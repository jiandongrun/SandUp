using System.Collections.Immutable;
using System.Globalization;
using Microsoft.Data.Sqlite;
using SandUp.Domain;

namespace SandUp.Infrastructure;

public sealed partial class SqliteJournalStore
{
    private sealed record SavedHarvestField(string Type, string Key, Guid? HarvestId, HarvestField Field);

    internal static void InstallHarvestsAndArchive(SqliteConnection db, SqliteTransaction tx) => Execute(db, tx, """
        CREATE TABLE IF NOT EXISTS archived_tasks (
            task_id TEXT PRIMARY KEY REFERENCES library_tasks(id) ON DELETE CASCADE);
        CREATE TABLE IF NOT EXISTS journal_task_harvests (
            source_type TEXT NOT NULL, source_key TEXT NOT NULL, id TEXT NOT NULL,
            task_id TEXT REFERENCES library_tasks(id) ON DELETE SET NULL,
            task_name TEXT NOT NULL, content TEXT NOT NULL, sort_order INTEGER NOT NULL,
            PRIMARY KEY(source_type,source_key,id));
        CREATE INDEX IF NOT EXISTS task_harvests_by_task ON journal_task_harvests(task_id);
        """);

    internal static void InstallHarvestFields(SqliteConnection db, SqliteTransaction tx)
    {
        Execute(db, tx, """
        CREATE TABLE IF NOT EXISTS journal_harvest_fields (
            source_type TEXT NOT NULL, source_key TEXT NOT NULL, harvest_id TEXT NOT NULL,
            text_offset INTEGER NOT NULL CHECK(text_offset>=0), clock_time TEXT, number_value TEXT,
            CHECK((clock_time IS NULL)<>(number_value IS NULL)),
            PRIMARY KEY(source_type,source_key,harvest_id,text_offset));
        """);
        if (!ReadRows(db, tx, "PRAGMA table_info(journal_task_harvests)", row => row.GetString(1)).Contains("note_offset"))
            Execute(db, tx, "ALTER TABLE journal_task_harvests ADD COLUMN note_offset INTEGER");
    }

    private static SavedHarvestField ReadHarvestField(SqliteDataReader row) => new(row.GetString(0), row.GetString(1),
        row.GetString(2).Length == 0 ? null : ReadId(row, 2), new(row.GetInt32(3),
            row.IsDBNull(4) ? null : TimeOnly.ParseExact(row.GetString(4), "HH:mm", CultureInfo.InvariantCulture),
            row.IsDBNull(5) ? null : decimal.Parse(row.GetString(5), CultureInfo.InvariantCulture)));

    private static ILookup<(string Type, string Key, Guid? Id), HarvestField> ReadSavedHarvestFields(
        SqliteConnection db, SqliteTransaction tx, string? type = null, string? from = null, string? through = null) =>
        ReadRows(db, tx, """
            SELECT source_type,source_key,harvest_id,text_offset,clock_time,number_value FROM journal_harvest_fields
            WHERE ($p0 IS NULL AND harvest_id<>'') OR (source_type=$p0 AND source_key BETWEEN $p1 AND $p2)
            ORDER BY source_type,source_key,harvest_id,text_offset
            """, ReadHarvestField, type, from, through).ToLookup(entry => (entry.Type, entry.Key, entry.HarvestId), entry => entry.Field);

    public Task<ImmutableArray<HarvestFieldEntry>> ReadHarvestFieldsAsync(JournalDateRange range) => Run<ImmutableArray<HarvestFieldEntry>>(false, (db, tx) =>
    {
        if (range.Start > range.End) throw new ArgumentOutOfRangeException(nameof(range));
        var entries = ReadRows(db, tx, """
            SELECT f.source_type,f.source_key,f.harvest_id,f.text_offset,f.clock_time,f.number_value,h.task_id
            FROM journal_harvest_fields f LEFT JOIN journal_task_harvests h
            ON h.source_type=f.source_type AND h.source_key=f.source_key AND h.id=f.harvest_id
            WHERE f.source_type<>'day' OR f.source_key BETWEEN $p0 AND $p1
            ORDER BY f.source_type,f.source_key,f.harvest_id,f.text_offset
            """, row =>
        {
            var field = ReadHarvestField(row);
            PeriodKey? period = field.Type == "day" ? null : ReadPeriodKey(field.Type, field.Key);
            var date = period?.Range().Start ?? ReadDateOnly(field.Key);
            return new HarvestFieldEntry(date, period, field.HarvestId, row.IsDBNull(6) ? null : ReadId(row, 6), field.Field);
        }, Date(range.Start), Date(range.End));
        return [.. entries.Where(entry => entry.Date <= range.End &&
            (entry.Period?.Range().End ?? entry.Date) >= range.Start).OrderBy(entry => entry.Date)];
    });

