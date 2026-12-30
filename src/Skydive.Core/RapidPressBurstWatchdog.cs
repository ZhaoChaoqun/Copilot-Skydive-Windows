using System.Diagnostics;

namespace Skydive.Core;

/// <summary>
/// Keystroke timing profile for `press` commands (aligned 1:1 with macOS PR #36 `DesktopInput.PressPacing`).
/// Rapid unmodified regular single-key presses use a deduplicated ~25ms/key cadence (10ms hold + 15ms settle),
/// while modified chords, standalone modifiers, and UI-boundary keys (`return`/`enter`, `tab`, `escape`)
/// retain full safe pacing (~42ms).
/// </summary>
public readonly record struct PressPacingProfile(
    int KeyDownHoldMs,
    int PostKeyUpSettleMs,
    bool IsRapidUnmodified)
{
    public int TotalMs => KeyDownHoldMs + PostKeyUpSettleMs;

    /// <summary>Single clean OS-safe cadence (~25ms/key) for rapid unmodified regular keys without double-sleeping.</summary>
    public static PressPacingProfile RapidUnmodified { get; } = new(KeyDownHoldMs: 10, PostKeyUpSettleMs: 15, IsRapidUnmodified: true);

    /// <summary>Full safe cadence (~42ms) for modified chords, standalone modifiers, and UI-boundary keys.</summary>
    public static PressPacingProfile Standard { get; } = new(KeyDownHoldMs: 18, PostKeyUpSettleMs: 24, IsRapidUnmodified: false);

    private static readonly HashSet<string> BoundaryKeyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "return", "enter", "tab", "escape", "esc"
    };

    private static readonly HashSet<string> ModifierKeyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "shift", "lshift", "rshift",
        "ctrl", "control", "lctrl", "rctrl",
        "alt", "option", "lalt", "ralt",
        "win", "windows", "lwin", "rwin", "super", "meta", "cmd", "command"
    };

    private static readonly HashSet<string> SymbolicShortcutNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "show_desktop", "task_view", "desktop_left", "desktop_right", "search", "spotlight"
    };

    public static bool HasHeldModifier(IReadOnlyCollection<string>? heldInputs)
    {
        if (heldInputs is null || heldInputs.Count == 0)
            return false;

        foreach (string held in heldInputs)
        {
            if (ModifierKeyNames.Contains(held.Trim()))
                return true;
        }
        return false;
    }

    public static bool IsRapidUnmodifiedPress(string? keyName, IReadOnlyCollection<string>? heldInputs = null)
    {
        if (string.IsNullOrWhiteSpace(keyName))
            return false;

        string trimmed = keyName.Trim();
        if (trimmed.Contains('+', StringComparison.Ordinal))
            return false;
        if (BoundaryKeyNames.Contains(trimmed) ||
            ModifierKeyNames.Contains(trimmed) ||
            SymbolicShortcutNames.Contains(trimmed))
        {
            return false;
        }

        return !HasHeldModifier(heldInputs);
    }

    public static bool IsRapidUnmodifiedPress(WireAction? action, IReadOnlyCollection<string>? heldInputs = null) =>
        action is PressKeysAction press && IsRapidUnmodifiedPress(press.Key, heldInputs);

    public static PressPacingProfile Resolve(string? keyName, IReadOnlyCollection<string>? heldInputs = null) =>
        IsRapidUnmodifiedPress(keyName, heldInputs) ? RapidUnmodified : Standard;

    public static PressPacingProfile Resolve(WireAction? action, IReadOnlyCollection<string>? heldInputs = null) =>
        IsRapidUnmodifiedPress(action, heldInputs) ? RapidUnmodified : Standard;
}

/// <summary>
/// Pure 32x20 luma thumbnail diff metrics (global MAD + 4x4 local max-block MAD, PR #36).
/// </summary>
public static class LumaThumbnailMetrics
{
    public const int DefaultWidth = 32;
    public const int DefaultHeight = 20;
    public const int DefaultBlockSize = 4;

