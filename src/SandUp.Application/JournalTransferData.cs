using System.Collections.Immutable;
using SandUp.Domain;

namespace SandUp.Application;

[Flags]
public enum JournalTransferModules
{
    Tasks = 1,
    Habits = 2,
    Days = 4,
    Weeks = 8,
    Months = 16,
    Years = 32,
    All = Tasks | Habits | Days | Weeks | Months | Years
}

public sealed record JournalTransferData(ImmutableArray<LibraryTask> Tasks, ImmutableArray<TaskLink> Links,
    ImmutableArray<JournalHabit> Habits, ImmutableArray<DailyEntry> Days, ImmutableArray<PeriodPlan> Plans,
    ImmutableArray<TaskRepeatRule> RepeatRules = default, ImmutableArray<TaskRepeatSkip> RepeatSkips = default);

public sealed record TaskRepeatSkip(Guid TaskId, string PeriodType, string Period);

public sealed record JournalTransferResult(int Tasks, int Links, int Habits, int Days, int Plans)
{
    public int ScheduleChanges { get; init; }
    public bool Changed => Tasks + Links + Habits + Days + Plans + ScheduleChanges > 0;
}
