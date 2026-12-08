using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using SandUp.Domain;

namespace SandUp.Application;

/// <summary>One ordered application queue owns the session. Emergency window closure never waits for that queue.</summary>
public sealed partial class WorkClockApplication : IWorkClockApplication
{
    private readonly ISessionEngine _engine;
    private readonly IClock _clock;
    private readonly IPulseSource _pulses;
    private readonly IWorkClockStore _store;
    private readonly IBreakOverlayHost _overlays;
    private readonly IDisplayTopology _displays;
    private readonly ISystemSignals? _signals;
    private readonly IReadOnlyList<ActivityDefinition> _defaultActivities;
    private IReadOnlyList<ActivityDefinition> _activities;
    private readonly ConcurrentQueue<Func<Task>> _urgent = new(), _normal = new();
    private readonly SemaphoreSlim _available = new(0);
    private readonly ConcurrentDictionary<Guid, byte> _invalidBatches = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _presentations = new();
    private readonly ConcurrentDictionary<long, Action<AppSnapshot>> _observers = new();
    private readonly Dictionary<Guid, CommandResult> _receipts = new();
    private readonly Queue<AtomicWriteBatch> _pending = new();
    private readonly Dictionary<Guid, TimeSlice> _slices = new();
    private readonly Task _worker;
    private SessionState _state = EmptyState();
    private SessionRecord? _session;
    private SettingsSnapshot _settings = Defaults();
    private WorkspaceDraft _draft = new("", DateTimeOffset.MinValue);
    private PersistenceState _persistence = new(PersistenceStatus.Saved, null, null);
    private Guid? _pendingCheckIn;
    private string _prompt = "walk";
    private long _storageRevision, _viewRevision, _observerId;
    private long _cycleCompletedRounds, _cycleGeneration, _roundNumber, _roundGeneration;
    private CyclePlan? _roundPlan;
    private int _restSegment = -1;
    private IReadOnlyList<CycleSegment>? _roundSegments;
    private CycleSchedule? _cycleSchedule, _roundSchedule;
    private PlanProgressKey lastProgressKey;
    private PlanProgress? lastProgress;
    private long _roundCount, _roundRepeatStart;
    private bool _cursorDirty;
    private DateTimeOffset _lastCheckpoint;
    private AppSnapshot _snapshot;
    private bool _initialized, _desktopAvailable = true, _shutdown;
    private int _pulseQueued;
    private IDisposable? _pulseSubscription, _systemSubscription, _overlaySubscription;

    public WorkClockApplication(ISessionEngine engine, IClock clock, IPulseSource pulses,
        IWorkClockStore store, IBreakOverlayHost overlays, IDisplayTopology displays,
        ISystemSignals? signals = null, IActivityCatalog? catalog = null)
    {
        _engine = engine; _clock = clock; _pulses = pulses; _store = store;
        _overlays = overlays; _displays = displays; _signals = signals;
        _activities = _defaultActivities = Array.AsReadOnly((catalog ?? new BuiltinActivityCatalog()).List().ToArray());
        _snapshot = BuildSnapshot();
        _worker = Task.Run(PumpAsync);
    }

    public static SettingsSnapshot Defaults() => new(1_500_000, 300_000, 20_000, Array.AsReadOnly(new long[] { 180_000, 300_000 }), 1);
    private static SessionState EmptyState() => new(null, SessionPhase.Idle, null, null, null, 0, 0, 0, false, 0, 0, null, null, null, null, 0, 0);

