namespace Skydive.Core;

/// <summary>
/// Lightweight exponential moving average (EMA) smoother for real-time mic RMS (aligned with macOS 1fa7bdf &amp; PR #26).
/// </summary>
public sealed class SkydiveAudioLevelEma
{
    public double Smoothed { get; private set; }
    public double Alpha { get; }

    public SkydiveAudioLevelEma(double initial = 0.0, double alpha = 0.25)
    {
        Smoothed = Math.Clamp(double.IsFinite(initial) ? initial : 0.0, 0.0, 1.0);
        Alpha = Math.Clamp(double.IsFinite(alpha) ? alpha : 0.25, 0.01, 1.0);
    }

    public double Step(double rawTarget)
    {
        double clamped = Math.Clamp(double.IsFinite(rawTarget) ? rawTarget : 0.0, 0.0, 1.0);
        Smoothed += (clamped - Smoothed) * Alpha;
        if (Math.Abs(clamped - Smoothed) < 0.001)
            Smoothed = clamped;
        return Smoothed;
    }

    public void Reset(double value = 0.0) =>
        Smoothed = Math.Clamp(double.IsFinite(value) ? value : 0.0, 0.0, 1.0);
}

public readonly record struct AudioMeterUpdateDecision(
    bool ShouldPublish,
    float NextRms,
    float NextPeak);

/// <summary>
/// Dedicated audio meter deadband &amp; deduplication model (aligned 1:1 with macOS PR #26 `AudioMeterModel`).
/// Applies a `0.005` silence deadband and `0.002` publish delta, gated strictly on RMS change so
/// near-zero room silence and peak-only jitter emit zero UI dispatches or view invalidations.
/// </summary>
public sealed class AudioMeterModel
{
    public const float SilenceDeadbandThreshold = 0.005f;
    public const float MinPublishDelta = 0.002f;

    public float AudioRms { get; private set; }
    public float AudioPeak { get; private set; }
    public ulong PublishCount { get; private set; }

    public event Action<float, float>? LevelPublished;

    public AudioMeterModel(float audioRms = 0f, float audioPeak = 0f)
    {
        AudioRms = Quantize(audioRms);
        AudioPeak = Quantize(audioPeak);
    }

    /// <summary>Clamps finite values below <see cref="SilenceDeadbandThreshold"/> cleanly to 0.0 and bounds to [0, 1].</summary>
    public static float Quantize(float raw)
    {
        if (!float.IsFinite(raw))
            return 0f;
        float clamped = Math.Clamp(raw, 0f, 1f);
        return clamped < SilenceDeadbandThreshold ? 0f : clamped;
    }

    /// <summary>
    /// Pure deduplication and silence-deadband decision reusable on both audio capture threads
    /// (to avoid spawning redundant Dispatcher hops during silence) and UI model updates.
    /// Gated strictly on <c>rmsChanged</c> so peak-only jitter updates passively with zero broadcasts.
    /// </summary>
    public static AudioMeterUpdateDecision EvaluateUpdate(
        float previousRms,
        float previousPeak,
        float rawRms,
        float rawPeak)
    {
        _ = previousPeak;
        float nextRms = Quantize(rawRms);
        float nextPeak = Quantize(rawPeak);

        bool rmsChanged;
        if (nextRms == 0f && previousRms == 0f)
            rmsChanged = false;
        else if (nextRms == 0f || previousRms == 0f)
            rmsChanged = true;
        else
            rmsChanged = MathF.Abs(nextRms - previousRms) >= MinPublishDelta;

        return new AudioMeterUpdateDecision(
            ShouldPublish: rmsChanged,
            NextRms: rmsChanged ? nextRms : previousRms,
            NextPeak: nextPeak);
    }

    public bool Update(float rawRms, float rawPeak)
    {
        var decision = EvaluateUpdate(AudioRms, AudioPeak, rawRms, rawPeak);
        if (!decision.ShouldPublish)
        {
            AudioPeak = decision.NextPeak;
            return false;
        }

        AudioRms = decision.NextRms;
        AudioPeak = decision.NextPeak;
        PublishCount++;
        LevelPublished?.Invoke(AudioRms, AudioPeak);
        return true;
    }

