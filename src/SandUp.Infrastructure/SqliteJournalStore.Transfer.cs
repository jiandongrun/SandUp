using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using SandUp.Application;
using SandUp.Domain;

namespace SandUp.Infrastructure;

public sealed partial class SqliteJournalStore
{
    public Task<JournalTransferData> ReadTransferAsync(JournalTransferModules modules) => Run(false, (db, tx) =>
    {
        var schedule = unifiedTasks ? LoadSchedule(db, tx, DateOnly.MaxValue) : null;
        var days = modules.HasFlag(JournalTransferModules.Days) ? ReadEntries(db, tx, new(DateOnly.MinValue, DateOnly.MaxValue)) : [];
        if (schedule is not null)
            days = [.. days.Select(day => day with { Tasks = Project(day.Tasks, new(day.Date, day.Date), "day", Date(day.Date), schedule) })];
        var plans = ImmutableArray.CreateBuilder<PeriodPlan>();
        ReadSelectedPlans(JournalTransferModules.Weeks, PeriodKind.Week);
        ReadSelectedPlans(JournalTransferModules.Months, PeriodKind.Month);
        ReadSelectedPlans(JournalTransferModules.Years, PeriodKind.Year);

        var taskIds = days.SelectMany(day => day.Tasks).Concat(plans.SelectMany(plan => plan.Goals))
            .Select(item => item.TaskId).ToHashSet();
        taskIds.UnionWith(days.SelectMany(day => day.Harvests).Concat(plans.SelectMany(plan => plan.Harvests))
            .Select(record => record.TaskId).OfType<Guid>());
        var habitIds = days.SelectMany(day => day.CheckedHabits.Concat(day.HabitTargets ?? [])
            .Concat((day.HabitOverrides ?? []).Select(change => change.HabitId))).ToHashSet();
        var allLinks = ReadLinks(db, tx);
        if (!modules.HasFlag(JournalTransferModules.Tasks))
        {
            var parents = allLinks.ToLookup(link => link.ChildId, link => link.ParentId);
            var pending = new Stack<Guid>(taskIds);
            while (pending.TryPop(out var taskId))
                foreach (var parent in parents[taskId])
                    if (taskIds.Add(parent)) pending.Push(parent);
        }
        var tasks = ReadDefinitions(db, tx).Where(task => modules.HasFlag(JournalTransferModules.Tasks) || taskIds.Contains(task.Id));
        var links = allLinks.Where(link => modules.HasFlag(JournalTransferModules.Tasks) ||
            taskIds.Contains(link.ParentId) && taskIds.Contains(link.ChildId));
        var habits = unifiedTasks ? [] : ReadHabits(db, tx).Where(habit => modules.HasFlag(JournalTransferModules.Habits) || habitIds.Contains(habit.Id)).ToImmutableArray();
        var definitions = tasks.ToImmutableArray();
        var exportedIds = definitions.Select(task => task.Id).ToHashSet();
        return new JournalTransferData(definitions, [.. links], habits, days, plans.ToImmutable(),
            schedule is null ? default : [.. schedule.Rules.SelectMany(group => group).Where(rule => exportedIds.Contains(rule.TaskId))],
            schedule is null ? default : [.. schedule.Skips.Where(skip => exportedIds.Contains(skip.TaskId))
                .Select(skip => new TaskRepeatSkip(skip.TaskId, skip.Type, skip.Key))]);

        void ReadSelectedPlans(JournalTransferModules module, PeriodKind kind)
        {
            if (!modules.HasFlag(module)) return;
            var type = new PeriodKey(kind, 1, 1).Type;
            var keys = ReadRows(db, tx, "SELECT period_key FROM period_plans WHERE period_type=$p0 ORDER BY period_key",
                row => row.GetString(0), type);
            foreach (var key in keys)
            {
                if (!PeriodKey.TryParse(kind, key, out var period)) throw new InvalidDataException("周期键无效。");
                var plan = ReadPlan(db, tx, period);
                plans.Add(schedule is null || kind != PeriodKind.Week ? plan :
                    plan with { Goals = Project(plan.Goals, period.Range(), type, key, schedule) });
            }
        }
    });