    public Task<AppSnapshot> InitializeAsync() => Queue(async () =>
    {
        if (_initialized) return ReadSnapshot();
        try
        {
            var migration = await _store.OpenAndMigrateAsync();
            if (!migration.Succeeded)
            {
                ErrorLog.Report("store.migrate", null, $"v{migration.PreviousVersion}: {migration.Error}");
                _persistence = new(PersistenceStatus.Unavailable, null, migration.Error == MigrationReport.NewerSchemaError
                    ? "本地记录来自更新版本的沙立，请使用新版本打开；原数据未改动。"
                    : "无法打开本地记录，原数据已保留。请检查数据目录后重试。");
                Publish();
                return ReadSnapshot();
            }
            var saved = await _store.LoadAsync();
            _storageRevision = saved.StorageRevision;
            _cycleCompletedRounds = saved.Settings.CycleCompletedRounds;
            _cycleGeneration = saved.Settings.CycleGeneration;
            var stored = saved.Settings.Settings;
            _cycleSchedule = stored.CyclePlan?.Compile();
            if (stored.CyclePlan is { Blocks: not null } && _cycleSchedule is null)
                throw new InvalidOperationException("无法读取保存的循环计划。");
            var arrangement = stored.Arrangement?.UpgradeLegacyCounts();
            if (arrangement is not null && !arrangement.Matches(stored.CyclePlan))
                throw new InvalidOperationException("无法读取保存的组合库。");
            _settings = CopySettings(stored with
            {
                NoticeDurationMs = 20_000,
                Arrangement = arrangement,
                ReminderRates = stored.ReminderRates is { IsValid: true } rates ? rates : ReminderRates.Default,
                RestActivities = stored.RestActivities is { IsValid: true } activities ? activities : null
            });
            ConfigureActivities();
            if (_cycleSchedule is { } schedule && (_cycleCompletedRounds < 0 || _cycleCompletedRounds >= schedule.Rounds.Count))
                _cycleCompletedRounds = 0;
            _draft = saved.WorkspaceDraft;
            _session = saved.CurrentSession;
            _pendingCheckIn = saved.PendingCheckInSessionId;
            foreach (var slice in saved.CurrentSlices) _slices[slice.SliceId] = slice;
            RestoreCheckpoint(saved.CurrentCheckpoint);
            if ((_state.Phase is SessionPhase.Idle or SessionPhase.AwaitingCheckIn) &&
                (_cycleCompletedRounds == 0 || _cycleCompletedRounds == _cycleSchedule?.RepeatStart))
                UpgradeWorkMerging();
            _initialized = true;
            _lastCheckpoint = _clock.Read().UtcNow;
            _persistence = new(PersistenceStatus.Saved, saved.CurrentCheckpoint?.SavedAtUtc, null);
            _pulseSubscription = _pulses.Start(TimeSpan.FromMilliseconds(250), OnPulse);
            _systemSubscription = _signals?.Subscribe(PostSystemEvent);
            _overlaySubscription = _overlays.SubscribeActions(OnOverlayAction);
            Publish();
        }
        catch (Exception error)
        {
            ErrorLog.Report("app.initialize", error);
            _persistence = new(PersistenceStatus.Unavailable, null, "无法打开本地记录，原数据已保留。请检查数据目录后重试。");
            Publish();
        }
        return ReadSnapshot();
    });

    private void RestoreCheckpoint(RuntimeCheckpoint? checkpoint)
    {
        if (checkpoint is null || _session is null) return;
        _prompt = checkpoint.CurrentPromptId ?? "walk";
        _roundPlan = checkpoint.CyclePlan?.Copy();
        _roundNumber = checkpoint.CycleRound;
        _roundGeneration = checkpoint.CycleGeneration;
        var schedule = _roundPlan?.Compile();
        if (_roundPlan is { Blocks: not null } && (schedule is null || _roundNumber < 0 || _roundNumber >= schedule.Rounds.Count))
            throw new InvalidOperationException("无法读取保存的循环进度。");
        SetRoundSegments(schedule);
        if (_session.Outcome != SessionOutcome.Active)
        {
            if (_pendingCheckIn is not null)
                _state = EmptyState() with { SessionId = _session.SessionId, Phase = SessionPhase.AwaitingCheckIn,
                    Settings = SessionSettings(_session),
                    WorkElapsedMs = _session.WorkMs, RestElapsedMs = _session.RestMs };
            return;
        }
        var phase = checkpoint.SavedPhase == SessionPhase.Paused ? checkpoint.ResumePhase : checkpoint.SavedPhase;
        if (phase is SessionPhase.BreakPending or SessionPhase.Resting or SessionPhase.AwaitingRestMemo or SessionPhase.EditingRestMemo) phase = SessionPhase.Resting;
        var settings = SessionSettings(_session) with { CyclePlan = _roundPlan };
        // A new process never reuses a persisted monotonic timestamp or an open slice.
        foreach (var slice in _slices.Values.ToArray()) _slices[slice.SliceId] = slice with { Finalized = true };
        _state = new(_session.SessionId, SessionPhase.Paused, phase ?? SessionPhase.Working,
            checkpoint.PauseReason ?? PauseReason.SystemInterrupted, settings, checkpoint.WorkElapsedMs,
            checkpoint.RestElapsedMs, checkpoint.CurrentWorkTargetMs, checkpoint.DelayUsed,
            checkpoint.RequestedDelayMs, checkpoint.ActualDelayMs, null, null, null, null, 0,
            _slices.Count == 0 ? 0 : _slices.Values.Max(s => s.SequenceNo) + 1);
        _restSegment = SegmentIndex();
    }

