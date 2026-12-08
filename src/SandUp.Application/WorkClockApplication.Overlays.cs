using System.Collections.Frozen;
using SandUp.Domain;

namespace SandUp.Application;

public sealed partial class WorkClockApplication
{
    private void OnPulse()
    {
        if (_shutdown || Interlocked.Exchange(ref _pulseQueued, 1) != 0) return;
        var now = _clock.Read();
        _ = Queue(async () =>
        {
            try
            {
                if (!_initialized || _shutdown || _pending.Count > 0) return false;
                var oldPhase = _state.Phase;
                var oldSegment = _restSegment;
                var transition = _engine.Reduce(_state, new PulseEvent(Guid.NewGuid()), now);
                if (transition.Rejection is not null) return false;
                // Commit the closing day's final interval at the first pulse that reaches local midnight.
                var crossedMidnight = transition.Slices.Count > 0 && _state.ClockAnchor is { } previous &&
                    LocalDate(previous) != LocalDate(now);
                ApplyTransition(transition, now);
                if (oldPhase != _state.Phase || oldSegment != _restSegment || crossedMidnight || now.UtcNow - _lastCheckpoint >= TimeSpan.FromSeconds(5) && _state.Phase is not (SessionPhase.Idle or SessionPhase.Paused or SessionPhase.AwaitingCheckIn))
                {
                    var saved = await PersistAsync(BuildBatch(null, now), now);
                    if (saved)
                    {
                        RunShowEffects(transition);
                        if (transition.Result is { EndReason: EndReason.WorkTargetReached } && _desktopAvailable)
                            await StartNextWorkBlockAsync();
                    }
                }
                Publish(oldPhase != _state.Phase || oldSegment != _restSegment);
                if (oldPhase != _state.Phase || _state.Phase == SessionPhase.Resting) UpdateOverlay();
                return true;
            }
            finally { Interlocked.Exchange(ref _pulseQueued, 0); }
        });
    }

    private async Task StartNextWorkBlockAsync()
    {
        // The prior block and cursor are already durable. A failure while entering the
        // next block leaves it paused and retriable, or ready to start after a restart.
        var now = _clock.Read();
        var next = new StartEvent(Guid.NewGuid(), NextRoundSettings(), Guid.NewGuid());
        var transition = _engine.Reduce(_state, next, now);
        if (transition.Rejection is not null) return;
        CreateSession(next.SessionId, next.Settings, now);
        ApplyTransition(transition, now);
        if (await PersistAsync(BuildBatch(null, now), now))
        {
            _state = _state with { ClockAnchor = _clock.Read() };
            RunShowEffects(transition);
        }
        Publish();
    }

    private void RunShowEffects(Transition transition)
    {
        foreach (var effect in transition.SideEffects.OfType<ShowOverlayEffect>())
            if (!_invalidBatches.ContainsKey(effect.BatchId) && !_shutdown && _desktopAvailable) _ = PresentAsync(effect);
    }

    private async Task PresentAsync(ShowOverlayEffect effect)
    {
        OverlayResult result;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        _presentations[effect.BatchId] = timeout;
        try
        {
            if (_invalidBatches.ContainsKey(effect.BatchId) || _shutdown) return;
            var targets = _displays.Read();
            var request = new OverlayRequest(effect.BatchId, effect.SessionId, _viewRevision, targets,
                SegmentRemaining(), _prompt, OverlayActions()) { SegmentCaption = SegmentCaption() };
            result = await _overlays.ShowAsync(request, timeout.Token).WaitAsync(timeout.Token);
            var shown = result.ShownDisplays.ToHashSet();
            if (targets.Count == 0 || targets.Any(d => !shown.Contains(d.DisplayId)) || result.FailedDisplays.Count > 0)
                result = result with { AllShown = false };
        }
        catch (Exception error)
        {
            if (!_shutdown) ErrorLog.Report("overlay.show", error);
            result = new(effect.BatchId, [], [], false, ErrorCode.OverlayUnavailable);
        }
        finally { _presentations.TryRemove(effect.BatchId, out _); }
        await Queue(async () =>
        {
            if (_shutdown || _invalidBatches.ContainsKey(effect.BatchId) || _state.OverlayBatchId != effect.BatchId)
            { InvalidateAndClose(effect.BatchId, OverlayCloseReason.Interrupted); return false; }
            var now = _clock.Read();
            SessionEvent ev = result.AllShown ? new OverlayShownEvent(effect.BatchId, Guid.NewGuid()) : new OverlayFailedEvent(effect.BatchId);
            var transition = _engine.Reduce(_state, ev, now);
            if (transition.Rejection is null)
            {
                ApplyTransition(transition, now);
                await PersistAsync(BuildBatch(null, now), now);
                Publish();
                UpdateOverlay();
            }
            return true;
        }, true);
    }

