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
    public const double DefaultInkPlatterAvoidanceGapPx = 12.0;

    /// <summary>
    /// Pure deterministic placement resolver that shifts an ephemeral desktop <c>ink text1</c> pill cleanly
    /// below (or above / right / left / horizontal sibling slot / min-overlap fallback) overlapping active
    /// desktop answer-card platters, already-committed ephemeral pills, and floating canvases, clamped inside
    /// <paramref name="safePictureRect"/> (<c>MONITORINFO.rcWork</c> in picture coordinates) and picture bounds
    /// (aligned 1:1 with macOS PR #151 <c>resolvePlatterAvoidingText1Anchor</c>).
    /// When <paramref name="preferredExistingAnchor"/> is supplied for a growing in-flight streaming pill,
    /// preserves its current side and anchor while it remains overlap-free and inside <paramref name="safePictureRect"/>.
    /// </summary>
    public static OverlayPoint ResolvePlatterAvoidingText1Anchor(
        OverlayPoint requestedAnchor,
        double pillWidth,
        double pillHeight,
        IReadOnlyList<OverlayRect> platterRects,
        IReadOnlyList<OverlayRect>? additionalObstacleRects = null,
        OverlayPoint? preferredExistingAnchor = null,
        OverlayRect? safePictureRect = null,
        double pictureWidth = 1280.0,
        double pictureHeight = 720.0,
        double gap = DefaultInkPlatterAvoidanceGapPx,
        IReadOnlyList<OverlayRect>? forbiddenCanvasRects = null,
        double minRightReserve = 0.0,
        Func<double, double, OverlayRect>? candidateBoundsResolver = null)
    {
        if (platterRects is null || platterRects.Count == 0 ||
            !double.IsFinite(requestedAnchor.X) || !double.IsFinite(requestedAnchor.Y) ||
            !double.IsFinite(pictureWidth) || !double.IsFinite(pictureHeight) ||
            pictureWidth <= 0 || pictureHeight <= 0)
        {
            return requestedAnchor;
        }

        var safeRect = safePictureRect is { Width: > 0, Height: > 0 } sr
            ? sr
            : new OverlayRect(0, 0, pictureWidth, pictureHeight);
        double w = Math.Max(24.0, Math.Min(double.IsFinite(pillWidth) ? pillWidth : 24.0, Math.Max(24.0, safeRect.Width)));
        double h = Math.Max(16.0, Math.Min(double.IsFinite(pillHeight) ? pillHeight : 16.0, Math.Max(16.0, safeRect.Height)));

        double effectiveRightReserve = Math.Max(w, double.IsFinite(minRightReserve) && minRightReserve > 0 ? minRightReserve : 0.0);
        double minSafeX = Math.Max(0.0, safeRect.Left);
        double maxSafeX = Math.Max(minSafeX, Math.Min(pictureWidth, safeRect.Right) - effectiveRightReserve);
        double minSafeY = Math.Max(0.0, safeRect.Top);
        double maxSafeY = Math.Max(minSafeY, Math.Min(pictureHeight, safeRect.Bottom) - h);
        double clampedX = Math.Min(Math.Max(requestedAnchor.X, minSafeX), maxSafeX);
        double clampedY = Math.Min(Math.Max(requestedAnchor.Y, minSafeY), maxSafeY);

        OverlayRect ProbeRect(double x, double y)
        {
            if (candidateBoundsResolver is not null)
            {
                var r = candidateBoundsResolver(x, y);
                if (double.IsFinite(r.Left) && double.IsFinite(r.Top) && r.Width > 0 && r.Height > 0)
                    return r;
            }
            return new OverlayRect(x, y, w, h);
        }

        var initialRect = ProbeRect(requestedAnchor.X, requestedAnchor.Y);
        var clampedInitialRect = ProbeRect(clampedX, clampedY);
        const double pad = 2.0;

        static bool IntersectsPadded(OverlayRect a, OverlayRect b, double padding) =>
            a.Left < b.Right + padding && a.Right > b.Left - padding &&
            a.Top < b.Bottom + padding && a.Bottom > b.Top - padding;

        var initialCollisions = new List<OverlayRect>();
        foreach (var p in platterRects)
        {
            if (IntersectsPadded(initialRect, p, pad) || IntersectsPadded(clampedInitialRect, p, pad))
                initialCollisions.Add(p);
        }
        if (initialCollisions.Count == 0)
            return requestedAnchor;

        int extraCount = (additionalObstacleRects?.Count ?? 0) + (forbiddenCanvasRects?.Count ?? 0);
        var allObstacles = new List<OverlayRect>(platterRects.Count + extraCount);
        allObstacles.AddRange(platterRects);
        if (additionalObstacleRects is not null)
            allObstacles.AddRange(additionalObstacleRects);
        if (forbiddenCanvasRects is not null)
            allObstacles.AddRange(forbiddenCanvasRects);

        List<OverlayRect> OverlappingObstacles(OverlayRect rect)
        {
            var hits = new List<OverlayRect>();
            foreach (var o in allObstacles)
            {
                if (IntersectsPadded(rect, o, pad))
                    hits.Add(o);
            }
            return hits;
        }

        OverlayPoint ClampPoint(double x, double y) =>
            new(Math.Min(Math.Max(x, 0.0), pictureWidth), Math.Min(Math.Max(y, 0.0), pictureHeight));

        if (preferredExistingAnchor is { } existing &&
            double.IsFinite(existing.X) && double.IsFinite(existing.Y) &&
            existing.X >= minSafeX - 0.5 && existing.X <= maxSafeX + 0.5 &&
            existing.Y >= minSafeY - 0.5 && existing.Y <= maxSafeY + 0.5)
        {
            if (OverlappingObstacles(ProbeRect(existing.X, existing.Y)).Count == 0)
                return ClampPoint(existing.X, existing.Y);
        }

        double unionLeft = initialCollisions[0].Left;
        double unionTop = initialCollisions[0].Top;
        double unionRight = initialCollisions[0].Right;
        double unionBottom = initialCollisions[0].Bottom;
        for (int i = 1; i < initialCollisions.Count; i++)
        {
            unionLeft = Math.Min(unionLeft, initialCollisions[i].Left);
            unionTop = Math.Min(unionTop, initialCollisions[i].Top);
            unionRight = Math.Max(unionRight, initialCollisions[i].Right);
            unionBottom = Math.Max(unionBottom, initialCollisions[i].Bottom);
        }
        int maxSteps = Math.Max(1, allObstacles.Count + 1);

        // 1. Below the active answer card cluster (stepping past prior relocated pills / canvases).
        double belowY = unionBottom + gap;
        for (int step = 0; step < maxSteps && belowY <= maxSafeY; step++)
        {
            var hits = OverlappingObstacles(ProbeRect(clampedX, belowY));
            if (hits.Count == 0)
                return ClampPoint(clampedX, belowY);
            double nextMaxY = hits.Max(static r => r.Bottom);
            if (nextMaxY + gap > belowY)
                belowY = nextMaxY + gap;
            else
                break;
        }

        // 2. Above the answer card cluster when below overflows safePictureRect / taskbar.
        double aboveY = unionTop - gap - h;
        for (int step = 0; step < maxSteps && aboveY >= minSafeY; step++)
        {
            var hits = OverlappingObstacles(ProbeRect(clampedX, aboveY));
            if (hits.Count == 0)
                return ClampPoint(clampedX, aboveY);
            double nextMinY = hits.Min(static r => r.Top);
            if (nextMinY - gap - h < aboveY)
                aboveY = nextMinY - gap - h;
            else
                break;
        }

        // 3. Right or left of a tall platter when space exists inside safePictureRect (re-measuring wrapped height at candidate X!).
        double rightX = unionRight + gap;
        if (rightX <= maxSafeX && OverlappingObstacles(ProbeRect(rightX, clampedY)).Count == 0)
            return ClampPoint(rightX, clampedY);

        double leftX = unionLeft - gap - w;
        if (leftX >= minSafeX && OverlappingObstacles(ProbeRect(leftX, clampedY)).Count == 0)
            return ClampPoint(leftX, clampedY);

        // 4. Probe horizontal sibling slots along bottom / top rows around colliding obstacles.
        OverlayPoint? FirstFreeHorizontalSlot(double rowY)
        {
            var initialHits = OverlappingObstacles(ProbeRect(clampedX, rowY));
            if (initialHits.Count == 0)
                return new OverlayPoint(clampedX, rowY);

            double candidateRight = initialHits.Max(static r => r.Right) + gap;
            for (int step = 0; step < maxSteps && candidateRight <= maxSafeX; step++)
            {
                var hits = OverlappingObstacles(ProbeRect(candidateRight, rowY));
                if (hits.Count == 0)
                    return new OverlayPoint(candidateRight, rowY);
                double nextRight = hits.Max(static r => r.Right) + gap;
                if (nextRight <= candidateRight)
                    break;
                candidateRight = nextRight;
            }

            double candidateLeft = initialHits.Min(static r => r.Left) - gap - w;
            for (int step = 0; step < maxSteps && candidateLeft >= minSafeX; step++)
            {
                var hits = OverlappingObstacles(ProbeRect(candidateLeft, rowY));
                if (hits.Count == 0)
                    return new OverlayPoint(candidateLeft, rowY);
                double nextLeft = hits.Min(static r => r.Left) - gap - w;
                if (nextLeft >= candidateLeft)
                    break;
                candidateLeft = nextLeft;
            }

            return null;
        }

        double bottomRowY = unionBottom + gap <= maxSafeY ? unionBottom + gap : maxSafeY;
        double topRowY = unionTop - gap - h >= minSafeY ? unionTop - gap - h : minSafeY;
        if (FirstFreeHorizontalSlot(bottomRowY) is { } bottomSlot)
            return ClampPoint(bottomSlot.X, bottomSlot.Y);
        if (FirstFreeHorizontalSlot(topRowY) is { } topSlot)
            return ClampPoint(topSlot.X, topSlot.Y);

        // 5. Last resort: never place a desktop pill inside a forbidden floating canvas when any non-canvas candidate exists;
        //    otherwise pick bottom vs top minimizing platter overlap, then all-obstacle overlap (preferring bottom on tie).
        double OverlapScore(double ox, double oy, IEnumerable<OverlayRect> rects)
        {
            var probe = ProbeRect(ox, oy);
            double total = 0.0;
            foreach (var r in rects)
            {
                double iw = Math.Min(probe.Right, r.Right) - Math.Max(probe.Left, r.Left);
                double ih = Math.Min(probe.Bottom, r.Bottom) - Math.Max(probe.Top, r.Top);
                if (iw > 0 && ih > 0)
                    total += iw * ih;
            }
            return total;
        }

        bool AnchorInsideForbiddenCanvas(double ox, double oy)
        {
            if (forbiddenCanvasRects is not { Count: > 0 })
                return false;
            var probe = ProbeRect(ox, oy);
            foreach (var c in forbiddenCanvasRects)
            {
                if ((ox >= c.Left && ox <= c.Right && oy >= c.Top && oy <= c.Bottom) ||
                    IntersectsPadded(probe, c, 0.0))
                    return true;
            }
            return false;
        }

        if (forbiddenCanvasRects is { Count: > 0 })
        {
            bool bottomInCanvas = AnchorInsideForbiddenCanvas(clampedX, bottomRowY);
            bool topInCanvas = AnchorInsideForbiddenCanvas(clampedX, topRowY);
            if (bottomInCanvas != topInCanvas)
                return ClampPoint(clampedX, bottomInCanvas ? topRowY : bottomRowY);
            if (bottomInCanvas && topInCanvas && !AnchorInsideForbiddenCanvas(clampedX, clampedY))
                return ClampPoint(clampedX, clampedY);
        }

        double bottomPlatter = OverlapScore(clampedX, bottomRowY, platterRects);
        double topPlatter = OverlapScore(clampedX, topRowY, platterRects);
        if (Math.Abs(bottomPlatter - topPlatter) > 0.5)
            return ClampPoint(clampedX, bottomPlatter < topPlatter ? bottomRowY : topRowY);

        double bottomAll = OverlapScore(clampedX, bottomRowY, allObstacles);
        double topAll = OverlapScore(clampedX, topRowY, allObstacles);
        return ClampPoint(clampedX, bottomAll <= topAll ? bottomRowY : topRowY);
    }

    public static InkBoundsRect EstimatePictureBounds(
        double anchorX,
        double anchorY,
        string text,
        double? fontSize,
        bool backgroundEnabled,
        double pictureWidth)
    {
        double resolvedSize = Math.Max(11.0, fontSize ?? 17.0);
        var (padH, _) = FloatingLabelLayoutResolver.PillPadding(backgroundEnabled, resolvedSize, scale: 1.0, isMultiline: false);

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
        bool isMultiline = logicalLines.Length > 1 || totalWrappedLines > 1;
        var (_, padV) = FloatingLabelLayoutResolver.PillPadding(backgroundEnabled, resolvedSize, scale: 1.0, isMultiline);

        double minWidth = Math.Max(36.0, resolvedSize * 1.5 + padH * 2.0);
        double width = Math.Min(availableRight, Math.Max(minWidth, longestLineWidth + padH * 2.0));
        double height = Math.Max(24.0, totalWrappedLines * (resolvedSize * 1.35) + padV * 2.0);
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