    public Task<CommandResult> HandleAsync(CommandEnvelope envelope)
    {
        var captured = _clock.Read();
        var urgent = envelope.Command is EmergencyExit or PauseSession;
        if (envelope.Command is EmergencyExit emergency)
        {
            // Only a matching session may close the current batch. Old callbacks cannot affect a new round.
            var visible = ReadSnapshot();
            if (emergency.OverlayBatchId is Guid oldBatch) InvalidateAndClose(oldBatch, OverlayCloseReason.Emergency);
            else if (visible.CurrentSessionId == emergency.SessionId) InvalidateAndClose(null, OverlayCloseReason.Emergency);
        }
        return Queue(() => HandleCoreAsync(envelope, captured), urgent);
    }

    private async Task<CommandResult> HandleCoreAsync(CommandEnvelope envelope, ClockSample now)
    {
        if (!_initialized || _shutdown) return Reject(ErrorCode.InvalidState);
        if (_receipts.TryGetValue(envelope.CommandId, out var previous)) return previous;
        if (envelope.Command is not SetRestMemoEditing && _store is IWorkClockOperationReader reader && _pending.Count == 0)
        {
            try { if (await reader.FindReceiptByCommandAsync(envelope.CommandId) is not null) return Result(CommandDisposition.NoOp); }
            catch (Exception error) { ErrorLog.Report("store.find-receipt", error); return Reject(ErrorCode.StorageUnavailable); }
        }
        var safety = envelope.Command is EmergencyExit or PauseSession or EndPausedSession or DismissCheckIn;
        if (envelope.Command is not EmergencyExit && envelope.ExpectedViewRevision is long revision && revision != _viewRevision) return Reject(ErrorCode.StaleCommand);
        if (envelope.Command is not EmergencyExit && envelope.SessionId is Guid expected && expected != _state.SessionId) return Reject(ErrorCode.StaleCommand);
        if (!safety && _pending.Count > 0) return Reject(ErrorCode.StorageUnavailable);
        if (envelope.Command is StartSession or ResumeSession or SubmitCheckInAndContinue && !_desktopAvailable) return Reject(ErrorCode.DesktopUnavailable);

        CommandResult result;
        switch (envelope.Command)
        {
            case UpdateSettings settings:
                result = await UpdateSettingsAsync(settings, envelope.CommandId, now); break;
            case ResetPlanProgress:
                if (!CanResetPlan()) return Reject(ErrorCode.InvalidState);
                if (_state.Phase == SessionPhase.Paused)
                {
                    var ended = _engine.Reduce(_state, new EndPausedEvent(), now);
                    if (ended.Rejection is ErrorCode rejection) return Reject(rejection);
                    ApplyTransition(ended, now);
                }
                _cycleCompletedRounds = 0;
                _cycleGeneration++;
                _cursorDirty = true;
                UpgradeWorkMerging();
                result = await SaveMutationAsync(envelope.CommandId, now); break;
            case SaveResumeNote note:
                if (note.Text is null) return Reject(ErrorCode.InvalidArgument);
                if (new StringInfo(note.Text).LengthInTextElements > 200) return Reject(ErrorCode.TextTooLong);
                SetResumeNote(note.Text, now);
                result = await SaveMutationAsync(envelope.CommandId, now, draft: true); break;
            case SelectPrompt prompt:
                if (_state.Phase != SessionPhase.Resting) return Reject(ErrorCode.InvalidState);
                if (!_activities.Any(a => a.PromptId == prompt.PromptId)) return Reject(ErrorCode.UnknownPrompt);
                _prompt = prompt.PromptId;
                result = await SaveMutationAsync(envelope.CommandId, now);
                UpdateOverlay(); break;
            case SubmitCheckInAndContinue check:
                result = await CheckInAsync(check.SessionId, check.ActivityIds, check.OtherActivity, true, false, envelope.CommandId, now); break;
            case SaveCheckInAndStay check:
                result = await CheckInAsync(check.SessionId, check.ActivityIds, check.OtherActivity, false, false, envelope.CommandId, now); break;
            case UpdateHistoricalCheckIn check:
                result = await CheckInAsync(check.SessionId, check.ActivityIds, check.OtherActivity, false, true, envelope.CommandId, now); break;
            case DismissCheckIn dismiss:
                if (_state.Phase != SessionPhase.AwaitingCheckIn || dismiss.SessionId != _pendingCheckIn) return Reject(ErrorCode.InvalidState);
                CloseCheckInOverlay();
                _state = EmptyState(); _pendingCheckIn = null;
                result = await SaveMutationAsync(envelope.CommandId, now); break;
            case ClearHistory clear:
                result = await ClearAsync(clear.Request); break;
            default:
                var memo = envelope.Command switch { BreakNow start => start.Memo, CompleteBreakMemo complete => complete.Memo, _ => null };
                if (memo is not null && new StringInfo(memo).LengthInTextElements > 200) return Reject(ErrorCode.TextTooLong);
                var domainEvent = MapEvent(envelope.Command);
                if (domainEvent is null) return Reject(ErrorCode.InvalidArgument);
                var transition = _engine.Reduce(_state, domainEvent, now);
                if (transition.Rejection is ErrorCode error) return Reject(error);
                if (domainEvent is SetRestMemoEditingEvent && transition.NextState.Phase == _state.Phase)
                {
                    _state = transition.NextState;
                    return Result(CommandDisposition.Accepted);
                }
                if (domainEvent is StartEvent starting) CreateSession(starting.SessionId, starting.Settings, now);
                ApplyTransition(transition, now);
                var saveMemo = memo is not null && memo != _draft.Text &&
                    (envelope.Command is BreakNow && _state.Phase == SessionPhase.BreakPending ||
                     envelope.Command is CompleteBreakMemo && _state.Phase == SessionPhase.Resting);
                if (saveMemo) SetResumeNote(memo!, now);
                result = await SaveMutationAsync(envelope.CommandId, now, draft: saveMemo || domainEvent is StartEvent);
                if (_pending.Count == 0) RunShowEffects(transition);
                break;
        }
        if (result.Disposition != CommandDisposition.Rejected) _receipts[envelope.CommandId] = result;
        return result;
    }

