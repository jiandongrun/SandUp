using System.Collections.Immutable;

namespace SandUp.Domain;

public sealed record LibraryTask(Guid Id, string Name, string Description = "",
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool Archived = false);
public sealed record TaskLink(Guid ParentId, Guid ChildId);
public sealed record TaskUse(Guid TaskId, JournalDateRange Range, PeriodKey? Period = null, int Count = 1);
public sealed record TaskHarvest(Guid Id, Guid? TaskId, string TaskName, string Text)
{
    public int? NoteOffset { get; init; }
    public ImmutableArray<HarvestField> Fields { get; init; } = [];

    public bool Equals(TaskHarvest? other) => other is not null && Id == other.Id && TaskId == other.TaskId &&
        TaskName == other.TaskName && Text == other.Text && NoteOffset == other.NoteOffset &&
        (Fields.IsDefaultOrEmpty ? other.Fields.IsDefaultOrEmpty : !other.Fields.IsDefault && Fields.SequenceEqual(other.Fields));

    public override int GetHashCode() => HashCode.Combine(Id, TaskId, TaskName, Text, NoteOffset);

    public static void Validate(ImmutableArray<TaskHarvest> records, string? notes = null, ImmutableArray<HarvestField> noteFields = default)
    {
        var ids = new HashSet<Guid>();
        foreach (var record in records)
        {
            if (record is null || record.Id == Guid.Empty || record.TaskId == Guid.Empty ||
                string.IsNullOrWhiteSpace(record.TaskName) || record.Text is null || !ids.Add(record.Id))
                throw new ArgumentException("收获记录的任务、编号或内容无效。");
            HarvestField.Validate(record.Text, record.Fields);
            if (record.NoteOffset is int offset && (offset < 0 || notes is not null && offset > notes.Length ||
                !noteFields.IsDefaultOrEmpty && noteFields.Any(field => field.Offset < offset && offset < field.Offset + field.DisplayText.Length)))
                throw new ArgumentException("任务标签的位置与收获正文不符。");
        }
    }
}

public sealed record TaskHarvestEntry(DateOnly Date, PeriodKey? Period, TaskHarvest Record);
public sealed record TaskSelection(LibraryTask Original, bool InheritedChild);

public sealed class TaskLibrary(ImmutableArray<LibraryTask> tasks, ImmutableArray<TaskLink> links, ImmutableArray<TaskUse> uses,
    ImmutableArray<TaskHarvestEntry> harvests = default, ImmutableArray<TaskUse> projectedUses = default)
{
    public const string DuplicateNameMessage = "已有同名任务，请使用已有任务或换个名称。";

    public static TaskLibrary Empty { get; } = new([], [], []);
    public ImmutableArray<LibraryTask> Tasks { get; } = tasks;
    public ImmutableArray<TaskLink> Links { get; } = links;
    public ImmutableArray<TaskUse> Uses { get; } = uses;
    public ILookup<Guid, TaskUse> UsesByTask { get; } = uses.ToLookup(use => use.TaskId);
    public ILookup<Guid, TaskHarvestEntry> HarvestsByTask { get; } = (harvests.IsDefault ? [] : harvests)
        .Where(entry => entry.Record.TaskId.HasValue)
        .ToLookup(entry => entry.Record.TaskId!.Value);
    private readonly ILookup<Guid, TaskUse> projectedByTask = (projectedUses.IsDefault ? [] : projectedUses)
        .ToLookup(use => use.TaskId);
    public IReadOnlyDictionary<Guid, LibraryTask> ById { get; } = tasks.ToDictionary(task => task.Id);
    public ILookup<Guid, Guid> Children { get; } = links.ToLookup(link => link.ParentId, link => link.ChildId);
    private readonly ILookup<Guid, Guid> parents = links.ToLookup(link => link.ChildId, link => link.ParentId);

    public LibraryTask? FirstParent(Guid taskId) => ById.GetValueOrDefault(parents[taskId].FirstOrDefault());
    public IEnumerable<TaskUse> UsesThrough(Guid taskId, DateOnly today) =>
        UsesByTask[taskId].Concat(projectedByTask[taskId]).Where(use => use.Range.Start <= today);

    public static bool NamesEqual(string left, string right) =>
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    public bool HasName(string name) => Tasks.Any(task => NamesEqual(task.Name, name));

    public HashSet<Guid> AncestorsAndSelf(IEnumerable<Guid> taskIds) => RelatedTasks(taskIds, parents);

    public HashSet<Guid> DescendantsAndSelf(Guid taskId) => RelatedTasks([taskId], Children);

    private static HashSet<Guid> RelatedTasks(IEnumerable<Guid> taskIds, ILookup<Guid, Guid> links)
    {
        var seen = new HashSet<Guid>();
        var pending = new Stack<Guid>(taskIds);
        while (pending.TryPop(out var id))
        {
            if (seen.Add(id))
                foreach (var related in links[id]) pending.Push(related);
        }
        return seen;
    }

    public HashSet<Guid> UnavailableForPlacement(IEnumerable<JournalItem> placements, Guid? parentId)
    {
        var byId = placements.ToDictionary(item => item.Id);
        var siblings = byId.Values.Where(item => item.ParentId == parentId).Select(item => item.TaskId);
        var ancestors = new List<Guid>();
        while (parentId is Guid id)
        {
            var item = byId[id];
            ancestors.Add(item.TaskId);
            parentId = item.ParentId;
        }
        var unavailable = AncestorsAndSelf(ancestors);
        unavailable.UnionWith(siblings);
        return unavailable;
    }

    public ImmutableArray<JournalItem> Schedule(Guid taskId, Guid? parentOccurrence)
    {
        if (ById[taskId].Archived) throw new ArgumentException("请先从归档恢复该任务。");
        var result = ImmutableArray.CreateBuilder<JournalItem>();
        var path = new HashSet<Guid>();
        var pending = new Stack<(Guid Task, Guid? Parent, bool Leaving)>();
        pending.Push((taskId, parentOccurrence, false));
        while (pending.TryPop(out var entry))
        {
            if (entry.Leaving)
            {
                path.Remove(entry.Task);
                continue;
            }
            if (!path.Add(entry.Task)) throw new ArgumentException("任务库中存在循环引用。");
            var task = ById[entry.Task];
            var item = new JournalItem(Guid.NewGuid(), task.Name, ParentId: entry.Parent,
                Description: task.Description, LibraryId: task.Id)
            {
                Selection = new(task, result.Count > 0)
            };
            result.Add(item);
            pending.Push((task.Id, null, true));
            foreach (var child in Children[task.Id].Reverse())
                if (!ById[child].Archived) pending.Push((child, item.Id, false));
        }
        return result.ToImmutable();
    }
}
