namespace Skydive.Core;

/// <summary>Screen edge hosting the Windows Taskbar, resolved strictly from public monitor vs work-area bounds.</summary>
public enum TaskbarEdge
{
    Bottom,
    Left,
    Right,
    Top
}

/// <summary>Direction of a <see cref="ComposerFlightTrajectory"/> transition between the top-bar HUD anchor and the Taskbar.</summary>
public enum ComposerFlightDirection
{
    ToTaskbar,
    FromTaskbar
}

/// <summary>Instantaneous sampled kinematics and directional motion-blur shutter vector along a flight trajectory.</summary>
public readonly record struct ComposerFlightSample(
    double Progress,
    double CenterX,
    double CenterY,
    double VelocityX,
    double VelocityY,
    double Scale,
    double BlossomProgress,
    double Opacity,
    double ShutterStreakX,
    double ShutterStreakY,
    bool IsComplete);

/// <summary>
/// Pure, platform-neutral quintic Hermite flight kinematics and Windows Taskbar edge anchor resolver
/// (aligned 1:1 with macOS PR #61 <c>ComposerFlightTrajectory</c>, adapted natively to Windows +Y-down DIPs).
/// Preserves exact first-order launch velocity (<c>P'(0) = startVelocity</c>) for seamless mid-flight reversals
/// while guaranteeing zero-velocity, zero-jerk arrival (<c>P'(1) = 0, P''(1) = 0</c>).
/// </summary>
public readonly record struct ComposerFlightTrajectory
{
    public const double DefaultDurationSeconds = 0.26;
    public const double MinReversalDurationSeconds = 0.16;
    public const double ShutterExposureSeconds = 0.011;
    public const double MaxShutterStreakDip = 42.0;
    public const double TaskbarEdgeInsetThresholdDip = 12.0;
    public const double MinTaskbarMarginDip = 28.0;

    public ComposerFlightDirection Direction { get; }
    public TaskbarEdge TaskbarEdge { get; }
    public double StartCenterX { get; }
    public double StartCenterY { get; }
    public double EndCenterX { get; }
    public double EndCenterY { get; }
    public double StartVelocityX { get; }
    public double StartVelocityY { get; }
    public double StartBlossomProgress { get; }
    public double EndBlossomProgress { get; }
    public double StartScale { get; }
    public double StartOpacity { get; }
    public double DurationSeconds { get; }

    public ComposerFlightTrajectory(
        ComposerFlightDirection direction,
        TaskbarEdge taskbarEdge,
        double startCenterX,
        double startCenterY,
        double endCenterX,
        double endCenterY,
        double startVelocityX = 0.0,
        double startVelocityY = 0.0,
        double startBlossomProgress = 0.0,
        double endBlossomProgress = 1.0,
        double? startScale = null,
        double? startOpacity = null,
        double durationSeconds = DefaultDurationSeconds)
    {
        Direction = direction;
        TaskbarEdge = taskbarEdge;
        StartCenterX = double.IsFinite(startCenterX) ? startCenterX : 0.0;
        StartCenterY = double.IsFinite(startCenterY) ? startCenterY : 0.0;
        EndCenterX = double.IsFinite(endCenterX) ? endCenterX : StartCenterX;
        EndCenterY = double.IsFinite(endCenterY) ? endCenterY : StartCenterY;
        StartVelocityX = double.IsFinite(startVelocityX) ? startVelocityX : 0.0;
        StartVelocityY = double.IsFinite(startVelocityY) ? startVelocityY : 0.0;
        StartBlossomProgress = Math.Clamp(double.IsFinite(startBlossomProgress) ? startBlossomProgress : 0.0, 0.0, 1.0);
        EndBlossomProgress = Math.Clamp(double.IsFinite(endBlossomProgress) ? endBlossomProgress : 1.0, 0.0, 1.0);
        double defaultScale = direction == ComposerFlightDirection.ToTaskbar ? 1.0 : 0.44;
        double defaultOpacity = direction == ComposerFlightDirection.ToTaskbar ? 1.0 : 0.0;
        StartScale = startScale.HasValue && double.IsFinite(startScale.Value) ? Math.Clamp(startScale.Value, 0.1, 2.0) : defaultScale;
        StartOpacity = startOpacity.HasValue && double.IsFinite(startOpacity.Value) ? Math.Clamp(startOpacity.Value, 0.0, 1.0) : defaultOpacity;
        DurationSeconds = double.IsFinite(durationSeconds) ? Math.Max(0.05, durationSeconds) : DefaultDurationSeconds;
    }

    /// <summary>
    /// Infers which screen edge holds the Windows Taskbar using ONLY public monitor vs work-area bounds (+Y down).
    /// Falls back cleanly to <see cref="TaskbarEdge.Bottom"/> when auto-hidden or centered.
    /// </summary>
    public static TaskbarEdge ResolveTaskbarEdge(OverlayRect monitorRect, OverlayRect workArea)
    {
        if (!monitorRect.IsValid || !workArea.IsValid)
            return TaskbarEdge.Bottom;

        double bottomInset = Math.Max(0.0, monitorRect.Bottom - workArea.Bottom);
        double topInset = Math.Max(0.0, workArea.Top - monitorRect.Top);
        double leftInset = Math.Max(0.0, workArea.Left - monitorRect.Left);
        double rightInset = Math.Max(0.0, monitorRect.Right - workArea.Right);

        if (leftInset > TaskbarEdgeInsetThresholdDip && leftInset >= bottomInset && leftInset >= rightInset && leftInset >= topInset)
            return TaskbarEdge.Left;
        if (rightInset > TaskbarEdgeInsetThresholdDip && rightInset >= bottomInset && rightInset > leftInset && rightInset >= topInset)
            return TaskbarEdge.Right;
        if (topInset > TaskbarEdgeInsetThresholdDip && topInset > bottomInset && topInset > leftInset && topInset > rightInset)
            return TaskbarEdge.Top;
        return TaskbarEdge.Bottom;
    }

    /// <summary>
    /// Resolves the Windows +Y-down DIP anchor inside the Taskbar edge for a display using only public bounds.
    /// </summary>
    public static OverlayPoint ResolveTaskbarAnchor(OverlayRect monitorRect, OverlayRect workArea)
    {
        if (!monitorRect.IsValid)
            return new OverlayPoint(workArea.MidX, workArea.Bottom);

        TaskbarEdge edge = ResolveTaskbarEdge(monitorRect, workArea);
        return edge switch
        {
            TaskbarEdge.Left => new OverlayPoint(
                monitorRect.Left + Math.Max(MinTaskbarMarginDip, Math.Max(0.0, workArea.Left - monitorRect.Left) * 0.5),
                workArea.MidY),
            TaskbarEdge.Right => new OverlayPoint(
                monitorRect.Right - Math.Max(MinTaskbarMarginDip, Math.Max(0.0, monitorRect.Right - workArea.Right) * 0.5),
                workArea.MidY),
            TaskbarEdge.Top => new OverlayPoint(
                workArea.MidX,
                monitorRect.Top + Math.Max(MinTaskbarMarginDip, Math.Max(0.0, workArea.Top - monitorRect.Top) * 0.5)),
            _ => new OverlayPoint(
                workArea.MidX,
                monitorRect.Bottom - Math.Max(MinTaskbarMarginDip, Math.Max(0.0, monitorRect.Bottom - workArea.Bottom) * 0.5))
        };
    }

    /// <summary>
    /// Computes transparent flight carrier canvas dimensions with generous directional motion-blur headroom
    /// so the multi-tap shutter streak and <c>r = 1.08</c> AA skirt never clip at carrier window boundaries.
    /// </summary>
    public static (double Width, double Height) ComputeCarrierSize(
        double capsuleWidth,
        double capsuleHeight,
        double blossomDiameter)
    {
        double cw = double.IsFinite(capsuleWidth) ? Math.Max(40.0, capsuleWidth) : 280.0;
        double ch = double.IsFinite(capsuleHeight) ? Math.Max(32.0, capsuleHeight) : 44.0;
        double bd = double.IsFinite(blossomDiameter) ? Math.Max(32.0, blossomDiameter) : 68.0;
        double w = Math.Ceiling(Math.Max(cw + 64.0, Math.Max(bd + 140.0, 220.0)));
        double h = Math.Ceiling(Math.Max(ch + 140.0, Math.Max(bd + 140.0, 220.0)));
        return (w, h);
    }

    /// <summary>
    /// Constructs a hide (<see cref="ComposerFlightDirection.ToTaskbar"/>) or reveal (<see cref="ComposerFlightDirection.FromTaskbar"/>)
    /// trajectory, supporting seamless mid-flight reversal from <paramref name="startCenterOverride"/> without teleporting.
    /// </summary>
    public static ComposerFlightTrajectory Make(
        ComposerFlightDirection direction,
        OverlayPoint composerCenter,
        OverlayRect monitorRect,
        OverlayRect workArea,
        OverlayPoint? startCenterOverride = null,
        (double Vx, double Vy)? startVelocityOverride = null,
        double? startBlossomProgress = null,
        double? endBlossomProgress = null,
        double? startScaleOverride = null,
        double? startOpacityOverride = null,
        double durationSeconds = DefaultDurationSeconds)
    {
        TaskbarEdge edge = ResolveTaskbarEdge(monitorRect, workArea);
        OverlayPoint taskbarAnchor = ResolveTaskbarAnchor(monitorRect, workArea);
        OverlayPoint nominalStart = direction == ComposerFlightDirection.ToTaskbar ? composerCenter : taskbarAnchor;
        OverlayPoint targetEnd = direction == ComposerFlightDirection.ToTaskbar ? taskbarAnchor : composerCenter;
        OverlayPoint actualStart = startCenterOverride is { IsFinite: true } ov ? ov : nominalStart;

        double safeDuration = double.IsFinite(durationSeconds) ? Math.Max(0.05, durationSeconds) : DefaultDurationSeconds;
        double effectiveDuration;
        if (startCenterOverride is { IsFinite: true })
        {
            double nominalDist = double.Hypot(targetEnd.X - nominalStart.X, targetEnd.Y - nominalStart.Y);
            double actualDist = double.Hypot(targetEnd.X - actualStart.X, targetEnd.Y - actualStart.Y);
            double ratio = nominalDist > 1.0 ? Math.Clamp(actualDist / nominalDist, 0.35, 1.0) : 1.0;
            effectiveDuration = Math.Max(MinReversalDurationSeconds, safeDuration * ratio);
        }
        else
        {
            effectiveDuration = safeDuration;
        }

        double vx = 0.0;
        double vy = 0.0;
        if (startVelocityOverride is { } v0 && double.IsFinite(v0.Vx) && double.IsFinite(v0.Vy))
        {
            double chordDist = Math.Max(120.0, double.Hypot(targetEnd.X - actualStart.X, targetEnd.Y - actualStart.Y));
            double maxSpeed = Math.Min(8000.0, (chordDist * 1.6) / effectiveDuration);
            double speed = double.Hypot(v0.Vx, v0.Vy);
            if (speed > maxSpeed && speed > 1e-6)
            {
                double s = maxSpeed / speed;
                vx = v0.Vx * s;
                vy = v0.Vy * s;
            }
            else
            {
                vx = v0.Vx;
                vy = v0.Vy;
            }
        }

        double resolvedStartBlossom = startBlossomProgress ?? (direction == ComposerFlightDirection.ToTaskbar ? 0.0 : 1.0);
        double resolvedEndBlossom = endBlossomProgress ?? (direction == ComposerFlightDirection.ToTaskbar ? 1.0 : 0.0);

        return new ComposerFlightTrajectory(
            direction: direction,
            taskbarEdge: edge,
            startCenterX: actualStart.X,
            startCenterY: actualStart.Y,
            endCenterX: targetEnd.X,
            endCenterY: targetEnd.Y,
            startVelocityX: vx,
            startVelocityY: vy,
            startBlossomProgress: resolvedStartBlossom,
            endBlossomProgress: resolvedEndBlossom,
            startScale: startScaleOverride,
            startOpacity: startOpacityOverride,
            durationSeconds: effectiveDuration);
    }

    public ComposerFlightSample Sample(double elapsedSeconds, double carrierWidth, double carrierHeight)
    {
        double safeElapsed = double.IsFinite(elapsedSeconds) ? elapsedSeconds : DurationSeconds;
        double u = Math.Clamp(safeElapsed / DurationSeconds, 0.0, 1.0);
        bool isComplete = safeElapsed >= DurationSeconds;

        // Quintic smootherstep + Hermite launch tangent h(u) = u * (1 - u)^3:
        // h(0) = 0, h(1) = 0, h'(0) = 1, h'(1) = 0, h''(1) = 0.
        double oneMinusU = 1.0 - u;
        double s = u * u * u * (10.0 - 15.0 * u + 6.0 * u * u);
        double dsdu = 30.0 * u * u * oneMinusU * oneMinusU;
        double h = u * oneMinusU * oneMinusU * oneMinusU;
        double dhdu = oneMinusU * oneMinusU * (1.0 - 4.0 * u);

        double dx = EndCenterX - StartCenterX;
        double dy = EndCenterY - StartCenterY;
        double m0x = StartVelocityX * DurationSeconds;
        double m0y = StartVelocityY * DurationSeconds;

        double cx = StartCenterX + dx * s + m0x * h;
        double cy = StartCenterY + dy * s + m0y * h;
        double invDur = 1.0 / DurationSeconds;
        double vx = (dx * dsdu + m0x * dhdu) * invDur;
        double vy = (dy * dsdu + m0y * dhdu) * invDur;

        double blossomProgress;
        double scale;
        double opacity;
        if (Direction == ComposerFlightDirection.ToTaskbar)
        {
            double morphT = Smoothstep(0.0, 0.38, u);
            blossomProgress = StartBlossomProgress + (EndBlossomProgress - StartBlossomProgress) * morphT;
            scale = StartScale + (0.44 - StartScale) * s;
            double fadeOut = Smoothstep(0.78, 1.0, u);
            opacity = StartOpacity * (1.0 - fadeOut);
        }
        else
        {
            double morphT = Smoothstep(0.62, 1.0, u);
            blossomProgress = StartBlossomProgress + (EndBlossomProgress - StartBlossomProgress) * morphT;
            double pulseWindow = Smoothstep(0.70, 1.0, u);
            double arrivalPulse = 0.035 * Math.Sin(Math.PI * pulseWindow);
            scale = StartScale + (1.0 - StartScale) * s + arrivalPulse;
            double fadeIn = Smoothstep(0.0, 0.22, u);
            opacity = StartOpacity + (1.0 - StartOpacity) * fadeIn;
        }

        double safeW = Math.Max(1.0, double.IsFinite(carrierWidth) ? carrierWidth : 220.0);
        double safeH = Math.Max(1.0, double.IsFinite(carrierHeight) ? carrierHeight : 220.0);
        double streakX = vx * (0.5 * ShutterExposureSeconds);
        double streakY = vy * (0.5 * ShutterExposureSeconds);
        double maxStreak = Math.Min(MaxShutterStreakDip, Math.Min(safeW, safeH) * 0.22);
        double streakLen = double.Hypot(streakX, streakY);
        if (streakLen > maxStreak && streakLen > 1e-6)
        {
            double clampScale = maxStreak / streakLen;
            streakX *= clampScale;
            streakY *= clampScale;
        }

        if (streakLen < 1e-4 || isComplete)
        {
            streakX = 0.0;
            streakY = 0.0;
        }

        return new ComposerFlightSample(
            Progress: u,
            CenterX: cx,
            CenterY: cy,
            VelocityX: vx,
            VelocityY: vy,
            Scale: scale,
            BlossomProgress: Math.Clamp(blossomProgress, 0.0, 1.0),
            Opacity: Math.Clamp(opacity, 0.0, 1.0),
            ShutterStreakX: streakX,
            ShutterStreakY: streakY,
            IsComplete: isComplete);
    }

    private static double Smoothstep(double edge0, double edge1, double x)
    {
        double t = Math.Clamp((x - edge0) / Math.Max(1e-9, edge1 - edge0), 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }
}

/// <summary>
/// Pure pointer-drag physics mapper translating live pointer pull velocity/offset into normalized
/// <see cref="BlossomFlexState"/> shoulder deformation and underdamped release recoil impulses (PR #61).
/// </summary>
public static class BlossomDragFlexMapper
{
    public const double DragImpulseVelocityScale = 0.0022;
    public const double MaxPullDisplacement = 0.85;

    /// <summary>
    /// Converts a local pointer position inside a surface (<c>+Y</c> down in WPF DIPs) and instantaneous
    /// drag velocity (<c>DIP/sec</c>) into a normalized <see cref="BlossomFlexState"/> (<c>+Y</c> up).
    /// </summary>
    public static BlossomFlexState FromDragStep(
        double localX,
        double localY,
        double surfaceWidth,
        double surfaceHeight,
        double velocityDipPerSecX,
        double velocityDipPerSecY,
        bool reduceMotion = false)
    {
        if (reduceMotion ||
            !double.IsFinite(localX) || !double.IsFinite(localY) ||
            !double.IsFinite(surfaceWidth) || !double.IsFinite(surfaceHeight) ||
            surfaceWidth <= 1.0 || surfaceHeight <= 1.0 ||
            !double.IsFinite(velocityDipPerSecX) || !double.IsFinite(velocityDipPerSecY))
        {
            return BlossomFlexState.Zero;
        }

        double ax = Math.Clamp((localX / surfaceWidth) * 2.0 - 1.0, -1.0, 1.0);
        // Flip Y from WPF (+Y down) into mathematical Blossom contour coordinates (+Y up).
        double ay = Math.Clamp(1.0 - (localY / surfaceHeight) * 2.0, -1.0, 1.0);

        double rawDx = Math.Tanh(velocityDipPerSecX / 680.0) * MaxPullDisplacement;
        double rawDy = Math.Tanh(-velocityDipPerSecY / 680.0) * MaxPullDisplacement;
        double mag = double.Hypot(rawDx, rawDy);
        if (mag > MaxPullDisplacement && mag > 1e-6)
        {
            double s = MaxPullDisplacement / mag;
            rawDx *= s;
            rawDy *= s;
        }

        return new BlossomFlexState(ax, ay, rawDx, rawDy);
    }

    public static (double Vx, double Vy) ComputeReleaseImpulse(
        double velocityDipPerSecX,
        double velocityDipPerSecY,
        bool reduceMotion = false)
    {
        if (reduceMotion || !double.IsFinite(velocityDipPerSecX) || !double.IsFinite(velocityDipPerSecY))
            return (0.0, 0.0);

        double vx = Math.Clamp(velocityDipPerSecX * DragImpulseVelocityScale, -5.0, 5.0);
        double vy = Math.Clamp(-velocityDipPerSecY * DragImpulseVelocityScale, -5.0, 5.0);
        return (vx, vy);
    }
}