    public static double ComputeMeanAbsDiff(byte[]? a, byte[]? b)
    {
        if (a is null || b is null)
            return 255.0;
        if (a.Length == 0 && b.Length == 0)
            return 0.0;
        if (a.Length != b.Length)
            return 255.0;

        long total = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = a[i] - b[i];
            total += d >= 0 ? d : -d;
        }
        return total / (double)a.Length;
    }

    /// <summary>
    /// Computes the maximum per-block Mean Absolute Difference (0..255) across non-overlapping
    /// <paramref name="blockSize"/>x<paramref name="blockSize"/> tiles (default 32x20 -> 8x5 = 40 tiles of 4x4 pixels).
    /// Avoids whole-screen averaging diluting a ~25% active region while averaging 16 pixels per tile to reject jitter.
    /// </summary>
    public static double ComputeMaxBlockMad(
        byte[]? a,
        byte[]? b,
        int width = DefaultWidth,
        int height = DefaultHeight,
        int blockSize = DefaultBlockSize)
    {
        if (a is null || b is null || a.Length != b.Length || a.Length == 0)
            return 255.0;
        if (width <= 0 || height <= 0 || blockSize <= 0 || a.Length < width * height)
            return ComputeMeanAbsDiff(a, b);

        double maxMad = 0.0;
        for (int by = 0; by < height; by += blockSize)
        {
            int yEnd = Math.Min(by + blockSize, height);
            for (int bx = 0; bx < width; bx += blockSize)
            {
                int xEnd = Math.Min(bx + blockSize, width);
                long sum = 0;
                int count = 0;
                for (int y = by; y < yEnd; y++)
                {
                    int rowOffset = y * width;
                    for (int x = bx; x < xEnd; x++)
                    {
                        int d = a[rowOffset + x] - b[rowOffset + x];
                        sum += d >= 0 ? d : -d;
                        count++;
                    }
                }
                if (count > 0)
                {
                    double mad = sum / (double)count;
                    if (mad > maxMad)
                        maxMad = mad;
                }
            }
        }
        return maxMad;
    }
}

public sealed record StreamThumbnailSample(
    long Sequence,
    nint DisplayHandle,
    double TimestampSeconds,
    byte[] Thumbnail);

/// <summary>
/// Thread-safe ring buffer and liveness tracker for live 32x20 stream luma thumbnails (PR #36).
/// Tracks <see cref="LastAliveTimestampSeconds"/> across idle callbacks so static thumbnails remain valid across 2-3s LLM TTFT.
/// </summary>
public sealed class StreamThumbnailBuffer
{
    private readonly object _gate = new();
    private readonly List<StreamThumbnailSample> _samples = [];
    private readonly int _capacity;

    public StreamThumbnailBuffer(int capacity = 8)
    {
        _capacity = Math.Max(1, capacity);
    }

    public int Capacity => _capacity;
    public bool IsRunning { get { lock (_gate) return _isRunning; } }
    public nint DisplayHandle { get { lock (_gate) return _displayHandle; } }
    public bool ExcludedSelf { get { lock (_gate) return _excludedSelf; } }
    public long Sequence { get { lock (_gate) return _sequence; } }
    public double LastAliveTimestampSeconds { get { lock (_gate) return _lastAliveTimestampSeconds; } }

    private bool _isRunning;
    private nint _displayHandle;
    private bool _excludedSelf;
    private long _sequence;
    private double _lastAliveTimestampSeconds;

    public static double MonotonicNowSeconds() =>
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    public static bool IsSampleFresh(
        double sampleTimestampSeconds,
        double lastAliveTimestampSeconds,
        double? nowSeconds = null,
        double maxAgeSeconds = 2.0)
    {
        double now = nowSeconds ?? MonotonicNowSeconds();
        double freshest = Math.Max(sampleTimestampSeconds, lastAliveTimestampSeconds);
        return freshest > 0.0 && (now - freshest) < maxAgeSeconds;
    }

    public void Start(nint displayHandle, bool excludedSelf, double? nowSeconds = null)
    {
        double now = nowSeconds ?? MonotonicNowSeconds();
        lock (_gate)
        {
            _isRunning = true;
            _displayHandle = displayHandle;
            _excludedSelf = excludedSelf;
            _lastAliveTimestampSeconds = now;
        }
    }

    public void RecordIdleHeartbeat(double? nowSeconds = null)
    {
        double now = nowSeconds ?? MonotonicNowSeconds();
        lock (_gate)
        {
            if (!_isRunning)
                return;
            _lastAliveTimestampSeconds = Math.Max(_lastAliveTimestampSeconds, now);
        }
    }

