using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SandUp.Application;
using SandUp.Domain;

namespace SandUp.Infrastructure;

public sealed partial class SqliteJournalStore(string databasePath, Func<DateOnly>? localToday = null, bool unifiedTasks = false) : IJournalStore
{
    private readonly string path = Path.GetFullPath(databasePath);
    private readonly Func<DateOnly> today = localToday ?? (() => DateOnly.FromDateTime(DateTime.Now));

    internal static void InstallSchema(SqliteConnection db, SqliteTransaction tx)
    {
        Execute(db, tx, """
            CREATE TABLE IF NOT EXISTS daily_entries (
                date TEXT PRIMARY KEY, score INTEGER CHECK(score IN (1,20,40,60,80,100)),
                summary TEXT NOT NULL, notes TEXT NOT NULL, revision INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS daily_tasks (
                date TEXT NOT NULL REFERENCES daily_entries(date) ON DELETE CASCADE,
                task_id TEXT NOT NULL, title TEXT NOT NULL, done INTEGER NOT NULL CHECK(done IN (0,1)),
                sort_order INTEGER NOT NULL, carried_from TEXT,
                PRIMARY KEY(date,task_id), UNIQUE(date,carried_from));
            CREATE TABLE IF NOT EXISTS habit_definitions (
                habit_id TEXT PRIMARY KEY, name TEXT NOT NULL, status INTEGER NOT NULL CHECK(status IN (0,1,2)));
            CREATE TABLE IF NOT EXISTS daily_habit_logs (
                date TEXT NOT NULL REFERENCES daily_entries(date) ON DELETE CASCADE,
                habit_id TEXT NOT NULL REFERENCES habit_definitions(habit_id), PRIMARY KEY(date,habit_id));
            CREATE TABLE IF NOT EXISTS period_plans (
                period_type TEXT NOT NULL CHECK(period_type IN ('week','month','quarter','year')),
                period_key TEXT NOT NULL, summary TEXT NOT NULL, notes TEXT NOT NULL, revision INTEGER NOT NULL,
                PRIMARY KEY(period_type,period_key));
            CREATE TABLE IF NOT EXISTS period_goals (
                period_type TEXT NOT NULL, period_key TEXT NOT NULL,
                goal_id TEXT NOT NULL, title TEXT NOT NULL, done INTEGER NOT NULL CHECK(done IN (0,1)), sort_order INTEGER NOT NULL,
                PRIMARY KEY(period_type,period_key,goal_id),
                FOREIGN KEY(period_type,period_key) REFERENCES period_plans(period_type,period_key) ON DELETE CASCADE);
            """);
        foreach (var habit in JournalHabit.Defaults)
            Execute(db, tx, "INSERT OR IGNORE INTO habit_definitions VALUES($p0,$p1,$p2)", Id(habit.Id), habit.Name, (int)habit.Status);
    }