    private void SetResumeNote(string text, ClockSample now)
    {
        _draft = new(text, now.UtcNow);
        if (_session is { Outcome: SessionOutcome.Active }) _session = _session with { ResumeNote = text };
    }

    private SessionEvent? MapEvent(WorkClockCommand command) => command switch
    {
        StartSession => new StartEvent(Guid.NewGuid(), NextRoundSettings(), Guid.NewGuid()),
        PauseSession => new PauseEvent(), ResumeSession => new ResumeEvent(Guid.NewGuid(), Guid.NewGuid()),
        BreakNow => new BreakNowEvent(Guid.NewGuid()), SetRestMemoEditing memo => new SetRestMemoEditingEvent(memo.Editing),
        BeginBreakMemo => new BeginBreakMemoEvent(), CompleteBreakMemo => new CompleteBreakMemoEvent(),
        DelayBreak d => new DelayEvent(d.Minutes * 60_000L, Guid.NewGuid()),
        EmergencyExit e => new EmergencyEvent(e.SessionId, e.OverlayBatchId), EndPausedSession => new EndPausedEvent(), _ => null
    };

    private void CreateSession(Guid id, SettingsSnapshot roundSettings, ClockSample now)
    {
        _roundPlan = _settings.CyclePlan;
        _roundNumber = _cycleCompletedRounds;
        _roundGeneration = _cycleGeneration;
        _restSegment = -1;
        SetRoundSegments(_cycleSchedule);
        if (_roundSegments is { Count: > 0 }) _prompt = _roundSegments[0].PromptId;
        _slices.Clear(); _pendingCheckIn = null;
        _draft = new("", now.UtcNow);
        _session = new(id, now.UtcNow, null, now.TimeZoneId, LocalDate(now), null, null,
            roundSettings.WorkDurationMs, roundSettings.RestDurationMs, roundSettings.NoticeDurationMs, false, 0, 0, 0, 0,
            SessionOutcome.Active, null, CheckInStatus.Unrecorded, "", now.UtcNow);
    }