    public StreamThumbnailSample? RecordFrame(byte[] thumbnail, double? nowSeconds = null)
    {
        if (thumbnail is null || thumbnail.Length == 0)
            return null;

        double now = nowSeconds ?? MonotonicNowSeconds();
        lock (_gate)
        {
            if (!_isRunning)
                return null;
            _sequence++;
            _lastAliveTimestampSeconds = Math.Max(_lastAliveTimestampSeconds, now);
            var sample = new StreamThumbnailSample(_sequence, _displayHandle, now, thumbnail);
            _samples.Add(sample);
            if (_samples.Count > _capacity)
                _samples.RemoveRange(0, _samples.Count - _capacity);
            return sample;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _isRunning = false;
            _displayHandle = 0;
            _excludedSelf = false;
            _lastAliveTimestampSeconds = 0;
            _samples.Clear();
        }
    }

    public StreamThumbnailSample? GetLatestSample(
        nint? targetDisplayHandle = null,
        double? nowSeconds = null,
        double maxAgeSeconds = 2.0)
    {
        double now = nowSeconds ?? MonotonicNowSeconds();
        lock (_gate)
        {
            if (!_isRunning || !_excludedSelf)
                return null;
            if (targetDisplayHandle is { } tid && tid != 0 && _displayHandle != tid)
                return null;
            if (_samples.Count == 0)
                return null;
            var latest = _samples[^1];
            return IsSampleFresh(latest.TimestampSeconds, _lastAliveTimestampSeconds, now, maxAgeSeconds)
                ? latest
                : null;
        }
    }

    public IReadOnlyList<StreamThumbnailSample> GetRecentSamples(
        nint? targetDisplayHandle = null,
        double? nowSeconds = null,
        double maxAgeSeconds = 2.0)
    {
        double now = nowSeconds ?? MonotonicNowSeconds();
        lock (_gate)
        {
            if (!_isRunning || !_excludedSelf || _samples.Count == 0)
                return Array.Empty<StreamThumbnailSample>();
            if (targetDisplayHandle is { } tid && tid != 0 && _displayHandle != tid)
                return Array.Empty<StreamThumbnailSample>();
            var latest = _samples[^1];
            return IsSampleFresh(latest.TimestampSeconds, _lastAliveTimestampSeconds, now, maxAgeSeconds)
                ? _samples.ToArray()
                : Array.Empty<StreamThumbnailSample>();
        }
    }
}

public enum MotionStabilizationReason
{
    StabilizedEarly,
    Capped,
    Unavailable,
    Cancelled
}

public readonly record struct MotionStabilizationOutcome(
    MotionStabilizationReason Reason,
    double ElapsedMs,
    int Polls,
    bool SawMotion,
    double? LastMaxBlockMad)
{
    public string ReasonTag => Reason switch
    {
        MotionStabilizationReason.StabilizedEarly => "stabilized_early",
        MotionStabilizationReason.Capped => "capped",
        MotionStabilizationReason.Unavailable => "unavailable",
        MotionStabilizationReason.Cancelled => "cancelled",
        _ => "unavailable"
    };
}

public enum MotionStabilizationStepResult
{
    KeepWaiting,
    StabilizedEarly,
    Capped
}

/// <summary>
/// A new quiet frame can finish observed motion. Before any motion, wait a full
/// quiet window so a low-diff frame preceding the actual repaint cannot end the wait.
/// </summary>
public struct MotionStabilizationDetector
{
    public const double DefaultPollIntervalMs = 16.0;
    public const double DefaultMinFloorMs = 32.0;
    public const double DefaultMaxWaitMs = 120.0;
    public const double DefaultNoDamageQuietMs = 95.0;
    public const double DefaultMotionThreshold = 4.0;
    public const double DefaultSettleThreshold = 3.0;
    public const int DefaultRequiredStableFrames = 1;

    private readonly byte[] _baselineThumb;
    private byte[] _previousThumb;
    private long? _lastSequence;
    private double _lastNonQuietMs;

    public double MinFloorMs { get; }
    public double MaxWaitMs { get; }
    public double NoDamageQuietMs { get; }
    public double MotionThreshold { get; }
    public double SettleThreshold { get; }
    public int RequiredStableFrames { get; }
    public bool SawMotion { get; private set; }
    public int ConsecutiveStableFrames { get; private set; }
    public double LastMaxBlockMad { get; private set; }

