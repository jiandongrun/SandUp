using SandUp.Domain;
using System.Text.Json.Serialization;

namespace SandUp.Application;
// Each variant has exactly the payload described by the command table.
public abstract record WorkClockCommand;
public sealed record StartSession : WorkClockCommand;
public sealed record PauseSession : WorkClockCommand;
public sealed record ResumeSession : WorkClockCommand;
public sealed record BreakNow(string? Memo = null) : WorkClockCommand;
public sealed record SetRestMemoEditing(bool Editing) : WorkClockCommand;
internal sealed record BeginBreakMemo : WorkClockCommand;
internal sealed record CompleteBreakMemo(string Memo) : WorkClockCommand;
public sealed record DelayBreak(int Minutes) : WorkClockCommand;
public sealed record EmergencyExit(Guid SessionId, Guid? OverlayBatchId) : WorkClockCommand;
public sealed record EndPausedSession : WorkClockCommand;
public sealed record ResetPlanProgress : WorkClockCommand;
public sealed record SaveResumeNote(string Text) : WorkClockCommand;
public sealed record SelectPrompt(string PromptId) : WorkClockCommand;
public sealed record SubmitCheckInAndContinue(Guid SessionId, IReadOnlyList<string> ActivityIds, OtherActivityDetails? OtherActivity = null) : WorkClockCommand;
public sealed record SaveCheckInAndStay(Guid SessionId, IReadOnlyList<string> ActivityIds, OtherActivityDetails? OtherActivity = null) : WorkClockCommand;
public sealed record DismissCheckIn(Guid SessionId) : WorkClockCommand;
public sealed record UpdateHistoricalCheckIn(Guid SessionId, IReadOnlyList<string> ActivityIds, OtherActivityDetails? OtherActivity = null) : WorkClockCommand;
public sealed record UpdateSettings(int WorkMinutes, int RestMinutes, ReminderRates? Rates = null) : WorkClockCommand
{
    public CyclePlan? CyclePlan { get; init; }
    public CycleArrangement? Arrangement { get; init; }
    public RestActivitySettings? RestActivities { get; init; }
    public IReadOnlyList<Guid>? KnownCustomActivityIds { get; init; }
}
public sealed record ClearHistory(ClearHistoryRequest Request) : WorkClockCommand;
public sealed record OtherActivityDetails(string Description, ActivityRecovery Recovery)
{
    public const int MaxDescriptionLength = 200;
    public bool SaveToCatalog { get; init; }
    public bool IsValid => RestActivityOption.HasText(Description, SaveToCatalog ? RestActivityOption.MaxNameLength : MaxDescriptionLength)
        && Recovery.IsValid;
}
public sealed record ActivityReport(Guid SessionId, string ActivityId, DateTimeOffset ReportedAtUtc)
{
    public string? DisplayName { get; init; }
    public ActivityRecovery? Recovery { get; init; }
    [JsonIgnore] public string Name => DisplayName ?? RestActivitySettings.Default.For(ActivityId)?.Name ?? "其他活动";
    [JsonIgnore] public ActivityRecovery AppliedRecovery => Recovery ?? ActivityRecovery.DefaultFor(ActivityId);
}