    private void SetRoundSegments(CycleSchedule? schedule)
    {
        _roundSchedule = schedule;
        _roundSegments = schedule is null ? _roundPlan?.RestSegments(_roundNumber) : schedule.Rounds[(int)_roundNumber].Rests;
        _roundCount = schedule?.Rounds.Count ?? _roundPlan?.RoundCount ?? 0;
        _roundRepeatStart = schedule?.RepeatStart ?? 0;
    }

    private void ApplyTransition(Transition transition, ClockSample now)
    {
        _state = transition.NextState;
        foreach (var slice in transition.Slices) _slices[slice.SliceId] = slice;
        if (_state.CurrentSlice is { } current) _slices[current.SliceId] = current;
        foreach (var effect in transition.SideEffects.OfType<CloseOverlayEffect>()) InvalidateAndClose(effect.BatchId, OverlayCloseReason.Interrupted);
        if (_session is { Outcome: SessionOutcome.Active })
        {
            _session = _session with { WorkMs = _state.WorkElapsedMs, RestMs = _state.RestElapsedMs,
                DelayUsed = _state.DelayUsed, RequestedDelayMs = _state.RequestedDelayMs, ActualDelayMs = _state.ActualDelayMs, UpdatedAtUtc = now.UtcNow };
            if (transition.Result is { } end)
            {
                // Some terminal states clear their counters; slices are the authoritative persisted totals.
                var endedAt = end.Outcome == SessionOutcome.Completed
                    ? _slices.Values.Select(s => s.EndedAtUtc).DefaultIfEmpty(now.UtcNow).Max()
                    : now.UtcNow;
                _session = _session with { WorkMs = _slices.Values.Where(s => s.Kind == SliceKind.Work).Sum(s => s.DurationMs),
                    RestMs = _slices.Values.Where(s => s.Kind == SliceKind.Rest).Sum(s => s.DurationMs),
                    Outcome = end.Outcome, EndReason = end.EndReason, EndedAtUtc = endedAt,
                    EndTimeZoneId = now.TimeZoneId, EndedLocalDate = LocalDate(now with { UtcNow = endedAt }) };
                _pendingCheckIn = _state.Phase == SessionPhase.AwaitingCheckIn ? end.SessionId : null;
                if (end.Outcome == SessionOutcome.Completed && _roundPlan is not null && _roundGeneration == _cycleGeneration && SamePlan(_roundPlan, _settings.CyclePlan))
                {
                    var lapFinished = _roundNumber + 1 == _roundCount;
                    _cycleCompletedRounds = lapFinished ? _roundRepeatStart : _roundNumber + 1;
                    _cursorDirty = true;
                    if (lapFinished) UpgradeWorkMerging();
                }
            }
        }
        SyncRestSegment();
        if (_state.Phase == SessionPhase.Idle)
        {
            _state = EmptyState();
            _pendingCheckIn = null;
        }
    }

