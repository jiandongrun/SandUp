using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace SandUp.Domain;

public sealed record HarvestField(int Offset, TimeOnly? Time = null, decimal? Number = null)
{
    [JsonIgnore]
    public string DisplayText => Time?.ToString("HH:mm", CultureInfo.InvariantCulture)
        ?? Number?.ToString(CultureInfo.InvariantCulture) ?? "";

    public static void Validate(string text, ImmutableArray<HarvestField> fields)
    {
        if (fields.IsDefaultOrEmpty) return;
        int nextOffset = 0;
        foreach (var field in fields)
        {
            if (field is null || field.Time.HasValue == field.Number.HasValue ||
                field.Time is TimeOnly time && time.Ticks % TimeSpan.TicksPerMinute != 0)
                throw new ArgumentException("收获记录的时间或数字无效。");
            string display = field.DisplayText;
            if (field.Offset < nextOffset || field.Offset > text.Length - display.Length ||
                !text.AsSpan(field.Offset, display.Length).SequenceEqual(display.AsSpan()))
                throw new ArgumentException("收获字段的位置与正文不符。");
            nextOffset = field.Offset + display.Length;
        }
    }
}

public sealed record HarvestFieldEntry(DateOnly Date, PeriodKey? Period, Guid? HarvestId, Guid? TaskId, HarvestField Field);