    public MotionStabilizationDetector(
        byte[] baselineThumb,
        long? initialSequence = null,
        double minFloorMs = DefaultMinFloorMs,
        double maxWaitMs = DefaultMaxWaitMs,
        double noDamageQuietMs = DefaultNoDamageQuietMs,
        double motionThreshold = DefaultMotionThreshold,
        double settleThreshold = DefaultSettleThreshold,
        int requiredStableFrames = DefaultRequiredStableFrames)
    {
        _baselineThumb = baselineThumb ?? throw new ArgumentNullException(nameof(baselineThumb));
        _previousThumb = baselineThumb;
        _lastSequence = initialSequence;
        _lastNonQuietMs = 0.0;
        MinFloorMs = Math.Max(0.0, minFloorMs);
        MaxWaitMs = Math.Max(1.0, maxWaitMs);
        NoDamageQuietMs = Math.Max(0.0, noDamageQuietMs);
        MotionThreshold = Math.Max(0.0, motionThreshold);
        SettleThreshold = Math.Max(0.0, settleThreshold);
        RequiredStableFrames = Math.Max(1, requiredStableFrames);
        SawMotion = false;
        ConsecutiveStableFrames = 0;
        LastMaxBlockMad = 0.0;
    }

    public void SeedInitialObservation(byte[] currentThumb, long? sequence = null)
    {
        double diff = LumaThumbnailMetrics.ComputeMaxBlockMad(currentThumb, _baselineThumb);
        LastMaxBlockMad = diff;
        if (diff >= MotionThreshold)
            SawMotion = true;
        _previousThumb = currentThumb;
        _lastSequence = sequence;
        _lastNonQuietMs = 0.0;
    }

    public MotionStabilizationStepResult Observe(double elapsedMs, byte[] currentThumb, long? sequence = null)
    {
        double quietFloor = Math.Max(MinFloorMs, NoDamageQuietMs);
        if (sequence.HasValue && sequence == _lastSequence)
        {
            // A WGC heartbeat keeps the old sample alive; it is not a new post-motion frame.
            if (!SawMotion && elapsedMs - _lastNonQuietMs >= quietFloor)
            {
                LastMaxBlockMad = 0.0;
                return MotionStabilizationStepResult.StabilizedEarly;
            }
            return elapsedMs >= MaxWaitMs
                ? MotionStabilizationStepResult.Capped
                : MotionStabilizationStepResult.KeepWaiting;
        }

        double stepDiff = LumaThumbnailMetrics.ComputeMaxBlockMad(currentThumb, _previousThumb);
        double baseDiff = LumaThumbnailMetrics.ComputeMaxBlockMad(currentThumb, _baselineThumb);
        LastMaxBlockMad = stepDiff;
        bool motionStarted = !SawMotion && (stepDiff >= MotionThreshold || baseDiff >= MotionThreshold);
        SawMotion |= motionStarted;

        if (!motionStarted && stepDiff < SettleThreshold)
            ConsecutiveStableFrames++;
        else
        {
            ConsecutiveStableFrames = 0;
            _lastNonQuietMs = elapsedMs;
        }

        _previousThumb = currentThumb;
        if (sequence.HasValue)
            _lastSequence = sequence;

        if (ConsecutiveStableFrames >= RequiredStableFrames && (SawMotion || elapsedMs - _lastNonQuietMs >= quietFloor))
            return MotionStabilizationStepResult.StabilizedEarly;

        return elapsedMs >= MaxWaitMs
            ? MotionStabilizationStepResult.Capped
            : MotionStabilizationStepResult.KeepWaiting;
    }