    public bool SetRms(float rawRms) => Update(rawRms, AudioPeak);
    public bool SetPeak(float rawPeak) => Update(AudioRms, rawPeak);
    public void Reset() => Update(0f, 0f);
}

/// <summary>
/// Thread-safe audio-thread filter gating Dispatcher hops on <see cref="AudioMeterModel.EvaluateUpdate"/>
/// (aligned 1:1 with macOS PR #26 `DesktopSession.AudioMeterDispatchGate`).
/// </summary>
public sealed class AudioMeterDispatchGate
{
    private readonly object _gate = new();
    private bool _hasDispatched;
    private float _lastRms;
    private float _lastPeak;

    public bool TryFilter(float rawRms, float rawPeak, out float rms, out float peak)
    {
        lock (_gate)
        {
            if (!_hasDispatched)
            {
                float qRms = AudioMeterModel.Quantize(rawRms);
                float qPeak = AudioMeterModel.Quantize(rawPeak);
                _hasDispatched = true;
                _lastRms = qRms;
                _lastPeak = qPeak;
                rms = qRms;
                peak = qPeak;
                return true;
            }

            var decision = AudioMeterModel.EvaluateUpdate(_lastRms, _lastPeak, rawRms, rawPeak);
            if (!decision.ShouldPublish)
            {
                _lastPeak = decision.NextPeak;
                rms = 0f;
                peak = 0f;
                return false;
            }

            _lastRms = decision.NextRms;
            _lastPeak = decision.NextPeak;
            rms = decision.NextRms;
            peak = decision.NextPeak;
            return true;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _hasDispatched = false;
            _lastRms = 0f;
            _lastPeak = 0f;
        }
    }
}

public enum SkydiveOrbState
{
    Listening,
    Working
}

/// <summary>
/// Pure, unit-testable orb animation cadence scheduler (aligned 1:1 with macOS PR #26 `SkydiveOrbRenderCadence`).
/// Runs 30fps during Working, live speech (rms >= 0.015), and hover; 8fps for quiet non-dormant tail
/// (0.005 &lt;= rms &lt; 0.015); and pauses completely (0fps) when muted, silent (&lt; 0.005), or dormant.
/// </summary>
public readonly record struct SkydiveOrbRenderCadence(bool IsPaused, double? Fps)
{
    public const double ActiveFps = 30.0;
    public const double QuietBreathingFps = 8.0;
    public const float LiveSpeechAudioThreshold = 0.015f;
    public const float SilencePauseAudioThreshold = AudioMeterModel.SilenceDeadbandThreshold;

    public static SkydiveOrbRenderCadence Paused { get; } = new(true, null);
    public static SkydiveOrbRenderCadence FromFps(double fps) => new(false, fps);

    public double? MinimumIntervalSeconds =>
        IsPaused || Fps is null ? null : 1.0 / Math.Max(1.0, Fps.Value);

    public TimeSpan? MinimumInterval =>
        MinimumIntervalSeconds is { } sec ? TimeSpan.FromSeconds(sec) : null;

    public static SkydiveOrbRenderCadence Resolve(
        SkydiveOrbState orbState,
        bool isMuted,
        bool isHovered,
        float audioLevel,
        bool isDormant = false)
    {
        if (orbState == SkydiveOrbState.Working)
            return FromFps(ActiveFps);

        if (isMuted)
            return Paused;

        float level = float.IsFinite(audioLevel) ? MathF.Max(0f, audioLevel) : 0f;
        if (isHovered || level >= LiveSpeechAudioThreshold)
            return FromFps(ActiveFps);

        if (isDormant || level < SilencePauseAudioThreshold)
            return Paused;

        return FromFps(QuietBreathingFps);
    }

    /// <summary>
    /// Resolves the smoothed orb audio level for a tick, unconditionally resetting the EMA smoother to 0.0
    /// whenever <paramref name="reactsToAudioLevel"/> is false or <paramref name="cadence"/> is paused
    /// so dormant/muted/silent states never leave a frozen partial halo or ripple ring.
    /// </summary>
    public static double ResolveSmoothedAudioLevel(
        SkydiveAudioLevelEma smoother,
        float targetAudio,
        bool reactsToAudioLevel,
        SkydiveOrbRenderCadence cadence)
    {
        ArgumentNullException.ThrowIfNull(smoother);
        if (!reactsToAudioLevel || cadence.IsPaused)
        {
            smoother.Reset(0.0);
            return 0.0;
        }
        return smoother.Step(targetAudio);
    }
}

