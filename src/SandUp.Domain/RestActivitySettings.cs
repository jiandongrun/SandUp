using System.Globalization;
using System.Text.Json.Serialization;

namespace SandUp.Domain;

public readonly record struct ActivityRecovery(double Eyes, double Shoulders, double Back, double Abdomen, double Legs, double Pelvic)
{
    public double For(BodyPart part) => part switch
    {
        BodyPart.Eyes => Eyes, BodyPart.Shoulders => Shoulders, BodyPart.Back => Back,
        BodyPart.Abdomen => Abdomen, BodyPart.Legs => Legs, BodyPart.Pelvic => Pelvic,
        _ => throw new ArgumentOutOfRangeException(nameof(part))
    };

    [JsonIgnore]
    public bool IsValid => IsValidValue(Eyes) && IsValidValue(Shoulders) && IsValidValue(Back) &&
        IsValidValue(Abdomen) && IsValidValue(Legs) && IsValidValue(Pelvic);

    private static bool IsValidValue(double value) => value is >= 0 and <= 100;

    public static ActivityRecovery DefaultFor(string id) => id switch
    {
        "walk" => new(0, 0, 6, 3, 12, 4),
        "look_away" => new(12, 0, 0, 0, 0, 0),
        "relax_shoulders_hands" => new(0, 12, 0, 0, 0, 0),
        _ => default
    };
}

public sealed record RestActivityOption(string Name, ActivityRecovery Recovery)
{
    public const int MaxNameLength = 40;
    [JsonIgnore] public bool IsValid => HasText(Name, MaxNameLength) && Recovery.IsValid;

    public static bool HasText(string? text, int maxLength) =>
        !string.IsNullOrWhiteSpace(text) && new StringInfo(text.Trim()).LengthInTextElements <= maxLength;
}

public sealed record CustomRestActivity(Guid Id, RestActivityOption Option)
{
    private const string IdPrefix = "custom:";

    [JsonIgnore] public string ActivityId => IdPrefix + Id.ToString("N");
    [JsonIgnore] public bool IsValid => Id != Guid.Empty && Option is { IsValid: true };

    public static bool IsCustomId(string? id) => id is not null && id.StartsWith(IdPrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(id.AsSpan(IdPrefix.Length), "N", out var value) && value != Guid.Empty;
}

public sealed record RestActivitySettings(RestActivityOption Walk, RestActivityOption LookAway, RestActivityOption RelaxShouldersHands)
{
    public static RestActivitySettings Default { get; } = new(
        new("起身走动", ActivityRecovery.DefaultFor("walk")),
        new("看向远处", ActivityRecovery.DefaultFor("look_away")),
        new("放松肩手", ActivityRecovery.DefaultFor("relax_shoulders_hands")));

    public IReadOnlyList<CustomRestActivity> CustomActivities { get; init; } = [];

    [JsonIgnore]
    public bool IsValid => Walk is { IsValid: true } && LookAway is { IsValid: true } && RelaxShouldersHands is { IsValid: true } &&
        CustomActivities is not null && CustomActivities.All(activity => activity is { IsValid: true }) &&
        CustomActivities.Select(activity => activity.Id).Distinct().Count() == CustomActivities.Count;

    public RestActivitySettings CopyWithPresetNames() => this with
    {
        Walk = Walk with { Name = Default.Walk.Name },
        LookAway = LookAway with { Name = Default.LookAway.Name },
        RelaxShouldersHands = RelaxShouldersHands with { Name = Default.RelaxShouldersHands.Name },
        CustomActivities = Array.AsReadOnly(CustomActivities.ToArray())
    };

    public RestActivityOption? For(string id) => id switch
    {
        "walk" => Walk, "look_away" => LookAway, "relax_shoulders_hands" => RelaxShouldersHands, _ => null
    };
}