    public Task<JournalTransferResult> ImportTransferAsync(JournalTransferData data) => Run(true, (db, tx) =>
    {
        var asOf = today();
        var taskMap = ImportTaskDefinitions(db, tx, data.Tasks, out int tasksAdded);
        int linksAdded = 0;
        foreach (var link in data.Links)
        {
            var parent = taskMap[link.ParentId];
            var child = taskMap[link.ChildId];
            try { linksAdded += Link(db, tx, parent.Id, child.Id); }
            catch (ArgumentException error)
            {
                throw new ArgumentException($"「{parent.Name}」与「{child.Name}」的任务库关系形成循环。", error);
            }
        }
        var habitMap = ImportHabitDefinitions(db, tx, data.Habits, out int habitsAdded);
        var schedulesChanged = ImportSchedules(db, tx, data, taskMap);

        int daysChanged = 0;
        DateOnly? previousDate = null;
        Dictionary<Guid, Guid> previousPlacements = [];
        foreach (var day in data.Days.OrderBy(day => day.Date))
        {
            var current = ReadDay(db, tx, day.Date);
            var tasks = RemapGeneratedIds(day.Tasks, "day", Date(day.Date), taskMap);
            if (previousDate is DateOnly previous && previous.DayNumber + 1 == day.Date.DayNumber)
                tasks = [.. tasks.Select(item => item.CarriedFrom is Guid origin && previousPlacements.TryGetValue(origin, out var local)
                    ? item with { CarriedFrom = local } : item)];
            var placements = MergePlacements(current.Tasks, tasks, taskMap, out previousPlacements);
            previousDate = day.Date;
            var merged = MergeDay(current, day, placements, habitMap, asOf);
            merged = merged with
            {
                Harvests = MergeHarvests(current.Harvests, day.Harvests, taskMap,
                    merged.Notes == day.Notes && merged.NoteFields.SequenceEqual(day.NoteFields))
            };
            if (merged == current && current.Revision != 0) continue;
            WriteDay(db, tx, merged, asOf, import: false, resolvedTransfer: true);
            daysChanged++;
        }
        int plansChanged = 0;
        foreach (var plan in data.Plans)
        {
            var current = ReadPlan(db, tx, plan.Period);
            bool fillNotes = CanFillNotes(current.Notes, current.Harvests, plan.Notes);
            var merged = current with
            {
                Goals = MergePlacements(current.Goals, RemapGeneratedIds(plan.Goals, plan.Period.Type, plan.Period.Key, taskMap), taskMap, out _),
                Notes = fillNotes ? plan.Notes : current.Notes,
                NoteFields = fillNotes ? plan.NoteFields : current.NoteFields,
                Harvests = MergeHarvests(current.Harvests, plan.Harvests, taskMap,
                    fillNotes || current.Notes == plan.Notes && current.NoteFields.SequenceEqual(plan.NoteFields))
            };
            if (merged == current && current.Revision != 0) continue;
            WritePlan(db, tx, merged, asOf, import: false, resolvedTransfer: true);
            plansChanged++;
        }
        if (habitsAdded > 0) RefreshUpcomingHabitTargets(db, tx, asOf);
        if (unifiedTasks && !data.Habits.IsEmpty)
        {
            var ids = habitMap.Values.ToHashSet();
            ConvertLegacyTasks(db, tx, [.. ReadHabits(db, tx).Where(habit => ids.Contains(habit.Id))],
                [.. data.Days.Select(day => ReadDay(db, tx, day.Date))], asOf);
        }
        return new JournalTransferResult(tasksAdded, linksAdded, habitsAdded, daysChanged, plansChanged)
        { ScheduleChanges = schedulesChanged };
    });