    public void PostSystemEvent(SystemSignal signal)
    {
        if (_shutdown) return;
        var resumes = signal.Kind is SystemSignalKind.Unlock or SystemSignalKind.Resume or SystemSignalKind.SessionConnected;
        if (!resumes) InvalidateAndClose(null, OverlayCloseReason.Interrupted);
        _ = Queue(async () =>
        {
            if (!_initialized || _shutdown) return false;
            if (resumes) { _desktopAvailable = true; Publish(); return true; }
            if (signal.Kind is SystemSignalKind.Lock or SystemSignalKind.Suspend or SystemSignalKind.SessionDisconnected or SystemSignalKind.SessionSwitch or SystemSignalKind.Logoff) _desktopAvailable = false;
            SessionEvent ev = signal.Kind == SystemSignalKind.DisplaysChanged
                ? new DisplayChangedEvent(Guid.NewGuid())
                : new SystemInterruptedEvent(signal.Kind is SystemSignalKind.ClockChanged or SystemSignalKind.TimeZoneChanged ? PauseReason.ClockChanged : PauseReason.SystemInterrupted, true);
            var transition = _engine.Reduce(_state, ev, signal.Clock);
            if (transition.Rejection is null)
            {
                ApplyTransition(transition, signal.Clock); await PersistAsync(BuildBatch(null, signal.Clock), signal.Clock);
                if (_pending.Count == 0) RunShowEffects(transition);
                Publish();
            }
            return true;
        }, true);
    }

    private void OnOverlayAction(OverlayAction action)
    {
        var state = Volatile.Read(ref _state);
        if (action.Action != OverlayActionKind.EmergencyExit &&
            (action.BatchId != state.OverlayBatchId || action.SessionId != state.SessionId || _invalidBatches.ContainsKey(action.BatchId))) return;
        WorkClockCommand? command = action.Action switch
        {
            OverlayActionKind.EmergencyExit => new EmergencyExit(action.SessionId, action.BatchId),
            OverlayActionKind.SelectPrompt when state.Phase == SessionPhase.Resting => new SelectPrompt(action.PromptId ?? ""),
            OverlayActionKind.BeginMemo when state.Phase == SessionPhase.Resting => new BeginBreakMemo(),
            OverlayActionKind.ConfirmMemo when state.Phase == SessionPhase.EditingRestMemo && action.Memo is { } memo =>
                new CompleteBreakMemo(memo),
            OverlayActionKind.ContinueAfterBreak when state.Phase == SessionPhase.AwaitingCheckIn =>
                new SubmitCheckInAndContinue(action.SessionId, action.ActivityIds ?? [], action.OtherActivity),
            OverlayActionKind.FinishBreakForNow when state.Phase == SessionPhase.AwaitingCheckIn =>
                new SaveCheckInAndStay(action.SessionId, action.ActivityIds ?? [], action.OtherActivity),
            _ => null
        };
        if (command is null) return;
        var envelope = new CommandEnvelope(Guid.NewGuid(), command, action.SessionId, null);
        if (command is EmergencyExit) _ = HandleAsync(envelope);
        else
        {
            var captured = _clock.Read();
            _ = Queue(async () =>
            {
                if (_state.OverlayBatchId != action.BatchId || _invalidBatches.ContainsKey(action.BatchId))
                    return Reject(ErrorCode.StaleCommand);
                var result = await HandleCoreAsync(envelope, captured);
                if (command is BeginBreakMemo or CompleteBreakMemo) UpdateOverlay();
                if (result.Disposition == CommandDisposition.Rejected && _state.Phase == SessionPhase.AwaitingCheckIn &&
                    _state.OverlayBatchId == action.BatchId)
                {
                    // The fullscreen controls accepted this click. Return to the main window if
                    // the command could not proceed and the completed round still awaits input.
                    CloseCheckInOverlay();
                    _state = _state with { OverlayBatchId = null };
                    Publish();
                }
                return result;
            });
        }
    }

