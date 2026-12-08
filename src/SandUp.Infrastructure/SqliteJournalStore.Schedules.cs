using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SandUp.Application;
using SandUp.Domain;

namespace SandUp.Infrastructure;

public sealed partial class SqliteJournalStore
{
    internal static void InstallTaskSchedules(SqliteConnection db, SqliteTransaction tx) => Execute(db, tx, """
        CREATE TABLE IF NOT EXISTS task_repeat_rules (
            task_id TEXT NOT NULL REFERENCES library_tasks(id) ON DELETE CASCADE,
            starts_on TEXT NOT NULL, kind INTEGER NOT NULL, weekdays INTEGER NOT NULL,
            PRIMARY KEY(task_id,starts_on));
        CREATE TABLE IF NOT EXISTS task_repeat_skips (
            task_id TEXT NOT NULL REFERENCES library_tasks(id) ON DELETE CASCADE,
            period_type TEXT NOT NULL, period_key TEXT NOT NULL, PRIMARY KEY(task_id,period_type,period_key));
        CREATE TABLE IF NOT EXISTS legacy_task_map (
            habit_id TEXT PRIMARY KEY REFERENCES habit_definitions(habit_id),
            task_id TEXT REFERENCES library_tasks(id) ON DELETE SET NULL);
        """);

    public Task<TaskRepeatRule?> ReadRepeatRuleAsync(Guid taskId) => Run(false, (db, tx) =>
        ReadRows(db, tx, """
            SELECT task_id,starts_on,kind,weekdays FROM task_repeat_rules
            WHERE task_id=$p0 ORDER BY starts_on DESC LIMIT 1
            """, ReadRule, Id(taskId)).SingleOrDefault());

    public Task SaveRepeatRuleAsync(TaskRepeatRule rule) => Run(true, (db, tx) =>
    {
        rule.Validate();
        if (rule.Start < today()) throw new ArgumentException("开始日期须为今天或未来日期。");
        if (ReadDefinition(db, tx, rule.TaskId) is null) throw new JournalConflictException();
        var changed = Execute(db, tx, "DELETE FROM task_repeat_rules WHERE task_id=$p0 AND starts_on>=$p1", Id(rule.TaskId), Date(rule.Start));
        WriteRepeatRule(db, tx, rule);
        TouchScheduleDates(db, tx, rule.Start);
        return changed;
    });

    private static void TouchScheduleDates(SqliteConnection db, SqliteTransaction tx, DateOnly from) => Execute(db, tx, """
        UPDATE daily_entries SET revision=revision+1 WHERE date>=$p0;
        UPDATE period_plans SET revision=revision+1 WHERE period_type='week' AND period_key>=$p1;
        """, Date(from), PeriodKey.For(PeriodKind.Week, from).Key);

    private static TaskRepeatRule ReadRule(SqliteDataReader row) =>
        new(ReadId(row, 0), DateOnly.Parse(row.GetString(1), System.Globalization.CultureInfo.InvariantCulture),
            (TaskRepeatKind)row.GetInt32(2), row.GetInt32(3));

    private static void WriteRepeatRule(SqliteConnection db, SqliteTransaction tx, TaskRepeatRule rule) =>
        Execute(db, tx, "INSERT INTO task_repeat_rules VALUES($p0,$p1,$p2,$p3)", Id(rule.TaskId), Date(rule.Start), (int)rule.Kind, rule.Days);

    private sealed record Schedule(IReadOnlyDictionary<Guid, LibraryTask> Tasks, ILookup<Guid, TaskRepeatRule> Rules,
        HashSet<(Guid TaskId, string Type, string Key)> Skips);

    private static Schedule LoadSchedule(SqliteConnection db, SqliteTransaction tx, DateOnly through) =>
        new(ReadDefinitions(db, tx).ToDictionary(task => task.Id),
            ReadRows(db, tx, """
                SELECT task_id,starts_on,kind,weekdays FROM task_repeat_rules WHERE starts_on<=$p0 ORDER BY starts_on DESC
                """, ReadRule, Date(through)).ToLookup(rule => rule.TaskId),
            ReadRows(db, tx, "SELECT task_id,period_type,period_key FROM task_repeat_skips",
                row => (ReadId(row, 0), row.GetString(1), row.GetString(2))).ToHashSet());