    private static TaskHarvest ReadHarvest(SqliteDataReader row,
        ILookup<(string Type, string Key, Guid? Id), HarvestField> fields)
    {
        var id = ReadId(row, 2);
        return new(id, row.IsDBNull(3) ? null : ReadId(row, 3), row.GetString(4), row.GetString(5))
        {
            NoteOffset = row.IsDBNull(6) ? null : row.GetInt32(6),
            Fields = [.. fields[(row.GetString(0), row.GetString(1), id)]]
        };
    }

    private static ILookup<string, TaskHarvest> ReadHarvests(SqliteConnection db, SqliteTransaction tx,
        string type, string from, string through, ILookup<(string Type, string Key, Guid? Id), HarvestField> fields) =>
        ReadRows(db, tx, """
            SELECT source_type,source_key,id,task_id,task_name,content,note_offset FROM journal_task_harvests
            WHERE source_type=$p0 AND source_key BETWEEN $p1 AND $p2 ORDER BY source_key,sort_order
            """, row => (Key: row.GetString(1), Record: ReadHarvest(row, fields)), type, from, through)
            .ToLookup(entry => entry.Key, entry => entry.Record);

    private static ImmutableArray<TaskHarvestEntry> ReadLinkedHarvests(SqliteConnection db, SqliteTransaction tx)
    {
        var fields = ReadSavedHarvestFields(db, tx);
        return [.. ReadRows(db, tx, """
            SELECT source_type,source_key,id,task_id,task_name,content,note_offset FROM journal_task_harvests
            WHERE task_id IS NOT NULL ORDER BY source_type,source_key,sort_order
            """, row =>
        {
            var record = ReadHarvest(row, fields);
            if (row.GetString(0) == "day") return new TaskHarvestEntry(ReadDateOnly(row.GetString(1)), null, record);
            var period = ReadPeriodKey(row.GetString(0), row.GetString(1));
            return new TaskHarvestEntry(period.Range().Start, period, record);
        })];
    }

    private static DateOnly ReadDateOnly(string value) =>
        DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static PeriodKey ReadPeriodKey(string type, string value)
    {
        if (!Enum.TryParse<PeriodKind>(type, true, out var kind) || !PeriodKey.TryParse(kind, value, out var key))
            throw new InvalidDataException("周期键无效。");
        return key;
    }

    private static void WriteHarvests(SqliteConnection db, SqliteTransaction tx, string type, string key,
        string notes, ImmutableArray<HarvestField> noteFields, ImmutableArray<TaskHarvest> records)
    {
        HarvestField.Validate(notes, noteFields);
        TaskHarvest.Validate(records, notes, noteFields);
        Execute(db, tx, "DELETE FROM journal_task_harvests WHERE source_type=$p0 AND source_key=$p1", type, key);
        Execute(db, tx, "DELETE FROM journal_harvest_fields WHERE source_type=$p0 AND source_key=$p1", type, key);
        WriteFields("", noteFields);
        for (int i = 0; i < records.Length; i++)
        {
            var record = records[i];
            Execute(db, tx, """
                INSERT INTO journal_task_harvests VALUES($p0,$p1,$p2,(SELECT id FROM library_tasks WHERE id=$p3),$p4,$p5,$p6,$p7)
                """, type, key, Id(record.Id), record.TaskId is Guid task ? Id(task) : null, record.TaskName, record.Text, i,
                    record.NoteOffset);
            WriteFields(Id(record.Id), record.Fields);
        }

        void WriteFields(string harvestId, ImmutableArray<HarvestField> fields)
        {
            if (fields.IsDefaultOrEmpty) return;
            foreach (var field in fields)
                Execute(db, tx, "INSERT INTO journal_harvest_fields VALUES($p0,$p1,$p2,$p3,$p4,$p5)",
                    type, key, harvestId, field.Offset, field.Time?.ToString("HH:mm", CultureInfo.InvariantCulture),
                    field.Number?.ToString(CultureInfo.InvariantCulture));
        }
    }
}
