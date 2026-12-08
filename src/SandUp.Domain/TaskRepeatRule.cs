namespace SandUp.Domain;

public enum TaskRepeatKind { Paused, Daily, Weekdays, SelectedDays, Weekly }

public sealed record TaskRepeatRule(Guid TaskId, [property: System.Text.Json.Serialization.JsonRequired] DateOnly Start,
    [property: System.Text.Json.Serialization.JsonRequired] TaskRepeatKind Kind, int Days = 0)
{
    public bool AppliesTo(DateOnly date) => date >= Start && Kind switch
    {
        TaskRepeatKind.Daily => true,
        TaskRepeatKind.Weekdays => date.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday,
        TaskRepeatKind.SelectedDays => (Days & (1 << (int)date.DayOfWeek)) != 0,
        _ => false
    };

    public void Validate()
    {
        if (TaskId == Guid.Empty || !Enum.IsDefined(Kind) || Days is < 0 or > 127 ||
            (Kind == TaskRepeatKind.SelectedDays) != (Days != 0))
            throw new ArgumentException("请选择有效的重复安排。");
    }
}
