using System.Collections.Immutable;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using SandUp.Domain;

namespace SandUp.Application;

public static class JournalTransfer
{
    private const string Format = "sandup-task-page";
    private const int Version = 4;
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        Converters =
        {
            new JsonStringEnumConverter<HabitStatus>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<HabitFrequency>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<TaskRepeatKind>(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
        }
    };

    public static async Task ExportAsync(IJournalStore store, JournalTransferModules modules, string path)
    {
        var data = await store.ReadTransferAsync(modules).ConfigureAwait(false);
        bool unified = !data.RepeatRules.IsDefault;
        bool includesArchiveOrHarvests = data.Tasks.Any(task => task.Archived) ||
            data.Days.Any(day => !day.Harvests.IsEmpty) || data.Plans.Any(plan => !plan.Harvests.IsEmpty);
        bool includesFields = data.Days.Any(day => !day.NoteFields.IsEmpty || day.Harvests.Any(HasInlineData)) ||
            data.Plans.Any(plan => !plan.NoteFields.IsEmpty || plan.Harvests.Any(HasInlineData));
        await WriteFileAsync(path, file => JsonSerializer.SerializeAsync(file, new TransferFile
        {
            Format = Format, Version = includesFields ? Version : includesArchiveOrHarvests ? 3 : unified ? 2 : 1,
            LibraryTasks = Section(data.Tasks, JournalTransferModules.Tasks),
            TaskLinks = Section(data.Links, JournalTransferModules.Tasks),
            Habits = unified ? null : Section(data.Habits, JournalTransferModules.Habits),
            RepeatRules = unified ? data.RepeatRules.ToArray() : null,
            RepeatSkips = unified ? data.RepeatSkips.ToArray() : null,
            DailyEntries = Section(data.Days.Select(day => new DayRecord(day.Date, day.Tasks.Select(ToPlacement).ToArray(),
                day.Notes, day.SelfFulfillment, day.LegacyScore, unified ? null : day.CheckedHabits.ToArray(),
                unified ? null : day.HabitTargets?.ToArray(), unified ? null :
                    day.HabitOverrides?.Select(change => new HabitOverride(change.HabitId, change.Included)).ToArray(),
                ExportHarvests(day.Harvests), ExportFields(day.NoteFields)))
                .ToImmutableArray(), JournalTransferModules.Days),
            WeeklyPlans = Plans(PeriodKind.Week, JournalTransferModules.Weeks),
            MonthlyPlans = Plans(PeriodKind.Month, JournalTransferModules.Months),
            YearlyPlans = Plans(PeriodKind.Year, JournalTransferModules.Years)
        }, Options)).ConfigureAwait(false);

        T[]? Section<T>(ImmutableArray<T> records, JournalTransferModules module) =>
            modules.HasFlag(module) || records.Length > 0 ? records.ToArray() : null;

        PlanRecord[]? Plans(PeriodKind kind, JournalTransferModules module) => Section(data.Plans
            .Where(plan => plan.Period.Kind == kind)
            .Select(plan => new PlanRecord(plan.Period.Key, plan.Goals.Select(ToPlacement).ToArray(), plan.Notes,
                ExportHarvests(plan.Harvests), ExportFields(plan.NoteFields)))
            .ToImmutableArray(), module);
    }

    private static HarvestField[]? ExportFields(ImmutableArray<HarvestField> fields) =>
        fields.IsEmpty ? null : fields.ToArray();

    private static bool HasInlineData(TaskHarvest record) => record.NoteOffset.HasValue || !record.Fields.IsEmpty;

    private static HarvestRecord[]? ExportHarvests(ImmutableArray<TaskHarvest> harvests) => harvests.IsEmpty ? null :
        [.. harvests.Select(record => new HarvestRecord(record.Id, record.TaskId, record.TaskName, record.Text, ExportFields(record.Fields),
            record.NoteOffset))];

    public static async Task SaveTemplateAsync(string path, bool legacy = false)
    {
        var name = legacy ? "SandUp.TaskPageTemplateV1.json" : "SandUp.TaskPageTemplate.json";
        await using var template = typeof(JournalTransfer).Assembly.GetManifestResourceStream(name)!;
        await WriteFileAsync(path, file => template.CopyToAsync(file)).ConfigureAwait(false);
    }