    // Use short transactions on a connection independent of the timer's store and queue.
    private Task<T> Run<T>(bool write, Func<SqliteConnection, SqliteTransaction, T> action) => Task.Run(() =>
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, ForeignKeys = true, DefaultTimeout = 1
        }.ToString());
        db.Open();
        if (write) db.CreateFunction<string, string, bool>("task_names_equal", TaskLibrary.NamesEqual, isDeterministic: true);
        using var tx = db.BeginTransaction(deferred: !write);
        var result = action(db, tx);
        tx.Commit();
        return result;
    });

    // Schema v3: assessments, nesting and descriptions. Installed only by SqliteWorkClockStore.OpenAndMigrateAsync
    // so that user_version always describes every table; older builds refuse a v3 database instead of dropping rows.
    // IF NOT EXISTS keeps databases that 1.21.x extended lazily under user_version 2 upgradable.
    internal static void InstallV3Schema(SqliteConnection db, SqliteTransaction tx) => Execute(db, tx, """
        CREATE TABLE IF NOT EXISTS daily_assessments (
            date TEXT PRIMARY KEY REFERENCES daily_entries(date) ON DELETE CASCADE,
            self_fulfillment INTEGER CHECK(self_fulfillment BETWEEN 0 AND 100),
            habit_targets TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS daily_task_parents (
            date TEXT NOT NULL, task_id TEXT NOT NULL, parent_id TEXT NOT NULL,
            PRIMARY KEY(date,task_id),
            FOREIGN KEY(date,task_id) REFERENCES daily_tasks(date,task_id) ON DELETE CASCADE,
            FOREIGN KEY(date,parent_id) REFERENCES daily_tasks(date,task_id) ON DELETE CASCADE);
        CREATE TABLE IF NOT EXISTS period_goal_parents (
            period_type TEXT NOT NULL, period_key TEXT NOT NULL, goal_id TEXT NOT NULL, parent_id TEXT NOT NULL,
            PRIMARY KEY(period_type,period_key,goal_id),
            FOREIGN KEY(period_type,period_key,goal_id) REFERENCES period_goals(period_type,period_key,goal_id) ON DELETE CASCADE,
            FOREIGN KEY(period_type,period_key,parent_id) REFERENCES period_goals(period_type,period_key,goal_id) ON DELETE CASCADE);
        CREATE TABLE IF NOT EXISTS daily_task_descriptions (
            date TEXT NOT NULL, task_id TEXT NOT NULL, description TEXT NOT NULL,
            PRIMARY KEY(date,task_id),
            FOREIGN KEY(date,task_id) REFERENCES daily_tasks(date,task_id) ON DELETE CASCADE);
        CREATE TABLE IF NOT EXISTS period_goal_descriptions (
            period_type TEXT NOT NULL, period_key TEXT NOT NULL, goal_id TEXT NOT NULL, description TEXT NOT NULL,
            PRIMARY KEY(period_type,period_key,goal_id),
            FOREIGN KEY(period_type,period_key,goal_id) REFERENCES period_goals(period_type,period_key,goal_id) ON DELETE CASCADE);
        """);

    public Task<DailyEntry> ReadDayAsync(DateOnly date) => Run(false, (db, tx) => AgendaDay(db, tx, date));
    public Task<DailyEntry> SaveDayAsync(DailyEntry day) => Run(true, (db, tx) => SaveAgendaDay(db, tx, day));
    public Task<DailyEntry> SaveDayReviewAsync(DailyEntry original, string notes, ImmutableArray<TaskHarvest> harvests,
        int? selfFulfillment, ImmutableArray<HarvestField> noteFields = default) => Run(true, (db, tx) =>
    {
        var current = ReadDay(db, tx, original.Date);
        if (current.Notes != original.Notes || current.SelfFulfillment != original.SelfFulfillment ||
            !current.NoteFields.SequenceEqual(original.NoteFields) || !current.Harvests.SequenceEqual(original.Harvests))
            throw new JournalConflictException();
        if (selfFulfillment is < 0 or > 100) throw new ArgumentException("自我充实度请输入 0–100 的整数。");
        var key = Date(original.Date);
        Execute(db, tx, """
            INSERT INTO daily_entries(date,summary,notes,revision) VALUES($p0,'',$p1,1)
            ON CONFLICT(date) DO UPDATE SET summary='',notes=excluded.notes,revision=revision+1
            """, key, notes);
        var fields = noteFields.IsDefault && notes == original.Notes ? original.NoteFields : noteFields;
        WriteHarvests(db, tx, "day", key, notes, fields, harvests);
        Execute(db, tx, """
            INSERT INTO daily_assessments(date,self_fulfillment,habit_targets) VALUES($p0,$p1,$p2)
            ON CONFLICT(date) DO UPDATE SET self_fulfillment=excluded.self_fulfillment
            """, key, selfFulfillment, JsonSerializer.Serialize(current.HabitsForDay(ReadHabits(db, tx), today())));
        return AgendaDay(db, tx, original.Date);
    });
    public Task<bool> ImportDayAsync(DailyEntry day) => Run(true, (db, tx) => WriteDay(db, tx, day, today(), import: true) is not null);

    public Task<DailyEntry> SetTodayTaskDoneAsync(DateOnly date, Guid taskId, bool done) => Run(true, (db, tx) =>
    {
        EnsureToday(date);
        var day = AgendaDay(db, tx, date);
        var task = day.Tasks.FirstOrDefault(item => item.Id == taskId) ?? throw new JournalConflictException();
        if (task.Done == done) return day;
        return SaveAgendaDay(db, tx, day with { Tasks = day.Tasks.Replace(task, task with { Done = done }) });
    });

    public Task<DailyEntry> SetTodayHabitCheckedAsync(DateOnly date, Guid habitId, bool isChecked) => Run(true, (db, tx) =>
    {
        EnsureToday(date);
        var day = ReadDay(db, tx, date);
        if (!day.HabitsForDay(ReadHabits(db, tx), date).Contains(habitId)) throw new JournalConflictException();
        if (day.CheckedHabits.Contains(habitId) == isChecked) return day;
        var habits = isChecked ? day.CheckedHabits.Add(habitId) : day.CheckedHabits.Remove(habitId);
        return WriteDay(db, tx, day with { CheckedHabits = habits }, date, import: false)!;
    });

    private void EnsureToday(DateOnly date)
    {
        if (date != today()) throw new JournalConflictException();
    }

    public Task<DailyEntry> CarryUnfinishedAsync(DateOnly target, long expectedRevision) => Run(true, (db, tx) =>
    {
        var current = AgendaDay(db, tx, target);
        if (target == DateOnly.MinValue) return current;
        var previous = AgendaDay(db, tx, target.AddDays(-1));
        var tasks = JournalItemTree.CarryUnfinished(current.Tasks, previous.Tasks);
        if (tasks == current.Tasks) return current;
        if (current.Revision != expectedRevision) throw new JournalConflictException();
        return SaveAgendaDay(db, tx, current with { Tasks = tasks });
    });

    public Task<JournalCalendar> ReadCalendarAsync(JournalDateRange range)
    {
        if (range.End.DayNumber - range.Start.DayNumber is < 0 or > 365) throw new ArgumentOutOfRangeException(nameof(range));
        return Run(false, (db, tx) =>
            new JournalCalendar(CalendarDays(db, tx, range, today()), unifiedTasks ? [] : ReadHabits(db, tx)));
    }

    public Task<JournalHome> ReadHomeAsync(DateOnly date, DateOnly? asOf = null) => Run<JournalHome>(false, (db, tx) =>
    {
        var today = asOf ?? date;
        var current = AgendaDay(db, tx, date);
        var habits = unifiedTasks ? [] : ReadHabits(db, tx);
        var start = date == DateOnly.MinValue ? date : date.AddDays(-1);
        var range = new JournalDateRange(start, date);
        ImmutableArray<DailyEntry> entries = start == date ? [current] : [AgendaDay(db, tx, start), current];
        var facts = ReadCalendarDays(db, tx, range, entries, today, combined: unifiedTasks);
        var yesterday = start == date ? null : facts[0];
        return new(current, habits, yesterday)
        {
            Assessment = facts[^1],
            Library = current.Tasks.IsEmpty ? TaskLibrary.Empty : new(ReadDefinitions(db, tx), ReadLinks(db, tx), []),
            Week = AgendaPlan(db, tx, PeriodKey.For(PeriodKind.Week, today))
        };
    });

    private static ImmutableArray<JournalDay> ReadCalendarDays(SqliteConnection db, SqliteTransaction tx,
        JournalDateRange range, ImmutableArray<DailyEntry> entries, DateOnly asOf, bool combined = false)
    {
        var byDate = entries.ToDictionary(entry => entry.Date);
        var start = Date(range.Start);
        var end = Date(range.End);
        var work = ReadRows(db, tx, """
            SELECT local_date,SUM(duration_ms) FROM time_slices
            WHERE local_date BETWEEN $p0 AND $p1 AND kind=$p2 GROUP BY local_date
            """, row => (Date: ReadDate(row), Value: row.GetInt64(1)), start, end, (int)SliceKind.Work)
            .ToDictionary(item => item.Date, item => item.Value);
        var rounds = ReadRows(db, tx, """
            SELECT end_date,COUNT(*) FROM sessions
            WHERE end_date BETWEEN $p0 AND $p1 AND outcome=$p2 GROUP BY end_date
            """, row => (Date: ReadDate(row), Value: row.GetInt32(1)), start, end, (int)SessionOutcome.Completed)
            .ToDictionary(item => item.Date, item => item.Value);
        return range.Days().Select(date =>
        {
            var entry = byDate.GetValueOrDefault(date) ?? DailyEntry.Empty(date);
            var completed = rounds.GetValueOrDefault(date);
            var excluded = (entry.HabitOverrides ?? []).Where(change => !change.Included).Select(change => change.HabitId).ToHashSet();
            return new JournalDay(date, date < asOf ? entry.LegacyScore : null,
                combined ? DailyAssessment.ForTasks(entry, completed, asOf) : DailyAssessment.For(entry, completed, asOf),
                work.GetValueOrDefault(date), completed, [.. entry.CheckedHabits.Where(id => !excluded.Contains(id))], HasPlan: entry.Revision > 0);
        }).ToImmutableArray();
    }

    public Task<PeriodPlan> ReadPlanAsync(PeriodKey period) => Run(false, (db, tx) => AgendaPlan(db, tx, period));

    public Task<ImmutableArray<PeriodPlan>> ReadPlansAsync(ImmutableArray<PeriodKey> periods) =>
        Run(false, (db, tx) => periods.Select(period => AgendaPlan(db, tx, period)).ToImmutableArray());

    public Task<ImmutableArray<ManagedTaskGroup>> ReadDailyTasksAsync(JournalDateRange range) => Run(false, (db, tx) =>
    {
        if (!unifiedTasks)
            return ReadTasks(db, tx, range).Select(group => new ManagedTaskGroup(group.Key, null, group.ToImmutableArray())).ToImmutableArray();
        var saved = ReadEntries(db, tx, range).ToDictionary(day => day.Date);
        var schedule = LoadSchedule(db, tx, range.End);
        return range.Days().Select(date => new ManagedTaskGroup(date, null,
            Project(saved.GetValueOrDefault(date)?.Tasks ?? [], new(date, date), "day", Date(date), schedule)))
            .Where(group => !group.Items.IsEmpty).ToImmutableArray();
    });

    public Task SetItemDoneAsync(DateOnly? date, PeriodKey? period, Guid itemId, bool done) => Run(true, (db, tx) =>
    {
        if (date is DateOnly dayDate)
        {
            var day = AgendaDay(db, tx, dayDate);
            var task = day.Tasks.FirstOrDefault(item => item.Id == itemId) ?? throw new JournalConflictException();
            if (task.Done == done) return 0;
            SaveAgendaDay(db, tx, day with { Tasks = day.Tasks.Replace(task, task with { Done = done }) });
            return 0;
        }
        if (period is PeriodKey periodKey)
        {
            var plan = AgendaPlan(db, tx, periodKey);
            var goal = plan.Goals.FirstOrDefault(item => item.Id == itemId) ?? throw new JournalConflictException();
            if (goal.Done == done) return 0;
            SaveAgendaPlan(db, tx, plan with { Goals = plan.Goals.Replace(goal, goal with { Done = done }) });
            return 0;
        }
        throw new ArgumentException("未指定任务所属日期或周期。");
    });

    public Task<PeriodPlan> SavePlanAsync(PeriodPlan plan) => Run(true, (db, tx) => SaveAgendaPlan(db, tx, plan));
    public Task<bool> ImportPlanAsync(PeriodPlan plan) => Run(true, (db, tx) => WritePlan(db, tx, plan, today(), import: true) is not null);

    public Task<JournalBackup> ReadBackupAsync(int year)
    {
        var period = new PeriodKey(PeriodKind.Year, year, 1);
        var range = period.Range();
        return Run(false, (db, tx) =>
        {
            var planKeys = ReadRows(db, tx, """
                SELECT period_type,period_key FROM period_plans
                WHERE substr(period_key,1,4)=$p0 AND period_type IN ('week','month','year')
                ORDER BY period_key,period_type
                """, row =>
            {
                var kind = Enum.Parse<PeriodKind>(row.GetString(0), ignoreCase: true);
                if (!PeriodKey.TryParse(kind, row.GetString(1), out var key)) throw new InvalidDataException("周期键无效。");
                return key;
            }, period.Key);
            var entries = ReadEntries(db, tx, range);
            return new JournalBackup(year, entries, ReadHabits(db, tx),
                planKeys.Select(key => ReadPlan(db, tx, key)).ToImmutableArray(),
                ReadCalendarDays(db, tx, range, entries, today()).Where(day => day.Score.HasValue).ToImmutableArray(),
                ReadDefinitions(db, tx), ReadLinks(db, tx));
        });
    }

    private static DailyEntry ReadDay(SqliteConnection db, SqliteTransaction tx, DateOnly date) =>
        ReadEntries(db, tx, new(date, date)).SingleOrDefault() ?? DailyEntry.Empty(date);

    private static ImmutableArray<DailyEntry> ReadEntries(SqliteConnection db, SqliteTransaction tx, JournalDateRange range)
    {
        var start = Date(range.Start);
        var end = Date(range.End);
        var entries = ReadRows(db, tx, """
            SELECT e.date,e.score,e.summary,e.notes,e.revision,a.self_fulfillment,a.habit_targets
            FROM daily_entries e LEFT JOIN daily_assessments a ON a.date=e.date
            WHERE e.date BETWEEN $p0 AND $p1 ORDER BY e.date
            """, row => new DailyEntry(ReadDate(row), ReadScore(row), DailyEntry.CombineNotes(row.GetString(2), row.GetString(3)),
                [], [], row.GetInt64(4), row.IsDBNull(5) ? null : row.GetInt32(5),
                row.IsDBNull(6) ? null : JsonSerializer.Deserialize<ImmutableArray<Guid>>(row.GetString(6))), start, end);
        if (entries.Count == 0) return [];
        var tasks = ReadTasks(db, tx, range);
        var logs = ReadLogs(db, tx, range);
        var fields = ReadSavedHarvestFields(db, tx, "day", start, end);
        var harvests = ReadHarvests(db, tx, "day", start, end, fields);
        var overrides = ReadRows(db, tx, """
            SELECT date,habit_id,included FROM daily_habit_overrides WHERE date BETWEEN $p0 AND $p1 ORDER BY date,habit_id
            """, row => (Date: ReadDate(row), Change: new HabitDayOverride(ReadId(row, 1), row.GetBoolean(2))), start, end)
            .ToLookup(entry => entry.Date, entry => entry.Change);
        return entries.Select(entry => entry with
        {
            Tasks = tasks[entry.Date].ToImmutableArray(), CheckedHabits = logs[entry.Date].ToImmutableArray(),
            Harvests = [.. harvests[Date(entry.Date)]], NoteFields = [.. fields[("day", Date(entry.Date), null)]],
            HabitOverrides = overrides.Contains(entry.Date) ? overrides[entry.Date].ToImmutableArray() : null
        }).ToImmutableArray();
    }

    private static ILookup<DateOnly, JournalItem> ReadTasks(SqliteConnection db, SqliteTransaction tx, JournalDateRange range) =>
        ReadRows(db, tx, """
            SELECT t.date,t.task_id,l.name,t.done,t.carried_from,p.parent_id,l.description,nullif(r.library_id,t.task_id)
            FROM daily_tasks t
            JOIN daily_task_refs r USING(date,task_id)
            JOIN library_tasks l ON l.id=r.library_id
            LEFT JOIN daily_task_parents p ON p.date=t.date AND p.task_id=t.task_id
            WHERE t.date BETWEEN $p0 AND $p1 ORDER BY t.date,t.sort_order
            """, row => (Date: ReadDate(row), Item: new JournalItem(ReadId(row, 1), row.GetString(2), row.GetBoolean(3),
                row.IsDBNull(4) ? null : ReadId(row, 4), row.IsDBNull(5) ? null : ReadId(row, 5),
                row.GetString(6), row.IsDBNull(7) ? null : ReadId(row, 7))), Date(range.Start), Date(range.End))
            .ToLookup(task => task.Date, task => task.Item);

    private static ILookup<DateOnly, Guid> ReadLogs(SqliteConnection db, SqliteTransaction tx, JournalDateRange range) =>
        ReadRows(db, tx, """
            SELECT date,habit_id FROM daily_habit_logs WHERE date BETWEEN $p0 AND $p1 ORDER BY date,habit_id
            """, row => (Date: ReadDate(row), Id: ReadId(row, 1)), Date(range.Start), Date(range.End))
            .ToLookup(log => log.Date, log => log.Id);

    private static DailyEntry? WriteDay(SqliteConnection db, SqliteTransaction tx, DailyEntry day, DateOnly asOf, bool import,
        bool resolvedTransfer = false)
    {
        ValidateItems(day.Tasks);
        if (day.LegacyScore is int score && JournalScore.Find(score) is null) throw new ArgumentException("原手填评分档位无效。");
        if (day.SelfFulfillment is < 0 or > 100) throw new ArgumentException("自我充实度请输入 0–100 的整数。");
        string date = Date(day.Date);
        int changes = import || day.Revision == 0
            ? Execute(db, tx, """
                INSERT INTO daily_entries(date,score,summary,notes,revision) VALUES($p0,$p1,'',$p2,1) ON CONFLICT(date) DO NOTHING
                """, date, day.LegacyScore, day.Notes)
            : Execute(db, tx, """
                UPDATE daily_entries SET score=$p1,summary='',notes=$p2,revision=revision+1 WHERE date=$p0 AND revision=$p3
                """, date, day.LegacyScore, day.Notes, day.Revision);
        if (changes == 0)
        {
            if (import) return null;
            var existing = ReadDay(db, tx, day.Date);
            if (existing.LegacyScore == day.LegacyScore && existing.SelfFulfillment == day.SelfFulfillment && existing.Notes == day.Notes &&
                existing.NoteFields.SequenceEqual(day.NoteFields) && existing.Harvests.SequenceEqual(day.Harvests) &&
                SamePlacements(existing.Tasks, day.Tasks) && existing.CheckedHabits.ToHashSet().SetEquals(day.CheckedHabits) &&
                (existing.HabitOverrides ?? []).ToHashSet().SetEquals(day.HabitOverrides ?? []) &&
                (day.Date >= asOf || day.HabitTargets is not { } requestedTargets ||
                    (existing.HabitTargets ?? []).SequenceEqual(requestedTargets))) return existing;
            throw new JournalConflictException();
        }
        var previous = resolvedTransfer ? [] : ReadTasks(db, tx, new(day.Date, day.Date))[day.Date].ToImmutableArray();
        Execute(db, tx, "DELETE FROM daily_tasks WHERE date=$p0", date);
        if (!resolvedTransfer)
        {
            if (import) day = day with { Tasks = ReuseImportedDefinitions(db, tx, day.Tasks) };
            SyncDefinitions(db, tx, day.Tasks, previous, import ? null : asOf);
        }
        for (var i = 0; i < day.Tasks.Length; i++)
        {
            var task = day.Tasks[i];
            Execute(db, tx, "INSERT INTO daily_tasks VALUES($p0,$p1,$p2,$p3,$p4,$p5)", date, Id(task.Id), task.Text,
                task.Done, i, task.CarriedFrom is Guid origin ? Id(origin) : null);
            Execute(db, tx, "INSERT INTO daily_task_refs VALUES($p0,$p1,$p2)", date, Id(task.Id), Id(task.TaskId));
        }
        foreach (var task in day.Tasks)
        {
            if (task.ParentId is Guid parentId)
                Execute(db, tx, "INSERT INTO daily_task_parents(date,task_id,parent_id) VALUES($p0,$p1,$p2)", date, Id(task.Id), Id(parentId));
            if (!string.IsNullOrWhiteSpace(task.Description))
                Execute(db, tx, "INSERT INTO daily_task_descriptions(date,task_id,description) VALUES($p0,$p1,$p2)",
                    date, Id(task.Id), task.Description.Trim());
        }
        Execute(db, tx, "DELETE FROM daily_habit_logs WHERE date=$p0", date);
        foreach (var habit in day.CheckedHabits.Distinct())
            Execute(db, tx, "INSERT INTO daily_habit_logs VALUES($p0,$p1)", date, Id(habit));
        Execute(db, tx, "DELETE FROM daily_habit_overrides WHERE date=$p0", date);
        foreach (var change in day.HabitOverrides ?? [])
            Execute(db, tx, "INSERT INTO daily_habit_overrides VALUES($p0,$p1,$p2)", date, Id(change.HabitId), change.Included);
        var targets = (import || resolvedTransfer && day.Revision == 0) && day.HabitTargets is { } importedTargets
            ? importedTargets : day.HabitsForDay(ReadHabits(db, tx), asOf);
        Execute(db, tx, """
            INSERT INTO daily_assessments(date,self_fulfillment,habit_targets) VALUES($p0,$p1,$p2)
            ON CONFLICT(date) DO UPDATE SET self_fulfillment=excluded.self_fulfillment,habit_targets=excluded.habit_targets
            """, date, day.SelfFulfillment, JsonSerializer.Serialize(targets));
        WriteHarvests(db, tx, "day", date, day.Notes, day.NoteFields, day.Harvests);
        return ReadDay(db, tx, day.Date);
    }

    private static PeriodPlan ReadPlan(SqliteConnection db, SqliteTransaction tx, PeriodKey period)
    {
        if (!period.IsValid) throw new ArgumentException("周期无效。");
        var plan = ReadRows(db, tx, "SELECT summary,notes,revision FROM period_plans WHERE period_type=$p0 AND period_key=$p1",
            row => new PeriodPlan(period, DailyEntry.CombineNotes(row.GetString(0), row.GetString(1)), [], row.GetInt64(2)), period.Type, period.Key)
            .SingleOrDefault();
        if (plan is null) return PeriodPlan.Empty(period);
        var goals = ReadRows(db, tx, """
            SELECT g.goal_id,l.name,g.done,p.parent_id,l.description,nullif(r.library_id,g.goal_id)
            FROM period_goals g
            JOIN period_goal_refs r USING(period_type,period_key,goal_id)
            JOIN library_tasks l ON l.id=r.library_id
            LEFT JOIN period_goal_parents p ON p.period_type=g.period_type AND p.period_key=g.period_key AND p.goal_id=g.goal_id
            WHERE g.period_type=$p0 AND g.period_key=$p1 ORDER BY g.sort_order
            """, row => new JournalItem(ReadId(row, 0), row.GetString(1), row.GetBoolean(2),
                ParentId: row.IsDBNull(3) ? null : ReadId(row, 3),
                Description: row.GetString(4), LibraryId: row.IsDBNull(5) ? null : ReadId(row, 5)), period.Type, period.Key);
        var fields = ReadSavedHarvestFields(db, tx, period.Type, period.Key, period.Key);
        return plan with { Goals = goals.ToImmutableArray(), NoteFields = [.. fields[(period.Type, period.Key, null)]],
            Harvests = [.. ReadHarvests(db, tx, period.Type, period.Key, period.Key, fields)[period.Key]] };
    }

    private static PeriodPlan? WritePlan(SqliteConnection db, SqliteTransaction tx, PeriodPlan plan, DateOnly asOf, bool import,
        bool resolvedTransfer = false)
    {
        ValidateItems(plan.Goals);
        if (!plan.Period.IsValid) throw new ArgumentException("周期无效。");
        var type = plan.Period.Type;
        var key = plan.Period.Key;
        int changes = import || plan.Revision == 0
            ? Execute(db, tx, """
                INSERT INTO period_plans VALUES($p0,$p1,'',$p2,1) ON CONFLICT(period_type,period_key) DO NOTHING
                """, type, key, plan.Notes)
            : Execute(db, tx, """
                UPDATE period_plans SET summary='',notes=$p2,revision=revision+1
                WHERE period_type=$p0 AND period_key=$p1 AND revision=$p3
                """, type, key, plan.Notes, plan.Revision);
        if (changes == 0)
        {
            if (import) return null;
            var existing = ReadPlan(db, tx, plan.Period);
            if (existing.Notes == plan.Notes && existing.NoteFields.SequenceEqual(plan.NoteFields) &&
                existing.Harvests.SequenceEqual(plan.Harvests) &&
                SamePlacements(existing.Goals, plan.Goals)) return existing;
            throw new JournalConflictException();
        }
        var previous = resolvedTransfer ? [] : ReadPlan(db, tx, plan.Period).Goals;
        Execute(db, tx, "DELETE FROM period_goals WHERE period_type=$p0 AND period_key=$p1", type, key);
        if (!resolvedTransfer)
        {
            if (import) plan = plan with { Goals = ReuseImportedDefinitions(db, tx, plan.Goals) };
            SyncDefinitions(db, tx, plan.Goals, previous, import ? null : asOf);
        }
        for (var i = 0; i < plan.Goals.Length; i++)
        {
            var goal = plan.Goals[i];
            Execute(db, tx, "INSERT INTO period_goals VALUES($p0,$p1,$p2,$p3,$p4,$p5)", type, key, Id(goal.Id), goal.Text, goal.Done, i);
            Execute(db, tx, "INSERT INTO period_goal_refs VALUES($p0,$p1,$p2,$p3)", type, key, Id(goal.Id), Id(goal.TaskId));
        }
        foreach (var goal in plan.Goals)
        {
            if (goal.ParentId is Guid parentId)
                Execute(db, tx, "INSERT INTO period_goal_parents(period_type,period_key,goal_id,parent_id) VALUES($p0,$p1,$p2,$p3)",
                    type, key, Id(goal.Id), Id(parentId));
            if (!string.IsNullOrWhiteSpace(goal.Description))
                Execute(db, tx, "INSERT INTO period_goal_descriptions(period_type,period_key,goal_id,description) VALUES($p0,$p1,$p2,$p3)",
                    type, key, Id(goal.Id), goal.Description.Trim());
        }
        WriteHarvests(db, tx, type, key, plan.Notes, plan.NoteFields, plan.Harvests);
        return ReadPlan(db, tx, plan.Period);
    }

    private static void ValidateItems(ImmutableArray<JournalItem> items) => JournalItemTree.Validate(items);

    private static string Id(Guid id) => id.ToString("N");
    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateOnly ReadDate(SqliteDataReader row) => DateOnly.ParseExact(row.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static Guid ReadId(SqliteDataReader row, int column) => Guid.ParseExact(row.GetString(column), "N");
    private static int? ReadScore(SqliteDataReader row) => row.IsDBNull(1) ? null : row.GetInt32(1);

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction tx, string sql, object?[] args)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        for (var i = 0; i < args.Length; i++) command.Parameters.AddWithValue("$p" + i, args[i] ?? DBNull.Value);
        return command;
    }

    private static int Execute(SqliteConnection db, SqliteTransaction tx, string sql, params object?[] args)
    {
        using var command = Command(db, tx, sql, args);
        return command.ExecuteNonQuery();
    }

    private static List<T> ReadRows<T>(SqliteConnection db, SqliteTransaction tx, string sql, Func<SqliteDataReader, T> read,
        params object?[] args)
    {
        using var command = Command(db, tx, sql, args);
        using var reader = command.ExecuteReader();
        var result = new List<T>();
        while (reader.Read()) result.Add(read(reader));
        return result;
    }
}
