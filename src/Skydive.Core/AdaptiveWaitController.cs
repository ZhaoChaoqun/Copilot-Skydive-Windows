using System.Diagnostics;

namespace Skydive.Core;

/// <summary>
/// Thread-safe turn-epoch coordinator allowing off-thread sleeps (adaptive sleep, inter-command settle,
/// post-action settle, launcher focus polling) to wake immediately (&lt; 5ms) whenever the turn epoch advances
/// (aligned 1:1 with macOS PR #41 `TurnEpochCoordinator`).
/// </summary>
public sealed class TurnEpochCoordinator
{
    private readonly object _gate = new();
    private long _epoch;
    private long _nextWaiterId;
    private readonly Dictionary<long, Action> _waiters = [];

    public long CurrentEpoch
    {
        get
        {
            lock (_gate)
                return _epoch;
        }
    }

    public long Advance()
    {
        long nextEpoch;
        Action[] callbacks;
        lock (_gate)
        {
            nextEpoch = ++_epoch;
            callbacks = _waiters.Count > 0 ? _waiters.Values.ToArray() : [];
            _waiters.Clear();
        }

        foreach (var cancel in callbacks)
        {
            try { cancel(); } catch { }
        }
        return nextEpoch;
    }

    public long? RegisterCancelHandler(long expectedEpoch, Action onCancel)
    {
        ArgumentNullException.ThrowIfNull(onCancel);
        lock (_gate)
        {
            if (_epoch != expectedEpoch)
                return null;
            long id = ++_nextWaiterId;
            _waiters[id] = onCancel;
            return id;
        }
    }

    public void UnregisterCancelHandler(long id)
    {
        lock (_gate)
            _waiters.Remove(id);
    }
}

/// <summary>
/// Pure, app-agnostic early-exit detector for long `sleep` / `wait` durations (&gt;= 500ms)
/// using only foreground PID transitions and 32x20 luma thumbnail MAD (aligned 1:1 with macOS PR #41 `EarlyExitWaitDetector`).
/// </summary>
public struct EarlyExitWaitDetector
{
    public const double ActivationThresholdMs = 500.0;
    public const double PollIntervalMs = 100.0;
    public const double MinFloorMs = 200.0;
    public const double MacroJumpThreshold = 8.0;
    public const double SettleThreshold = 2.2;
    public const double SteadyMotionCeiling = 18.0;
    public const double NoSwitchSteadyMotionCeiling = 14.0;

    private readonly int? _baselinePid;
    private readonly byte[]? _baselineThumb;
    private byte[]? _previousThumb;
    private double? _appSwitchElapsedMs;
    private double? _macroJumpElapsedMs;
    private int _consecutiveQuietFrames;
    private int _consecutiveSteadyFrames;

    public EarlyExitWaitDetector(int? baselinePid, byte[]? baselineThumb)
    {
        _baselinePid = baselinePid;
        _baselineThumb = baselineThumb;
        _previousThumb = baselineThumb;
        _appSwitchElapsedMs = null;
        _macroJumpElapsedMs = null;
        _consecutiveQuietFrames = 0;
        _consecutiveSteadyFrames = 0;
    }

    public bool Observe(double elapsedMs, int? currentPid, byte[]? currentThumb)
    {
        if (_baselinePid is { } basePid && currentPid is { } curPid && curPid != basePid && _appSwitchElapsedMs is null)
            _appSwitchElapsedMs = elapsedMs;

        double? interFrameMad = null;
        if (currentThumb is not null)
        {
            if (_baselineThumb is not null && _macroJumpElapsedMs is null)
            {
                double baseMad = LumaThumbnailMetrics.ComputeMeanAbsDiff(currentThumb, _baselineThumb);
                if (baseMad >= MacroJumpThreshold)
                    _macroJumpElapsedMs = elapsedMs;
            }

            if (_previousThumb is not null)
            {
                double delta = LumaThumbnailMetrics.ComputeMeanAbsDiff(currentThumb, _previousThumb);
                interFrameMad = delta;
                if (delta <= SettleThreshold)
                    _consecutiveQuietFrames++;
                else
                    _consecutiveQuietFrames = 0;

                if (delta <= SteadyMotionCeiling)
                    _consecutiveSteadyFrames++;
                else
                    _consecutiveSteadyFrames = 0;
            }

            _previousThumb = currentThumb;
        }

        if (elapsedMs < MinFloorMs)
            return false;

        if (_appSwitchElapsedMs is null && _macroJumpElapsedMs is null)
            return false;

        // Path 1: Static / standard UI settled after transition (2 consecutive quiet frames).
        if (_consecutiveQuietFrames >= 2)
            return true;

        // Path 2: Foreground app switched + live/continuous-motion surface (e.g. camera, video, animation).
        if (_appSwitchElapsedMs is { } switchAt)
        {
            double sinceSwitch = elapsedMs - switchAt;
            if (sinceSwitch >= 400.0 && (_macroJumpElapsedMs is not null || sinceSwitch >= 600.0))
            {
                if (currentThumb is null || _consecutiveSteadyFrames >= 3)
                    return true;
            }
        }

        // Path 3: Same-app macro visual jump followed by sustained bounded motion for >= 400ms.
        if (_macroJumpElapsedMs is { } jumpAt &&
            elapsedMs - jumpAt >= 400.0 &&
            interFrameMad is { } mad &&
            mad <= NoSwitchSteadyMotionCeiling &&
            _consecutiveSteadyFrames >= 4)
        {
            return true;
        }

        return false;
    }
}