    public static Task<JournalTransferData> ReadAsync(string path) => Task.Run(async () =>
    {
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            var document = await JsonSerializer.DeserializeAsync<TransferFile>(file, Options).ConfigureAwait(false);
            return Parse(document);
        }
        catch (JsonException error)
        {
            throw new ArgumentException($"任务页 JSON 无法读取（{error.Path ?? "$"}）。请检查字段名、值的类型和重复字段。", error);
        }
    });

    private static JournalTransferData Parse(TransferFile? file)
    {
        if (file is null || file.Format != Format || file.Version is < 1 or > Version)
            throw new ArgumentException("请使用 SandUp 任务页 JSON（版本 1 至 4）。");

        var tasks = (file.LibraryTasks ?? []).ToImmutableArray();
        var taskById = new Dictionary<Guid, LibraryTask>();
        foreach (var task in tasks)
            if (task is null || task.Id == Guid.Empty || string.IsNullOrWhiteSpace(task.Name) || !taskById.TryAdd(task.Id, task))
                throw new ArgumentException("libraryTasks 中有任务缺少名称或有效 ID，或 ID 重复。");
        var links = (file.TaskLinks ?? []).ToImmutableArray();
        var uniqueLinks = new HashSet<TaskLink>();
        foreach (var link in links)
            if (link is null || link.ParentId == link.ChildId || !taskById.ContainsKey(link.ParentId) ||
                !taskById.ContainsKey(link.ChildId) || !uniqueLinks.Add(link))
                throw new ArgumentException("taskLinks 中有无效或重复的任务库父子关系。");

        var habits = (file.Habits ?? []).ToImmutableArray();
        var habitIds = new HashSet<Guid>();
        foreach (var habit in habits)
            if (habit is null || habit.Id == Guid.Empty || string.IsNullOrWhiteSpace(habit.Name) || !habitIds.Add(habit.Id))
                throw new ArgumentException("habits 中有习惯缺少名称或有效 ID，或 ID 重复。");

        var days = ImmutableArray.CreateBuilder<DailyEntry>();
        var dates = new HashSet<DateOnly>();
        foreach (var day in file.DailyEntries ?? [])
        {
            if (day is null || !dates.Add(day.Date)) throw new ArgumentException("dailyEntries 中有空记录或日期重复。");
            if (day.SelfFulfillment is < 0 or > 100 || day.LegacyScore is int legacy && JournalScore.Find(legacy) is null)
                throw new ArgumentException($"{day.Date:yyyy-MM-dd} 的评分无效。");
            var checks = HabitIds(day.CheckedHabits);
            var targets = day.HabitTargets is null ? (ImmutableArray<Guid>?)null : HabitIds(day.HabitTargets);
            ImmutableArray<HabitDayOverride>? overrides = null;
            if (day.HabitOverrides is { } changes)
            {
                if (changes.Any(change => change is null))
                    throw new ArgumentException("habitOverrides 含有空记录。");
                HabitIds(changes.Select(change => change.HabitId).ToArray());
                overrides = [.. changes.Select(change => new HabitDayOverride(change.HabitId, change.Included))];
            }
            var noteFields = ReadFields(day.Notes, day.NoteFields);
            days.Add(new(day.Date, day.LegacyScore, day.Notes, ReadPlacements(day.Tasks, $"{day.Date:yyyy-MM-dd}", daily: true),
                checks, SelfFulfillment: day.SelfFulfillment, HabitTargets: targets, HabitOverrides: overrides)
                { Harvests = ReadHarvests(day.Harvests, day.Notes, noteFields), NoteFields = noteFields });
        }

        var plans = ImmutableArray.CreateBuilder<PeriodPlan>();
        AddPlans(file.WeeklyPlans, PeriodKind.Week);
        AddPlans(file.MonthlyPlans, PeriodKind.Month);
        AddPlans(file.YearlyPlans, PeriodKind.Year);
        var rules = (file.RepeatRules ?? []).ToImmutableArray();
        var uniqueRules = new HashSet<(Guid, DateOnly)>();
        foreach (var rule in rules)
        {
            if (rule is null || !taskById.ContainsKey(rule.TaskId) || !uniqueRules.Add((rule.TaskId, rule.Start)))
                throw new ArgumentException("repeatRules 中存在空记录、无效任务或重复的生效日期。");
            rule.Validate();
        }
        var skips = (file.RepeatSkips ?? []).ToImmutableArray();
        var uniqueSkips = new HashSet<TaskRepeatSkip>();
        foreach (var skip in skips)
            if (skip is null || string.IsNullOrEmpty(skip.Period) || !taskById.ContainsKey(skip.TaskId) || !uniqueSkips.Add(skip) ||
                !(skip.PeriodType switch
                {
                    "day" => DateOnly.TryParseExact(skip.Period, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
                    "week" => PeriodKey.TryParse(PeriodKind.Week, skip.Period, out _),
                    _ => false
                }))
                throw new ArgumentException("repeatSkips 中存在无效或重复的日期或周。");
        return new(tasks, links, habits, days.ToImmutable(), plans.ToImmutable(),
            file.Version == 1 || file.Version >= 3 && file.RepeatRules is null ? default : rules,
            file.Version == 1 || file.Version >= 3 && file.RepeatSkips is null ? default : skips);

        ImmutableArray<Guid> HabitIds(Guid[]? ids)
        {
            if (ids is null) return [];
            if (ids.Any(id => !habitIds.Contains(id)) || ids.Distinct().Count() != ids.Length)
                throw new ArgumentException("每日记录引用了未定义或重复的习惯 ID。");
            return ids.ToImmutableArray();
        }

        void AddPlans(PlanRecord[]? records, PeriodKind kind)
        {
            var keys = new HashSet<PeriodKey>();
            foreach (var record in records ?? [])
            {
                if (record is null || !PeriodKey.TryParse(kind, record.Period, out var period) || !keys.Add(period))
                    throw new ArgumentException($"{kind} 计划中有无效或重复的周期。");
                var noteFields = ReadFields(record.Notes, record.NoteFields);
                plans.Add(new(period, record.Notes, ReadPlacements(record.Tasks, period.Key, daily: false))
                    { Harvests = ReadHarvests(record.Harvests, record.Notes, noteFields), NoteFields = noteFields });
            }
        }

        ImmutableArray<TaskHarvest> ReadHarvests(HarvestRecord[]? records, string notes, ImmutableArray<HarvestField> noteFields)
        {
            if (records is null) return [];
            if (records.Any(record => record is null)) throw new ArgumentException("收获记录含有空记录。");
            ImmutableArray<TaskHarvest> result = [.. records.Select(record => new TaskHarvest(record.Id, record.TaskId, record.TaskName, record.Text)
                { Fields = ReadFields(record.Text, record.Fields), NoteOffset = record.NoteOffset })];
            TaskHarvest.Validate(result, notes, noteFields);
            if (result.Any(record => record.TaskId is Guid taskId && !taskById.ContainsKey(taskId)))
                throw new ArgumentException("收获记录引用了未定义的任务 ID。");
            return result;
        }

        ImmutableArray<JournalItem> ReadPlacements(Placement[]? records, string key, bool daily)
        {
            var items = ImmutableArray.CreateBuilder<JournalItem>();
            var carrySources = new HashSet<Guid>();
            foreach (var record in records ?? [])
            {
                if (record is null || !taskById.TryGetValue(record.TaskId, out var task))
                    throw new ArgumentException($"{key} 有编排引用了未定义的任务 ID。");
                if (record.CarriedFrom is Guid source && (!daily || source == Guid.Empty || !carrySources.Add(source)))
                    throw new ArgumentException($"{key} 有无效或重复的顺延来源。");
                items.Add(new(record.Id, task.Name, record.Done, record.CarriedFrom, record.ParentId, task.Description, task.Id));
            }
            var result = items.ToImmutable();
            try { JournalItemTree.Validate(result); }
            catch (ArgumentException error) { throw new ArgumentException($"{key}：{error.Message}", error); }
            return result;
        }
    }

    private static ImmutableArray<HarvestField> ReadFields(string text, HarvestField[]? fields)
    {
        ImmutableArray<HarvestField> result = [.. fields ?? []];
        HarvestField.Validate(text, result);
        return result;
    }

    private static Placement ToPlacement(JournalItem item) =>
        new(item.Id, item.TaskId, item.Done, item.ParentId, item.CarriedFrom);

    private static async Task WriteFileAsync(string path, Func<Stream, Task> write)
    {
        var target = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, $".sandup-task-page-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                await write(file).ConfigureAwait(false);
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class TransferFile
    {
        public required string Format { get; init; }
        public required int Version { get; init; }
        public string[]? Instructions { get; init; }
        public LibraryTask[]? LibraryTasks { get; init; }
        public TaskLink[]? TaskLinks { get; init; }
        public JournalHabit[]? Habits { get; init; }
        public TaskRepeatRule[]? RepeatRules { get; init; }
        public TaskRepeatSkip[]? RepeatSkips { get; init; }
        public DayRecord[]? DailyEntries { get; init; }
        public PlanRecord[]? WeeklyPlans { get; init; }
        public PlanRecord[]? MonthlyPlans { get; init; }
        public PlanRecord[]? YearlyPlans { get; init; }
    }

    private sealed record Placement([property: JsonRequired] Guid Id, [property: JsonRequired] Guid TaskId,
        bool Done = false, Guid? ParentId = null, Guid? CarriedFrom = null);

    private sealed record DayRecord([property: JsonRequired] DateOnly Date, Placement[]? Tasks = null, string Notes = "",
        int? SelfFulfillment = null, int? LegacyScore = null, Guid[]? CheckedHabits = null, Guid[]? HabitTargets = null,
        HabitOverride[]? HabitOverrides = null, HarvestRecord[]? Harvests = null, HarvestField[]? NoteFields = null);

    private sealed record HabitOverride([property: JsonRequired] Guid HabitId, [property: JsonRequired] bool Included);

    private sealed record PlanRecord([property: JsonRequired] string Period, Placement[]? Tasks = null, string Notes = "",
        HarvestRecord[]? Harvests = null, HarvestField[]? NoteFields = null);

    private sealed record HarvestRecord(Guid Id, Guid? TaskId, string TaskName, string Text, HarvestField[]? Fields = null,
        int? NoteOffset = null);
}