    private static ImmutableArray<TaskHarvest> MergeHarvests(ImmutableArray<TaskHarvest> current,
        ImmutableArray<TaskHarvest> incoming, Dictionary<Guid, LibraryTask> taskMap, bool keepAnchors)
    {
        TaskHarvest.Validate(incoming);
        var ids = current.Select(record => record.Id).ToHashSet();
        var additions = incoming.Where(record => ids.Add(record.Id)).Select(record => record with
        {
            TaskId = record.TaskId is Guid task ? taskMap[task].Id : null,
            NoteOffset = keepAnchors ? record.NoteOffset : null
        }).ToArray();
        return additions.Length == 0 ? current : current.AddRange(additions);
    }

    private static int ImportSchedules(SqliteConnection db, SqliteTransaction tx, JournalTransferData data,
        Dictionary<Guid, LibraryTask> taskMap)
    {
        int changes = 0;
        if (!data.RepeatRules.IsDefaultOrEmpty)
        {
            var existing = ReadRows(db, tx, "SELECT task_id,starts_on,kind,weekdays FROM task_repeat_rules", ReadRule)
                .Select(rule => rule.TaskId).ToHashSet();
            DateOnly? earliest = null;
            foreach (var group in data.RepeatRules.GroupBy(rule => taskMap[rule.TaskId].Id))
            {
                if (existing.Contains(group.Key)) continue;
                foreach (var rule in group.DistinctBy(rule => rule.Start))
                {
                    WriteRepeatRule(db, tx, rule with { TaskId = group.Key });
                    if (earliest is null || rule.Start < earliest) earliest = rule.Start;
                    changes++;
                }
            }
            if (earliest is DateOnly start) TouchScheduleDates(db, tx, start);
        }
        if (!data.RepeatSkips.IsDefaultOrEmpty)
            foreach (var skip in data.RepeatSkips)
                changes += Execute(db, tx, "INSERT OR IGNORE INTO task_repeat_skips VALUES($p0,$p1,$p2)",
                    Id(taskMap[skip.TaskId].Id), skip.PeriodType, skip.Period);
        return changes;
    }

    private static ImmutableArray<JournalItem> RemapGeneratedIds(ImmutableArray<JournalItem> items, string type, string key,
        Dictionary<Guid, LibraryTask> tasks)
    {
        var ids = items.Where(item => tasks[item.TaskId].Id != item.TaskId && item.Id == RepeatId(item.TaskId, type, key))
            .ToDictionary(item => item.Id, item => RepeatId(tasks[item.TaskId].Id, type, key));
        return ids.Count == 0 ? items : [.. items.Select(item => item with
        {
            Id = ids.GetValueOrDefault(item.Id, item.Id),
            ParentId = item.ParentId is Guid parent ? ids.GetValueOrDefault(parent, parent) : null
        })];
    }