/// <summary>
/// Focused coordinator for turn-epoch sleeps, deduplicated 25ms/30ms/80ms inter-command pacing,
/// motion-stabilized early post-action capture, and guarded rapid-press micro-batch watchdog state
/// (aligned with macOS PR #36 + PR #41 `AdaptiveWaitController`).
/// </summary>
public sealed class AdaptiveWaitController
{
    public const int FastPostActionSettleMs = 100;
    public const int UiTriggerTransitionSettleMs = 80;
    public const int KeyboardPacingSettleMs = 30;
    public const int WindowTransitionSettleMs = 280;

    private readonly TurnEpochCoordinator _epochCoordinator;
    private readonly IDesktopEnvironment _desktop;
    private readonly ITelemetrySink _telemetry;
    private readonly AgentSessionOptions _options;

    public AdaptiveWaitController(
        TurnEpochCoordinator epochCoordinator,
        IDesktopEnvironment desktop,
        ITelemetrySink telemetry,
        AgentSessionOptions options)
    {
        _epochCoordinator = epochCoordinator ?? throw new ArgumentNullException(nameof(epochCoordinator));
        _desktop = desktop ?? throw new ArgumentNullException(nameof(desktop));
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public TurnEpochCoordinator EpochCoordinator => _epochCoordinator;

    /// <summary>
    /// Computes pure inter-command transition settle delay (ms) between consecutive commands in a batch:
    /// - Explicit wait/control commands or pointer chaining (`move -> click/hold/release`, `hold -> move`): `0ms`.
    /// - Consecutive rapid unmodified `press` commands (arrows/letters/digits/space, no modifiers held, excluding
    ///   `return`/`enter`/`tab`/`escape`): `0ms` here because `DesktopActions.PressKeyAsync` applies the single
    ///   deduplicated ~25ms/key cadence (preventing double-sleeping, PR #36).
    /// - UI triggers (`click` / `hotkey`) followed by another action: `ClickOrHotkeySettleMs` (default 80ms).
    /// - Other consecutive keyboard commands (boundary keys, modified chords, `press <-> text`, `text <-> text`):
    ///   `KeystrokeSettleMs` (default 30ms).
    /// </summary>
    public int ComputeInterCommandPacingMs(
        WireAction current,
        WireAction next,
        IReadOnlyCollection<string>? heldInputs = null)
    {
        if (next is WaitAction or SayAction or DoneAction or TaskActivateAction or TaskDismissAction or TaskFinishAction)
            return 0;

        if (current is MoveAction && next is ClickAction or HoldAction or ReleaseAction)
            return 0;

        if (current is HoldAction && next is MoveAction)
            return 0;

        if (current is ClickAction or HotkeyAction)
            return Math.Max(0, _options.ClickOrHotkeySettleMs);

        if (PressPacingProfile.IsRapidUnmodifiedPress(current, heldInputs) &&
            PressPacingProfile.IsRapidUnmodifiedPress(next, heldInputs))
        {
            return 0;
        }

        if (current is PressKeysAction or TextAction && next is PressKeysAction or TextAction)
            return Math.Max(0, _options.KeystrokeSettleMs);

        return 0;
    }

    /// <summary>
    /// Returns <c>true</c> ONLY when every observation-requiring executed command in the batch is a rapid
    /// unmodified `press` command (excluding modified shortcuts, `return`/`tab`/`escape`, `text`, pointer,
    /// hotkey, and wait commands), qualifying for motion-stabilized early capture (PR #36).
    /// </summary>
    public static bool IsRapidKeyboardContinuation(
        IReadOnlyList<WireCommand> executedCommands,
        IWireProtocol wire,
        IReadOnlyCollection<string>? heldInputs = null)
    {
        ArgumentNullException.ThrowIfNull(executedCommands);
        ArgumentNullException.ThrowIfNull(wire);

        int observedCount = 0;
        foreach (var cmd in executedCommands)
        {
            if (!wire.RequiresPostActionObservation(cmd.ToolName))
                continue;
            observedCount++;
            if (!PressPacingProfile.IsRapidUnmodifiedPress(cmd.Action, heldInputs))
                return false;
        }
        return observedCount > 0;
    }

    /// <summary>
    /// Epoch-aware sleep waking immediately when either <paramref name="ct"/> cancels or
    /// <see cref="TurnEpochCoordinator"/> advances past <paramref name="expectedEpoch"/>.
    /// </summary>
    public async Task<bool> SleepCheckingEpochAsync(int delayMs, long expectedEpoch, CancellationToken ct)
    {
        if (delayMs <= 0)
            return !ct.IsCancellationRequested && _epochCoordinator.CurrentEpoch == expectedEpoch;
        if (ct.IsCancellationRequested || _epochCoordinator.CurrentEpoch != expectedEpoch)
            return false;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long? token = _epochCoordinator.RegisterCancelHandler(expectedEpoch, () =>
        {
            try { linkedCts.Cancel(); } catch { }
        });
        if (token is null)
            return false;

        try
        {
            await Task.Delay(delayMs, linkedCts.Token).ConfigureAwait(false);
            return !ct.IsCancellationRequested && _epochCoordinator.CurrentEpoch == expectedEpoch;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _epochCoordinator.UnregisterCancelHandler(token.Value);
        }
    }

    /// <summary>
    /// Runs sequence-aware 32x20 motion-stabilized early capture wait before grabbing the post-action screenshot
    /// on rapid unmodified keyboard batches (PR #36). Returns <c>true</c> when motion stabilization handled settle
    /// (stabilized early or capped cleanly), or <c>false</c> when stream thumbnails are unavailable (caller falls back).
    /// </summary>
    public async Task<bool> TryMotionStabilizedSettleAsync(
        byte[]? baselineThumb,
        long expectedEpoch,
        int turnId,
        CancellationToken ct)
    {
        var outcome = await MotionStabilizationDetector.WaitAsync(
            sampleFrame: () =>
            {
                var sample = _desktop.GetLatestStreamThumbnail();
                return sample is null ? null : (sample.Thumbnail, (long?)sample.Sequence);
            },
            sleepMs: ms => SleepCheckingEpochAsync(ms, expectedEpoch, ct),
            baselineThumb: baselineThumb,
            nowMs: () => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency,
            isCancelled: () => ct.IsCancellationRequested || _epochCoordinator.CurrentEpoch != expectedEpoch)
            .ConfigureAwait(false);

        if (outcome.Reason == MotionStabilizationReason.Unavailable)
            return false;

        if (outcome.Reason == MotionStabilizationReason.Cancelled)
            throw new OperationCanceledException(ct);

        _telemetry.RecordEvent("capture.motion_stabilized_settle", turnId, new Dictionary<string, object?>
        {
            ["reason"] = outcome.ReasonTag,
            ["elapsed_ms"] = (int)Math.Round(outcome.ElapsedMs),
            ["polls"] = outcome.Polls,
            ["saw_motion"] = outcome.SawMotion
        });
        return true;
    }

    /// <summary>
    /// Per-batch state container for <see cref="RapidPressBurstWatchdog"/> pre-step &amp; post-step evaluation.
    /// </summary>
    public sealed class RapidPressBurstBatchState
    {
        public RapidPressBurstWatchdog Watchdog { get; } = new();
        public int ConsecutiveRapidPressCount { get; set; }
        public int RunInitialPid { get; set; }
        public RapidPressBurstWatchdog.ThumbnailReading? RunInitialReading { get; set; }
        public byte[]? BatchBaselineThumb { get; set; }

        public void ResetRun()
        {
            Watchdog.Reset();
            ConsecutiveRapidPressCount = 0;
            RunInitialPid = 0;
            RunInitialReading = null;
        }
    }

    public RapidPressBurstWatchdog.ThumbnailReading? SampleWatchdogThumbnail()
    {
        var sample = _desktop.GetLatestStreamThumbnail();
        if (sample is null)
            return null;
        return new RapidPressBurstWatchdog.ThumbnailReading(
            sample.Thumbnail,
            sample.Sequence >= 0 ? sample.Sequence : null,
            sample.TimestampSeconds);
    }

    public RapidPressBurstWatchdog.AbortDecision? PrepareRapidPressPreStep(
        RapidPressBurstBatchState state,
        WireCommand command,
        IReadOnlyList<WireCommand> batchCommands,
        int currentIndex,
        IReadOnlyCollection<string>? heldInputs)
    {
        bool isRapidPress = PressPacingProfile.IsRapidUnmodifiedPress(command.Action, heldInputs);
        int frontBeforePid = _desktop.ActiveExternalProcessId;

        if (!isRapidPress)
        {
            state.ResetRun();
            return null;
        }

        if (state.ConsecutiveRapidPressCount == 0)
        {
            state.RunInitialPid = frontBeforePid;
            state.RunInitialReading = SampleWatchdogThumbnail();
        }

        int queuedAhead = RapidPressBurstWatchdog.CountLeadingRapidUnmodifiedPresses(
            batchCommands, currentIndex + 1, heldInputs);
        int projectedBurstLength = state.ConsecutiveRapidPressCount + 1 + queuedAhead;

        if (state.Watchdog.IsActive)
        {
            var preAbort = state.Watchdog.CheckPreStepAbort(frontBeforePid, 1 + queuedAhead);
            if (preAbort is not null)
                return preAbort;
        }
        else if (projectedBurstLength >= RapidPressBurstWatchdog.MinimumBurstLength)
        {
            int initialPid = state.RunInitialPid != 0 ? state.RunInitialPid : frontBeforePid;
            state.Watchdog.BeginIfNeeded(
                initialPid,
                state.RunInitialReading ?? SampleWatchdogThumbnail(),
                priorExecutedSteps: state.ConsecutiveRapidPressCount);

            if (state.ConsecutiveRapidPressCount > 0 &&
                initialPid > 0 &&
                frontBeforePid > 0 &&
                frontBeforePid != initialPid)
            {
                return new RapidPressBurstWatchdog.AbortDecision(
                    RapidPressBurstAbortReason.ForegroundAppChanged,
                    AbortedCount: 1 + queuedAhead,
                    ExecutedInBurst: state.ConsecutiveRapidPressCount,
                    Diagnostic: RapidPressBurstWatchdog.FormatDiagnostic(
                        RapidPressBurstAbortReason.ForegroundAppChanged,
                        1 + queuedAhead));
            }
        }

        // Refresh pre-command baseline before each rapid unmodified press so motion-stabilized early
        // capture compares against the immediately preceding step rather than a stale step-1 baseline.
        if (_desktop.GetLatestStreamThumbnail() is { } latestSample)
            state.BatchBaselineThumb = latestSample.Thumbnail;

        return null;
    }

    public RapidPressBurstWatchdog.AbortDecision? RecordRapidPressPostStep(
        RapidPressBurstBatchState state,
        WireCommand command,
        IReadOnlyList<WireCommand> batchCommands,
        int currentIndex,
        IReadOnlyCollection<string>? heldInputs,
        double stepStartedAtSeconds)
    {
        if (!PressPacingProfile.IsRapidUnmodifiedPress(command.Action, heldInputs))
            return null;

        state.ConsecutiveRapidPressCount++;
        if (!state.Watchdog.IsActive)
            return null;

        int remainingRapid = RapidPressBurstWatchdog.CountLeadingRapidUnmodifiedPresses(
            batchCommands, currentIndex + 1, heldInputs);
        return state.Watchdog.RecordExecutedStep(
            currentPid: _desktop.ActiveExternalProcessId,
            reading: SampleWatchdogThumbnail(),
            stepStartedAtSeconds: stepStartedAtSeconds,
            nowSeconds: StreamThumbnailBuffer.MonotonicNowSeconds(),
            remainingQueuedPressCount: remainingRapid);
    }
}
