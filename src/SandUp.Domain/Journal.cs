using System.Collections.Immutable;
using System.Globalization;

namespace SandUp.Domain;

public enum PeriodKind { Week, Month, Year }

public readonly record struct JournalDateRange(DateOnly Start, DateOnly End)
{
    public IEnumerable<DateOnly> Days() => Enumerable.Range(Start.DayNumber, End.DayNumber - Start.DayNumber + 1)
        .Select(DateOnly.FromDayNumber);
}

public readonly record struct PeriodKey(PeriodKind Kind, int Year, int Unit)
{
    public static PeriodKey For(PeriodKind kind, DateOnly date) => kind switch
    {
        PeriodKind.Week => new(kind, ISOWeek.GetYear(date.ToDateTime(TimeOnly.MinValue)),
            ISOWeek.GetWeekOfYear(date.ToDateTime(TimeOnly.MinValue))),
        PeriodKind.Month => new(kind, date.Year, date.Month),
        PeriodKind.Year => new(kind, date.Year, 1),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public string Type => Kind.ToString().ToLowerInvariant();
    public string Key => Kind switch
    {
        PeriodKind.Week => FormattableString.Invariant($"{Year:D4}-W{Unit:D2}"),
        PeriodKind.Month => FormattableString.Invariant($"{Year:D4}-{Unit:D2}"),
        PeriodKind.Year => Year.ToString("D4", CultureInfo.InvariantCulture),
        _ => throw new ArgumentOutOfRangeException(nameof(Kind))
    };

    public bool IsValid => Year is >= 1 and <= 9999 && Unit >= 1 && Unit <= (Kind switch
    {
        PeriodKind.Week => ISOWeek.GetWeeksInYear(Year), PeriodKind.Month => 12,
        PeriodKind.Year => 1, _ => 0
    });

    public JournalDateRange Range()
    {
        if (!IsValid) throw new ArgumentOutOfRangeException(nameof(PeriodKey));
        if (Kind == PeriodKind.Week)
        {
            var start = DateOnly.FromDateTime(ISOWeek.ToDateTime(Year, Unit, DayOfWeek.Monday));
            return new(start, start.AddDays(Math.Min(6, DateOnly.MaxValue.DayNumber - start.DayNumber)));
        }
        var month = Unit;
        var endMonth = Kind == PeriodKind.Year ? 12 : month;
        return new(new(Year, month, 1), new(Year, endMonth, DateTime.DaysInMonth(Year, endMonth)));
    }

    public PeriodKey? Parent(DateOnly focus) => Kind switch
    {
        PeriodKind.Week => For(PeriodKind.Month, focus),
        PeriodKind.Month => For(PeriodKind.Year, focus),
        PeriodKind.Year => null,
        _ => throw new ArgumentOutOfRangeException(nameof(Kind))
    };

    public ImmutableArray<PeriodKey> ChildPeriods()
    {
        var kind = Kind switch
        {
            PeriodKind.Month => PeriodKind.Week,
            PeriodKind.Year => PeriodKind.Month,
            _ => (PeriodKind?)null
        };
        return kind is PeriodKind child ? Range().Days().Select(date => For(child, date)).Distinct().ToImmutableArray() : [];
    }

    public static bool TryParse(PeriodKind kind, string text, out PeriodKey period)
    {
        period = default;
        if (text.Length < 4 || !int.TryParse(text.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year))
            return false;
        var offset = kind == PeriodKind.Month ? 5 : 6;
        var unit = 1;
        if (kind != PeriodKind.Year && (text.Length <= offset ||
            !int.TryParse(text.AsSpan(offset), NumberStyles.None, CultureInfo.InvariantCulture, out unit))) return false;
        period = new(kind, year, unit);
        return period.IsValid && period.Key == text;
    }
}

public sealed record JournalScore(int Value, string Emoji, string Description, string Color)
{
    public static ImmutableArray<JournalScore> Levels { get; } =
    [
        new(1, "🥲", "既没推进科研也没好好休息，糟糕状态", "#63aa82"),
        new(20, "🤣", "未推进科研，主要在休息娱乐或处理杂事", "#fedcdc"),
        new(40, "😐", "做了实事，但推进较慢或被卡住", "#fdb8bf"),
        new(60, "😉", "稳定推进了部分计划任务", "#f892a9"),
        new(80, "😊", "明显推进了当日核心科研任务", "#ec6a97"),
        new(100, "🥳", "高效的一天，核心任务有较大进展", "#bc3e54")
    ];

    public static JournalScore? Find(int? value) => Levels.FirstOrDefault(level => level.Value == value);

    public static JournalScore? Band(int? value) => value is int score &&
        score is >= 0 and <= 100 ? Levels.Last(level => level.Value <= Math.Max(1, score)) : null;
}

public sealed record DailyAssessment(decimal Pomodoro, decimal Tasks, decimal Habits, int SelfFulfillment)
{
    public const int PomodoroTarget = 4;
    public bool UsesCombinedTasks { get; init; }
    public int Total => (int)Math.Round((Pomodoro + Tasks + (UsesCombinedTasks ? Tasks : Habits) + SelfFulfillment) / 4,
        MidpointRounding.AwayFromZero);

    public static DailyAssessment? ForTasks(DailyEntry entry, int completedRounds, DateOnly today) =>
        entry.Date < today && entry.SelfFulfillment is int self
            ? new DailyAssessment(Percent(completedRounds, PomodoroTarget),
                Percent(entry.Tasks.Count(task => task.Done), entry.Tasks.Length), 0, self) { UsesCombinedTasks = true }
            : null;

    public static DailyAssessment? For(DailyEntry entry, int completedRounds, DateOnly today)
    {
        if (entry.Date >= today || entry.SelfFulfillment is not int self) return null;
        return new(
            Percent(completedRounds, PomodoroTarget),
            Percent(entry.Tasks.Count(task => task.Done), entry.Tasks.Length),
            entry.HabitTargets is { } targets ? Percent(targets.Count(entry.CheckedHabits.Contains), targets.Length) : 0,
            self);
    }

    private static decimal Percent(int complete, int total) => total == 0 ? 0 : Math.Min(100, 100m * complete / total);
}

public enum HabitStatus { Active, Inactive, Removed }
public enum HabitFrequency { Daily, Weekdays, Once }

public sealed record HabitDayOverride(Guid HabitId, bool Included);

public sealed record JournalHabit(Guid Id, string Name, HabitStatus Status = HabitStatus.Active, HabitFrequency Frequency = HabitFrequency.Daily)
{
    public bool AppliesTo(DateOnly date) => Status == HabitStatus.Active &&
        (Frequency == HabitFrequency.Daily || Frequency == HabitFrequency.Weekdays && date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday));

    public static ImmutableArray<JournalHabit> Defaults { get; } =
    [
        new(Guid.Parse("bd5db858-94d5-45ef-8e00-000000000001"), "早起"),
        new(Guid.Parse("bd5db858-94d5-45ef-8e00-000000000002"), "运动"),
        new(Guid.Parse("bd5db858-94d5-45ef-8e00-000000000003"), "早睡"),
        new(Guid.Parse("bd5db858-94d5-45ef-8e00-000000000004"), "不背单词"),
        new(Guid.Parse("bd5db858-94d5-45ef-8e00-000000000005"), "文献阅读", Frequency: HabitFrequency.Weekdays)
    ];
}