    private static Guid RepeatId(Guid taskId, string type, string key) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"sandup-repeat:{taskId:N}:{type}:{key}")).AsSpan(0, 16));

    private static ImmutableArray<TaskUse> ReadProjectedUses(SqliteConnection db, SqliteTransaction tx,
        IEnumerable<TaskUse> saved, DateOnly today)
    {
        var throughWeek = PeriodKey.For(PeriodKind.Week, today).Range().End;
        var schedule = LoadSchedule(db, tx, throughWeek);
        var stored = saved.Select(use => (use.TaskId, use.Period?.Type ?? "day", use.Period?.Key ?? Date(use.Range.Start))).ToHashSet();
        var result = ImmutableArray.CreateBuilder<TaskUse>();
        foreach (var group in schedule.Rules)
        {
            int nextStart = throughWeek.DayNumber + 1;
            foreach (var rule in group)
            {
                if (rule.Kind == TaskRepeatKind.Weekly)
                {
                    int monday = PeriodKey.For(PeriodKind.Week, rule.Start).Range().Start.DayNumber;
                    for (; monday <= today.DayNumber; monday += 7)
                    {
                        var week = PeriodKey.For(PeriodKind.Week, DateOnly.FromDayNumber(monday));
                        var range = week.Range();
                        if (range.End.DayNumber >= nextStart) break;
                        AddIfProjected(rule.TaskId, "week", week.Key, range, week);
                    }
                }
                else if (rule.Kind != TaskRepeatKind.Paused)
                {
                    int end = Math.Min(today.DayNumber, nextStart - 1);
                    for (int day = rule.Start.DayNumber; day <= end; day++)
                    {
                        var date = DateOnly.FromDayNumber(day);
                        if (rule.AppliesTo(date)) AddIfProjected(rule.TaskId, "day", Date(date), new(date, date), null);
                    }
                }
                nextStart = rule.Start.DayNumber;
            }
        }
        return result.ToImmutable();

        void AddIfProjected(Guid taskId, string type, string key, JournalDateRange range, PeriodKey? period)
        {
            if (!stored.Contains((taskId, type, key)) && !schedule.Skips.Contains((taskId, type, key)))
                result.Add(new(taskId, range, period));
        }
    }

    private static ImmutableArray<JournalItem> Project(ImmutableArray<JournalItem> stored, JournalDateRange range,
        string type, string key, Schedule schedule)
    {
        var due = new HashSet<Guid>();
        foreach (var group in schedule.Rules)
        {
            var rule = group.FirstOrDefault(candidate => candidate.Start <= range.End);
            if (rule is not null && !schedule.Skips.Contains((rule.TaskId, type, key)) &&
                (type == "week" ? rule.Kind == TaskRepeatKind.Weekly : rule.AppliesTo(range.Start)))
                due.Add(rule.TaskId);
        }
        var rows = ImmutableArray.CreateBuilder<JournalItem>();
        var parents = stored.Select(item => item.ParentId).ToHashSet();
        var satisfied = new HashSet<Guid>();
        foreach (var item in stored)
        {
            var active = due.Contains(item.TaskId);
            bool generated = item.Id == RepeatId(item.TaskId, type, key);
            if (generated && !active && !item.Done && item.ParentId is null && !parents.Contains(item.Id)) continue;
            rows.Add(item with { Recurring = generated || active });
            if (active) satisfied.Add(item.TaskId);
        }
        foreach (var taskId in due.Except(satisfied))
        {
            if (!schedule.Tasks.TryGetValue(taskId, out var task)) continue;
            rows.Add(new JournalItem(RepeatId(task.Id, type, key), task.Name, Description: task.Description, LibraryId: task.Id)
            { Recurring = true });
        }
        return rows.ToImmutable();
    }

    private DailyEntry AgendaDay(SqliteConnection db, SqliteTransaction tx, DateOnly date)
    {
        var stored = ReadDay(db, tx, date);
        return !unifiedTasks ? stored : stored with
        {
            Tasks = Project(stored.Tasks, new(date, date), "day", Date(date), LoadSchedule(db, tx, date))
        };
    }

    private PeriodPlan AgendaPlan(SqliteConnection db, SqliteTransaction tx, PeriodKey period)
    {
        var stored = ReadPlan(db, tx, period);
        return !unifiedTasks || period.Kind != PeriodKind.Week ? stored : stored with
        {
            Goals = Project(stored.Goals, period.Range(), "week", period.Key, LoadSchedule(db, tx, period.Range().End))
        };
    }

    private DailyEntry SaveAgendaDay(SqliteConnection db, SqliteTransaction tx, DailyEntry day)
    {
        if (!unifiedTasks) return WriteDay(db, tx, day, today(), import: false)!;
        var current = AgendaDay(db, tx, day.Date);
        if (current.Revision != day.Revision) throw new JournalConflictException();
        RecordSkips(db, tx, "day", Date(day.Date), current.Tasks, day.Tasks);
        var saved = ReadDay(db, tx, day.Date);
        WriteDay(db, tx, day with { Tasks = PrepareVirtualEdits(current.Tasks, saved.Tasks, day.Tasks) }, today(), import: false);
        return AgendaDay(db, tx, day.Date);
    }

    private PeriodPlan SaveAgendaPlan(SqliteConnection db, SqliteTransaction tx, PeriodPlan plan)
    {
        if (!unifiedTasks || plan.Period.Kind != PeriodKind.Week) return WritePlan(db, tx, plan, today(), import: false)!;
        var current = AgendaPlan(db, tx, plan.Period);
        if (current.Revision != plan.Revision) throw new JournalConflictException();
        RecordSkips(db, tx, "week", plan.Period.Key, current.Goals, plan.Goals);
        var saved = ReadPlan(db, tx, plan.Period);
        WritePlan(db, tx, plan with { Goals = PrepareVirtualEdits(current.Goals, saved.Goals, plan.Goals) }, today(), import: false);
        return AgendaPlan(db, tx, plan.Period);
    }

    private static void RecordSkips(SqliteConnection db, SqliteTransaction tx, string type, string key,
        ImmutableArray<JournalItem> before, ImmutableArray<JournalItem> after)
    {
        var retained = after.Select(item => item.TaskId).ToHashSet();
        foreach (var item in before.Where(item => item.Recurring && !retained.Contains(item.TaskId)))
            Execute(db, tx, "INSERT OR IGNORE INTO task_repeat_skips VALUES($p0,$p1,$p2)", Id(item.TaskId), type, key);
    }

    private static ImmutableArray<JournalItem> PrepareVirtualEdits(ImmutableArray<JournalItem> projected,
        ImmutableArray<JournalItem> saved, ImmutableArray<JournalItem> draft)
    {
        var storedIds = saved.Select(item => item.Id).ToHashSet();
        var original = projected.Where(item => item.Recurring && !storedIds.Contains(item.Id)).ToDictionary(item => item.Id);
        return original.Count == 0 ? draft : [.. draft.Select(item => original.TryGetValue(item.Id, out var before)
            ? item with { Selection = new(new(before.TaskId, before.Text, before.Description), false) } : item)];
    }

    private ImmutableArray<JournalDay> CalendarDays(SqliteConnection db, SqliteTransaction tx, JournalDateRange range, DateOnly asOf)
    {
        var entries = ReadEntries(db, tx, range);
        if (unifiedTasks)
        {
            var schedule = LoadSchedule(db, tx, range.End);
            entries = [.. entries.Select(day => day with
            {
                Tasks = Project(day.Tasks, new(day.Date, day.Date), "day", Date(day.Date), schedule)
            })];
        }
        return ReadCalendarDays(db, tx, range, entries, asOf, combined: unifiedTasks);
    }

    public Task ActivateUnifiedTasksAsync() => Run(true, (db, tx) =>
    {
        var values = ReadRows(db, tx, "SELECT key,payload FROM app_values WHERE key IN ('unified_tasks','task_history_start')",
            row => (row.GetString(0), row.GetString(1))).ToDictionary(value => value.Item1, value => value.Item2);
        if (values.ContainsKey("unified_tasks")) return 0;
        var start = values.TryGetValue("task_history_start", out var json) ? JsonSerializer.Deserialize<DateOnly>(json) : today();
        var days = ReadEntries(db, tx, new(DateOnly.MinValue, DateOnly.MaxValue));
        ConvertLegacyTasks(db, tx, ReadHabits(db, tx), days, start);
        Execute(db, tx, "INSERT INTO app_values VALUES ('unified_tasks','true')");
        return 0;
    });

    private static void ConvertLegacyTasks(SqliteConnection db, SqliteTransaction tx, ImmutableArray<JournalHabit> habits,
        ImmutableArray<DailyEntry> days, DateOnly start)
    {
        var map = ReadRows(db, tx, "SELECT habit_id,task_id FROM legacy_task_map",
            row => (Habit: ReadId(row, 0), Task: row.IsDBNull(1) ? (Guid?)null : ReadId(row, 1)))
            .ToDictionary(pair => pair.Habit, pair => pair.Task);
        var definitions = ReadDefinitions(db, tx).ToList();
        var used = days.SelectMany(day => (day.HabitTargets ?? []).Concat(day.CheckedHabits)
            .Concat((day.HabitOverrides ?? []).Select(change => change.HabitId))).ToHashSet();
        foreach (var habit in habits.Where(habit => habit.Frequency != HabitFrequency.Once && habit.Status != HabitStatus.Removed || used.Contains(habit.Id)))
        {
            if (map.ContainsKey(habit.Id)) continue;
            var task = definitions.FirstOrDefault(task => TaskLibrary.NamesEqual(task.Name, habit.Name));
            if (task is null)
            {
                var id = definitions.Any(task => task.Id == habit.Id) ? Guid.NewGuid() : habit.Id;
                task = new(id, habit.Name);
                SaveDefinition(db, tx, task, null);
                definitions.Add(task);
            }
            map.Add(habit.Id, task.Id);
            Execute(db, tx, "INSERT INTO legacy_task_map VALUES($p0,$p1)", Id(habit.Id), Id(task.Id));
            if (habit.Frequency != HabitFrequency.Once && habit.Status != HabitStatus.Removed &&
                ReadRows(db, tx, "SELECT 1 FROM task_repeat_rules WHERE task_id=$p0 LIMIT 1", _ => 1, Id(task.Id)).Count == 0)
                WriteRepeatRule(db, tx, new(task.Id, start, habit.Status == HabitStatus.Inactive ? TaskRepeatKind.Paused :
                    habit.Frequency == HabitFrequency.Daily ? TaskRepeatKind.Daily : TaskRepeatKind.Weekdays));
        }
        var byId = definitions.ToDictionary(task => task.Id);
        foreach (var day in days)
        {
            var targets = day.Date < start ? day.HabitTargets ?? day.CheckedHabits :
                [.. (day.HabitOverrides ?? []).Where(change => change.Included).Select(change => change.HabitId).Concat(day.CheckedHabits).Distinct()];
            var items = day.Tasks;
            var excluded = (day.HabitOverrides ?? []).Where(change => !change.Included).Select(change => change.HabitId).ToHashSet();
            foreach (var habit in excluded)
                if (map.GetValueOrDefault(habit) is Guid taskId)
                    Execute(db, tx, "INSERT OR IGNORE INTO task_repeat_skips VALUES($p0,'day',$p1)", Id(taskId), Date(day.Date));
            foreach (var habit in targets)
            {
                if (excluded.Contains(habit) || map.GetValueOrDefault(habit) is not Guid taskId) continue;
                var task = byId[taskId];
                var checkedIn = day.CheckedHabits.Contains(habit);
                var prior = items.FirstOrDefault(item => item.TaskId == task.Id);
                if (prior is null)
                    items = items.Add(new(RepeatId(task.Id, "legacy", Date(day.Date)), task.Name, checkedIn,
                        Description: task.Description, LibraryId: task.Id));
                else if (checkedIn && !prior.Done)
                    items = items.Replace(prior, prior with { Done = true });
            }
            if (items != day.Tasks)
                WriteDay(db, tx, day with { Tasks = items }, start, import: false, resolvedTransfer: true);
        }
    }
}