    public static async Task<MotionStabilizationOutcome> WaitAsync(
        Func<ValueTask<StreamThumbnailSample?>> sampleFrame,
        Func<int, Task<bool>> sleepMs,
        byte[]? baselineThumb = null,
        double pollIntervalMs = DefaultPollIntervalMs,
        double minFloorMs = DefaultMinFloorMs,
        double maxWaitMs = DefaultMaxWaitMs,
        double noDamageQuietMs = DefaultNoDamageQuietMs,
        double motionThreshold = DefaultMotionThreshold,
        double settleThreshold = DefaultSettleThreshold,
        int requiredStableFrames = DefaultRequiredStableFrames,
        Func<double>? nowMs = null,
        Func<bool>? isCancelled = null)
    {
        ArgumentNullException.ThrowIfNull(sampleFrame);
        ArgumentNullException.ThrowIfNull(sleepMs);
        isCancelled ??= static () => false;

        if (isCancelled())
            return new MotionStabilizationOutcome(MotionStabilizationReason.Cancelled, 0, 0, false, null);

        double? startMonotonicMs = nowMs?.Invoke();
        var initial = await sampleFrame().ConfigureAwait(false);
        if (isCancelled())
            return new MotionStabilizationOutcome(MotionStabilizationReason.Cancelled, 0, 0, false, null);
        if (initial is null)
            return new MotionStabilizationOutcome(MotionStabilizationReason.Unavailable, 0, 0, false, null);

        double effectivePollMs = Math.Max(1.0, pollIntervalMs);
        double effectiveMaxWaitMs = Math.Max(effectivePollMs, maxWaitMs);
        var detector = new MotionStabilizationDetector(
            baselineThumb ?? initial.Thumbnail,
            initialSequence: initial.Sequence,
            minFloorMs: minFloorMs,
            maxWaitMs: effectiveMaxWaitMs,
            noDamageQuietMs: noDamageQuietMs,
            motionThreshold: motionThreshold,
            settleThreshold: settleThreshold,
            requiredStableFrames: requiredStableFrames);

        if (baselineThumb is not null)
            detector.SeedInitialObservation(initial.Thumbnail, initial.Sequence);

        double accumulatedMs = 0.0;
        int polls = 0;

        while (!isCancelled())
        {
            double currentElapsedMs = startMonotonicMs.HasValue && nowMs is not null
                ? Math.Max(accumulatedMs, Math.Max(0.0, nowMs() - startMonotonicMs.Value))
                : accumulatedMs;
            double remainingMs = effectiveMaxWaitMs - currentElapsedMs;
            if (remainingMs <= 0.5)
            {
                return new MotionStabilizationOutcome(
                    MotionStabilizationReason.Capped,
                    Math.Min(effectiveMaxWaitMs, currentElapsedMs),
                    polls,
                    detector.SawMotion,
                    polls > 0 ? detector.LastMaxBlockMad : null);
            }

            double stepMs = Math.Min(effectivePollMs, remainingMs);
            int delayMs = Math.Max(1, (int)Math.Round(stepMs));
            bool completed = await sleepMs(delayMs).ConfigureAwait(false);
            if (!completed || isCancelled())
            {
                return new MotionStabilizationOutcome(
                    MotionStabilizationReason.Cancelled,
                    accumulatedMs,
                    polls,
                    detector.SawMotion,
                    polls > 0 ? detector.LastMaxBlockMad : null);
            }

            accumulatedMs += stepMs;
            double observedElapsedMs = startMonotonicMs.HasValue && nowMs is not null
                ? Math.Max(accumulatedMs, Math.Max(0.0, nowMs() - startMonotonicMs.Value))
                : accumulatedMs;
            if (observedElapsedMs >= effectiveMaxWaitMs)
                return new MotionStabilizationOutcome(MotionStabilizationReason.Capped, effectiveMaxWaitMs, polls, detector.SawMotion, detector.LastMaxBlockMad);

            polls++;
            var current = await sampleFrame().ConfigureAwait(false);
            if (startMonotonicMs.HasValue && nowMs is not null)
                observedElapsedMs = Math.Max(observedElapsedMs, nowMs() - startMonotonicMs.Value);
            if (isCancelled())
                return new MotionStabilizationOutcome(MotionStabilizationReason.Cancelled, observedElapsedMs, polls, detector.SawMotion, detector.LastMaxBlockMad);
            if (current is null || current.DisplayHandle != initial.DisplayHandle)
            {
                return new MotionStabilizationOutcome(
                    MotionStabilizationReason.Unavailable,
                    observedElapsedMs,
                    polls,
                    detector.SawMotion,
                    detector.LastMaxBlockMad);
            }

            if (observedElapsedMs >= effectiveMaxWaitMs)
                return new MotionStabilizationOutcome(MotionStabilizationReason.Capped, effectiveMaxWaitMs, polls, detector.SawMotion, detector.LastMaxBlockMad);
            switch (detector.Observe(observedElapsedMs, current.Thumbnail, current.Sequence))
            {
                case MotionStabilizationStepResult.StabilizedEarly:
                    return new MotionStabilizationOutcome(
                        MotionStabilizationReason.StabilizedEarly,
                        observedElapsedMs,
                        polls,
                        detector.SawMotion,
                        detector.LastMaxBlockMad);

                case MotionStabilizationStepResult.Capped:
                    return new MotionStabilizationOutcome(
                        MotionStabilizationReason.Capped,
                        Math.Min(effectiveMaxWaitMs, observedElapsedMs),
                        polls,
                        detector.SawMotion,
                        detector.LastMaxBlockMad);
            }
        }

        return new MotionStabilizationOutcome(
            MotionStabilizationReason.Cancelled,
            accumulatedMs,
            polls,
            detector.SawMotion,
            polls > 0 ? detector.LastMaxBlockMad : null);
    }
}

