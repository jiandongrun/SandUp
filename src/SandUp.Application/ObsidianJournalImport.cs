using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SandUp.Domain;

namespace SandUp.Application;

public sealed record JournalImportReport(int Imported, int Skipped, int Failed, int UnsupportedScores);

public static class ObsidianJournalImport
{
    private static readonly Regex Heading = new(@"^\s*(#{1,6})\s+(.+?)\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex TaskLine = new(@"^(\s*)[-*+]\s+\[([ xX])\]\s*(.*)$", RegexOptions.CultureInvariant);
    private static readonly Regex LegacyPeriod = new(@"^(\d{4})-(?:([WwMm])(\d{1,2})|(Overview))$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static Task<JournalImportReport> ImportAsync(IJournalStore store, string source) => Task.Run(async () =>
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint,
            MatchCasing = MatchCasing.CaseInsensitive
        };
        var files = Directory.EnumerateFiles(Path.GetFullPath(source), "*.md", options).Order(StringComparer.OrdinalIgnoreCase);
        int imported = 0, skipped = 0, failed = 0, unsupported = 0;
        foreach (var file in files)
        {
            var stem = Path.GetFileNameWithoutExtension(file);
            var daily = DateOnly.TryParseExact(stem, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date);
            var period = default(PeriodKey);
            if (!daily && !TryPeriod(stem, out period)) { skipped++; continue; }
            try
            {
                var raw = await File.ReadAllLinesAsync(file).ConfigureAwait(false);
                if (raw.All(string.IsNullOrWhiteSpace)) { skipped++; continue; }
                var (yaml, body) = ParseDocument(raw);
                bool added;
                if (daily)
                {
                    var entry = ParseDay(date, yaml, body, out var unsupportedScore);
                    added = entry is not null && await store.ImportDayAsync(entry).ConfigureAwait(false);
                    if (added && unsupportedScore) unsupported++;
                }
                else
                {
                    var plan = ParsePlan(period, body);
                    added = plan is not null && await store.ImportPlanAsync(plan).ConfigureAwait(false);
                }
                if (added) imported++; else skipped++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                or InvalidOperationException or System.Data.Common.DbException)
            { failed++; }
        }
        return new JournalImportReport(imported, skipped, failed, unsupported);
    });

    private static DailyEntry? ParseDay(DateOnly date, Dictionary<string, string> yaml, string[] body, out bool unsupported)
    {
        var occupied = new HashSet<int>();
        var tasks = Checklist(body, Section(body, title => Has(title, "task", "今日任务") || title.Trim() == "任务"), occupied);
        var summary = Value(yaml, "daynote", "一句话总结", "summary");
        if (summary.Length == 0) summary = Summary(body, occupied);
        int? score = null;
        var originalScore = Value(yaml, "Score");
        unsupported = originalScore.Length > 0 && originalScore != "0" && !originalScore.Equals("null", StringComparison.OrdinalIgnoreCase)
            && originalScore != "~";
        if (int.TryParse(originalScore, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && JournalScore.Find(parsed) is not null)
        {
            score = parsed;
            unsupported = false;
        }
        var habits = ImmutableArray.CreateBuilder<Guid>();
        var otherHabits = new List<string>();
        foreach (var (key, value) in yaml)
        {
            if (!bool.TryParse(value, out var checkedIn) || !checkedIn) continue;
            var name = HabitName(key);
            var habit = JournalHabit.Defaults.FirstOrDefault(item => item.Name == name);
            if (habit is not null) habits.Add(habit.Id);
            else otherHabits.Add(key);
        }
        var notes = Notes(body, occupied);
        var metadata = new List<string>();
        if (unsupported) metadata.Add($"Obsidian 原评分 {originalScore}");
        if (otherHabits.Count > 0) metadata.Add("Obsidian 其他打卡 " + string.Join("、", otherHabits));
        if (metadata.Count > 0) notes = string.Join("\n", metadata) + (notes.Length == 0 ? "" : "\n\n" + notes);
        if (score is null && summary.Length == 0 && notes.Length == 0 && tasks.IsEmpty && habits.Count == 0) return null;
        return new(date, score, DailyEntry.CombineNotes(summary, notes), tasks, habits.Distinct().ToImmutableArray(),
            HabitTargets: JournalHabit.Defaults.Select(habit => habit.Id).ToImmutableArray());
    }

    private static PeriodPlan? ParsePlan(PeriodKey period, string[] body)
    {
        var occupied = new HashSet<int>();
        var section = Section(body, title => Has(title, "核心目标", "最高优先级", "最值得将时间", "主要目标", "goals"));
        var goals = Checklist(body, section, occupied);
        if (section is null) goals = Checklist(body, (0, body.Length), occupied);
        var summary = Summary(body, occupied);
        var notes = Notes(body, occupied);
        return goals.IsEmpty && summary.Length == 0 && notes.Length == 0 ? null : new(period, DailyEntry.CombineNotes(summary, notes), goals);
    }

    private static (Dictionary<string, string> Yaml, string[] Body) ParseDocument(string[] lines)
    {
        var yaml = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int start = 0;
        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            int end = Array.FindIndex(lines, 1, line => line.Trim() is "---" or "...");
            if (end >= 0)
            {
                for (var i = 1; i < end; i++)
                {
                    if (lines[i].Length == 0 || char.IsWhiteSpace(lines[i][0])) continue;
                    int colon = lines[i].IndexOf(':');
                    if (colon > 0) yaml[Unquote(lines[i][..colon])] = Unquote(Scalar(lines[i][(colon + 1)..]));
                }
                start = end + 1;
            }
        }
        var body = new List<string>();
        string? dataviewFence = null;
        foreach (var line in lines.Skip(start))
        {
            var text = line.TrimStart();
            if (dataviewFence is not null)
            {
                if (text.StartsWith(dataviewFence, StringComparison.Ordinal)) dataviewFence = null;
                continue;
            }
            if (text.StartsWith("```dataview", StringComparison.OrdinalIgnoreCase) || text.StartsWith("~~~dataview", StringComparison.OrdinalIgnoreCase))
            {
                dataviewFence = text[..3];
                continue;
            }
            if (text.StartsWith("`= ", StringComparison.Ordinal) && text.EndsWith('`')) continue;
            body.Add(line);
        }
        return (yaml, body.ToArray());
    }

    private static string Scalar(string text)
    {
        var value = text.Trim();
        int comment = value.IndexOf(" #", StringComparison.Ordinal);
        return comment >= 0 && value[0] is not ('\'' or '"') ? value[..comment].TrimEnd() : value;
    }

    private static string Unquote(string text)
    {
        text = text.Trim();
        if (text.Length < 2) return text;
        if (text[0] == '\'' && text[^1] == '\'') return text[1..^1].Replace("''", "'", StringComparison.Ordinal);
        if (text[0] == '"' && text[^1] == '"')
        {
            try { return JsonSerializer.Deserialize<string>(text) ?? ""; }
            catch (JsonException) { return text[1..^1]; }
        }
        return text;
    }

    private static string Value(Dictionary<string, string> yaml, params string[] keys) =>
        keys.Select(key => yaml.GetValueOrDefault(key)).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";

    private static string HabitName(string key)
    {
        int prefix = key.StartsWith('(') ? key.IndexOf(')') : -1;
        var name = prefix >= 0 ? key[(prefix + 1)..].Trim() : key;
        if (name.StartsWith("运动(", StringComparison.Ordinal) || name.StartsWith("运动（", StringComparison.Ordinal)) return "运动";
        return name == "论文" ? "文献阅读" : name;
    }

    private static ImmutableArray<JournalItem> Checklist(string[] body, (int Start, int End)? section, HashSet<int> occupied)
    {
        if (section is not { } range) return [];
        var list = ImmutableArray.CreateBuilder<JournalItem>();
        var stack = new List<(int Indent, Guid Id)>();
        for (int i = range.Start; i < range.End; i++)
        {
            var match = TaskLine.Match(body[i]);
            if (!match.Success) continue;
            var indent = LeadingIndent(match.Groups[1].Value);
            while (stack.Count > 0 && stack[^1].Indent >= indent)
                stack.RemoveAt(stack.Count - 1);
            var title = match.Groups[3].Value.Trim();
            if (title.Length > 0)
            {
                var id = Guid.NewGuid();
                Guid? parentId = stack.Count > 0 ? stack[^1].Id : null;
                list.Add(new(id, title, match.Groups[2].Value != " ", ParentId: parentId));
                stack.Add((indent, id));
            }
            occupied.Add(i);
        }
        return list.ToImmutable();
    }

    private static int LeadingIndent(string prefix)
    {
        int width = 0;
        foreach (char ch in prefix) width += ch == '\t' ? 4 : 1;
        return width;
    }

    private static string Summary(string[] body, HashSet<int> occupied)
    {
        if (Section(body, title => Has(title, "abstract", "一句话总结", "一句话概括", "summary")) is not { } range) return "";
        for (int i = range.Start; i < range.End; i++)
        {
            var line = body[i].Trim();
            if (!HasContent(line) || Heading.IsMatch(line) || line.StartsWith('|')) continue;
            occupied.Add(i);
            return line.TrimStart('>', '-', ' ');
        }
        return "";
    }

    private static string Notes(string[] body, HashSet<int> occupied)
    {
        var result = new List<string>();
        for (var i = 0; i < body.Length; i++)
        {
            if (occupied.Contains(i)) continue;
            var line = body[i];
            if (Heading.Match(line) is { Success: true } heading)
            {
                var end = EndOfSection(body, i + 1, heading.Groups[1].Length);
                if (Enumerable.Range(i + 1, end - i - 1).Any(index =>
                    !occupied.Contains(index) && HasContent(body[index]) && !Heading.IsMatch(body[index]))) result.Add(line);
            }
            else if (HasContent(line) || (string.IsNullOrWhiteSpace(line) && result.Count > 0 && result[^1].Length > 0))
                result.Add(line.TrimEnd());
        }
        return string.Join("\n", result).Trim();
    }

    private static bool HasContent(string line)
    {
        var text = line.Trim();
        if (text.Length == 0 || text is "-" or "*" or "+" or ">" or "---") return false;
        var task = TaskLine.Match(text);
        return !task.Success || !string.IsNullOrWhiteSpace(task.Groups[2].Value);
    }

    private static (int Start, int End)? Section(string[] body, Func<string, bool> match)
    {
        for (int i = 0; i < body.Length; i++)
            if (Heading.Match(body[i]) is { Success: true } heading && match(heading.Groups[2].Value))
                return (i + 1, EndOfSection(body, i + 1, heading.Groups[1].Length));
        return null;
    }

    private static int EndOfSection(string[] body, int start, int level)
    {
        for (int i = start; i < body.Length; i++)
            if (Heading.Match(body[i]) is { Success: true } heading && heading.Groups[1].Length <= level) return i;
        return body.Length;
    }

    private static bool Has(string text, params string[] variants) =>
        variants.Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));

    private static bool TryPeriod(string name, out PeriodKey period)
    {
        foreach (var kind in Enum.GetValues<PeriodKind>())
            if (PeriodKey.TryParse(kind, name, out period)) return true;
        period = default;
        var match = LegacyPeriod.Match(name);
        if (!match.Success) return false;
        var year = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        if (match.Groups[4].Success) period = new(PeriodKind.Year, year, 1);
        else
        {
            PeriodKind? kind = char.ToUpperInvariant(match.Groups[2].Value[0]) switch
            {
                'W' => PeriodKind.Week,
                'M' => PeriodKind.Month,
                _ => null
            };
            if (kind is not PeriodKind resolved) return false;
            period = new(resolved, year, int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture));
        }
        return period.IsValid;
    }
}