    private void InvalidateAndClose(Guid? batch, OverlayCloseReason reason)
    {
        if (batch is Guid id)
        {
            if (!_invalidBatches.TryAdd(id, 0)) return;
        }
        else if (_state.OverlayBatchId is Guid current) _invalidBatches.TryAdd(current, 0);
        if (batch is Guid specified)
        { if (_presentations.TryGetValue(specified, out var pending)) { try { pending.Cancel(); } catch (ObjectDisposedException) { } } }
        else foreach (var pending in _presentations.Values) { try { pending.Cancel(); } catch (ObjectDisposedException) { } }
        try { _overlays.CloseAll(batch, reason); }
        catch (Exception error) { ErrorLog.Report("overlay.close", error); /* Exit remains possible even when a window has already disappeared. */ }
    }

    private IReadOnlySet<OverlayActionKind> OverlayActions() => _state.Phase switch
    {
        SessionPhase.Resting => RestActions,
        SessionPhase.EditingRestMemo => MemoActions,
        _ => PreparingRestActions
    };

    private static readonly IReadOnlySet<OverlayActionKind> RestActions =
        new[] { OverlayActionKind.EmergencyExit, OverlayActionKind.SelectPrompt, OverlayActionKind.BeginMemo }.ToFrozenSet();
    private static readonly IReadOnlySet<OverlayActionKind> MemoActions =
        new[] { OverlayActionKind.EmergencyExit, OverlayActionKind.ConfirmMemo }.ToFrozenSet();
    private static readonly IReadOnlySet<OverlayActionKind> PreparingRestActions =
        new[] { OverlayActionKind.EmergencyExit }.ToFrozenSet();
    private static readonly IReadOnlySet<OverlayActionKind> CheckInActions =
        new[] { OverlayActionKind.EmergencyExit, OverlayActionKind.ContinueAfterBreak, OverlayActionKind.FinishBreakForNow }.ToFrozenSet();

    private void CloseCheckInOverlay()
    {
        if (_state.Phase == SessionPhase.AwaitingCheckIn && _state.OverlayBatchId is Guid batch)
            InvalidateAndClose(batch, OverlayCloseReason.Completed);
    }

    private void UpdateOverlay()
    {
        if (_state.OverlayBatchId is not Guid batch || _invalidBatches.ContainsKey(batch)) return;
        if (_state.Phase is SessionPhase.Resting or SessionPhase.EditingRestMemo)
            _overlays.Update(new(batch, SegmentRemaining(), _prompt, OverlayActions()) { SegmentCaption = SegmentCaption(), Memo = _draft.Text });
        else if (_state.Phase == SessionPhase.AwaitingCheckIn && _persistence.Status == PersistenceStatus.Saved)
            _overlays.Update(new(batch, 0, null, CheckInActions)
            {
                CheckInActivities = _activities,
                CheckInLocalDate = _session?.EndedLocalDate
            });
    }

    public AppSnapshot ReadSnapshot() => Volatile.Read(ref _snapshot);

