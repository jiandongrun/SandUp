using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using SandUp.Application;
using SandUp.Domain;

namespace SandUp.Infrastructure;

public sealed partial class SqliteJournalStore
{
    internal static void InstallTaskLibrary(SqliteConnection db, SqliteTransaction tx) => Execute(db, tx, """
        CREATE TABLE library_tasks (id TEXT PRIMARY KEY, name TEXT NOT NULL, description TEXT NOT NULL);
        CREATE TABLE library_children (
            parent TEXT NOT NULL REFERENCES library_tasks(id), child TEXT NOT NULL REFERENCES library_tasks(id),
            PRIMARY KEY(parent,child), CHECK(parent<>child));
        CREATE TABLE daily_task_refs (
            date TEXT NOT NULL, task_id TEXT NOT NULL, library_id TEXT NOT NULL REFERENCES library_tasks(id),
            PRIMARY KEY(date,task_id), FOREIGN KEY(date,task_id) REFERENCES daily_tasks(date,task_id) ON DELETE CASCADE);
        CREATE TABLE period_goal_refs (
            period_type TEXT NOT NULL, period_key TEXT NOT NULL, goal_id TEXT NOT NULL,
            library_id TEXT NOT NULL REFERENCES library_tasks(id), PRIMARY KEY(period_type,period_key,goal_id),
            FOREIGN KEY(period_type,period_key,goal_id) REFERENCES period_goals(period_type,period_key,goal_id) ON DELETE CASCADE);
        CREATE INDEX daily_library_uses ON daily_task_refs(library_id,date);
        CREATE INDEX period_library_uses ON period_goal_refs(library_id,period_type,period_key);

        CREATE TEMP TABLE old_items (
            kind TEXT, source TEXT, occurrence TEXT, parent TEXT, name TEXT, note TEXT, definition TEXT,
            PRIMARY KEY(kind,source,occurrence));
        INSERT INTO old_items
            SELECT 'day',t.date,t.task_id,p.parent_id,t.title,coalesce(d.description,''),lower(hex(randomblob(16)))
            FROM daily_tasks t LEFT JOIN daily_task_parents p USING(date,task_id)
            LEFT JOIN daily_task_descriptions d USING(date,task_id) ORDER BY t.date,t.sort_order;
        INSERT INTO old_items
            SELECT g.period_type,g.period_key,g.goal_id,p.parent_id,g.title,coalesce(d.description,''),lower(hex(randomblob(16)))
            FROM period_goals g LEFT JOIN period_goal_parents p USING(period_type,period_key,goal_id)
            LEFT JOIN period_goal_descriptions d USING(period_type,period_key,goal_id)
            WHERE g.period_type IN ('week','month','year') ORDER BY g.period_type,g.period_key,g.sort_order;
        INSERT INTO library_tasks SELECT definition,name,note FROM old_items;
        INSERT INTO library_children SELECT p.definition,c.definition FROM old_items c JOIN old_items p
            ON p.kind=c.kind AND p.source=c.source AND p.occurrence=c.parent ORDER BY c.rowid;
        INSERT INTO daily_task_refs SELECT source,occurrence,definition FROM old_items WHERE kind='day';
        INSERT INTO period_goal_refs SELECT kind,source,occurrence,definition FROM old_items WHERE kind<>'day';
        DROP TABLE old_items;
        """);

    public Task<TaskLibrary> ReadTaskLibraryAsync() => Run(false, (db, tx) =>
    {
        var uses = ReadRows(db, tx, """
            SELECT date,library_id,COUNT(*) FROM daily_task_refs GROUP BY date,library_id
            """, row =>
        {
            var date = ReadDate(row);
            return new TaskUse(ReadId(row, 1), new(date, date), Count: row.GetInt32(2));
        });
        uses.AddRange(ReadRows(db, tx, """
            SELECT library_id,period_type,period_key,COUNT(*) FROM period_goal_refs
            GROUP BY library_id,period_type,period_key
            """, row =>
        {
            var key = ReadPeriodKey(row.GetString(1), row.GetString(2));
            return new TaskUse(ReadId(row, 0), key.Range(), key, row.GetInt32(3));
        }));
        var projected = unifiedTasks ? ReadProjectedUses(db, tx, uses, today()) : [];
        return new TaskLibrary(ReadDefinitions(db, tx), ReadLinks(db, tx), uses.ToImmutableArray(),
            ReadLinkedHarvests(db, tx), projected);
    });

