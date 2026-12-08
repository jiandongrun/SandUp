using System.Text.Json;
using SandUp.Application;
using SandUp.Domain;
using SandUp.Infrastructure;

namespace SandUp.Infrastructure.Tests;

public sealed class JournalTransferTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("SandUp-transfer-").FullName;
    private static readonly DateOnly Today = new(2026, 12, 8);
    private static readonly DateOnly SampleDay = new(2026, 12, 7);

    [Fact]
    public async Task TemplateAndFullExportAreImportableWithAllTaskPageModules()
    {
        var template = Path.Combine(directory, "template.json");
        await JournalTransfer.SaveTemplateAsync(template, legacy: true);
        var data = await JournalTransfer.ReadAsync(template);
        var source = await OpenAsync("source.db");
        Assert.Equal(new JournalTransferResult(2, 1, 2, 1, 3), await source.ImportTransferAsync(data));
        Assert.False((await source.ImportTransferAsync(data)).Changed);
        var day = await source.ReadDayAsync(SampleDay);
        Assert.Equal(day.Tasks[0].Id, day.Tasks[1].ParentId);
        var once = Assert.Single(data.Habits, habit => habit.Frequency == HabitFrequency.Once);
        Assert.Contains(once.Id, day.HabitTargets!.Value);
        await source.SaveDayAsync(day with { Notes = "笔记\n第二行", SelfFulfillment = 87, LegacyScore = 60, CheckedHabits = [once.Id] });
        await source.SaveHabitAsync(JournalHabit.Defaults[0] with { Name = "调整后的早起", Status = HabitStatus.Inactive });
        await source.CarryUnfinishedAsync(Today, expectedRevision: 0);
        var carried = (await source.ReadDayAsync(Today)).Tasks;
        var unused = new LibraryTask(Guid.NewGuid(), "只在库里");
        await source.SaveLibraryTaskAsync(unused, null, null);
        var nextYear = new PeriodKey(PeriodKind.Year, 2027, 1);
        await source.SavePlanAsync(PeriodPlan.Empty(nextYear) with { Notes = "下一年复盘" });

        var file = Path.Combine(directory, "export.json");
        await JournalTransfer.ExportAsync(source, JournalTransferModules.All, file);
        var exported = await JournalTransfer.ReadAsync(file);
        var target = await OpenAsync("target.db");
        Assert.True((await target.ImportTransferAsync(exported)).Changed);
        Assert.False((await target.ImportTransferAsync(exported)).Changed);
        var imported = await target.ReadDayAsync(SampleDay);
        Assert.Equal("笔记\n第二行", imported.Notes);
        Assert.Equal(87, imported.SelfFulfillment);
        Assert.Equal(60, imported.LegacyScore);
        Assert.Contains(once.Id, imported.CheckedHabits);
        Assert.Equal(carried.Select(item => (item.Id, item.CarriedFrom, item.ParentId)),
            (await target.ReadDayAsync(Today)).Tasks.Select(item => (item.Id, item.CarriedFrom, item.ParentId)));
        Assert.Equal("下一年复盘", (await target.ReadPlanAsync(nextYear)).Notes);
        Assert.Contains(unused, (await target.ReadTaskLibraryAsync()).Tasks);
        Assert.Single((await target.ReadTaskLibraryAsync()).Links);
        Assert.Contains(await target.ReadHabitsAsync(), habit => habit.Name == "调整后的早起" && habit.Status == HabitStatus.Inactive);

        await JournalTransfer.ExportAsync(source, JournalTransferModules.Weeks, file);
        using var selected = JsonDocument.Parse(await File.ReadAllTextAsync(file));
        Assert.True(selected.RootElement.TryGetProperty("weeklyPlans", out _));
        Assert.False(selected.RootElement.TryGetProperty("dailyEntries", out _));
        Assert.False(selected.RootElement.TryGetProperty("habits", out _));
        var weekOnly = await JournalTransfer.ReadAsync(file);
        Assert.Single(weekOnly.Tasks);
        Assert.Empty(weekOnly.Links);
        Assert.Single(weekOnly.Plans);
        Assert.Equal(PeriodKind.Week, weekOnly.Plans[0].Period.Kind);
    }

    [Fact]
    public async Task MergingReusesLocalBranchesAndKeepsLocalCompletionAndNotes()
    {
        var store = await OpenAsync("merge.db");
        var localTask = new LibraryTask(Guid.NewGuid(), "已有任务", "原描述");
        await store.SaveLibraryTaskAsync(localTask, null, null);
        var local = new JournalItem(Guid.NewGuid(), localTask.Name, Done: true, Description: localTask.Description, LibraryId: localTask.Id);
        await store.SaveDayAsync(DailyEntry.Empty(SampleDay) with { Tasks = [local], Notes = "本地备注", SelfFulfillment = 58 });
        var remoteTask = localTask with { Id = Guid.NewGuid(), Name = " 已有任务 " };
        var child = new LibraryTask(Guid.NewGuid(), "新子任务");
        var parentPlacement = Guid.NewGuid();
        var childPlacement = Guid.NewGuid();
        var imported = new JournalTransferData([remoteTask, child], [new(remoteTask.Id, child.Id)], [],
        [
            DailyEntry.Empty(SampleDay) with
            {
                Notes = "文件备注", SelfFulfillment = 90,
                Tasks =
                [
                    new(childPlacement, child.Name, ParentId: parentPlacement, LibraryId: child.Id),
                    new(parentPlacement, remoteTask.Name, LibraryId: remoteTask.Id)
                ]
            },
            DailyEntry.Empty(Today) with
            {
                Tasks = [new(Guid.NewGuid(), remoteTask.Name, CarriedFrom: parentPlacement, LibraryId: remoteTask.Id)]
            }
        ], []);
        Assert.Equal(new JournalTransferResult(1, 1, 0, 2, 0), await store.ImportTransferAsync(imported));
        Assert.False((await store.ImportTransferAsync(imported)).Changed);
        var day = await store.ReadDayAsync(SampleDay);
        Assert.Equal("本地备注", day.Notes);
        Assert.Equal(58, day.SelfFulfillment);
        Assert.Equal(2, day.Tasks.Length);
        Assert.Equal(local, day.Tasks[0]);
        Assert.Equal(local.Id, day.Tasks[1].ParentId);
        Assert.Equal(local.Id, Assert.Single((await store.ReadDayAsync(Today)).Tasks).CarriedFrom);
    }

    [Fact]
    public async Task ConflictingReferenceRollsBackEarlierWritesAndInvalidJsonIsRejected()
    {
        var store = await OpenAsync("rollback.db");
        var parent = new LibraryTask(Guid.NewGuid(), "父任务");
        var child = new LibraryTask(Guid.NewGuid(), "子任务");
        var extra = new LibraryTask(Guid.NewGuid(), "待回滚任务");
        await store.SaveLibraryTaskAsync(parent, null, null);
        await store.SaveLibraryTaskAsync(child, null, parent.Id);
        var data = new JournalTransferData([parent, child, extra], [new(extra.Id, parent.Id), new(child.Id, parent.Id)], [], [], []);
        await Assert.ThrowsAsync<ArgumentException>(() => store.ImportTransferAsync(data));
        var library = await store.ReadTaskLibraryAsync();
        Assert.DoesNotContain(extra, library.Tasks);
        Assert.Equal(new TaskLink(parent.Id, child.Id), Assert.Single(library.Links));

        var file = Path.Combine(directory, "invalid.json");
        await File.WriteAllTextAsync(file, """
            {"format":"sandup-task-page","version":1,"weeklyPlans":[{"period":"2026-W99"}]}
            """);
        await Assert.ThrowsAsync<ArgumentException>(() => JournalTransfer.ReadAsync(file));
        await File.WriteAllTextAsync(file, """
            {"format":"sandup-task-page","version":1,"dailyEntries":[{"date":"2026-12-07","tasks":[{"id":"d6f9cc21-6403-4370-ab51-26ce36bbd051","taskId":"d6f9cc21-6403-4370-ab51-26ce36bbd052"}]}]}
            """);
        await Assert.ThrowsAsync<ArgumentException>(() => JournalTransfer.ReadAsync(file));
    }

    private async Task<SqliteJournalStore> OpenAsync(string name)
    {
        var path = Path.Combine(directory, name);
        Assert.True((await new SqliteWorkClockStore(path).OpenAndMigrateAsync()).Succeeded);
        return new(path, () => Today);
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