    private async Task<CommandResult> CheckInAsync(Guid id, IReadOnlyList<string> ids, OtherActivityDetails? otherActivity,
        bool startNext, bool historical, Guid commandId, ClockSample now)
    {
        if (ids is null || ids.Any(string.IsNullOrEmpty)) return Reject(ErrorCode.InvalidActivity);
        var selected = ids.ToHashSet();
        if (selected.Contains("other") && (otherActivity is not { IsValid: true } || historical && otherActivity.SaveToCatalog))
            return Reject(ErrorCode.InvalidActivity);
        if (!historical && (_state.Phase != SessionPhase.AwaitingCheckIn || _pendingCheckIn != id)) return Reject(ErrorCode.InvalidState);
        var record = _session?.SessionId == id ? _session : _store is IWorkClockRecordReader reader ? await reader.FindSessionAsync(id) : null;
        if (record is null) return Reject(ErrorCode.SessionNotFound);
        if (record.Outcome == SessionOutcome.Active) return Reject(ErrorCode.SessionStillActive);
        var existing = historical && _store is IWorkClockRecordReader recordsReader
            ? (await recordsReader.ReadActivitiesAsync(id)).ToDictionary(a => a.ActivityId)
            : new Dictionary<string, ActivityReport>();
        var options = _activities.ToDictionary(a => a.ActivityId);
        var available = options.Keys.Concat(existing.Keys).Distinct().ToArray();
        if (selected.Except(available).Any()) return Reject(ErrorCode.InvalidActivity);

        RestActivitySettings? updatedActivities = null;
        var otherId = "other";
        if (selected.Contains("other") && otherActivity is { SaveToCatalog: true } added)
        {
            var settings = _settings.RestActivities ?? RestActivitySettings.Default;
            var option = new RestActivityOption(added.Description.Trim(), added.Recovery);
            var custom = settings.CustomActivities.FirstOrDefault(activity =>
                activity.Option.Name.Trim() == option.Name && activity.Option.Recovery == option.Recovery);
            if (custom is null)
            {
                custom = new CustomRestActivity(Guid.NewGuid(), option);
                updatedActivities = settings with { CustomActivities = Array.AsReadOnly<CustomRestActivity>([.. settings.CustomActivities, custom]) };
            }
            otherId = custom.ActivityId;
            if (selected.Contains(otherId)) selected.Remove("other");
        }

        var activities = available.Where(selected.Contains).Select(activityId =>
        {
            if (activityId == "other")
                return new ActivityReport(id, otherId, now.UtcNow) { DisplayName = otherActivity!.Description.Trim(), Recovery = otherActivity.Recovery };
            if (existing.TryGetValue(activityId, out var report)) return report;
            var option = options[activityId];
            return new ActivityReport(id, activityId, now.UtcNow) { DisplayName = option.DisplayName, Recovery = option.Recovery };
        }).ToArray();
        record = record with { CheckInStatus = activities.Length == 0 ? CheckInStatus.Unrecorded : CheckInStatus.Reported, UpdatedAtUtc = now.UtcNow };
        var records = new List<SessionRecord> { record };
        var completedSlices = _slices.Values.ToArray();
        Transition? nextTransition = null;
        if (!historical)
        {
            CloseCheckInOverlay();
            _pendingCheckIn = null; _state = EmptyState();
            if (startNext)
            {
                var next = new StartEvent(Guid.NewGuid(), NextRoundSettings(), Guid.NewGuid());
                nextTransition = _engine.Reduce(_state, next, now);
                CreateSession(next.SessionId, next.Settings, now); ApplyTransition(nextTransition, now); records.Add(_session!);
                // Stage a non-running next round until the atomic check-in/create transaction succeeds.
                // A retry leaves this round paused, as all failed-save recovery does.
                _state = _state with { Phase = SessionPhase.Paused,
                    ResumePhase = next.Settings.WorkDurationMs == 0 ? SessionPhase.Resting : SessionPhase.Working,
                    PauseReason = PauseReason.StorageUnavailable, ClockAnchor = null, OverlayBatchId = null };
            }
            else _session = record;
        }
        else if (_session?.SessionId == id) _session = record;
        var batch = BuildBatch(commandId, now, draft: startNext, records: records, activities: [new(id, activities)]);
        if (startNext) batch = batch with { Slices = completedSlices.Concat(batch.Slices).ToArray() };
        if (updatedActivities is not null)
        {
            var settings = batch.Settings ?? new StoredSettings(_settings, now.UtcNow, 1)
                { CycleCompletedRounds = _cycleCompletedRounds, CycleGeneration = _cycleGeneration };
            batch = batch with { Settings = settings with { Settings = settings.Settings with { RestActivities = updatedActivities } } };
        }
        var saved = await PersistAsync(batch, now);
        if (saved && nextTransition is not null)
            _state = nextTransition.NextState with { ClockAnchor = _clock.Read() };
        Publish();
        if (saved && nextTransition is not null) RunShowEffects(nextTransition);
        // The operation is retained under its original ID on failure; a duplicate cannot create another round.
        return Result(CommandDisposition.Accepted, saved ? null : ErrorCode.StorageUnavailable);
    }

    private async Task<CommandResult> ClearAsync(ClearHistoryRequest request)
    {
        if (!request.Confirmed) return Reject(ErrorCode.ConfirmationRequired);
        if (request.Range.From > request.Range.To) return Reject(ErrorCode.InvalidArgument);
        if (_pending.Count > 0) return Reject(ErrorCode.StorageUnavailable);
        try
        {
            await _store.ClearHistoryAsync(request);
            var saved = await _store.LoadAsync(); _storageRevision = saved.StorageRevision;
            if (request.IncludeDraft) _draft = saved.WorkspaceDraft;
            if (_session is { Outcome: not SessionOutcome.Active } && _session.EndedLocalDate is DateOnly date && date >= request.Range.From && date <= request.Range.To)
            { CloseCheckInOverlay(); _session = null; _state = EmptyState(); _pendingCheckIn = null; _slices.Clear(); }
            _receipts.Clear(); Publish(); return Result(CommandDisposition.Accepted);
        }
        catch (Exception error) { ErrorLog.Report("store.clear-history", error); return Reject(ErrorCode.StorageUnavailable); }
    }

