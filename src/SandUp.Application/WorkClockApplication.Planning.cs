using SandUp.Domain;

namespace SandUp.Application;

public sealed partial class WorkClockApplication
{
    private static SettingsSnapshot CopySettings(SettingsSnapshot source) => source with
    {
        DelayOptionsMs = Array.AsReadOnly(source.DelayOptionsMs.ToArray()),
        CyclePlan = source.CyclePlan?.Copy(), Arrangement = source.Arrangement?.Copy(),
        RestActivities = source.RestActivities?.CopyWithPresetNames()
    };

    private static bool SamePlan(CyclePlan? a, CyclePlan? b) => a is null ? b is null : a.SameAs(b);

    private bool CanResetPlan() => _state.Phase == SessionPhase.Paused ||
        _state.Phase == SessionPhase.Idle && _settings.CyclePlan is not null && _cycleCompletedRounds != 0;

    private void ConfigureActivities()
    {
        if (_settings.RestActivities is not { } settings)
        {
            _activities = _defaultActivities;
            return;
        }
        var configured = _defaultActivities.Select(activity =>
            settings.For(activity.ActivityId) is { } option
                ? activity with { Recovery = option.Recovery }
                : activity).ToList();
        var otherIndex = configured.FindIndex(activity => activity.ActivityId == "other");
        configured.InsertRange(otherIndex < 0 ? configured.Count : otherIndex,
            settings.CustomActivities.Select(activity => new ActivityDefinition(activity.ActivityId, activity.Option.Name.Trim(), null, null, null)
            {
                Recovery = activity.Option.Recovery
            }));
        _activities = configured.AsReadOnly();
    }

    private void UpgradeWorkMerging()
    {
        if (_settings.CyclePlan is not { Blocks: not null, MergeAdjacentRests: true, MergeAdjacentWork: null } legacy) return;
        // The old lap may have already played its opening rest at the seam. A newly merged
        // opening work block must still play at the start of the first lap under the new rules.
        var openingRestAlreadyPlayed = _cycleCompletedRounds != 0;
        var plan = legacy with { MergeAdjacentWork = true };
        var schedule = plan.Compile()!;
        _settings = _settings with { CyclePlan = plan };
        _cycleSchedule = schedule;
        _cycleCompletedRounds = openingRestAlreadyPlayed ? schedule.RepeatStart : 0;
        _cycleGeneration++;
        _cursorDirty = true;
    }

    private SettingsSnapshot NextRoundSettings()
    {
        var settings = _settings with { Arrangement = null };
        if (_cycleSchedule is { } schedule)
        {
            var round = schedule.Rounds[(int)_cycleCompletedRounds];
            return settings with { WorkDurationMs = round.WorkMs, RestDurationMs = round.Rests.Sum(rest => rest.DurationMs) };
        }
        var plan = settings.CyclePlan;
        return plan is null ? CopySettings(settings) : CopySettings(settings) with
        {
            WorkDurationMs = plan.WorkMinutes * 60_000L,
            RestDurationMs = plan.RestSegments(_cycleCompletedRounds).Sum(x => x.DurationMs)
        };
    }

    private int SegmentIndex()
    {
        if (_roundSegments is not { Count: > 0 } segments) return 0;
        long end = 0;
        for (var i = 0; i < segments.Count; i++)
        {
            end += segments[i].DurationMs;
            if (_state.RestElapsedMs < end) return i;
        }
        return segments.Count - 1;
    }

    private void SyncRestSegment()
    {
        if (_roundSegments is not { Count: > 0 }) return;
        var index = SegmentIndex();
        if (_restSegment != index)
        {
            _restSegment = index;
            _prompt = _roundSegments[index].PromptId;
        }
    }

    private long SegmentRemaining()
    {
        if (_roundPlan is null || _roundPlan.MergeAdjacentRests)
            return Math.Max(0, (_state.Settings?.RestDurationMs ?? 0) - _state.RestElapsedMs);
        var segments = _roundSegments!;
        return Math.Max(0, segments.Take(SegmentIndex() + 1).Sum(x => x.DurationMs) - _state.RestElapsedMs);
    }