    private static ImmutableArray<LibraryTask> ReadDefinitions(SqliteConnection db, SqliteTransaction tx) =>
        ReadRows(db, tx, """
            SELECT id,name,description,a.task_id IS NOT NULL FROM library_tasks l
            LEFT JOIN archived_tasks a ON a.task_id=l.id ORDER BY name COLLATE NOCASE,l.rowid
            """, row => new LibraryTask(ReadId(row, 0), row.GetString(1), row.GetString(2), row.GetBoolean(3))).ToImmutableArray();

    private static ImmutableArray<TaskLink> ReadLinks(SqliteConnection db, SqliteTransaction tx) =>
        ReadRows(db, tx, "SELECT parent,child FROM library_children ORDER BY rowid",
            row => new TaskLink(ReadId(row, 0), ReadId(row, 1))).ToImmutableArray();

    public Task SaveLibraryTaskAsync(LibraryTask task, LibraryTask? original, Guid? parentId) => Run(true, (db, tx) =>
    {
        SaveDefinition(db, tx, task, original);
        if (parentId is Guid parent) Link(db, tx, parent, task.Id);
        return 0;
    });

    public Task SetLibraryTaskArchivedAsync(Guid task, bool archived, bool includeDescendants = false) => Run(true, (db, tx) =>
    {
        if (ReadDefinition(db, tx, task) is null) throw new JournalConflictException();
        if (!archived) return Execute(db, tx, "DELETE FROM archived_tasks WHERE task_id=$p0", Id(task));
        return includeDescendants
            ? Execute(db, tx, """
                WITH RECURSIVE descendants(id) AS (
                    SELECT $p0 UNION SELECT c.child FROM library_children c JOIN descendants d ON c.parent=d.id)
                INSERT OR IGNORE INTO archived_tasks SELECT id FROM descendants
                """, Id(task))
            : Execute(db, tx, "INSERT OR IGNORE INTO archived_tasks VALUES($p0)", Id(task));
    });

    public Task DeleteLibraryTaskAsync(Guid task, int confirmedPlacements = 0) => Run(true, (db, tx) =>
    {
        var id = Id(task);
        using var check = Command(db, tx, """
            SELECT (SELECT COUNT(*) FROM daily_task_refs WHERE library_id=$p0)
                + (SELECT COUNT(*) FROM period_goal_refs WHERE library_id=$p0)
            """, [id]);
        int placements = Convert.ToInt32(check.ExecuteScalar());
        if (placements > confirmedPlacements)
            throw new ArgumentException("该任务有尚未确认删除的编排，请重新操作并确认。");
        if (placements > 0)
        {
            // Cascading foreign keys remove placement references and parent links, leaving child placements intact.
            Execute(db, tx, """
                UPDATE daily_entries SET revision=revision+1 WHERE date IN
                    (SELECT date FROM daily_task_refs WHERE library_id=$p0);
                UPDATE period_plans SET revision=revision+1 WHERE (period_type,period_key) IN
                    (SELECT period_type,period_key FROM period_goal_refs WHERE library_id=$p0);
                DELETE FROM daily_tasks WHERE (date,task_id) IN
                    (SELECT date,task_id FROM daily_task_refs WHERE library_id=$p0);
                DELETE FROM period_goals WHERE (period_type,period_key,goal_id) IN
                    (SELECT period_type,period_key,goal_id FROM period_goal_refs WHERE library_id=$p0);
                """, id);
        }
        Execute(db, tx, """
            UPDATE daily_entries SET revision=revision+1 WHERE date IN (
                SELECT source_key FROM journal_task_harvests WHERE task_id=$p0 AND source_type='day');
            UPDATE period_plans SET revision=revision+1 WHERE (period_type,period_key) IN (
                SELECT source_type,source_key FROM journal_task_harvests WHERE task_id=$p0 AND source_type<>'day');
            """, id);
        Execute(db, tx, "DELETE FROM library_children WHERE parent=$p0 OR child=$p0", id);
        return Execute(db, tx, "DELETE FROM library_tasks WHERE id=$p0", id);
    });