    private async Task<CommandResult> UpdateSettingsAsync(UpdateSettings change, Guid commandId, ClockSample now)
    {
        if (change.WorkMinutes is < 1 or > 180 || change.RestMinutes is < 1 or > 30 ||
            change.Rates is { IsValid: false } || change.RestActivities is { IsValid: false } ||
            change.CyclePlan is { } plan && !plan.IsValid() ||
            change.Arrangement is { } arrangement && !arrangement.Matches(change.CyclePlan))
            return Reject(ErrorCode.InvalidArgument);

        var unchanged = SamePlan(_settings.CyclePlan, change.CyclePlan);
        var next = _settings with
        {
            CyclePlan = change.CyclePlan?.Copy(),
            Arrangement = change.Arrangement?.Copy() ?? (unchanged ? _settings.Arrangement : null),
            WorkDurationMs = change.WorkMinutes * 60_000L, RestDurationMs = change.RestMinutes * 60_000L,
            ReminderRates = change.Rates ?? _settings.ReminderRates,
            RestActivities = MergeRestActivitySettings(change)
        };
        var nextRound = unchanged ? _cycleCompletedRounds : 0;
        var generation = unchanged ? _cycleGeneration : _cycleGeneration + 1;
        // A failed settings write may still need record recovery. The settings stay in the editor until saved.
        var recovery = BuildBatch(null, now);
        var operation = Guid.NewGuid();
        var proposed = recovery with
        {
            OperationId = operation,
            Settings = new StoredSettings(next, now.UtcNow, 1) { CycleCompletedRounds = nextRound, CycleGeneration = generation },
            Receipt = recovery.Receipt with { OperationId = operation, CommandId = commandId }
        };
        var saved = await PersistAsync(proposed, now, recovery);
        if (saved)
        {
            _settings = next;
            _cycleCompletedRounds = nextRound;
            _cycleGeneration = generation;
            _cycleSchedule = next.CyclePlan?.Compile();
            ConfigureActivities();
        }
        Publish();
        return saved ? Result(CommandDisposition.Accepted) : Reject(ErrorCode.StorageUnavailable);
    }

    private RestActivitySettings? MergeRestActivitySettings(UpdateSettings change)
    {
        if (change.RestActivities is not { } proposed) return _settings.RestActivities;
        if (change.KnownCustomActivityIds is { } known && _settings.RestActivities is { } current)
        {
            var knownIds = known.ToHashSet();
            var submittedIds = proposed.CustomActivities.Select(activity => activity.Id).ToHashSet();
            var addedDuringEditing = current.CustomActivities.Where(activity => !knownIds.Contains(activity.Id) && !submittedIds.Contains(activity.Id));
            proposed = proposed with { CustomActivities = [.. proposed.CustomActivities, .. addedDuringEditing] };
        }
        return proposed.CopyWithPresetNames();
    }

    private async Task<CommandResult> SaveMutationAsync(Guid? commandId, ClockSample now, bool draft = false)
    {
        var saved = await PersistAsync(BuildBatch(commandId, now, draft), now);
        Publish();
        return Result(CommandDisposition.Accepted, saved ? null : ErrorCode.StorageUnavailable);
    }