    private string? SegmentCaption()
    {
        var segments = _roundSegments;
        if (segments is null || segments.Count < 2) return null;
        var index = SegmentIndex();
        var caption = _roundPlan!.MergeAdjacentRests ? $"合并休息 · 动作 {index + 1}/{segments.Count}" : $"本轮休息 {index + 1}/{segments.Count}";
        if (index + 1 < segments.Count)
        {
            var next = segments[index + 1];
            var name = next.PromptId switch { "walk" => "起身走动", "look_away" => "远眺", _ => "放松肩颈和双手" };
            var duration = next.DurationMs % 60000 == 0 ? $"{next.DurationMs / 60000} 分钟" : $"{next.DurationMs / 1000} 秒";
            caption += $" · 接下来{name} {duration}";
        }
        return caption;
    }

    private readonly record struct PlanProgressKey(CyclePlan? Plan, CycleSchedule? Schedule, long Round, long WorkMs,
        long RestMs, bool Current, bool InRest, bool Finished, int RestIndex);

    private PlanProgress BuildPlanProgress()
    {
        var hasRound = _state.Phase != SessionPhase.Idle;
        var finished = _state.Phase == SessionPhase.AwaitingCheckIn;
        var phase = _state.Phase == SessionPhase.Paused ? _state.ResumePhase : _state.Phase;
        var inRest = phase is SessionPhase.Resting or SessionPhase.BreakPending or SessionPhase.EditingRestMemo;
        var plan = hasRound ? _roundPlan : _settings.CyclePlan;
        var schedule = hasRound ? _roundSchedule : _cycleSchedule;
        var round = hasRound ? _roundNumber : _cycleCompletedRounds;
        var workMs = plan is not null ? plan.WorkMinutes * 60_000L : hasRound ? _session?.PlannedWorkMs ?? _settings.WorkDurationMs : _settings.WorkDurationMs;
        var restMs = plan is null && hasRound ? _session?.PlannedRestMs ?? _settings.RestDurationMs : _settings.RestDurationMs;
        var restIndex = inRest ? Math.Max(0, _restSegment) : 0;
        var key = new PlanProgressKey(plan, schedule, round, workMs, restMs, hasRound && !finished, inRest, finished, restIndex);
        if (lastProgress is not null && lastProgressKey == key) return lastProgress;

        var first = schedule is not null && round >= schedule.RepeatStart ? schedule.RepeatStart : 0L;
        var count = schedule?.Rounds.Count ?? plan?.RoundCount ?? 1;
        // Very large legacy plans keep their original execution order and show the portion near the cursor.
        const int legacyWindowSize = 64;
        var start = schedule is null && count > legacyWindowSize ? Math.Clamp(round - 16, first, count - legacyWindowSize) : first;
        var end = schedule is null ? Math.Min(count, start + legacyWindowSize) : count;
        var modules = new List<PlannedModule>();
        var completed = 0;
        for (var index = start; index < end; index++)
        {
            var before = modules.Count;
            var entry = schedule?.Rounds[(int)index];
            var work = entry?.WorkMs ?? workMs;
            if (work > 0) modules.Add(new PlannedModule(SliceKind.Work, work));
            if ((entry?.Rests ?? plan?.RestSegments(index)) is { } rests)
            {
                if (plan?.MergeAdjacentRests == true && rests.Count > 0)
                    modules.Add(new PlannedModule(SliceKind.Rest, rests.Sum(rest => rest.DurationMs)));
                else
                    modules.AddRange(rests.Select(rest => new PlannedModule(SliceKind.Rest, rest.DurationMs)));
            }
            else if (restMs > 0) modules.Add(new PlannedModule(SliceKind.Rest, restMs));

            if (index < round || index == round && finished) completed = modules.Count;
            else if (index == round && inRest)
            {
                var passed = (work > 0 ? 1 : 0) + (plan?.MergeAdjacentRests == true ? 0 : restIndex);
                completed = Math.Min(before + passed, modules.Count);
            }
        }
        lastProgressKey = key;
        return lastProgress = new PlanProgress(modules.AsReadOnly(), completed, key.Current && completed < modules.Count,
            start > first, end < count);
    }

    private static SettingsSnapshot SessionSettings(SessionRecord session) => new(session.PlannedWorkMs, session.PlannedRestMs,
        session.NoticeMs, Array.AsReadOnly(new long[] { 180_000, 300_000 }), 1);

    private static DateOnly LocalDate(ClockSample now) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(now.TimeZoneId)).DateTime);
}
