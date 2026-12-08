using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text.Json;
using SandUp.Application;
using SandUp.Domain;
using SandUp.Infrastructure;

namespace SandUp.Infrastructure.Tests;

public sealed class SqliteJournalStoreTests : IDisposable
{
    private readonly string path = Path.Combine(Directory.CreateTempSubdirectory("SandUp-journal-tests-").FullName, "test.db");
    private static readonly DateOnly Day = new(2026, 12, 3);

    [Fact]
    public async Task V1MigrationKeepsAllClockRowsAndSchemasAndIsIdempotent()
    {
        var clock = new SqliteWorkClockStore(path);
        Assert.True((await clock.OpenAndMigrateAsync()).Succeeded);
        var batch = ClockBatch(0);
        Assert.Equal(CommitStatus.Committed, (await clock.CommitAsync(batch)).Status);
        // The clock DDL is identical in all versions. Remove v2 and v3 tables to exercise the v1 upgrade.
        Execute("""
            DROP TABLE daily_task_refs; DROP TABLE period_goal_refs; DROP TABLE library_children; DROP TABLE library_tasks;
            DROP TABLE daily_task_parents; DROP TABLE period_goal_parents;
            DROP TABLE daily_task_descriptions; DROP TABLE period_goal_descriptions; DROP TABLE daily_assessments;
            DROP TABLE period_goals; DROP TABLE period_plans;
            DROP TABLE daily_habit_overrides; DROP TABLE daily_habit_logs; DROP TABLE habit_definitions;
            DROP TABLE daily_tasks; DROP TABLE daily_entries;
            PRAGMA user_version=1;
            """);
        var before = ClockRows();
        var upgraded = await clock.OpenAndMigrateAsync();
        Assert.Equal(new MigrationReport(1, 8, true, null), upgraded);
        Assert.Equal(before, ClockRows());
        Assert.Equal(batch.Sessions[0], await clock.FindSessionAsync(batch.Sessions[0].SessionId));
        Assert.Equal(batch.Slices[0], Assert.Single(await clock.QuerySlicesAsync(new(Day, Day))));
        var journal = new SqliteJournalStore(path);
        Assert.Equal(5, (await journal.ReadHabitsAsync()).Length);
        await journal.SaveHabitAsync(JournalHabit.Defaults[0] with { Status = HabitStatus.Inactive });
        await journal.SaveDayAsync(DailyEntry.Empty(Day) with { LegacyScore = 1 });
        Assert.Equal(new MigrationReport(8, 8, true, null), await clock.OpenAndMigrateAsync());
        Assert.Equal(1, (await journal.ReadDayAsync(Day)).LegacyScore);
        Assert.Equal(HabitStatus.Inactive, (await journal.ReadHabitsAsync())[0].Status);
        Assert.Equal(before, ClockRows());
    }

    [Fact]
    public async Task V2DatabaseWithPartialLazyTablesUpgradesToV5AndKeepsRows()
    {
        var journal = await OpenJournal();
        var parent = new JournalItem(Guid.NewGuid(), "父任务");
        await journal.SaveDayAsync(DailyEntry.Empty(Day) with { Tasks = [parent], Notes = "保留" });
        // 1.21.x created v3 tables lazily under user_version 2; some installs only have the assessment table.
        Execute("""
            DROP TABLE daily_task_refs; DROP TABLE period_goal_refs; DROP TABLE library_children; DROP TABLE library_tasks;
            DROP TABLE daily_task_parents; DROP TABLE period_goal_parents;
            DROP TABLE daily_task_descriptions; DROP TABLE period_goal_descriptions;
            DROP TABLE daily_habit_overrides; ALTER TABLE habit_definitions DROP COLUMN frequency;
            PRAGMA user_version=2;
            """);
        Assert.Equal(new MigrationReport(2, 8, true, null), await new SqliteWorkClockStore(path).OpenAndMigrateAsync());
        var kept = await journal.ReadDayAsync(Day);
        Assert.Equal("保留", kept.Notes);
        Assert.Equal(parent.Id, Assert.Single(kept.Tasks).Id);
        var child = new JournalItem(Guid.NewGuid(), "子任务", ParentId: parent.Id, Description: "说明");
        var saved = await journal.SaveDayAsync(kept with { Tasks = [.. kept.Tasks, child] });
        Assert.Equal("说明", saved.Tasks.Single(t => t.Id == child.Id).Description);
        Assert.Equal(parent.Id, saved.Tasks.Single(t => t.Id == child.Id).ParentId);
    }

    [Fact]
    public async Task OlderBuildsAreRefusedByANewerDatabaseMarker()
    {
        Assert.True((await new SqliteWorkClockStore(path).OpenAndMigrateAsync()).Succeeded);
        using (var db = Connect())
        {
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA user_version";
            Assert.Equal(SqliteWorkClockStore.SchemaVersion, Convert.ToInt32(command.ExecuteScalar()));
        }
        Execute($"PRAGMA user_version={SqliteWorkClockStore.SchemaVersion + 1}");
        var refused = await new SqliteWorkClockStore(path).OpenAndMigrateAsync();
        Assert.False(refused.Succeeded);
        Assert.Equal(SqliteWorkClockStore.SchemaVersion + 1, refused.CurrentVersion);
    }

    [Fact]
    public async Task V3MigrationPreservesSeparateSameNameTasksAndNesting()
    {
        var journal = await OpenJournal();
        var parent = new JournalItem(Guid.NewGuid(), "实验", true, Description: "日注释");
        var child = new JournalItem(Guid.NewGuid(), "校对", ParentId: parent.Id);
        var day = await journal.SaveDayAsync(DailyEntry.Empty(Day) with { Tasks = [parent, child] });
        var week = PeriodKey.For(PeriodKind.Week, Day);
        await journal.SavePlanAsync(PeriodPlan.Empty(week) with { Goals = [parent] });
        Execute("""
            DROP TABLE daily_task_refs; DROP TABLE period_goal_refs; DROP TABLE library_children; DROP TABLE library_tasks;
            UPDATE period_goal_descriptions SET description='周注释';
            DROP TABLE daily_habit_overrides; ALTER TABLE habit_definitions DROP COLUMN frequency;
            PRAGMA user_version=3;
            """);
        var clock = new SqliteWorkClockStore(path);
        Assert.Equal(new MigrationReport(3, 8, true, null), await clock.OpenAndMigrateAsync());
        var migrated = await journal.ReadDayAsync(Day);
        var weekly = Assert.Single((await journal.ReadPlanAsync(week)).Goals);
        Assert.Equal(day.Revision, migrated.Revision);
        Assert.True(migrated.Tasks[0].Done);
        Assert.Equal(parent.Id, migrated.Tasks[0].Id);
        Assert.Equal(parent.Id, migrated.Tasks[1].ParentId);
        Assert.Equal("周注释", weekly.Description);
        Assert.Equal("日注释", migrated.Tasks[0].Description);
        Assert.NotEqual(migrated.Tasks[0].TaskId, weekly.TaskId);
        Assert.Equal(new MigrationReport(8, 8, true, null), await clock.OpenAndMigrateAsync());
        var library = await journal.ReadTaskLibraryAsync();
        Assert.Equal(3, library.Tasks.Length);
        Assert.Equal(new TaskLink(migrated.Tasks[0].TaskId, migrated.Tasks[1].TaskId), Assert.Single(library.Links));
        var existing = library.ById[weekly.TaskId];
        await journal.SaveLibraryTaskAsync(existing with { Description = "修改周注释" }, existing, null);
        Assert.Equal("修改周注释", Assert.Single((await journal.ReadPlanAsync(week)).Goals).Description);
    }