    private AtomicWriteBatch BuildBatch(Guid? commandId, ClockSample now, bool draft = false,
        IReadOnlyList<SessionRecord>? records = null, IReadOnlyList<ActivityReplacement>? activities = null)
    {
        var operation = Guid.NewGuid();
        var revision = _storageRevision + _pending.Count;
        CheckpointChange checkpoint = _state.Phase == SessionPhase.Idle ? new ClearCheckpoint() : new SetCheckpoint(new(
            _state.SessionId, _state.Phase, _state.ResumePhase, _state.PauseReason, _state.WorkElapsedMs, _state.RestElapsedMs,
            _state.CurrentWorkTargetMs, _state.DelayUsed, _state.RequestedDelayMs, _state.ActualDelayMs, _state.CurrentSliceId,
            _prompt, _pendingCheckIn, now.UtcNow, revision + 1)
            { CyclePlan = _roundPlan?.Copy(), CycleRound = _roundNumber, CycleGeneration = _roundGeneration });
        var storedSettings = _cursorDirty
            ? new StoredSettings(CopySettings(_settings), now.UtcNow, 1) { CycleCompletedRounds = _cycleCompletedRounds, CycleGeneration = _cycleGeneration } : null;
        _cursorDirty = false;
        return new(operation, revision, records ?? (_session is null ? [] : [_session]), _slices.Values.ToArray(), activities ?? [],
            draft ? _draft : null, storedSettings,
            checkpoint, new(operation, commandId, _state.SessionId, revision + 1, _state.Phase.ToString()));
    }

    private async Task<bool> PersistAsync(AtomicWriteBatch batch, ClockSample now, AtomicWriteBatch? recovery = null)
    {
        if (_pending.Count > 0) { _pending.Enqueue(batch); return false; }
        _persistence = new(PersistenceStatus.Saving, _persistence.LastSavedAtUtc, null);
        Publish(false);
        CommitResult result;
        try { result = await _store.CommitAsync(batch); }
        catch (Exception error)
        {
            ErrorLog.Report("store.commit", error);
            result = new(CommitStatus.Failed, null, "保存失败");
            // A replay with the original ID can acknowledge a settings transaction that completed before an exception.
            if (recovery is not null)
                try { result = await _store.CommitAsync(batch); }
                catch (Exception replay) { ErrorLog.Report("store.commit-replay", replay); }
        }
        if (result.Status is CommitStatus.Failed or CommitStatus.Conflict)
            ErrorLog.Report("store.commit", null, $"{result.Status}: {result.DiagnosticError}");
        if (result.Status is CommitStatus.Committed or CommitStatus.AlreadyCommitted)
        {
            _storageRevision = result.NewStorageRevision ?? batch.ExpectedStorageRevision + 1;
            if (recovery is null) ApplyAddedActivities(batch);
            _persistence = new(PersistenceStatus.Saved, now.UtcNow, null); _lastCheckpoint = now.UtcNow;
            return true;
        }
        _pending.Enqueue(recovery ?? batch);
        InvalidateAndClose(_state.OverlayBatchId, OverlayCloseReason.Failure);
        var pause = _engine.Reduce(_state, new SystemInterruptedEvent(PauseReason.StorageUnavailable, false), now);
        if (pause.Rejection is null)
        {
            ApplyTransition(pause, now);
            _pending.Enqueue(BuildBatch(null, now));
        }
        _persistence = new(PersistenceStatus.PendingRetry, _persistence.LastSavedAtUtc, "记录尚未保存，计时已暂停；可重试保存或退出。");
        return false;
    }

    public Task<CommandResult> RetryPendingSaveAsync() => Queue(async () =>
    {
        if (!_initialized) return Reject(ErrorCode.StorageUnavailable);
        while (_pending.TryPeek(out var batch))
        {
            CommitResult result;
            try { result = await _store.CommitAsync(batch); }
            catch (Exception error) { ErrorLog.Report("store.retry", error); return Reject(ErrorCode.StorageUnavailable); }
            if (result.Status is not (CommitStatus.Committed or CommitStatus.AlreadyCommitted))
            {
                ErrorLog.Report("store.retry", null, $"{result.Status}: {result.DiagnosticError}");
                return Reject(ErrorCode.StorageUnavailable);
            }
            _storageRevision = result.NewStorageRevision ?? batch.ExpectedStorageRevision + 1;
            ApplyAddedActivities(batch);
            _pending.Dequeue();
        }
        _persistence = new(PersistenceStatus.Saved, _clock.Read().UtcNow, null); Publish();
        return Result(CommandDisposition.Accepted);
    }, true);

    private void ApplyAddedActivities(AtomicWriteBatch batch)
    {
        if (batch.Settings?.Settings.RestActivities is not { } activities ||
            activities.CustomActivities.Count <= (_settings.RestActivities?.CustomActivities.Count ?? 0)) return;
        _settings = _settings with { RestActivities = activities };
        ConfigureActivities();
    }
}