    private static void SaveDefinition(SqliteConnection db, SqliteTransaction tx, LibraryTask task, LibraryTask? original)
    {
        if (task.Id == Guid.Empty || string.IsNullOrWhiteSpace(task.Name)) throw new ArgumentException("请填写任务名称。");
        if (original is null)
        {
            if (ReadDefinition(db, tx, task.Id) is { } existing)
            {
                if (existing != task) throw new JournalConflictException();
                return;
            }
            EnsureTaskNameAvailable(db, tx, task);
            Execute(db, tx, "INSERT INTO library_tasks VALUES($p0,$p1,$p2)", Id(task.Id), task.Name, task.Description);
            if (task.Archived) Execute(db, tx, "INSERT INTO archived_tasks VALUES($p0)", Id(task.Id));
            return;
        }
        if (original.Id != task.Id) throw new JournalConflictException();
        if (task == original) return;
        if (!TaskLibrary.NamesEqual(task.Name, original.Name)) EnsureTaskNameAvailable(db, tx, task);
        if (Execute(db, tx, """
            UPDATE library_tasks SET name=$p1,description=$p2 WHERE id=$p0 AND name=$p3 AND description=$p4
            """, Id(task.Id), task.Name, task.Description, original.Name, original.Description) != 1)
        {
            if (ReadDefinition(db, tx, task.Id) == task) return;
            throw new JournalConflictException();
        }
        // Open plan drafts must observe a conflict before they can replace shared edits.
        Execute(db, tx, """
            UPDATE daily_entries SET revision=revision+1 WHERE date IN
                (SELECT date FROM daily_task_refs WHERE library_id=$p0);
            UPDATE period_plans SET revision=revision+1 WHERE (period_type,period_key) IN
                (SELECT period_type,period_key FROM period_goal_refs WHERE library_id=$p0);
            """, Id(task.Id));
    }

    private static void EnsureTaskNameAvailable(SqliteConnection db, SqliteTransaction tx, LibraryTask task)
    {
        using var check = Command(db, tx, """
            SELECT EXISTS(SELECT 1 FROM library_tasks WHERE id<>$p0 AND task_names_equal(name,$p1))
            """, [Id(task.Id), task.Name]);
        if (Convert.ToInt32(check.ExecuteScalar()) != 0) throw new ArgumentException(TaskLibrary.DuplicateNameMessage);
    }

    private static LibraryTask? ReadDefinition(SqliteConnection db, SqliteTransaction tx, Guid id) =>
        ReadRows(db, tx, """
            SELECT name,description,EXISTS(SELECT 1 FROM archived_tasks WHERE task_id=l.id)
            FROM library_tasks l WHERE id=$p0
            """, row => new LibraryTask(id, row.GetString(0), row.GetString(1), row.GetBoolean(2)), Id(id)).SingleOrDefault();

    private static ImmutableArray<JournalItem> ReuseImportedDefinitions(SqliteConnection db, SqliteTransaction tx,
        ImmutableArray<JournalItem> items)
    {
        var imported = ImmutableArray.CreateBuilder<JournalItem>(items.Length);
        foreach (var item in items)
        {
            if (item.LibraryId is not null)
            {
                imported.Add(item);
                continue;
            }
            var match = ReadRows(db, tx, """
                SELECT id,name,description FROM library_tasks
                WHERE task_names_equal(name,$p0) AND description=$p1 ORDER BY rowid LIMIT 1
                """, row => new LibraryTask(ReadId(row, 0), row.GetString(1), row.GetString(2)), item.Text, item.Description)
                .SingleOrDefault();
            if (match is null)
            {
                SaveDefinition(db, tx, new LibraryTask(item.TaskId, item.Text, item.Description), null);
                imported.Add(item);
            }
            else
            {
                imported.Add(item with { LibraryId = match.Id == item.Id ? null : match.Id, Text = match.Name });
            }
        }
        return imported.MoveToImmutable();
    }