    [Fact]
    public async Task DuplicateTaskNamesAreRejectedWithoutChangingExistingArrangements()
    {
        var journal = await OpenJournal();
        var task = new LibraryTask(Guid.NewGuid(), "Outline");
        var other = new LibraryTask(Guid.NewGuid(), "Collect");
        await journal.SaveLibraryTaskAsync(task, null, null);
        await journal.SaveLibraryTaskAsync(other, null, null);

        var duplicate = new LibraryTask(Guid.NewGuid(), "\u3000outline ");
        await Assert.ThrowsAsync<ArgumentException>(() => journal.SaveLibraryTaskAsync(duplicate, null, other.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => journal.SaveLibraryTaskAsync(other with { Name = duplicate.Name }, other, null));
        var item = new JournalItem(duplicate.Id, duplicate.Name);
        await Assert.ThrowsAsync<ArgumentException>(() => journal.SaveDayAsync(DailyEntry.Empty(Day) with { Tasks = [item] }));
        var week = PeriodKey.For(PeriodKind.Week, Day);
        await Assert.ThrowsAsync<ArgumentException>(() => journal.SavePlanAsync(PeriodPlan.Empty(week) with { Goals = [item] }));
        Assert.Empty((await journal.ReadDayAsync(Day)).Tasks);
        Assert.Empty((await journal.ReadPlanAsync(week)).Goals);

        var imported = DailyEntry.Empty(Day) with { Tasks = [item with { Done = true }] };
        Assert.True(await journal.ImportDayAsync(imported));
        var saved = Assert.Single((await journal.ReadDayAsync(Day)).Tasks);
        Assert.Equal(task.Id, saved.TaskId);
        Assert.True(saved.Done);
        await Assert.ThrowsAsync<ArgumentException>(() => journal.ImportPlanAsync(PeriodPlan.Empty(week) with
        {
            Goals = [item with { Description = "同名但注释不同" }]
        }));
        Assert.Empty((await journal.ReadPlanAsync(week)).Goals);
        Assert.Equal(2, (await journal.ReadTaskLibraryAsync()).Tasks.Length);
    }

    [Fact]
    public async Task SharedTasksKeepIndependentOccurrencesAndProtectEditsAndLinks()
    {
        var journal = await OpenJournal();
        var a = new LibraryTask(Guid.NewGuid(), "准备");
        var b = new LibraryTask(Guid.NewGuid(), "收尾");
        var child = new LibraryTask(Guid.NewGuid(), "核对", "清单");
        await journal.SaveLibraryTaskAsync(a, null, null);
        await journal.SaveLibraryTaskAsync(a, null, null);
        await journal.SaveLibraryTaskAsync(b, null, null);
        await journal.SaveLibraryTaskAsync(child, null, a.Id);
        await journal.LinkLibraryTaskAsync(b.Id, child.Id);
        await journal.LinkLibraryTaskAsync(b.Id, child.Id);
        await Assert.ThrowsAsync<ArgumentException>(() => journal.LinkLibraryTaskAsync(child.Id, a.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => journal.LinkLibraryTaskAsync(a.Id, a.Id));
        var library = await journal.ReadTaskLibraryAsync();
        Assert.Empty(library.Uses);
        Assert.Equal(2, library.Links.Length);
        var first = await journal.SaveDayAsync(DailyEntry.Empty(Day) with { Tasks = library.Schedule(a.Id, null) });
        var week = PeriodKey.For(PeriodKind.Week, Day);
        var other = await journal.SavePlanAsync(PeriodPlan.Empty(week) with { Goals = library.Schedule(b.Id, null) });
        Assert.NotEqual(first.Tasks[1].Id, other.Goals[1].Id);
        await journal.SetTodayTaskDoneAsync(Day, first.Tasks[1].Id, true);
        var renamed = child with { Name = "复核", Description = "逐项记录" };
        await journal.SaveLibraryTaskAsync(renamed, child, null);
        await Assert.ThrowsAsync<JournalConflictException>(() => journal.SaveLibraryTaskAsync(child with { Name = "旧编辑" }, child, null));
        await Assert.ThrowsAsync<JournalConflictException>(() => journal.SavePlanAsync(other with { Notes = "旧草稿" }));
        var home = await journal.ReadHomeAsync(Day);
        Assert.Equal("复核", home.Today.Tasks[1].Text);
        Assert.True(home.Today.Tasks[1].Done);
        var historicalHome = await journal.ReadHomeAsync(Day, Day.AddDays(1));
        Assert.Equal(home.Today.Tasks.AsEnumerable(), historicalHome.Today.Tasks.AsEnumerable());
        Assert.Contains(child.Id, historicalHome.Library.Children[a.Id]);
        Assert.Equal(Day, historicalHome.Assessment?.Date);
        var updated = await journal.ReadPlanAsync(week);
        Assert.False(updated.Goals[1].Done);
        Assert.Equal("逐项记录", updated.Goals[1].Description);
        await journal.UnlinkLibraryTaskAsync(b.Id, child.Id);
        updated = await journal.ReadPlanAsync(week);
        Assert.Null(updated.Goals[1].ParentId);
        await journal.SavePlanAsync(updated with { Goals = updated.Goals.SetItem(1, updated.Goals[1] with { Description = "共享注释" }) });
        library = await journal.ReadTaskLibraryAsync();
        Assert.Empty(library.Children[b.Id]);
        Assert.Single(library.Children[a.Id]);
        Assert.Equal("共享注释", (await journal.ReadDayAsync(Day)).Tasks[1].Description);
        Assert.Equal(2, (await journal.ReadPlanAsync(week)).Goals.Length);
        var tomorrow = await journal.CarryUnfinishedAsync(Day.AddDays(1), 0);
        Assert.Equal(a.Id, Assert.Single(tomorrow.Tasks).TaskId);
        Assert.Equal(3, (await journal.ReadBackupAsync(Day.Year)).LibraryTasks.Length);
        var output = Path.Combine(Path.GetDirectoryName(path)!, "shared-tasks.json");
        await journal.SaveLibraryTaskAsync(new(Guid.NewGuid(), "未安排"), null, null);
        await JournalExport.WriteAsync(journal, Day.Year, output);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(output));
        Assert.Equal(5, json.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(4, json.RootElement.GetProperty("LibraryTasks").GetArrayLength());
        Assert.Single(json.RootElement.GetProperty("TaskLinks").EnumerateArray());
        Assert.Equal(child.Id, json.RootElement.GetProperty("Plans")[0].GetProperty("Goals")[1].GetProperty("LibraryId").GetGuid());

        var month = PeriodKey.For(PeriodKind.Month, Day);
        await journal.SavePlanAsync(PeriodPlan.Empty(month) with
        {
            Goals = [.. library.Schedule(a.Id, null), .. library.Schedule(child.Id, null)]
        });
        var childUses = (await journal.ReadTaskLibraryAsync()).UsesByTask[child.Id];
        Assert.Contains(new TaskUse(child.Id, new(Day, Day)), childUses);
        Assert.Contains(new TaskUse(child.Id, week.Range(), week), childUses);
        Assert.Contains(new TaskUse(child.Id, month.Range(), month, Count: 2), childUses);
    }

    [Fact]
    public async Task DeletingLibraryTaskRequiresConfirmationForAllPlacementsAndPreservesChildren()
    {
        var journal = await OpenJournal();
        var unused = new LibraryTask(Guid.NewGuid(), "暂不安排");
        var daily = new LibraryTask(Guid.NewGuid(), "已经在日任务中");
        var child = new LibraryTask(Guid.NewGuid(), "已安排的子任务");
        await journal.SaveLibraryTaskAsync(unused, null, null);
        await journal.SaveLibraryTaskAsync(daily, null, unused.Id);
        await journal.SaveLibraryTaskAsync(child, null, daily.Id);
        var library = await journal.ReadTaskLibraryAsync();
        var day = await journal.SaveDayAsync(DailyEntry.Empty(Day) with
        {
            Tasks = [.. library.Schedule(daily.Id, null), .. library.Schedule(daily.Id, null)], Notes = "保留日记"
        });
        PeriodKey[] periods = [PeriodKey.For(PeriodKind.Week, Day), PeriodKey.For(PeriodKind.Month, Day), PeriodKey.For(PeriodKind.Year, Day)];
        foreach (var period in periods)
            await journal.SavePlanAsync(PeriodPlan.Empty(period) with { Goals = library.Schedule(daily.Id, null), Notes = "保留复盘" });
        await journal.SetTodayTaskDoneAsync(Day, day.Tasks[1].Id, true);

        await Assert.ThrowsAsync<ArgumentException>(() => journal.DeleteLibraryTaskAsync(daily.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => journal.DeleteLibraryTaskAsync(daily.Id, confirmedPlacements: 4));
        Assert.Equal(5, (await journal.ReadTaskLibraryAsync()).UsesByTask[daily.Id].Sum(use => use.Count));
        await journal.DeleteLibraryTaskAsync(unused.Id);
        await journal.DeleteLibraryTaskAsync(unused.Id);
        Assert.Equal(new TaskLink(daily.Id, child.Id), Assert.Single((await journal.ReadTaskLibraryAsync()).Links));

        var beforeDeletion = await journal.ReadDayAsync(Day);
        await journal.DeleteLibraryTaskAsync(daily.Id, confirmedPlacements: 5);
        library = await journal.ReadTaskLibraryAsync();
        Assert.False(library.ById.ContainsKey(unused.Id));
        Assert.False(library.ById.ContainsKey(daily.Id));
        Assert.Empty(library.UsesByTask[daily.Id]);
        Assert.True(library.ById.ContainsKey(child.Id));
        Assert.Empty(library.Links);
        var after = await journal.ReadDayAsync(Day);
        Assert.Equal("保留日记", after.Notes);
        Assert.Equal(beforeDeletion.Revision + 1, after.Revision);
        Assert.Equal(beforeDeletion.Tasks.Where(item => item.TaskId == child.Id).Select(item => item with { ParentId = null }), after.Tasks);
        Assert.True(after.Tasks[0].Done);
        await Assert.ThrowsAsync<JournalConflictException>(() => journal.SaveDayAsync(beforeDeletion with { Notes = "旧草稿" }));
        Assert.All(await journal.ReadPlansAsync([.. periods]), plan =>
        {
            Assert.Equal("保留复盘", plan.Notes);
            Assert.Equal(2, plan.Revision);
            var remaining = Assert.Single(plan.Goals);
            Assert.Equal(child.Id, remaining.TaskId);
            Assert.Null(remaining.ParentId);
        });
    }

    [Fact]
    public async Task LibraryAddsChildrenWithoutChangingExistingPlacements()
    {
        var journal = await OpenJournal();
        var root = new LibraryTask(Guid.NewGuid(), "读书");
        var existing = new LibraryTask(Guid.NewGuid(), "已有任务");
        await journal.SaveLibraryTaskAsync(root, null, null);
        await journal.SaveLibraryTaskAsync(existing, null, null);
        var snapshot = await journal.ReadTaskLibraryAsync();
        var daily = await journal.SaveDayAsync(DailyEntry.Empty(Day) with
        {
            Tasks = [snapshot.Schedule(root.Id, null)[0] with { Done = true }, snapshot.Schedule(existing.Id, null)[0]]
        });
        var future = await journal.SaveDayAsync(DailyEntry.Empty(Day.AddDays(1)) with { Tasks = snapshot.Schedule(root.Id, null) });
        PeriodKey[] periods = [PeriodKey.For(PeriodKind.Week, Day), PeriodKey.For(PeriodKind.Month, Day), PeriodKey.For(PeriodKind.Year, Day)];
        var plans = new List<PeriodPlan>();
        foreach (var key in periods)
            plans.Add(await journal.SavePlanAsync(PeriodPlan.Empty(key) with { Goals = snapshot.Schedule(root.Id, null) }));

        var added = new LibraryTask(Guid.NewGuid(), "新子任务");
        await journal.SaveLibraryTaskAsync(added, null, root.Id);
        await journal.LinkLibraryTaskAsync(root.Id, existing.Id);
        var updated = await journal.ReadTaskLibraryAsync();
        Assert.Equal(new[] { added.Id, existing.Id }, updated.Children[root.Id]);
        Assert.Empty(updated.UsesByTask[added.Id]);
        Assert.Single(updated.UsesByTask[existing.Id]);
        Assert.Equal(root, updated.FirstParent(existing.Id));
        Assert.Equal(3, updated.Schedule(root.Id, null).Length);
        var saved = await journal.ReadDayAsync(Day);
        Assert.Equal(daily.Revision, saved.Revision);
        Assert.Equal(daily.Tasks, saved.Tasks.AsEnumerable());
        saved = await journal.ReadDayAsync(future.Date);
        Assert.Equal(future.Revision, saved.Revision);
        Assert.Equal(future.Tasks, saved.Tasks.AsEnumerable());
        foreach (var plan in plans)
        {
            var current = await journal.ReadPlanAsync(plan.Period);
            Assert.Equal(plan.Revision, current.Revision);
            Assert.Equal(plan.Goals, current.Goals.AsEnumerable());
        }
    }

    [Fact]
    public async Task AssigningAParentNestsOnlyTheSelectedPlacementAndPreservesItsCompletion()
    {
        var journal = await OpenJournal();
        var parent = new LibraryTask(Guid.NewGuid(), "学习计划");
        var child = new LibraryTask(Guid.NewGuid(), "读书");
        var unarranged = new LibraryTask(Guid.NewGuid(), "复习主题");
        await journal.SaveLibraryTaskAsync(parent, null, null);
        await journal.SaveLibraryTaskAsync(child, null, null);
        await journal.SaveLibraryTaskAsync(unarranged, null, null);
        var library = await journal.ReadTaskLibraryAsync();
        var occurrences = library.Schedule(child.Id, null).AddRange(library.Schedule(parent.Id, null));
        occurrences = occurrences.SetItem(0, occurrences[0] with { Done = true });
        var saved = await journal.SaveDayAsync(DailyEntry.Empty(Day) with { Tasks = occurrences, Notes = "日记" });
        var week = PeriodKey.For(PeriodKind.Week, Day);
        var plan = await journal.SavePlanAsync(PeriodPlan.Empty(week) with { Goals = occurrences, Notes = "周复盘" });
        var future = await journal.SaveDayAsync(DailyEntry.Empty(Day.AddDays(1)) with { Tasks = library.Schedule(parent.Id, null) });

        await journal.AssignArrangedTaskParentAsync(unarranged.Id, child.Id, saved.Tasks[0].Id, Day, null);
        Assert.Equal(unarranged.Id, (await journal.ReadTaskLibraryAsync()).FirstParent(child.Id)?.Id);
        Assert.Equal(saved.Tasks.AsEnumerable(), (await journal.ReadDayAsync(Day)).Tasks.AsEnumerable());
        await journal.AssignArrangedTaskParentAsync(parent.Id, child.Id, saved.Tasks[0].Id, Day, null);
        var day = await journal.ReadDayAsync(Day);
        Assert.Equal(saved.Notes, day.Notes);
        Assert.Equal(new[] { saved.Tasks[0] with { ParentId = saved.Tasks[1].Id }, saved.Tasks[1] }, day.Tasks);
        Assert.Equal(plan.Goals.AsEnumerable(), (await journal.ReadPlanAsync(week)).Goals.AsEnumerable());
        Assert.Equal(future.Tasks.AsEnumerable(), (await journal.ReadDayAsync(future.Date)).Tasks.AsEnumerable());

        await journal.AssignArrangedTaskParentAsync(parent.Id, child.Id, plan.Goals[0].Id, null, week);
        var weekAfter = await journal.ReadPlanAsync(week);
        Assert.Equal("周复盘", weekAfter.Notes);
        Assert.Equal(day.Tasks.AsEnumerable(), weekAfter.Goals.AsEnumerable());
        await Assert.ThrowsAsync<ArgumentException>(() => journal.AssignArrangedTaskParentAsync(child.Id, parent.Id, saved.Tasks[1].Id, Day, null));
        await journal.UnlinkLibraryTaskAsync(parent.Id, child.Id);
        var remaining = (await journal.ReadDayAsync(Day)).Tasks.Single(item => item.TaskId == child.Id);
        Assert.Equal(saved.Tasks[0], remaining);
        Assert.Equal(unarranged.Id, (await journal.ReadTaskLibraryAsync()).FirstParent(child.Id)?.Id);
    }

    [Fact]
    public async Task SharedNewLinksUpdateActiveArrangementsAndUnlinkKeepsTheirCompletion()
    {
        var journal = await OpenJournal();
        var root = new LibraryTask(Guid.NewGuid(), "深度学习入门");
        var child = new LibraryTask(Guid.NewGuid(), "D2L-en");
        var leaf = new LibraryTask(Guid.NewGuid(), "快速浏览ch1");
        await journal.SaveLibraryTaskAsync(root, null, null);
        await journal.SaveLibraryTaskAsync(child, null, null);
        await journal.SaveLibraryTaskAsync(leaf, null, child.Id);
        var library = await journal.ReadTaskLibraryAsync();
        var earlier = Day.AddDays(-1);
        await journal.SaveDayAsync(DailyEntry.Empty(earlier) with { Tasks = library.Schedule(root.Id, null) });
        var daily = await journal.SaveDayAsync(DailyEntry.Empty(Day) with { Notes = "每日备注", Tasks = library.Schedule(root.Id, null) });
        PeriodKey[] cycles = [PeriodKey.For(PeriodKind.Week, Day), PeriodKey.For(PeriodKind.Month, Day), PeriodKey.For(PeriodKind.Year, Day)];
        foreach (var period in cycles)
            await journal.SavePlanAsync(PeriodPlan.Empty(period) with { Notes = "复盘", Goals = library.Schedule(root.Id, null) });

        await journal.SaveDayAsync(daily with { Tasks = daily.Tasks.AddRange(library.Schedule(child.Id, daily.Tasks[0].Id)) });
        Assert.Contains(child.Id, (await journal.ReadTaskLibraryAsync()).Children[root.Id]);
        Assert.Single((await journal.ReadDayAsync(earlier)).Tasks);
        var week = await journal.ReadPlanAsync(cycles[0]);
        await journal.SetItemDoneAsync(null, week.Period, week.Goals.Single(item => item.TaskId == leaf.Id).Id, true);
        Assert.All(await journal.ReadPlansAsync([.. cycles]), plan =>
        {
            Assert.Equal("复盘", plan.Notes);
            Assert.Equal(new[] { root.Id, child.Id, leaf.Id }, JournalItemTree.OrderTree(plan.Goals).Select(node => node.Item.TaskId));
        });

        await journal.UnlinkLibraryTaskAsync(root.Id, child.Id);
        var updatedWeek = await journal.ReadPlanAsync(week.Period);
        Assert.Null(updatedWeek.Goals.Single(item => item.TaskId == child.Id).ParentId);
        var completed = updatedWeek.Goals.Single(item => item.TaskId == leaf.Id);
        Assert.True(completed.Done);
        Assert.False((await journal.ReadDayAsync(Day)).Tasks.Single(item => item.TaskId == leaf.Id).Done);
        Assert.Equal("每日备注", (await journal.ReadDayAsync(Day)).Notes);
    }

    [Fact]
    public async Task SchedulingAnOpenLibraryDraftDoesNotRestoreRemovedLinksOrOverwriteNewerText()
    {
        var journal = await OpenJournal();
        var parent = new LibraryTask(Guid.NewGuid(), "阅读");
        var child = new LibraryTask(Guid.NewGuid(), "笔记");
        await journal.SaveLibraryTaskAsync(parent, null, null);
        await journal.SaveLibraryTaskAsync(child, null, parent.Id);
        var snapshot = await journal.ReadTaskLibraryAsync();
        var draft = DailyEntry.Empty(Day) with { Tasks = snapshot.Schedule(parent.Id, null) };
        var next = DailyEntry.Empty(Day.AddDays(1)) with { Tasks = snapshot.Schedule(child.Id, null) };
        await journal.UnlinkLibraryTaskAsync(parent.Id, child.Id);
        await journal.SaveLibraryTaskAsync(child with { Name = "读书笔记" }, child, null);
        var saved = await journal.SaveDayAsync(draft);
        Assert.Equal(parent.Id, saved.Tasks[0].TaskId);
        Assert.Equal("读书笔记", saved.Tasks[1].Text);
        Assert.Empty((await journal.ReadTaskLibraryAsync()).Links);
        await Assert.ThrowsAsync<JournalConflictException>(() => journal.SaveDayAsync(next with
        {
            Tasks = [next.Tasks[0] with { Text = "自己的改名" }]
        }));
        var fresh = (await journal.ReadTaskLibraryAsync()).Schedule(child.Id, null);
        var edited = next with { Tasks = [fresh[0] with { Description = "记录要点" }] };
        var updated = await journal.SaveDayAsync(edited);
        Assert.Equal(updated.Revision, (await journal.SaveDayAsync(edited)).Revision);
        Assert.Equal("记录要点", (await journal.ReadDayAsync(Day)).Tasks[1].Description);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReusedTasksCompleteIndependentlyAndDailyScoresUseOnlyThatDaysTasks(bool withChild)
    {
        var journal = await OpenJournal();
        var task = new LibraryTask(Guid.NewGuid(), "复习");
        await journal.SaveLibraryTaskAsync(task, null, null);
        if (withChild) await journal.SaveLibraryTaskAsync(new(Guid.NewGuid(), "练习"), null, task.Id);
        var library = await journal.ReadTaskLibraryAsync();
        var firstDate = Day.AddDays(-2);
        var secondDate = Day.AddDays(-1);
        var first = await journal.SaveDayAsync(DailyEntry.Empty(firstDate) with
            { Tasks = library.Schedule(task.Id, null), SelfFulfillment = 60 });
        var second = await journal.SaveDayAsync(DailyEntry.Empty(secondDate) with
            { Tasks = library.Schedule(task.Id, null), SelfFulfillment = 60 });

        PeriodKey[] periods =
        [
            PeriodKey.For(PeriodKind.Week, firstDate),
            PeriodKey.For(PeriodKind.Week, firstDate.AddDays(-7)),
            PeriodKey.For(PeriodKind.Month, firstDate),
            PeriodKey.For(PeriodKind.Year, firstDate)
        ];
        var placements = new List<PeriodPlan>();
        foreach (var key in periods)
            placements.Add(await journal.SavePlanAsync(PeriodPlan.Empty(key) with { Goals = library.Schedule(task.Id, null) }));
        var roots = placements.Select(plan => plan.Goals[0]).Append(first.Tasks[0]).Append(second.Tasks[0]).ToArray();
        Assert.All(roots, root => Assert.Equal(task.Id, root.TaskId));
        Assert.Equal(roots.Length, roots.Select(root => root.Id).Distinct().Count());

        await journal.SetItemDoneAsync(null, periods[0], placements[0].Goals[0].Id, true);
        await journal.SetItemDoneAsync(null, periods[2], placements[2].Goals[0].Id, true);
        Assert.False((await journal.ReadPlanAsync(periods[1])).Goals[0].Done);
        Assert.False((await journal.ReadPlanAsync(periods[3])).Goals[0].Done);
        Assert.All((await journal.ReadCalendarAsync(new(firstDate, secondDate))).Days,
            day => Assert.Equal(0m, day.Assessment!.Tasks));

        foreach (var item in second.Tasks) await journal.SetItemDoneAsync(secondDate, null, item.Id, true);
        var scores = (await journal.ReadCalendarAsync(new(firstDate, secondDate))).Days;
        Assert.Equal(0m, scores[0].Assessment!.Tasks);
        Assert.Equal(100m, scores[1].Assessment!.Tasks);
        Assert.All((await journal.ReadDayAsync(firstDate)).Tasks, item => Assert.False(item.Done));
    }

    [Fact]
    public async Task ScoresCarryHabitsAndPlanWritesKeepTheirSemantics()
    {
        var journal = await OpenJournal();
        var yesterday = Day.AddDays(-1);
        var todo = new JournalItem(Guid.NewGuid(), "读论文");
        var done = new JournalItem(Guid.NewGuid(), "写提纲", true);
        var habit = JournalHabit.Defaults[0];
        var previous = DailyEntry.Empty(yesterday) with
        {
            LegacyScore = 1, Tasks = [done, todo], CheckedHabits = [habit.Id], Notes = "推进了一步"
        };
        var saved = await journal.SaveDayAsync(previous);
        Assert.Equal(saved.Revision, (await journal.SaveDayAsync(previous)).Revision);
        Assert.Null((await journal.ReadDayAsync(Day)).LegacyScore);
        var carried = await journal.CarryUnfinishedAsync(Day, 0);
        var task = Assert.Single(carried.Tasks);
        Assert.Equal(todo.Id, task.CarriedFrom);
        Assert.Equal(task, Assert.Single((await journal.CarryUnfinishedAsync(Day, 0)).Tasks));
        Assert.Equal(new[] { done, todo }, (await journal.ReadDayAsync(yesterday)).Tasks);
        await journal.SaveHabitAsync(habit with { Status = HabitStatus.Inactive });
        Assert.Equal(habit.Id, Assert.Single((await journal.ReadDayAsync(yesterday)).CheckedHabits));
        var calendar = await journal.ReadCalendarAsync(new(yesterday, Day));
        Assert.Equal(1, calendar.Days[0].Score);
        Assert.Null(calendar.Days[1].Score);
        Assert.Equal(HabitStatus.Inactive, calendar.Habits[0].Status);
        await journal.SaveHabitAsync(habit with { Status = HabitStatus.Removed });
        Assert.Contains(habit.Id, (await journal.ReadCalendarAsync(new(yesterday, Day))).Days[0].CheckedHabits);

        var week = PeriodKey.For(PeriodKind.Week, Day);
        var plan = PeriodPlan.Empty(week) with { Notes = "完成采集", Goals = [done, todo] };
        await journal.SavePlanAsync(plan);
        Assert.Equal(1, (await journal.SavePlanAsync(plan)).Revision);
        Assert.False(await journal.ImportPlanAsync(plan with { Notes = "不覆盖" }));
        Assert.Equal(plan.Notes, (await journal.ReadPlanAsync(week)).Notes);
        Assert.Equal(new[] { done, todo }, (await journal.ReadPlanAsync(week)).Goals);
        await Assert.ThrowsAsync<JournalConflictException>(() => journal.SavePlanAsync(plan with { Notes = "过期草稿" }));
    }

    [Fact]
    public async Task JournalFailureRollsBackAndClockWritesDoNotWaitForJournalReaders()
    {
        var journal = await OpenJournal();
        await Assert.ThrowsAsync<SqliteException>(() =>
            journal.SaveDayAsync(DailyEntry.Empty(Day) with { SelfFulfillment = 60, CheckedHabits = [Guid.NewGuid()] }));
        Assert.Equal(0, (await journal.ReadDayAsync(Day)).Revision);
        using var reader = Connect();
        using var readTx = reader.BeginTransaction(deferred: true);
        using (var command = reader.CreateCommand())
        {
            command.Transaction = readTx;
            command.CommandText = "SELECT COUNT(*) FROM daily_entries";
            Assert.Equal(0L, command.ExecuteScalar());
        }
        var clock = new SqliteWorkClockStore(path);
        Assert.True((await clock.OpenAndMigrateAsync()).Succeeded);
        Assert.Equal(CommitStatus.Committed, (await clock.CommitAsync(ClockBatch(0))).Status);
        var day = Assert.Single((await journal.ReadCalendarAsync(new(Day, Day))).Days);
        Assert.Equal(60_000, day.WorkMs);
        Assert.Equal(1, day.CompletedRounds);
        Assert.Null(day.Score);
        Assert.Equal(1, (await clock.LoadAsync()).StorageRevision);
    }

    [Fact]
    public async Task HomeShowsAssessmentOnlyTheNextDayAndRetainsTheHabitDenominator()
    {
        var clock = new SqliteWorkClockStore(path);
        Assert.True((await clock.OpenAndMigrateAsync()).Succeeded);
        Assert.Equal(CommitStatus.Committed, (await clock.CommitAsync(ClockBatch(0))).Status);
        var date = Day;
        var journal = new SqliteJournalStore(path, () => date);
        var habit = JournalHabit.Defaults[0];
        var saved = await journal.SaveDayAsync(DailyEntry.Empty(Day) with
        {
            SelfFulfillment = 85, Tasks = [new(Guid.NewGuid(), "阅读", true), new(Guid.NewGuid(), "整理")],
            CheckedHabits = [habit.Id]
        });
        Assert.Equal(5, saved.HabitTargets!.Value.Length);
        Assert.Null(Assert.Single((await journal.ReadCalendarAsync(new(Day, Day))).Days).Score);
        Assert.Null((await journal.ReadHomeAsync(date)).Yesterday!.Score);
        Assert.Equal(2, (await journal.ReadHomeAsync(date)).Today.Tasks.Length);

        date = date.AddDays(1);
        await journal.SaveHabitAsync(habit with { Status = HabitStatus.Inactive });
        await journal.SaveHabitAsync(new(Guid.NewGuid(), "新习惯"));
        var previous = (await journal.ReadHomeAsync(date)).Yesterday!;
        Assert.Equal(new DailyAssessment(25, 50, 20, 85), previous.Assessment);
        Assert.Equal(45, previous.Score);
        Assert.Equal(45, Assert.Single((await journal.ReadBackupAsync(2026)).ScoredDays).Score);
        var revised = await journal.SaveDayAsync((await journal.ReadDayAsync(Day)) with { Notes = "后来补记" });
        Assert.Equal(saved.HabitTargets!.Value.ToArray(), revised.HabitTargets!.Value.ToArray());
    }

    [Fact]
    public async Task HomeWritesOnlyTheChosenItemsAndRejectsAnOldDate()
    {
        Assert.True((await new SqliteWorkClockStore(path).OpenAndMigrateAsync()).Succeeded);
        var today = Day;
        var journal = new SqliteJournalStore(path, () => today);
        var task = new JournalItem(Guid.NewGuid(), "任务");
        var habit = JournalHabit.Defaults[0].Id;
        await journal.SaveDayAsync(DailyEntry.Empty(Day) with { Notes = "已保存的备注", SelfFulfillment = 71, Tasks = [task] });
        await Task.WhenAll(journal.SetTodayTaskDoneAsync(Day, task.Id, true), journal.SetTodayHabitCheckedAsync(Day, habit, true));
        var updated = await journal.ReadDayAsync(Day);
        Assert.True(Assert.Single(updated.Tasks).Done);
        Assert.Equal(habit, Assert.Single(updated.CheckedHabits));
        Assert.Equal("已保存的备注", updated.Notes);
        Assert.Equal(71, updated.SelfFulfillment);
        Assert.Equal(updated.Revision, (await journal.SetTodayTaskDoneAsync(Day, task.Id, true)).Revision);
        today = Day.AddDays(1);
        await Assert.ThrowsAsync<JournalConflictException>(() => journal.SetTodayHabitCheckedAsync(Day, habit, false));
        Assert.Equal(habit, Assert.Single((await journal.ReadDayAsync(Day)).CheckedHabits));
    }

    [Fact]
    public async Task PresetSchedulesAndTemporaryChangesFollowTheSelectedDate()
    {
        var clock = new SqliteWorkClockStore(path);
        Assert.True((await clock.OpenAndMigrateAsync()).Succeeded);
        var friday = new DateOnly(2026, 12, 4);
        var saturday = friday.AddDays(1);
        var today = friday;
        var journal = new SqliteJournalStore(path, () => today);
        var presets = await journal.ReadHabitsAsync();
        var sleep = presets.Single(habit => habit.Name == "早睡");
        var reading = presets.Single(habit => habit.Name == "文献阅读");
        Assert.Equal(HabitFrequency.Daily, sleep.Frequency);
        Assert.Equal(HabitFrequency.Weekdays, reading.Frequency);
        var weekday = await journal.SaveDayAsync(DailyEntry.Empty(friday) with { SelfFulfillment = 80 });
        var weekend = await journal.SaveDayAsync(DailyEntry.Empty(saturday) with { SelfFulfillment = 80 });
        Assert.Contains(reading.Id, weekday.HabitTargets!.Value);
        Assert.DoesNotContain(reading.Id, weekend.HabitTargets!.Value);
        today = saturday;
        await Assert.ThrowsAsync<JournalConflictException>(() => journal.SetTodayHabitCheckedAsync(saturday, reading.Id, true));
        var beforeCancel = await journal.AddDayHabitAsync(saturday, reading.Name);
        Assert.Contains(reading.Id, beforeCancel.HabitTargets!.Value);
        var completed = await journal.SetTodayHabitCheckedAsync(saturday, reading.Id, true);
        Assert.Contains(reading.Id, completed.CheckedHabits);
        var cancelled = await journal.CancelDayHabitAsync(saturday, reading.Id);
        Assert.DoesNotContain(reading.Id, cancelled.HabitTargets!.Value);
        Assert.Contains(reading.Id, cancelled.CheckedHabits);
        Assert.DoesNotContain(reading.Id, Assert.Single((await journal.ReadCalendarAsync(new(saturday, saturday))).Days).CheckedHabits);
        var restored = await journal.AddDayHabitAsync(saturday, reading.Name);
        Assert.Contains(reading.Id, restored.HabitTargets!.Value);
        Assert.Contains(reading.Id, restored.CheckedHabits);

        var temporary = await journal.AddDayHabitAsync(saturday, "整理书架");
        var saved = (await journal.ReadHabitsAsync()).Single(habit => habit.Name == "整理书架");
        Assert.Equal(HabitFrequency.Once, saved.Frequency);
        Assert.Contains(saved.Id, temporary.HabitTargets!.Value);
        Assert.DoesNotContain(saved.Id, (await journal.ReadDayAsync(saturday.AddDays(1))).HabitsForDay(await journal.ReadHabitsAsync(), today));
        await journal.CancelDayHabitAsync(saturday, sleep.Id);
        await journal.SaveHabitAsync(reading with { Frequency = HabitFrequency.Daily });
        var home = await journal.ReadHomeAsync(saturday);
        Assert.DoesNotContain(sleep.Id, home.Today.HabitTargets!.Value);
        Assert.Contains(reading.Id, home.Today.HabitTargets.Value);
        Assert.Contains(saved.Id, home.Today.HabitTargets.Value);
        Assert.Equal(weekday.HabitTargets.Value, (await journal.ReadDayAsync(friday)).HabitTargets!.Value.AsEnumerable());
        today = saturday.AddDays(1);
        var scored = Assert.Single((await journal.ReadCalendarAsync(new(saturday, saturday))).Days);
        Assert.Equal(100m / home.Today.HabitTargets.Value.Length, scored.Assessment?.Habits);
        var historical = await journal.CancelDayHabitAsync(saturday, reading.Id);
        Assert.DoesNotContain(reading.Id, historical.HabitTargets!.Value);
        Assert.Contains(saved.Id, historical.HabitTargets.Value);
    }

    [Fact]
    public async Task V4MigrationKeepsHistoricalCheckmarksAndHabitTargets()
    {
        var clock = new SqliteWorkClockStore(path);
        Assert.True((await clock.OpenAndMigrateAsync()).Succeeded);
        var journal = new SqliteJournalStore(path);
        var reading = JournalHabit.Defaults.Single(habit => habit.Name == "文献阅读");
        var date = DateOnly.FromDateTime(DateTime.Today).AddDays(-7);
        Assert.True(await journal.ImportDayAsync(DailyEntry.Empty(date) with { CheckedHabits = [reading.Id], HabitTargets = [reading.Id] }));
        Execute("DROP TABLE daily_habit_overrides; ALTER TABLE habit_definitions DROP COLUMN frequency; PRAGMA user_version=4;");
        Assert.Equal(new MigrationReport(4, 8, true, null), await clock.OpenAndMigrateAsync());
        var entry = await journal.ReadDayAsync(date);
        Assert.Equal(reading.Id, Assert.Single(entry.CheckedHabits));
        Assert.Equal(reading.Id, Assert.Single(entry.HabitTargets!.Value));
        Assert.Equal(HabitFrequency.Weekdays, (await journal.ReadHabitsAsync()).Single(habit => habit.Id == reading.Id).Frequency);
    }

    [Fact]
    public async Task NestedSubtasksPersistCarryAcrossDaysAndTrackWithinTheRequestedRange()
    {
        var journal = await OpenJournal();
        var date = Day.AddDays(-1);
        var parentDone = new JournalItem(Guid.NewGuid(), "已完成父任务", Done: true);
        var orphanedChild = new JournalItem(Guid.NewGuid(), "昨日未完子任务", ParentId: parentDone.Id);
        var parent = new JournalItem(Guid.NewGuid(), "学习 D2L", Description: "聚焦深度学习基础");
        var chapter1 = new JournalItem(Guid.NewGuid(), "学习第一章", Done: true, ParentId: parent.Id);
        var chapter2 = new JournalItem(Guid.NewGuid(), "学习第二章", ParentId: parent.Id, Description: "推导线性代数");
        var exercise = new JournalItem(Guid.NewGuid(), "做习题", ParentId: chapter2.Id);
        await journal.SaveDayAsync(DailyEntry.Empty(date) with { Tasks = [parentDone, orphanedChild, parent, chapter1, chapter2, exercise] });

        var loadedDay = await journal.ReadDayAsync(date);
        Assert.Equal("聚焦深度学习基础", loadedDay.Tasks.Single(t => t.Id == parent.Id).Description);
        Assert.Equal(parent.Id, loadedDay.Tasks.Single(t => t.Id == chapter2.Id).ParentId);
        Assert.Equal("推导线性代数", loadedDay.Tasks.Single(t => t.Id == chapter2.Id).Description);
        Assert.Equal(chapter2.Id, loadedDay.Tasks.Single(t => t.Id == exercise.Id).ParentId);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            journal.SaveDayAsync(DailyEntry.Empty(date.AddDays(-1)) with { Tasks = [new(Guid.NewGuid(), "孤儿", ParentId: Guid.NewGuid())] }));

        var week = PeriodKey.For(PeriodKind.Week, date);
        var year = PeriodKey.For(PeriodKind.Year, date);
        var inheritedDay = Assert.Single(await journal.ReadDailyTasksAsync(week.Range()));
        Assert.Equal(chapter2.Id, inheritedDay.Items.Single(t => t.Id == exercise.Id).ParentId);
        Assert.Equal("推导线性代数", inheritedDay.Items.Single(t => t.Id == chapter2.Id).Description);
        Assert.Equal(0, (await journal.ReadPlanAsync(week)).Revision);

        var weekParent = new JournalItem(Guid.NewGuid(), "本周主线", Description: "周目标说明");
        var weekChild = new JournalItem(Guid.NewGuid(), "完成练习", Done: true, ParentId: weekParent.Id);
        await journal.SavePlanAsync(PeriodPlan.Empty(week) with { Goals = [weekParent, weekChild] });
        var loadedWeek = await journal.ReadPlanAsync(week);
        Assert.Equal(weekParent.Id, loadedWeek.Goals.Single(g => g.Id == weekChild.Id).ParentId);
        Assert.Equal("周目标说明", loadedWeek.Goals.Single(g => g.Id == weekParent.Id).Description);

        var month = PeriodKey.For(PeriodKind.Month, date);
        var inherited = await journal.ReadPlansAsync(month.ChildPeriods());
        var inheritedWeek = Assert.Single(inherited, plan => plan.Goals.Length > 0).Goals;
        Assert.All(await journal.ReadPlansAsync(year.ChildPeriods()), plan => Assert.Empty(plan.Goals));
        Assert.Equal(weekParent.Id, inheritedWeek.Single(g => g.Id == weekChild.Id).ParentId);
        Assert.True(inheritedWeek.Single(g => g.Id == weekChild.Id).Done);
        Assert.Equal(0, (await journal.ReadPlanAsync(year)).Revision);

        var carried = (await journal.CarryUnfinishedAsync(Day, 0)).Tasks;
        Assert.Equal(4, carried.Length);
        var carriedPromoted = carried.Single(t => t.CarriedFrom == orphanedChild.Id);
        Assert.Null(carriedPromoted.ParentId);
        var carriedParent = carried.Single(t => t.CarriedFrom == parent.Id);
        var carriedChapter2 = carried.Single(t => t.CarriedFrom == chapter2.Id);
        var carriedExercise = carried.Single(t => t.CarriedFrom == exercise.Id);
        Assert.Equal(carriedParent.Id, carriedChapter2.ParentId);
        Assert.Equal("聚焦深度学习基础", carriedParent.Description);
        Assert.Equal("推导线性代数", carriedChapter2.Description);
        Assert.Equal(carriedChapter2.Id, carriedExercise.ParentId);

        await journal.SetTodayTaskDoneAsync(Day, carriedExercise.Id, true);
        var home = await journal.ReadHomeAsync(Day);
        Assert.True(home.Today.Tasks.Single(t => t.Id == carriedExercise.Id).Done);
        Assert.Equal(carriedChapter2.Id, home.Today.Tasks.Single(t => t.Id == carriedExercise.Id).ParentId);

        await journal.SaveDayAsync(DailyEntry.Empty(Day.AddDays(7)) with { Tasks = [new(Guid.NewGuid(), "下周任务")] });
        var overview = await journal.ReadDailyTasksAsync(week.Range());
        Assert.Equal(2, overview.Length);
        Assert.Contains(overview, g => g.Period is null && g.Date == Day && g.Items.Any(i => i.Description == "聚焦深度学习基础"));

        await journal.SetItemDoneAsync(null, week, weekParent.Id, true);
        await journal.SetItemDoneAsync(date, null, chapter2.Id, true);
        var toggledWeek = (await journal.ReadPlanAsync(week)).Goals.Single(g => g.Id == weekParent.Id);
        Assert.True(toggledWeek.Done);
        Assert.Equal("周目标说明", toggledWeek.Description);
        var toggledDay = (await journal.ReadDayAsync(date)).Tasks.Single(t => t.Id == chapter2.Id);
        Assert.True(toggledDay.Done);
        Assert.Equal("推导线性代数", toggledDay.Description);

        var backup = await journal.ReadBackupAsync(2026);
        Assert.Contains(backup.DailyEntries.SelectMany(d => d.Tasks), t => t.ParentId == carriedChapter2.Id);
    }

    [Fact]
    public async Task ExistingV2SummaryBecomesNotesWithoutChangingOldScoresOrTheClock()
    {
        var journal = await OpenJournal();
        Execute("""
            INSERT INTO daily_entries(date,score,summary,notes,revision)
            VALUES('2026-12-02',60,'原来的一句话','原复盘',1);
            INSERT INTO period_plans(period_type,period_key,summary,notes,revision)
            VALUES('month','2026-12','旧月概括','月复盘',1);
            """);
        var clockRows = ClockRows();
        var oldDay = Day.AddDays(-1);
        var entry = await journal.ReadDayAsync(oldDay);
        Assert.Equal("原来的一句话\n\n原复盘", entry.Notes);
        Assert.Equal(60, entry.LegacyScore);
        Assert.Equal(60, (await journal.ReadHomeAsync(Day)).Yesterday!.Score);
        Assert.Null(entry.SelfFulfillment);
        var output = Path.Combine(Path.GetDirectoryName(path)!, "legacy-backup.json");
        await JournalExport.WriteAsync(journal, 2026, output);
        await journal.SaveDayAsync(entry with { SelfFulfillment = 80 });
        var revised = await journal.ReadDayAsync(oldDay);
        Assert.Equal(entry.Notes, revised.Notes);
        Assert.Equal(60, revised.LegacyScore);
        Assert.Equal(20, (await journal.ReadHomeAsync(Day)).Yesterday!.Score);
        var month = PeriodKey.For(PeriodKind.Month, Day);
        var plan = await journal.ReadPlanAsync(month);
        Assert.Equal("旧月概括\n\n月复盘", plan.Notes);
        await journal.SavePlanAsync(plan with { Goals = [new(Guid.NewGuid(), "目标")] });
        Execute("DROP TABLE journal_task_harvests; DROP TABLE archived_tasks; PRAGMA user_version=6;");
        Assert.Equal(new MigrationReport(6, 8, true, null), await new SqliteWorkClockStore(path).OpenAndMigrateAsync());
        Assert.Equal(plan.Notes, (await journal.ReadPlanAsync(month)).Notes);
        Assert.Equal(revised.Notes, (await journal.ReadDayAsync(oldDay)).Notes);
        Assert.Equal(clockRows, ClockRows());
        Assert.Equal(new MigrationReport(8, 8, true, null), await new SqliteWorkClockStore(path).OpenAndMigrateAsync());
    }

    [Fact]
    public async Task ImportsMarkdownOnceAndExportsTheYearWithoutEditingTheSource()
    {
        var journal = await OpenJournal();
        var source = Path.Combine(Path.GetDirectoryName(path)!, "vault");
        Directory.CreateDirectory(source);
        var dayFile = Path.Combine(source, "2026-12-03.md");
        const string raw = """
            ---
            Score: 1
            daynote: '核对结果'
            (🍭3) 早起: true
            (🍭8) 运动(自重训练/慢跑): true
            不背单词: false
            文献阅读: true
            ---
            ## 📍Task
            - [x] 完成一项
              - [ ] 细化子项
            - [ ] 明天继续
            # Review
            ## Gains
            记录了一项发现。
            """;
        await File.WriteAllTextAsync(dayFile, raw);
        await File.WriteAllTextAsync(Path.Combine(source, "2026-12-04.md"), "---\nScore: 10\n---\n");
        await File.WriteAllTextAsync(Path.Combine(source, "2026-12-05.md"), "  ");
        foreach (var file in new[] { "2026-W49.md", "2026-M12.md", "2026-Q04.md", "2026-Overview.md" })
            await File.WriteAllTextAsync(Path.Combine(source, file), "# Abstract\n计划摘要\n# 🎯核心目标\n- [x] 整理资料\n# Review\n复盘原文\n");
        var report = await ObsidianJournalImport.ImportAsync(journal, source);
        Assert.Equal(new JournalImportReport(5, 2, 0, 1), report);
        var imported = await journal.ReadDayAsync(Day);
        Assert.Equal(1, imported.LegacyScore);
        Assert.StartsWith("核对结果", imported.Notes);
        Assert.Contains("记录了一项发现", imported.Notes);
        Assert.True(imported.Tasks[0].Done);
        Assert.Equal("细化子项", imported.Tasks[1].Text);
        Assert.Equal(imported.Tasks[0].Id, imported.Tasks[1].ParentId);
        Assert.Equal("明天继续", imported.Tasks[2].Text);
        Assert.Null(imported.Tasks[2].ParentId);
        Assert.Equal(3, imported.CheckedHabits.Length);
        Assert.Contains(JournalHabit.Defaults[1].Id, imported.CheckedHabits);
        Assert.DoesNotContain(JournalHabit.Defaults[3].Id, imported.CheckedHabits);
        var extra = await journal.ReadDayAsync(Day.AddDays(1));
        Assert.Null(extra.LegacyScore);
        Assert.Contains("原评分 10", extra.Notes);
        foreach (var kind in Enum.GetValues<PeriodKind>())
        {
            var period = await journal.ReadPlanAsync(PeriodKey.For(kind, Day));
            Assert.StartsWith("计划摘要", period.Notes);
            Assert.True(Assert.Single(period.Goals).Done);
            Assert.Contains("复盘原文", period.Notes);
        }
        await journal.SaveDayAsync(imported with { Notes = "保留应用中编辑" });
        Assert.Equal(new JournalImportReport(0, 7, 0, 0), await ObsidianJournalImport.ImportAsync(journal, source));
        Assert.Equal("保留应用中编辑", (await journal.ReadDayAsync(Day)).Notes);
        Assert.Equal(raw, await File.ReadAllTextAsync(dayFile));
        var output = Path.Combine(Path.GetDirectoryName(path)!, "backup.json");
        await JournalExport.WriteAsync(journal, 2026, output);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(output));
        Assert.Equal(3, document.RootElement.GetProperty("Plans").GetArrayLength());
        Assert.Equal(2, document.RootElement.GetProperty("DailyEntries").GetArrayLength());
        Assert.Equal(5, document.RootElement.GetProperty("Habits").GetArrayLength());
    }

    [Fact]
    public async Task LegacyQuarterPlansArePreservedInSqliteAndIgnoredOnBackupAndSummary()
    {
        var journal = await OpenJournal();
        Execute("""
            INSERT INTO period_plans(period_type,period_key,summary,notes,revision)
            VALUES('quarter','2026-Q4','','旧季度复盘',1);
            INSERT INTO period_goals(period_type,period_key,goal_id,title,done,sort_order)
            VALUES('quarter','2026-Q4','11111111111111111111111111111111','季度旧目标',0,0);
            """);
        var year = new PeriodKey(PeriodKind.Year, 2026, 1);
        Assert.All(await journal.ReadPlansAsync(year.ChildPeriods()), plan => Assert.Empty(plan.Goals));
        var backup = await journal.ReadBackupAsync(2026);
        Assert.Empty(backup.Plans);
    }

    [LocalObsidianFact]
    public async Task RealObsidianVaultImportsIdempotentlyIntoAnIsolatedDatabase()
    {
        var source = Environment.GetEnvironmentVariable("SANDUP_OBSIDIAN_TEST_SOURCE")!;
        string[] Hashes() => Directory.EnumerateFiles(source, "*.md", SearchOption.AllDirectories)
            .Order(StringComparer.OrdinalIgnoreCase).Select(file => file + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))).ToArray();
        var before = Hashes();
        var journal = await OpenJournal();
        var first = await ObsidianJournalImport.ImportAsync(journal, source);
        var second = await ObsidianJournalImport.ImportAsync(journal, source);
        Assert.True(first.Imported > 0);
        Assert.Equal(0, first.Failed);
        Assert.Equal(new JournalImportReport(0, before.Length, 0, 0), second);
        Assert.Equal(before, Hashes());
        var backup = await journal.ReadBackupAsync(2026);
        Assert.Equal(3, backup.Plans.Select(plan => plan.Period.Kind).Distinct().Count());
        Assert.NotEmpty(backup.DailyEntries);
        var reportPath = Environment.GetEnvironmentVariable("SANDUP_OBSIDIAN_TEST_REPORT");
        if (!string.IsNullOrEmpty(reportPath))
            await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(new
            {
                SourceFiles = before.Length, First = first, Second = second, Daily = backup.DailyEntries.Length,
                Plans = backup.Plans.Length, SourceHashesUnchanged = true
            }));
    }

    private sealed class LocalObsidianFactAttribute : FactAttribute
    {
        public LocalObsidianFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SANDUP_OBSIDIAN_TEST_SOURCE")))
                Skip = "Requires the optional local Obsidian source.";
        }
    }

    private async Task<SqliteJournalStore> OpenJournal()
    {
        Assert.True((await new SqliteWorkClockStore(path).OpenAndMigrateAsync()).Succeeded);
        return new(path, () => Day);
    }

    private static AtomicWriteBatch ClockBatch(long revision)
    {
        var now = new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero);
        var id = Guid.NewGuid();
        var operation = Guid.NewGuid();
        var session = new SessionRecord(id, now, now.AddMinutes(1), "UTC", Day, "UTC", Day, 60_000, 30_000,
            20_000, false, 0, 0, 60_000, 0, SessionOutcome.Completed, EndReason.RestTargetReached,
            CheckInStatus.Reported, "旧备忘录", now);
        var slice = new TimeSlice(Guid.NewGuid(), id, 0, SliceKind.Work, WorkSubtype.Base, Day, "UTC",
            now, now.AddMinutes(1), 60_000, true);
        return new(operation, revision, [session], [slice], [new(id, [new(id, "walk", now)])],
            new("旧草稿", now), new(WorkClockApplication.Defaults() with { WorkDurationMs = 3_000_000 }, now, 1),
            null, new(operation, Guid.NewGuid(), id, revision + 1, "saved"));
    }

    private string[] ClockRows()
    {
        using var db = Connect();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT name,sql FROM sqlite_master WHERE name IN ('sessions','time_slices','session_activities','app_values') ORDER BY name;
            SELECT key,payload FROM app_values ORDER BY key;
            SELECT session_id,payload FROM sessions ORDER BY session_id;
            SELECT slice_id,payload FROM time_slices ORDER BY slice_id;
            SELECT activity_id,payload FROM session_activities ORDER BY session_id,activity_id;
            """;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        do { while (reader.Read()) rows.Add(reader.GetString(0) + "=" + reader.GetString(1)); } while (reader.NextResult());
        return rows.ToArray();
    }

    private SqliteConnection Connect()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private void Execute(string sql)
    {
        using var db = Connect();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose() => Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
}