public enum RapidPressBurstAbortReason
{
    ForegroundAppChanged,
    ConsecutiveVisualNoOps
}

/// <summary>
/// Lightweight two-tier watchdog guarding speculative rapid unmodified `press` bursts (&gt;= 3 consecutive steps)
/// (aligned 1:1 with macOS PR #36 `RapidPressBurstWatchdog`):
/// - Tier 1 (1-step immediate abort): aborts remaining queued `press` steps when frontmost external PID changes.
/// - Tier 2 (2-consecutive-no-ops abort): tracks 4x4 local max-block diff on 32x20 luma thumbnails and aborts
///   remaining queued `press` steps after 2 consecutive visual no-ops (&lt; 3.5) or 95ms stream silence.
/// </summary>
public sealed class RapidPressBurstWatchdog
{
    public const int MinimumBurstLength = 3;
    public const double DefaultNoOpThreshold = 3.5;
    public const int DefaultMaxConsecutiveNoOps = 2;
    public const double DefaultStreamNoDamageIntervalSeconds = 0.095;

    public sealed record ThumbnailReading(
        byte[] Thumbnail,
        long? Sequence = null,
        double TimestampSeconds = 0.0);

    public sealed record AbortDecision(
        RapidPressBurstAbortReason Reason,
        int AbortedCount,
        int ExecutedInBurst,
        string Diagnostic)
    {
        public string ReasonTag => Reason == RapidPressBurstAbortReason.ForegroundAppChanged
            ? "foreground_app_changed"
            : "consecutive_visual_no_ops";
    }

    public enum PreStepFocusDecisionKind
    {
        Proceed = 0,
        PauseAndReverify = 1,
        Abort = 2
    }

    public readonly record struct PreStepFocusDecision(
        PreStepFocusDecisionKind Kind,
        AbortDecision? Abort = null)
    {
        public static PreStepFocusDecision Proceed { get; } = new(PreStepFocusDecisionKind.Proceed);
        public static PreStepFocusDecision PauseAndReverify { get; } = new(PreStepFocusDecisionKind.PauseAndReverify);
        public static PreStepFocusDecision FromAbort(AbortDecision decision) => new(PreStepFocusDecisionKind.Abort, decision);
    }

    public double NoOpThreshold { get; }
    public int MaxConsecutiveNoOps { get; }
    public double StreamNoDamageIntervalSeconds { get; }

    public bool IsActive { get; private set; }
    public int InitialPid { get; private set; }
    public nint InitialWindowHandle { get; private set; }
    public int ExecutedSteps { get; private set; }
    public int ConsecutiveNoOps { get; private set; }
    public double? LastMaxBlockMad { get; private set; }

    private byte[]? _lastEvaluatedThumb;
    private long? _lastEvaluatedSequence;
    private double _lastEvaluatedAtSeconds;
    private RapidPressBurstAbortReason? _pendingAbortReason;

    public RapidPressBurstWatchdog(
        double noOpThreshold = DefaultNoOpThreshold,
        int maxConsecutiveNoOps = DefaultMaxConsecutiveNoOps,
        double streamNoDamageIntervalSeconds = DefaultStreamNoDamageIntervalSeconds)
    {
        NoOpThreshold = Math.Max(0.0, noOpThreshold);
        MaxConsecutiveNoOps = Math.Max(1, maxConsecutiveNoOps);
        StreamNoDamageIntervalSeconds = Math.Max(0.0, streamNoDamageIntervalSeconds);
    }