    public Task LinkLibraryTaskAsync(Guid parentId, Guid childId) =>
        Run(true, (db, tx) => Link(db, tx, parentId, childId));

    public Task AssignArrangedTaskParentAsync(Guid parentId, Guid childId, Guid occurrenceId, DateOnly? date, PeriodKey? period) =>
        Run(true, (db, tx) =>
        {
            int linked = Link(db, tx, parentId, childId);
            if (date is DateOnly dayDate && period is null)
            {
                var day = AgendaDay(db, tx, dayDate);
                var items = AttachToArrangedParent(day.Tasks, parentId, childId, occurrenceId);
                if (items != day.Tasks) SaveAgendaDay(db, tx, day with { Tasks = items });
            }
            else if (period is PeriodKey key && date is null)
            {
                var plan = AgendaPlan(db, tx, key);
                var items = AttachToArrangedParent(plan.Goals, parentId, childId, occurrenceId);
                if (items != plan.Goals) SaveAgendaPlan(db, tx, plan with { Goals = items });
            }
            else throw new ArgumentException("请选择任务所在的日期或周期。");
            return linked;
        });

    private static ImmutableArray<JournalItem> AttachToArrangedParent(ImmutableArray<JournalItem> items, Guid parentId, Guid childId, Guid occurrenceId)
    {
        var child = items.SingleOrDefault(item => item.Id == occurrenceId && item.TaskId == childId) ?? throw new JournalConflictException();
        var parent = items.FirstOrDefault(item => item.TaskId == parentId);
        if (parent is null || child.ParentId == parent.Id) return items;
        return items.Replace(child, child with { ParentId = parent.Id });
    }

    public Task UnlinkLibraryTaskAsync(Guid parentId, Guid childId) => Run(true, (db, tx) =>
    {
        int changed = Execute(db, tx, "DELETE FROM library_children WHERE parent=$p0 AND child=$p1", Id(parentId), Id(childId));
        if (changed != 0)
            UpdateSubtrees(db, tx, parentId, today(), includePast: true, items =>
            {
                var parents = items.Where(item => item.TaskId == parentId).Select(item => item.Id).ToHashSet();
                // Detach these placements without losing their dates, checkmarks or children.
                return [.. items.Select(item => item.TaskId == childId && item.ParentId is Guid parent && parents.Contains(parent)
                    ? item with { ParentId = null } : item)];
            });
        return changed;
    });

    private static int Link(SqliteConnection db, SqliteTransaction tx, Guid parent, Guid child, DateOnly? synchronizeFrom = null)
    {
        using var cycle = Command(db, tx, """
            WITH RECURSIVE descendants(id) AS (
                SELECT $p0 UNION SELECT c.child FROM library_children c JOIN descendants d ON c.parent=d.id)
            SELECT EXISTS(SELECT 1 FROM descendants WHERE id=$p1)
            """, [Id(child), Id(parent)]);
        if (Convert.ToInt32(cycle.ExecuteScalar()) != 0) throw new ArgumentException("任务不能包含自己或其上级任务。");
        int changed = Execute(db, tx, "INSERT INTO library_children VALUES($p0,$p1) ON CONFLICT DO NOTHING", Id(parent), Id(child));
        if (changed != 0 && synchronizeFrom is DateOnly asOf)
        {
            var library = new TaskLibrary(ReadDefinitions(db, tx), ReadLinks(db, tx), []);
            UpdateSubtrees(db, tx, parent, asOf, includePast: false, items =>
            {
                var existingParents = items.Where(item => item.TaskId == child).Select(item => item.ParentId).ToHashSet();
                var additions = items.Where(item => item.TaskId == parent && !existingParents.Contains(item.Id))
                    .SelectMany(item => library.Schedule(child, item.Id));
                return items.AddRange(additions);
            });
        }
        return changed;
    }