    private static Dictionary<Guid, LibraryTask> ImportTaskDefinitions(SqliteConnection db, SqliteTransaction tx,
        ImmutableArray<LibraryTask> incoming, out int added)
    {
        var existing = ReadDefinitions(db, tx).ToDictionary(task => task.Id);
        var byName = existing.Values.GroupBy(task => task.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
        var incomingNames = incoming.ToLookup(task => task.Name.Trim(), StringComparer.OrdinalIgnoreCase);
        var mapped = new Dictionary<Guid, LibraryTask>();
        added = 0;
        foreach (var original in incoming)
        {
            var task = original with { Name = original.Name.Trim() };
            if (existing.TryGetValue(task.Id, out var sameId))
            {
                if (!TaskLibrary.NamesEqual(sameId.Name, task.Name))
                    throw new ArgumentException($"任务 ID {task.Id} 已由「{sameId.Name}」使用。请为「{task.Name}」分配新 ID，并更新它的引用。");
                mapped.Add(task.Id, sameId);
                continue;
            }
            if (incomingNames[task.Name].Skip(1).Any())
                throw new ArgumentException($"文件中有多个名为「{task.Name}」的任务。请为不同任务使用唯一名称，或只保留并引用一个定义。");
            if (byName.TryGetValue(task.Name, out var names))
            {
                var sameDefinition = names.Where(candidate => candidate.Description == task.Description).ToArray();
                if (sameDefinition.Length != 1)
                    throw new ArgumentException($"「{task.Name}」与现有同名任务的描述冲突或有多个匹配。请使用现有任务的 ID，或为导入任务换个名称。");
                mapped.Add(task.Id, sameDefinition[0]);
                continue;
            }
            SaveDefinition(db, tx, task, original: null);
            mapped.Add(task.Id, task);
            byName.Add(task.Name, [task]);
            added++;
        }
        return mapped;
    }

    private static Dictionary<Guid, Guid> ImportHabitDefinitions(SqliteConnection db, SqliteTransaction tx,
        ImmutableArray<JournalHabit> incoming, out int added)
    {
        var definitions = ReadHabits(db, tx);
        var existing = definitions.ToDictionary(habit => habit.Id);
        bool onlyUntouchedDefaults = definitions.SequenceEqual(JournalHabit.Defaults) &&
            ReadRows(db, tx, "SELECT 1 FROM daily_entries LIMIT 1", _ => 1).Count == 0;
        var mapped = new Dictionary<Guid, Guid>();
        added = 0;
        foreach (var original in incoming)
        {
            var habit = original with { Name = original.Name.Trim() };
            if (existing.TryGetValue(habit.Id, out var sameId))
            {
                if (onlyUntouchedDefaults && habit != sameId)
                {
                    WriteHabit(db, tx, habit);
                    existing[habit.Id] = habit;
                    added++;
                }
                else if (!TaskLibrary.NamesEqual(sameId.Name, habit.Name))
                    throw new ArgumentException($"习惯 ID {habit.Id} 已由「{sameId.Name}」使用。请为「{habit.Name}」分配新 ID，并更新它的引用。");
                mapped.Add(habit.Id, sameId.Id);
                continue;
            }
            var match = habit.Frequency == HabitFrequency.Once ? null : existing.Values.FirstOrDefault(candidate =>
                TaskLibrary.NamesEqual(candidate.Name, habit.Name) && candidate.Status == habit.Status && candidate.Frequency == habit.Frequency);
            if (match is null)
            {
                WriteHabit(db, tx, habit);
                existing.Add(habit.Id, habit);
                added++;
            }
            mapped.Add(habit.Id, match?.Id ?? habit.Id);
        }
        return mapped;
    }

    private static DailyEntry MergeDay(DailyEntry current, DailyEntry incoming, ImmutableArray<JournalItem> tasks,
        Dictionary<Guid, Guid> habitMap, DateOnly asOf)
    {
        var checks = AppendMissing(current.CheckedHabits, incoming.CheckedHabits.Select(id => habitMap[id]));
        var overrides = (current.HabitOverrides ?? []).ToDictionary(change => change.HabitId);
        var incomingOverrides = new Dictionary<Guid, bool>();
        foreach (var change in incoming.HabitOverrides ?? [])
        {
            var habit = habitMap[change.HabitId];
            if (!incomingOverrides.TryAdd(habit, change.Included) && incomingOverrides[habit] != change.Included)
                throw new ArgumentException($"{incoming.Date:yyyy-MM-dd} 的同一习惯同时被加入和取消。");
            overrides.TryAdd(habit, change with { HabitId = habit });
        }
        var targets = current.HabitTargets;
        if (current.Revision == 0)
        {
            targets = incoming.HabitTargets is { } snapshot ? [.. snapshot.Select(id => habitMap[id]).Distinct()] : null;
        }
        else if (current.Date < asOf && (targets is not null || incoming.HabitTargets is not null ||
            incoming.CheckedHabits.Length > 0 || (incoming.HabitOverrides?.Length ?? 0) > 0))
        {
            var incomingTargets = (incoming.HabitTargets is { } snapshot ? snapshot.Select(id => habitMap[id])
                : incoming.CheckedHabits.Select(id => habitMap[id]))
                .Concat(incomingOverrides.Keys.Where(id => overrides[id].Included));
            var oldTargets = targets ?? [];
            if (oldTargets.Any(id => overrides.TryGetValue(id, out var change) && !change.Included))
                oldTargets = [.. oldTargets.Where(id => !overrides.TryGetValue(id, out var change) || change.Included)];
            targets = AppendMissing(oldTargets, incomingTargets.Where(id => !overrides.TryGetValue(id, out var change) || change.Included));
        }
        bool fillNotes = CanFillNotes(current.Notes, current.Harvests, incoming.Notes);
        return current with
        {
            Tasks = tasks,
            Notes = fillNotes ? incoming.Notes : current.Notes,
            NoteFields = fillNotes ? incoming.NoteFields : current.NoteFields,
            LegacyScore = current.LegacyScore ?? incoming.LegacyScore,
            SelfFulfillment = current.SelfFulfillment ?? incoming.SelfFulfillment,
            CheckedHabits = checks,
            HabitTargets = targets,
            HabitOverrides = overrides.Count == (current.HabitOverrides?.Length ?? 0) ? current.HabitOverrides : [.. overrides.Values]
        };
    }

    private static ImmutableArray<JournalItem> MergePlacements(ImmutableArray<JournalItem> current, ImmutableArray<JournalItem> incoming,
        Dictionary<Guid, LibraryTask> taskMap, out Dictionary<Guid, Guid> mapped)
    {
        mapped = new Dictionary<Guid, Guid>();
        if (incoming.IsEmpty) return current;
        var byId = current.ToDictionary(item => item.Id);
        var byBranch = current.ToLookup(item => (item.TaskId, item.ParentId));
        var incomingChildren = incoming.ToLookup(item => item.ParentId);
        var used = new HashSet<Guid>();
        var candidates = new Queue<JournalItem>(incomingChildren[null]);
        var additions = new Dictionary<Guid, JournalItem>();
        var carried = current.Where(item => item.CarriedFrom is not null).ToDictionary(item => item.CarriedFrom!.Value);

        // Reserve exact matches before looking for a matching task on the same branch.
        foreach (var item in incoming)
            if (byId.TryGetValue(item.Id, out var saved))
            {
                if (saved.TaskId != taskMap[item.TaskId].Id)
                    throw new ArgumentException($"编排 ID {item.Id} 已用于其他任务。请更换该编排的 ID，并更新它的子任务引用。");
                mapped.Add(item.Id, item.Id);
                used.Add(item.Id);
            }

        while (candidates.TryDequeue(out var item))
        {
            foreach (var child in incomingChildren[item.Id]) candidates.Enqueue(child);
            if (mapped.ContainsKey(item.Id)) continue;
            var task = taskMap[item.TaskId];
            Guid? parent = item.ParentId is Guid parentId ? mapped[parentId] : null;
            var match = item.CarriedFrom is Guid origin ? carried.GetValueOrDefault(origin) : null;
            if (match is not null && (match.TaskId != task.Id || used.Contains(match.Id)))
                throw new ArgumentException($"「{task.Name}」的顺延来源已被其他编排使用。");
            match ??= byBranch[(task.Id, parent)].FirstOrDefault(saved => !used.Contains(saved.Id));
            if (match is not null)
            {
                used.Add(match.Id);
                mapped.Add(item.Id, match.Id);
                continue;
            }
            mapped.Add(item.Id, item.Id);
            additions.Add(item.Id, item with { LibraryId = task.Id, Text = task.Name, Description = task.Description, ParentId = parent });
            if (item.CarriedFrom is Guid source) carried.Add(source, additions[item.Id]);
        }
        return additions.Count == 0 ? current : current.AddRange(incoming.Where(item => additions.ContainsKey(item.Id)).Select(item => additions[item.Id]));
    }

    private static ImmutableArray<Guid> AppendMissing(ImmutableArray<Guid> current, IEnumerable<Guid> incoming)
    {
        var seen = current.ToHashSet();
        var additions = incoming.Where(seen.Add).ToArray();
        return additions.Length == 0 ? current : current.AddRange(additions);
    }

    private static bool CanFillNotes(string current, ImmutableArray<TaskHarvest> harvests, string incoming) =>
        string.IsNullOrWhiteSpace(current) && !string.IsNullOrWhiteSpace(incoming) && harvests.All(record => record.NoteOffset is null);
}