    public void Reset()
    {
        IsActive = false;
        InitialPid = 0;
        InitialWindowHandle = 0;
        ExecutedSteps = 0;
        ConsecutiveNoOps = 0;
        LastMaxBlockMad = null;
        _lastEvaluatedThumb = null;
        _lastEvaluatedSequence = null;
        _lastEvaluatedAtSeconds = 0.0;
        _pendingAbortReason = null;
    }

    public void BeginIfNeeded(
        int initialPid,
        ThumbnailReading? initialReading,
        int priorExecutedSteps = 0,
        double? nowSeconds = null,
        nint initialWindowHandle = 0)
    {
        if (IsActive)
            return;

        IsActive = true;
        InitialPid = initialPid;
        InitialWindowHandle = initialWindowHandle;
        ExecutedSteps = Math.Max(0, priorExecutedSteps);
        ConsecutiveNoOps = 0;
        LastMaxBlockMad = null;
        _lastEvaluatedThumb = initialReading?.Thumbnail;
        _lastEvaluatedSequence = initialReading?.Sequence;
        _lastEvaluatedAtSeconds = nowSeconds ?? StreamThumbnailBuffer.MonotonicNowSeconds();
        _pendingAbortReason = null;
    }

    /// <summary>
    /// 3-state focus-aware pre-step evaluation (macOS PR #142):
    /// pauses for bounded re-verification on <see cref="FocusDisposition.PassiveOverlay"/>,
    /// <see cref="FocusDisposition.Unknown"/>, or <c>currentPid &lt;= 0</c>, and aborts immediately on
    /// cross-app PID change OR same-PID different-HWND switch!
    /// </summary>
    public PreStepFocusDecision EvaluatePreStepFocus(
        int currentPid,
        FocusDisposition currentDisposition,
        nint currentWindowHandle,
        int queuedPressCountIncludingCurrent)
    {
        if (!IsActive || queuedPressCountIncludingCurrent <= 0)
            return PreStepFocusDecision.Proceed;

        int totalBurst = ExecutedSteps + queuedPressCountIncludingCurrent;
        if (totalBurst < MinimumBurstLength)
            return PreStepFocusDecision.Proceed;

        if (_pendingAbortReason is { } pendingReason)
            return PreStepFocusDecision.FromAbort(MakeAbortDecision(pendingReason, queuedPressCountIncludingCurrent));

        if (currentPid <= 0 || currentDisposition is FocusDisposition.PassiveOverlay or FocusDisposition.Unknown)
            return PreStepFocusDecision.PauseAndReverify;

        if (InitialPid > 0 && currentPid != InitialPid)
        {
            _pendingAbortReason = RapidPressBurstAbortReason.ForegroundAppChanged;
            return PreStepFocusDecision.FromAbort(MakeAbortDecision(
                RapidPressBurstAbortReason.ForegroundAppChanged, queuedPressCountIncludingCurrent));
        }

        if (InitialWindowHandle != 0 && currentWindowHandle != 0 && currentWindowHandle != InitialWindowHandle)
        {
            _pendingAbortReason = RapidPressBurstAbortReason.ForegroundAppChanged;
            return PreStepFocusDecision.FromAbort(MakeAbortDecision(
                RapidPressBurstAbortReason.ForegroundAppChanged, queuedPressCountIncludingCurrent));
        }

        return PreStepFocusDecision.Proceed;
    }

    public AbortDecision? CheckPreStepAbort(int currentPid, int queuedPressCountIncludingCurrent)
    {
        if (!IsActive || ExecutedSteps <= 0 || queuedPressCountIncludingCurrent <= 0)
            return null;

        int totalBurst = ExecutedSteps + queuedPressCountIncludingCurrent;
        if (totalBurst < MinimumBurstLength)
            return null;

        if (_pendingAbortReason is { } pendingReason)
            return MakeAbortDecision(pendingReason, queuedPressCountIncludingCurrent);

        if (InitialPid > 0 && currentPid > 0 && currentPid != InitialPid)
        {
            _pendingAbortReason = RapidPressBurstAbortReason.ForegroundAppChanged;
            return MakeAbortDecision(RapidPressBurstAbortReason.ForegroundAppChanged, queuedPressCountIncludingCurrent);
        }

        return null;
    }