public readonly record struct InkBoundsRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;

    public InkBoundsRect Inflate(double dx, double dy) =>
        new(X - dx, Y - dy, Math.Max(0.0, Width + dx * 2.0), Math.Max(0.0, Height + dy * 2.0));

    public bool Contains(double px, double py) =>
        double.IsFinite(px) && double.IsFinite(py) &&
        px >= X && px <= Right && py >= Y && py <= Bottom;

    public bool Intersects(InkBoundsRect other) =>
        Width > 0 && Height > 0 && other.Width > 0 && other.Height > 0 &&
        X < other.Right && Right > other.X &&
        Y < other.Bottom && Bottom > other.Y;
}

/// <summary>
/// Pure picture-space pill bounds estimator and frontmost-app visibility predicate for desktop `ink text1`
/// (aligned 1:1 with macOS PR #25 `InkText.estimatedPictureBounds` and `AppState.isAttachmentVisible`).
/// </summary>
public static class InkTextLayout
{
    public static InkBoundsRect EstimatePictureBounds(
        double anchorX,
        double anchorY,
        string text,
        double? fontSize,
        bool backgroundEnabled,
        double pictureWidth)
    {
        double resolvedSize = Math.Max(11.0, fontSize ?? 17.0);
        double padH = backgroundEnabled
            ? (resolvedSize >= 48.0 ? 24.0 : (resolvedSize >= 28.0 ? 18.0 : 14.0))
            : 0.0;
        double padV = backgroundEnabled ? 2.0 : 0.0;

        double safePicWidth = pictureWidth > 0 && double.IsFinite(pictureWidth) ? pictureWidth : 1280.0;
        double availableRight = Math.Max(48.0, safePicWidth - anchorX - 12.0);
        double maxTextWidth = Math.Max(24.0, availableRight - padH * 2.0);

        string[] logicalLines = (text ?? string.Empty).Split('\n');
        int totalWrappedLines = 0;
        double longestLineWidth = 0.0;

        foreach (string line in logicalLines)
        {
            double lineWidth = 0.0;
            foreach (var rune in line.EnumerateRunes())
                lineWidth += rune.IsAscii ? (resolvedSize * 0.60) : resolvedSize;

            int wrapped = Math.Max(1, (int)Math.Ceiling(lineWidth / maxTextWidth));
            totalWrappedLines += wrapped;
            longestLineWidth = Math.Max(longestLineWidth, Math.Min(lineWidth, maxTextWidth));
        }

        totalWrappedLines = Math.Max(1, totalWrappedLines);

        double minWidth = Math.Max(36.0, resolvedSize * 1.5 + padH * 2.0);
        double width = Math.Min(availableRight, Math.Max(minWidth, longestLineWidth + padH * 2.0));
        double height = Math.Max(16.0, totalWrappedLines * (resolvedSize * 1.25) + padV * 2.0);
        return new InkBoundsRect(anchorX, anchorY, width, height);
    }

    /// <summary>
    /// Pure visibility predicate for `windowAtAttachment`: desktop overlays bound to <paramref name="attachedAppPid"/>
    /// stay visible only while that external app is active (unbound overlays and headless tests remain visible everywhere).
    /// </summary>
    public static bool IsAttachmentVisible(int? attachedAppPid, int? activeExternalAppPid)
    {
        if (attachedAppPid is not > 0)
            return true;
        if (activeExternalAppPid is not > 0)
            return true;
        return attachedAppPid.Value == activeExternalAppPid.Value;
    }
}