    private static void UpdateSubtrees(SqliteConnection db, SqliteTransaction tx, Guid parent, DateOnly asOf,
        bool includePast, Func<ImmutableArray<JournalItem>, ImmutableArray<JournalItem>> update)
    {
        var dates = ReadRows(db, tx, "SELECT DISTINCT date FROM daily_task_refs WHERE library_id=$p0 AND date >= $p1",
            row => ReadDate(row), Id(parent), Date(includePast ? DateOnly.MinValue : asOf));
        foreach (var date in dates)
        {
            var day = ReadDay(db, tx, date);
            var tasks = update(day.Tasks);
            if (!tasks.SequenceEqual(day.Tasks)) WriteDay(db, tx, day with { Tasks = tasks }, asOf, import: false);
        }

        var periods = ReadRows(db, tx, "SELECT DISTINCT period_type,period_key FROM period_goal_refs WHERE library_id=$p0", row =>
        {
            var kind = Enum.Parse<PeriodKind>(row.GetString(0), true);
            if (!PeriodKey.TryParse(kind, row.GetString(1), out var period)) throw new InvalidDataException("周期键无效。");
            return period;
        }, Id(parent));
        foreach (var period in periods)
        {
            if (!includePast && period.Range().End < asOf) continue;
            var plan = ReadPlan(db, tx, period);
            var goals = update(plan.Goals);
            if (!goals.SequenceEqual(plan.Goals)) WritePlan(db, tx, plan with { Goals = goals }, asOf, import: false);
        }
    }

    // The caller has removed this source's placements inside the same transaction.
    private static void SyncDefinitions(SqliteConnection db, SqliteTransaction tx, ImmutableArray<JournalItem> items,
        ImmutableArray<JournalItem> previous, DateOnly? synchronizeFrom)
    {
        var old = previous.ToDictionary(item => item.Id);
        foreach (var group in items.GroupBy(item => item.TaskId))
        {
            if (group.All(item => old.TryGetValue(item.Id, out var prior) && prior.TaskId == item.TaskId &&
                prior.Text == item.Text && prior.Description == item.Description)) continue;
            var current = ReadDefinition(db, tx, group.Key);
            var edits = new HashSet<LibraryTask>();
            foreach (var item in group)
            {
                var definition = new LibraryTask(item.TaskId, item.Text, item.Description, current?.Archived ?? false);
                if (old.TryGetValue(item.Id, out var prior))
                {
                    if (prior.TaskId != item.TaskId) throw new JournalConflictException();
                    if (prior.Text != item.Text || prior.Description != item.Description) edits.Add(definition);
                }
                else if (item.Selection is { } selection)
                {
                    if (current is null || selection.Original.Id != item.TaskId) throw new JournalConflictException();
                    if (current.Archived && !item.Recurring) throw new ArgumentException("请先从归档恢复该任务。");
                    var original = selection.Original with { Archived = current.Archived };
                    if (definition == original || definition == current) continue;
                    if (original != current) throw new JournalConflictException();
                    edits.Add(definition);
                }
                else if (current is null && item.LibraryId is null) edits.Add(definition);
                else if (current != definition) throw new JournalConflictException();
            }
            if (edits.Count > 1) throw new ArgumentException("同一任务的多处名称或注释不同，请在任务管理中统一编辑。");
            if (edits.Count == 1) SaveDefinition(db, tx, edits.Single(), current);
        }
        var placements = items.ToDictionary(item => item.Id);
        foreach (var item in items)
            if (item.CarriedFrom is null && item.Selection?.InheritedChild != true && item.ParentId is Guid parent &&
                !(old.TryGetValue(item.Id, out var prior) && prior.ParentId == parent))
                Link(db, tx, placements[parent].TaskId, item.TaskId, synchronizeFrom);
    }

    private static bool SamePlacements(ImmutableArray<JournalItem> stored, ImmutableArray<JournalItem> draft) =>
        stored.SequenceEqual(draft.Select(item => item.Selection is null ? item : item with { Selection = null }));
}