    private AppSnapshot BuildSnapshot()
    {
        var projection = _engine.Project(_state, _clock.Read());
        projection = projection with { AllowedActions = projection.AllowedActions.ToFrozenSet() };
        var allowed = new HashSet<CommandType>();
        if (_initialized && !_shutdown)
        {
            allowed.UnionWith([CommandType.SaveResumeNote, CommandType.UpdateSettings, CommandType.UpdateHistoricalCheckIn, CommandType.ClearHistory]);
            foreach (var action in projection.AllowedActions)
                allowed.Add(action switch { SessionAction.Start => CommandType.StartSession, SessionAction.Pause => CommandType.PauseSession,
                    SessionAction.Resume => CommandType.ResumeSession, SessionAction.BreakNow => CommandType.BreakNow, SessionAction.Delay => CommandType.DelayBreak,
                    SessionAction.Emergency => CommandType.EmergencyExit, _ => CommandType.EndPausedSession });
            if (_state.Phase == SessionPhase.Resting) allowed.Add(CommandType.SelectPrompt);
            if (CanResetPlan() && _persistence.Status == PersistenceStatus.Saved) allowed.Add(CommandType.ResetPlanProgress);
            if (_state.Phase == SessionPhase.AwaitingCheckIn) allowed.UnionWith([CommandType.SubmitCheckInAndContinue, CommandType.SaveCheckInAndStay, CommandType.DismissCheckIn]);
            if (_pending.Count > 0) allowed.IntersectWith([CommandType.PauseSession, CommandType.EmergencyExit, CommandType.EndPausedSession, CommandType.DismissCheckIn]);
            if (!_desktopAvailable) allowed.ExceptWith([CommandType.StartSession, CommandType.ResumeSession]);
        }
        var nextRound = _cycleSchedule?.Rounds[(int)_cycleCompletedRounds];
        return new(_viewRevision, projection, _state.SessionId, _pendingCheckIn, _draft.Text, _settings, _activities,
            _persistence, _persistence.FailureReason, allowed.ToFrozenSet())
        {
            NextWorkDurationMs = nextRound?.WorkMs ?? (_settings.CyclePlan is { } nextPlan ? nextPlan.WorkMinutes * 60_000L : _settings.WorkDurationMs),
            NextRestDurationMs = nextRound is { WorkMs: 0 }
                ? (_settings.CyclePlan!.MergeAdjacentRests ? nextRound.Rests.Sum(rest => rest.DurationMs) : nextRound.Rests[0].DurationMs) : 0,
            PlanProgress = BuildPlanProgress(),
            HasFullscreenCheckIn = _state.Phase == SessionPhase.AwaitingCheckIn &&
                _state.OverlayBatchId is Guid batch && !_invalidBatches.ContainsKey(batch)
        };
    }

    private void Publish(bool logicalChange = true)
    {
        if (logicalChange) _viewRevision++;
        var snapshot = BuildSnapshot(); Volatile.Write(ref _snapshot, snapshot);
        foreach (var observer in _observers.Values)
        {
            try { observer(snapshot); }
            catch (Exception error) { ErrorLog.Report("ui.observer", error); /* One UI observer cannot stop the coordinator. */ }
        }
    }

    public IDisposable SubscribeSnapshots(Action<AppSnapshot> observer)
    {
        ArgumentNullException.ThrowIfNull(observer); var id = Interlocked.Increment(ref _observerId);
        _observers[id] = observer; observer(ReadSnapshot()); return new Subscription(() => _observers.TryRemove(id, out _));
    }

    private sealed class Subscription(Action dispose) : IDisposable { public void Dispose() => dispose(); }
    private CommandResult Reject(ErrorCode error) => Result(CommandDisposition.Rejected, error);
    private CommandResult Result(CommandDisposition disposition, ErrorCode? error = null) => new(disposition, error, ReadSnapshot(), _persistence, error?.ToString());

    private Task<T> Queue<T>(Func<Task<T>> action, bool urgent = false)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        (urgent ? _urgent : _normal).Enqueue(async () =>
        {
            try { completion.TrySetResult(await action()); }
            catch (Exception exception) { completion.TrySetException(exception); }
        });
        _available.Release(); return completion.Task;
    }

    private async Task PumpAsync()
    {
        while (true)
        {
            await _available.WaitAsync();
            if (_urgent.TryDequeue(out var action) || _normal.TryDequeue(out action)) await action();
        }
    }

    public async Task<ShutdownReport> ShutdownAsync(TimeSpan deadline)
    {
        InvalidateAndClose(null, OverlayCloseReason.Shutdown);
        _pulseSubscription?.Dispose(); _systemSubscription?.Dispose(); _overlaySubscription?.Dispose();
        var save = Queue(async () =>
        {
            if (_initialized)
            {
                var now = _clock.Read(); var transition = _engine.Reduce(_state, new SystemInterruptedEvent(PauseReason.SystemInterrupted, true), now);
                if (transition.Rejection is null) { ApplyTransition(transition, now); await PersistAsync(BuildBatch(null, now), now); }
            }
            _shutdown = true; Publish(); return _pending.Count == 0;
        }, true);
        try
        {
            var saved = await save.WaitAsync(TimeSpan.FromMilliseconds(Math.Clamp(deadline.TotalMilliseconds, 1, 1000)));
            return new(true, saved, saved ? null : "部分记录尚未保存。");
        }
        catch (TimeoutException) { _shutdown = true; return new(true, false, "保存超时，窗口已关闭。"); }
    }
}
