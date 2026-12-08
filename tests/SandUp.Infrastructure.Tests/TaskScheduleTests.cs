using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using SandUp.Application;
using SandUp.Domain;
using SandUp.Infrastructure;

namespace SandUp.Infrastructure.Tests;

public sealed class TaskScheduleTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("SandUp-schedule-").FullName;
    private static readonly DateOnly Monday = new(2026, 12, 7);

    [Fact]
    public async Task RepeatRulesProjectDaysAndWeeksAndKeepPerOccurrenceState()
    {
        var now = Monday;
        var store = await OpenAsync("schedule.db", () => now);
        var work = new LibraryTask(Guid.NewGuid(), "读文献");
        var weekly = new LibraryTask(Guid.NewGuid(), "周复盘");
        var selected = new LibraryTask(Guid.NewGuid(), "整理");
        foreach (var task in new[] { work, weekly, selected }) await store.SaveLibraryTaskAsync(task, null, null);
        await store.SaveRepeatRuleAsync(new(work.Id, Monday, TaskRepeatKind.Weekdays));
        await store.SaveRepeatRuleAsync(new(weekly.Id, Monday, TaskRepeatKind.Weekly));
        await store.SaveRepeatRuleAsync(new(selected.Id, Monday, TaskRepeatKind.SelectedDays, 4 | 16));
        var initial = await store.ReadDayAsync(Monday);
        Assert.Equal(0, initial.Revision);
        var first = Assert.Single(initial.Tasks);
        Assert.Equal(work.Id, first.TaskId);
        Assert.True(first.Recurring);
        Assert.Equal(first.Id, Assert.Single((await store.ReadDayAsync(Monday)).Tasks).Id);
        Assert.Empty((await store.ReadDayAsync(Monday.AddDays(5))).Tasks);
        Assert.Equal(2, (await store.ReadDayAsync(Monday.AddDays(1))).Tasks.Length);
        var period = PeriodKey.For(PeriodKind.Week, Monday);
        Assert.Equal(weekly.Id, Assert.Single((await store.ReadPlanAsync(period)).Goals).TaskId);

        var checkedIn = await store.SetTodayTaskDoneAsync(Monday, first.Id, true);
        await store.SaveDayAsync(checkedIn with { SelfFulfillment = 80 });
        now = Monday.AddDays(1);
        var second = await store.ReadDayAsync(now);
        Assert.All(second.Tasks, item => Assert.False(item.Done));
        await store.SaveDayAsync(second with { Tasks = [.. second.Tasks.Where(item => item.TaskId != selected.Id)] });
        Assert.DoesNotContain((await store.ReadDayAsync(now)).Tasks, item => item.TaskId == selected.Id);
        Assert.Contains((await store.ReadDayAsync(Monday.AddDays(3))).Tasks, item => item.TaskId == selected.Id);
        Assert.Single((await store.CarryUnfinishedAsync(now, (await store.ReadDayAsync(now)).Revision)).Tasks);
        await store.SaveRepeatRuleAsync(new(work.Id, now, TaskRepeatKind.Paused));
        Assert.Empty((await store.ReadDayAsync(now)).Tasks);
        Assert.True(Assert.Single((await store.ReadDayAsync(Monday)).Tasks).Done);
        var score = Assert.Single((await store.ReadCalendarAsync(new(Monday, Monday))).Days).Assessment;
        Assert.Equal(70, score!.Total);
    }

    [Fact]
    public async Task V2TemplateAndScheduleExportRoundTripAndLegacyPresetsBecomeTasks()
    {
        var file = Path.Combine(directory, "template.json");
        await JournalTransfer.SaveTemplateAsync(file);
        var template = await JournalTransfer.ReadAsync(file);
        Assert.Equal(2, template.RepeatRules.Length);
        var source = await OpenAsync("source.db", () => Monday);
        Assert.True((await source.ImportTransferAsync(template)).Changed);
        Assert.False((await source.ImportTransferAsync(template)).Changed);
        var morning = await source.ReadDayAsync(Monday);
        Assert.Equal(2, morning.Tasks.Length);
        var repeated = Assert.Single(morning.Tasks.Where(task => task.Recurring));
        await source.SaveDayAsync(morning with { Tasks = [.. morning.Tasks.Where(task => task.Id != repeated.Id)] });
        await JournalTransfer.ExportAsync(source, JournalTransferModules.All, file);
        var target = await OpenAsync("target.db", () => Monday);
        var exported = await JournalTransfer.ReadAsync(file);
        Assert.True((await target.ImportTransferAsync(exported)).Changed);
        Assert.Single((await target.ReadDayAsync(Monday)).Tasks);
        Assert.Equal(repeated.TaskId, Assert.Single((await target.ReadDayAsync(Monday.AddDays(1))).Tasks).TaskId);
        Assert.Single((await target.ReadPlanAsync(PeriodKey.For(PeriodKind.Week, Monday))).Goals);
        await target.ActivateUnifiedTasksAsync();
        await target.ActivateUnifiedTasksAsync();
        Assert.Equal(5, (await target.ReadHomeAsync(Monday.AddDays(1))).Today.Tasks.Count(task =>
            JournalHabit.Defaults.Any(preset => preset.Id == task.TaskId)));
    }

    [Fact]
    public async Task ResetDateStartsMigratedRulesAndV1ImportAddsItsTasksToTheUnifiedAgenda()
    {
        const string name = "fresh-start.db";
        var yesterday = Monday.AddDays(-1);
        var store = await OpenAsync(name, () => yesterday);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, name), Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """INSERT INTO app_values VALUES ('task_history_start','"2026-12-07"')""";
            command.ExecuteNonQuery();
        }
        await store.ActivateUnifiedTasksAsync();
        Assert.Empty((await store.ReadDayAsync(yesterday)).Tasks);
        Assert.Equal(5, (await store.ReadDayAsync(Monday)).Tasks.Length);

        var file = Path.Combine(directory, "v1.json");
        await JournalTransfer.SaveTemplateAsync(file, legacy: true);
        var legacy = await JournalTransfer.ReadAsync(file);
        Assert.True((await store.ImportTransferAsync(legacy)).Changed);
        var day = await store.ReadDayAsync(Monday);
        Assert.Contains(day.Tasks, item => item.Text == "阅读 20 分钟" && item.Recurring);
        Assert.Contains(day.Tasks, item => item.Text == "归档本次阅读资料");
        Assert.False((await store.ImportTransferAsync(legacy)).Changed);
    }

    [Fact]
    public async Task ArchivePreservesArrangementsAndHarvestsAndTransfersBoth()
    {
        var store = await OpenAsync("harvests.db", () => Monday);
        var parent = new LibraryTask(Guid.NewGuid(), "阅读");
        var child = new LibraryTask(Guid.NewGuid(), "做摘录");
        await store.SaveLibraryTaskAsync(parent, null, null);
        await store.SaveLibraryTaskAsync(child, null, parent.Id);
        var library = await store.ReadTaskLibraryAsync();
        var previous = Monday.AddDays(-1);
        var harvest = new TaskHarvest(Guid.NewGuid(), parent.Id, parent.Name, "09:25 读完 3 章");
        await store.SaveDayAsync(DailyEntry.Empty(previous) with
        {
            Notes = "整体记录", Tasks = library.Schedule(parent.Id, null).Select(item => item with { Done = true }).ToImmutableArray(),
            Harvests = [harvest]
        });
        await store.SaveDayAsync(DailyEntry.Empty(Monday.AddDays(1)) with { Tasks = library.Schedule(parent.Id, null) });
        var week = PeriodKey.For(PeriodKind.Week, Monday);
        var weeklyHarvest = harvest with { Id = Guid.NewGuid(), Text = "完成一轮阅读" };
        await store.SavePlanAsync(PeriodPlan.Empty(week) with { Goals = library.Schedule(parent.Id, null), Harvests = [weeklyHarvest] });
        await store.SaveRepeatRuleAsync(new(parent.Id, Monday, TaskRepeatKind.Daily));

        await store.SetLibraryTaskArchivedAsync(parent.Id, true);
        library = await store.ReadTaskLibraryAsync();
        Assert.True(library.ById[parent.Id].Archived);
        Assert.False(library.ById[child.Id].Archived);
        Assert.Equal(3, library.UsesThrough(parent.Id, Monday).Sum(use => use.Count));
        Assert.Equal(2, library.HarvestsByTask[parent.Id].Count());
        Assert.Throws<ArgumentException>(() => library.Schedule(parent.Id, null));
        Assert.All((await store.ReadDayAsync(previous)).Tasks, item => Assert.True(item.Done));
        Assert.Equal(harvest, Assert.Single((await store.ReadDayAsync(previous)).Harvests));
        Assert.Equal(weeklyHarvest, Assert.Single((await store.ReadPlanAsync(week)).Harvests));

        await store.SetLibraryTaskArchivedAsync(parent.Id, true, includeDescendants: true);
        var file = Path.Combine(directory, "harvests.json");
        await JournalTransfer.ExportAsync(store, JournalTransferModules.Days | JournalTransferModules.Weeks, file);
        var data = await JournalTransfer.ReadAsync(file);
        var restored = await OpenAsync("restored-harvests.db", () => Monday);
        Assert.True((await restored.ImportTransferAsync(data)).Changed);
        Assert.False((await restored.ImportTransferAsync(data)).Changed);
        library = await restored.ReadTaskLibraryAsync();
        Assert.True(library.ById[parent.Id].Archived);
        Assert.True(library.ById[child.Id].Archived);
        Assert.Equal("整体记录", (await restored.ReadDayAsync(previous)).Notes);
        Assert.Equal(harvest, Assert.Single((await restored.ReadDayAsync(previous)).Harvests));

        await restored.SetLibraryTaskArchivedAsync(parent.Id, false);
        library = await restored.ReadTaskLibraryAsync();
        Assert.False(library.ById[parent.Id].Archived);
        Assert.Single(library.Schedule(parent.Id, null));
        await restored.SetLibraryTaskArchivedAsync(parent.Id, true);
        await restored.DeleteLibraryTaskAsync(parent.Id, confirmedPlacements: 3);
        var remainingDay = await restored.ReadDayAsync(previous);
        Assert.Equal(harvest with { TaskId = null }, Assert.Single(remainingDay.Harvests));
        Assert.True(Assert.Single(remainingDay.Tasks).Done);
        Assert.Equal(weeklyHarvest with { TaskId = null }, Assert.Single((await restored.ReadPlanAsync(week)).Harvests));
    }

    [Fact]
    public async Task DailyReviewWritesOnlyReviewAndDoesNotOverwriteNewerReview()
    {
        var store = await OpenAsync("home-review.db", () => Monday);
        var task = new LibraryTask(Guid.NewGuid(), "阅读");
        await store.SaveLibraryTaskAsync(task, null, null);
        await store.SaveRepeatRuleAsync(new(task.Id, Monday, TaskRepeatKind.Daily));
        var original = (await store.ReadHomeAsync(Monday)).Today;
        var reading = Assert.Single(original.Tasks);
        var harvest = new TaskHarvest(Guid.NewGuid(), task.Id, task.Name, "第一章");
        var noted = await store.SaveDayReviewAsync(original, "整体总结", [harvest], 85);
        Assert.True(Assert.Single(noted.Tasks).Recurring);
        Assert.Empty((await store.ReadTaskLibraryAsync()).UsesByTask[task.Id]);
        await store.SetTodayTaskDoneAsync(Monday, reading.Id, true);
        var newPlacement = new JournalItem(Guid.NewGuid(), "整理资料");
        var latest = await store.ReadDayAsync(Monday);
        await store.SaveDayAsync(latest with { Tasks = latest.Tasks.Add(newPlacement) });
        var revised = await store.SaveDayReviewAsync(noted, "更新总结", [harvest], 90);
        Assert.Contains(revised.Tasks, item => item.Id == reading.Id && item.Done);
        Assert.Contains(revised.Tasks, item => item.Id == newPlacement.Id);
        await Assert.ThrowsAsync<JournalConflictException>(() => store.SaveDayReviewAsync(noted, "过期草稿", [], 100));
        Assert.Equal("更新总结", (await store.ReadDayAsync(Monday)).Notes);
    }

    [Fact]
    public async Task StructuredHarvestFieldsSurviveMigrationExportAndRangeReads()
    {
        const string name = "structured-harvests.db";
        var store = await OpenAsync(name, () => Monday);
        var task = new LibraryTask(Guid.NewGuid(), "早起");
        await store.SaveLibraryTaskAsync(task, null, null);
        var recordId = Guid.NewGuid();
        const string notes = "手输 11:29 和 3.5";
        await store.SaveDayReviewAsync(DailyEntry.Empty(Monday), notes, [new(recordId, task.Id, task.Name, "旧稿 07:45")], null);
        var filePath = Path.Combine(directory, name);
        using (var connection = new SqliteConnection($"Data Source={filePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE journal_harvest_fields; ALTER TABLE journal_task_harvests DROP COLUMN note_offset; PRAGMA user_version=7;";
            command.ExecuteNonQuery();
        }
        var migration = await new SqliteWorkClockStore(filePath).OpenAndMigrateAsync();
        Assert.Equal(new MigrationReport(7, 8, true, null), migration);
        var previous = await store.ReadDayAsync(Monday);
        Assert.Equal(notes, previous.Notes);
        Assert.Empty(await store.ReadHarvestFieldsAsync(new(Monday, Monday)));
        Assert.Empty(Assert.Single(previous.Harvests).Fields);

        var record = previous.Harvests.Single() with
        {
            Text = "07:45 手输 07:45",
            Fields = [new(0, Time: new(7, 45))],
            NoteOffset = notes.Length + "，记 3.5".Length
        };
        var overall = new HarvestField(notes.Length + "，记 ".Length, Number: 3.5m);
        var saved = await store.SaveDayReviewAsync(previous, notes + "，记 3.5", [record], 90, [overall]);
        Assert.Equal(record, Assert.Single(saved.Harvests));
        Assert.Equal(overall, Assert.Single(saved.NoteFields));
        var week = PeriodKey.For(PeriodKind.Week, Monday);
        await store.SavePlanAsync(PeriodPlan.Empty(week) with { Notes = "12:15", NoteFields = [new(0, Time: new(12, 15))] });

        var fields = await store.ReadHarvestFieldsAsync(new(Monday, Monday));
        Assert.Equal(3, fields.Length);
        Assert.Contains(fields, entry => entry.HarvestId == recordId && entry.TaskId == task.Id && entry.Field.Time == new TimeOnly(7, 45));
        Assert.Contains(fields, entry => entry.Period == week && entry.Field.Time == new TimeOnly(12, 15));
        Assert.Contains(fields, entry => entry.HarvestId is null && entry.Field.Number == 3.5m);
        Assert.Single(await store.ReadHarvestFieldsAsync(new(Monday.AddDays(1), Monday.AddDays(1))));

        var export = Path.Combine(directory, "structured-harvests.json");
        await JournalTransfer.ExportAsync(store, JournalTransferModules.Days | JournalTransferModules.Weeks, export);
        var imported = await JournalTransfer.ReadAsync(export);
        var target = await OpenAsync("imported-harvests.db", () => Monday);
        Assert.True((await target.ImportTransferAsync(imported)).Changed);
        Assert.False((await target.ImportTransferAsync(imported)).Changed);
        Assert.Equal(fields.AsEnumerable(), await target.ReadHarvestFieldsAsync(new(Monday, Monday)));
        Assert.Equal(record, Assert.Single((await target.ReadDayAsync(Monday)).Harvests));
    }

    private async Task<SqliteJournalStore> OpenAsync(string name, Func<DateOnly> today)
    {
        var file = Path.Combine(directory, name);
        Assert.True((await new SqliteWorkClockStore(file).OpenAndMigrateAsync()).Succeeded);
        return new(file, today, unifiedTasks: true);
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