public sealed record JournalItem(Guid Id, string Text, bool Done = false, Guid? CarriedFrom = null, Guid? ParentId = null,
    string Description = "", Guid? LibraryId = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid TaskId => LibraryId ?? Id;
    [System.Text.Json.Serialization.JsonIgnore]
    public TaskSelection? Selection { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Recurring { get; init; }
}

public static class JournalItemTree
{
    public static void Validate(ImmutableArray<JournalItem> items)
    {
        if (items.Any(item => item.Id == Guid.Empty || string.IsNullOrWhiteSpace(item.Text)))
            throw new ArgumentException("请填写所有任务或目标名称。");
        var byId = new Dictionary<Guid, JournalItem>(items.Length);
        foreach (var item in items)
        {
            if (!byId.TryAdd(item.Id, item))
                throw new ArgumentException("任务标识重复。");
        }
        foreach (var item in items)
        {
            if (item.ParentId is not Guid parentId) continue;
            var seen = new HashSet<Guid> { item.Id };
            Guid? cursor = parentId;
            while (cursor is Guid current)
            {
                if (!seen.Add(current) || !byId.TryGetValue(current, out var parent))
                    throw new ArgumentException("任务的父子嵌套关系无效。");
                cursor = parent.ParentId;
            }
        }
    }

    public static ImmutableArray<(JournalItem Item, int Depth)> OrderTree(ImmutableArray<JournalItem> items)
    {
        if (items.IsDefaultOrEmpty) return [];
        var byId = new Dictionary<Guid, JournalItem>(items.Length);
        foreach (var item in items) byId.TryAdd(item.Id, item);

        var children = new Dictionary<Guid, List<JournalItem>>();
        var roots = new List<JournalItem>();
        foreach (var item in items)
        {
            if (item.ParentId is Guid parentId && parentId != item.Id && byId.ContainsKey(parentId))
            {
                if (!children.TryGetValue(parentId, out var list))
                {
                    list = [];
                    children[parentId] = list;
                }
                list.Add(item);
            }
            else
            {
                roots.Add(item);
            }
        }

        var result = ImmutableArray.CreateBuilder<(JournalItem, int)>(items.Length);
        var visited = new HashSet<Guid>();
        void Visit(JournalItem node, int depth)
        {
            if (!visited.Add(node.Id)) return;
            result.Add((node, depth));
            if (children.TryGetValue(node.Id, out var list))
            {
                foreach (var child in list) Visit(child, depth + 1);
            }
        }
        foreach (var root in roots) Visit(root, 0);
        foreach (var item in items) Visit(item, 0);
        return result.ToImmutable();
    }

    public static string DisplayPath(JournalItem item, IReadOnlyDictionary<Guid, JournalItem> byId, string separator = " · ",
        TaskLibrary? library = null, bool includeTask = true)
    {
        var names = AncestorNames(item, byId, library).Reverse();
        return string.Join(separator, includeTask ? names.Append(item.Text) : names);
    }

    public static IReadOnlyList<string> AncestorNames(JournalItem item, IReadOnlyDictionary<Guid, JournalItem> byId,
        TaskLibrary? library = null)
    {
        var parts = new List<string>();
        var seen = new HashSet<Guid> { item.Id };
        var root = item;
        var cursor = item.ParentId;
        while (cursor is Guid parentId && seen.Add(parentId) && byId.TryGetValue(parentId, out var parent))
        {
            parts.Add(parent.Text);
            root = parent;
            cursor = parent.ParentId;
        }
        if (library is not null)
        {
            var definitions = seen.Where(byId.ContainsKey).Select(id => byId[id].TaskId).ToHashSet();
            definitions.Add(item.TaskId);
            for (var parent = library.FirstParent(root.TaskId); parent is not null && definitions.Add(parent.Id);
                 parent = library.FirstParent(parent.Id))
                parts.Add(parent.Name);
        }
        return parts;
    }

    public static ImmutableArray<JournalItem> CarryUnfinished(ImmutableArray<JournalItem> current,
        ImmutableArray<JournalItem> previous)
    {
        var idMap = new Dictionary<Guid, Guid>();
        foreach (var item in current)
            if (item.CarriedFrom is Guid origin) idMap[origin] = item.Id;
        var unfinished = previous.Where(item => !item.Done && !item.Recurring && !idMap.ContainsKey(item.Id)).ToArray();
        if (unfinished.Length == 0) return current;
        foreach (var item in unfinished) idMap[item.Id] = Guid.NewGuid();
        return current.AddRange(unfinished.Select(item => new JournalItem(
            idMap[item.Id], item.Text, CarriedFrom: item.Id,
            ParentId: item.ParentId is Guid oldParent && idMap.TryGetValue(oldParent, out var mapped) ? mapped : null,
            Description: item.Description, LibraryId: item.TaskId)));
    }
}

public sealed record DailyEntry(DateOnly Date, int? LegacyScore, string Notes,
    ImmutableArray<JournalItem> Tasks, ImmutableArray<Guid> CheckedHabits, long Revision = 0,
    int? SelfFulfillment = null, ImmutableArray<Guid>? HabitTargets = null, ImmutableArray<HabitDayOverride>? HabitOverrides = null)
{
    public ImmutableArray<HarvestField> NoteFields { get; init; } = [];
    public ImmutableArray<TaskHarvest> Harvests { get; init; } = [];
    public static DailyEntry Empty(DateOnly date) => new(date, null, "", [], []);

    public ImmutableArray<Guid> HabitsForDay(ImmutableArray<JournalHabit> habits, DateOnly today)
    {
        if (Date < today && HabitTargets is { } targets) return targets;
        var overrides = (HabitOverrides ?? []).ToDictionary(change => change.HabitId, change => change.Included);
        var checkedIds = CheckedHabits.ToHashSet();
        return [.. habits.Where(habit => overrides.GetValueOrDefault(habit.Id, habit.AppliesTo(Date) || checkedIds.Contains(habit.Id)))
            .Select(habit => habit.Id)];
    }

    public static string CombineNotes(string formerSummary, string notes) =>
        string.IsNullOrWhiteSpace(formerSummary) ? notes :
        string.IsNullOrWhiteSpace(notes) ? formerSummary : $"{formerSummary}\n\n{notes}";
}

public sealed record PeriodPlan(PeriodKey Period, string Notes, ImmutableArray<JournalItem> Goals, long Revision = 0)
{
    public ImmutableArray<HarvestField> NoteFields { get; init; } = [];
    public ImmutableArray<TaskHarvest> Harvests { get; init; } = [];
    public static PeriodPlan Empty(PeriodKey period) => new(period, "", []);
}
