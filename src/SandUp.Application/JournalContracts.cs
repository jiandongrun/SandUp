using System.Collections.Immutable;
using SandUp.Domain;

namespace SandUp.Application;

public sealed record JournalDay(DateOnly Date, int? LegacyScore, DailyAssessment? Assessment, long WorkMs,
    int CompletedRounds, ImmutableArray<Guid> CheckedHabits, bool HasPlan = false)
{
    public int? Score => Assessment?.Total ?? LegacyScore;
}

public sealed record JournalCalendar(ImmutableArray<JournalDay> Days, ImmutableArray<JournalHabit> Habits);

public sealed record JournalHome(DailyEntry Today, ImmutableArray<JournalHabit> Habits, JournalDay? Yesterday)
{
    public JournalDay? Assessment { get; init; }
    public TaskLibrary Library { get; init; } = TaskLibrary.Empty;
    public PeriodPlan Week { get; init; } = PeriodPlan.Empty(PeriodKey.For(PeriodKind.Week, Today.Date));
}

public sealed record ManagedTaskGroup(DateOnly Date, PeriodKey? Period, ImmutableArray<JournalItem> Items);

public sealed record JournalBackup(int Year, ImmutableArray<DailyEntry> DailyEntries, ImmutableArray<JournalHabit> Habits,
    ImmutableArray<PeriodPlan> Plans, ImmutableArray<JournalDay> ScoredDays,
    ImmutableArray<LibraryTask> LibraryTasks, ImmutableArray<TaskLink> TaskLinks);

public sealed class JournalConflictException() : InvalidOperationException("这条记录已有更新，请重新读取后再保存。");

public interface IJournalStore
{
    Task<TaskRepeatRule?> ReadRepeatRuleAsync(Guid taskId);
    Task SaveRepeatRuleAsync(TaskRepeatRule rule);
    Task<TaskLibrary> ReadTaskLibraryAsync();
    Task SaveLibraryTaskAsync(LibraryTask task, LibraryTask? original, Guid? parentId);
    Task SetLibraryTaskArchivedAsync(Guid task, bool archived, bool includeDescendants = false);
    Task DeleteLibraryTaskAsync(Guid task, int confirmedPlacements = 0);
    Task LinkLibraryTaskAsync(Guid parentId, Guid childId);
    Task AssignArrangedTaskParentAsync(Guid parentId, Guid childId, Guid occurrenceId, DateOnly? date, PeriodKey? period);
    Task UnlinkLibraryTaskAsync(Guid parentId, Guid childId);
    Task<DailyEntry> ReadDayAsync(DateOnly date);
    Task<DailyEntry> SaveDayAsync(DailyEntry day);
    Task<DailyEntry> SaveDayReviewAsync(DailyEntry original, string notes, ImmutableArray<TaskHarvest> harvests,
        int? selfFulfillment, ImmutableArray<HarvestField> noteFields = default);
    Task<ImmutableArray<HarvestFieldEntry>> ReadHarvestFieldsAsync(JournalDateRange range);
    Task<DailyEntry> CarryUnfinishedAsync(DateOnly target, long expectedRevision);
    Task<ImmutableArray<JournalHabit>> ReadHabitsAsync();
    Task SaveHabitAsync(JournalHabit habit);
    Task<DailyEntry> AddDayHabitAsync(DateOnly date, string name);
    Task<DailyEntry> CancelDayHabitAsync(DateOnly date, Guid habitId);
    Task<JournalCalendar> ReadCalendarAsync(JournalDateRange range);
    Task<JournalHome> ReadHomeAsync(DateOnly date, DateOnly? asOf = null);
    Task<ImmutableArray<ManagedTaskGroup>> ReadDailyTasksAsync(JournalDateRange range);
    Task SetItemDoneAsync(DateOnly? date, PeriodKey? period, Guid itemId, bool done);
    Task<DailyEntry> SetTodayTaskDoneAsync(DateOnly date, Guid taskId, bool done);
    Task<DailyEntry> SetTodayHabitCheckedAsync(DateOnly date, Guid habitId, bool isChecked);
    Task<PeriodPlan> ReadPlanAsync(PeriodKey period);
    Task<ImmutableArray<PeriodPlan>> ReadPlansAsync(ImmutableArray<PeriodKey> periods);
    Task<PeriodPlan> SavePlanAsync(PeriodPlan plan);
    Task<JournalBackup> ReadBackupAsync(int year);
    Task<JournalTransferData> ReadTransferAsync(JournalTransferModules modules);
    Task<JournalTransferResult> ImportTransferAsync(JournalTransferData data);
    Task<bool> ImportDayAsync(DailyEntry day);
    Task<bool> ImportPlanAsync(PeriodPlan plan);
}