    public AbortDecision? RecordExecutedStep(
        int currentPid,
        ThumbnailReading? reading,
        double? stepStartedAtSeconds = null,
        double? nowSeconds = null,
        int remainingQueuedPressCount = 0,
        nint currentWindowHandle = 0)
    {
        if (!IsActive)
            return null;

        double now = nowSeconds ?? StreamThumbnailBuffer.MonotonicNowSeconds();
        ExecutedSteps++;
        int totalBurst = ExecutedSteps + Math.Max(0, remainingQueuedPressCount);

        // Tier 1: 1-step immediate abort on foreground external app PID or same-PID window change.
        bool pidChanged = InitialPid > 0 && currentPid > 0 && currentPid != InitialPid;
        bool hwndChanged = InitialWindowHandle != 0 && currentWindowHandle != 0 && currentWindowHandle != InitialWindowHandle;
        if (pidChanged || hwndChanged)
        {
            _pendingAbortReason = RapidPressBurstAbortReason.ForegroundAppChanged;
            if (remainingQueuedPressCount > 0 && totalBurst >= MinimumBurstLength)
                return MakeAbortDecision(RapidPressBurstAbortReason.ForegroundAppChanged, remainingQueuedPressCount);
            return null;
        }

        // Tier 2: 2-consecutive-no-ops abort via local 4x4 max-block diff on 32x20 luma thumbnails.
        if (reading is not null)
        {
            if (_lastEvaluatedThumb is not null)
            {
                bool hasDistinctSequence = !reading.Sequence.HasValue ||
                                           !_lastEvaluatedSequence.HasValue ||
                                           reading.Sequence.Value != _lastEvaluatedSequence.Value;

                if (hasDistinctSequence)
                {
                    double diff = LumaThumbnailMetrics.ComputeMaxBlockMad(reading.Thumbnail, _lastEvaluatedThumb);
                    LastMaxBlockMad = diff;
                    _lastEvaluatedThumb = reading.Thumbnail;
                    _lastEvaluatedSequence = reading.Sequence;
                    _lastEvaluatedAtSeconds = now;

                    bool isLaggingPreStepFrame = reading.Sequence.HasValue &&
                                                 stepStartedAtSeconds.HasValue &&
                                                 reading.TimestampSeconds < stepStartedAtSeconds.Value;
                    if (diff >= NoOpThreshold)
                        ConsecutiveNoOps = 0;
                    else if (!isLaggingPreStepFrame)
                        ConsecutiveNoOps++;
                }
                else if ((now - _lastEvaluatedAtSeconds) >= StreamNoDamageIntervalSeconds)
                {
                    // Damage-driven stream stayed silent across a full 95ms frame interval: count as visual no-op.
                    LastMaxBlockMad = 0.0;
                    _lastEvaluatedAtSeconds = now;
                    ConsecutiveNoOps++;
                }
            }
            else
            {
                _lastEvaluatedThumb = reading.Thumbnail;
                _lastEvaluatedSequence = reading.Sequence;
                _lastEvaluatedAtSeconds = now;
            }

            if (ConsecutiveNoOps >= MaxConsecutiveNoOps)
            {
                _pendingAbortReason = RapidPressBurstAbortReason.ConsecutiveVisualNoOps;
                if (remainingQueuedPressCount > 0 && totalBurst >= MinimumBurstLength)
                    return MakeAbortDecision(RapidPressBurstAbortReason.ConsecutiveVisualNoOps, remainingQueuedPressCount);
            }
        }

        return null;
    }

    public static int CountLeadingRapidUnmodifiedPresses(
        IReadOnlyList<WireCommand> commands,
        int startIndex,
        IReadOnlyCollection<string>? heldInputs = null)
    {
        int count = 0;
        for (int i = Math.Max(0, startIndex); i < commands.Count; i++)
        {
            if (PressPacingProfile.IsRapidUnmodifiedPress(commands[i].Action, heldInputs))
                count++;
            else
                break;
        }
        return count;
    }

    public static string FormatDiagnostic(RapidPressBurstAbortReason reason, int abortedCount)
    {
        string noun = abortedCount == 1 ? "step" : "steps";
        return reason == RapidPressBurstAbortReason.ForegroundAppChanged
            ? $"Aborted remaining {abortedCount} queued press {noun}: foreground app changed"
            : $"Aborted remaining {abortedCount} queued press {noun}: 2 consecutive steps had no visible screen change";
    }

    private AbortDecision MakeAbortDecision(RapidPressBurstAbortReason reason, int abortedCount) =>
        new(reason, abortedCount, ExecutedSteps, FormatDiagnostic(reason, abortedCount));
}
