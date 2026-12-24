namespace Skydive.Core;

// MARK: - Target Window Frame Resolution (Pure Fail-Closed Filter)

public sealed record ClickEffectWindowCandidate(
    int ProcessId,
    bool IsVisible,
    bool IsMinimized,
    bool IsCloaked,
    bool IsToolWindow,
    bool IsDesktopShellWindow,
    double Alpha,
    PixelRect Bounds);

/// <summary>
/// Distinguishes an authoritative live window lookup (where <c>null</c> means empty desktop/wallpaper)
/// from unavailability of the OS window query (aligned with macOS PR #43 review fix).
/// </summary>
public readonly record struct LiveWindowLookupResult(bool IsAvailable, PixelRect? WindowRect)
{
    public static LiveWindowLookupResult Resolved(PixelRect? rect) => new(true, rect is { IsValid: true } r ? r : null);
    public static LiveWindowLookupResult Unavailable => new(false, null);
}

/// <summary>
/// Pure fail-closed target-window filter for click effects (aligned 1:1 with macOS PR #43 `ClickEffectWindowResolver`).
/// Skips own PID, invisible/minimized/cloaked windows, non-normal tool/overlay/desktop-shell windows,
/// near-zero alpha windows, and tiny helper windows (&lt; 120x80).
/// </summary>
public static class ClickEffectWindowFilter
{
    public const int MinWindowWidth = 120;
    public const int MinWindowHeight = 80;
    public const double MinWindowAlpha = 0.01;

    private static readonly HashSet<string> DesktopShellClassNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "DV2ControlHost",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "Shell_InputSwitchTopLevelWindow"
    };

    public static bool IsDesktopShellClassName(string? className) =>
        !string.IsNullOrWhiteSpace(className) && DesktopShellClassNames.Contains(className.Trim());

    public static bool ContainsPixel(PixelRect bounds, DesktopPixel point) =>
        bounds.IsValid &&
        point.X >= bounds.Left && point.X < bounds.Right &&
        point.Y >= bounds.Top && point.Y < bounds.Bottom;

    public static bool IsEligibleCandidate(ClickEffectWindowCandidate candidate, int ownPid)
    {
        if (candidate.ProcessId == ownPid)
            return false;
        if (!candidate.IsVisible || candidate.IsMinimized || candidate.IsCloaked)
            return false;
        if (candidate.IsToolWindow || candidate.IsDesktopShellWindow)
            return false;
        if (!double.IsFinite(candidate.Alpha) || candidate.Alpha <= MinWindowAlpha)
            return false;
        if (!candidate.Bounds.IsValid ||
            candidate.Bounds.Width < MinWindowWidth ||
            candidate.Bounds.Height < MinWindowHeight)
        {
            return false;
        }
        return true;
    }

    public static PixelRect? ResolveWindowRect(
        DesktopPixel point,
        IReadOnlyList<ClickEffectWindowCandidate> zOrderedWindows,
        int ownPid)
    {
        if (zOrderedWindows is null || zOrderedWindows.Count == 0)
            return null;

        foreach (var candidate in zOrderedWindows)
        {
            if (!IsEligibleCandidate(candidate, ownPid))
                continue;
            if (ContainsPixel(candidate.Bounds, point))
                return candidate.Bounds;
        }

        return null;
    }

    /// <summary>
    /// Resolves the click target window rect using the exact macOS PR #43 review semantics:
    /// - When live lookup is enabled and returns <see cref="LiveWindowLookupResult.Resolved"/>,
    ///   that answer is authoritative (an empty-desktop <c>null</c> NEVER falls back to stale <paramref name="fallbackWindowBounds"/>).
    /// - Only when live lookup is disabled or returns <see cref="LiveWindowLookupResult.Unavailable"/>
    ///   does resolution fall back to <paramref name="fallbackWindowBounds"/> (if valid, &gt;= 120x80, and containing <paramref name="point"/>).
    /// </summary>
    public static PixelRect? ResolveWithFallback(
        DesktopPixel point,
        bool liveLookupEnabled,
        Func<DesktopPixel, LiveWindowLookupResult>? liveLookup,
        PixelRect? fallbackWindowBounds)
    {
        if (liveLookupEnabled && liveLookup is not null)
        {
            var result = liveLookup(point);
            if (result.IsAvailable)
                return result.WindowRect;
        }

        if (fallbackWindowBounds is { IsValid: true } fallback &&
            fallback.Width >= MinWindowWidth &&
            fallback.Height >= MinWindowHeight &&
            ContainsPixel(fallback, point))
        {
            return fallback;
        }

        return null;
    }
}

// MARK: - Aurora & Spark Animation Curve Math (1:1 Parity With macOS PR #43 `AuroraClickEffectMath`)

public readonly record struct AuroraClickFrameState(
    double Progress,
    double ShockwaveRadius,
    double ShockwaveThickness,
    double ShockwaveOpacity,
    double ImpactFlashOpacity,
    double EdgeGlowOpacity,
    double EdgeGlowAngleDegrees,
    bool IsFinished);

public readonly record struct ResolvedClickContainer(
    OverlayRect Rect,
    double CornerRadius);

public readonly record struct AuroraSparkParticle(
    double X,
    double Y,
    double Radius,
    double Opacity,
    int ColorSlot);

/// <summary>
/// Pure deterministic animation evaluator driving the radial prism shockwave, pinpoint click flash,
/// structured spark glints, and flowing inward window edge-glow rotation
/// (aligned 1:1 with macOS PR #43 `AuroraClickEffectMath`).
/// </summary>
public static class AuroraClickEffectMath
{
    public const double ShockwaveEndProgress = 0.78;
    public const double ImpactFlashEndProgress = 0.24;
    public const double EdgeGlowRiseStartProgress = 0.08;
    public const double EdgeGlowPeakStartProgress = 0.30;
    public const double EdgeGlowPeakEndProgress = 0.58;
    public const double EdgeGlowTotalSweepDegrees = 140.0;
    public const double DefaultFeatherMargin = 120.0;
    public const double WindowCornerRadius = 12.0;

    /// <summary>
    /// Returns <c>true</c> only when <paramref name="localOrigin"/> lies within <c>[0, canvasWidth] x [0, canvasHeight]</c>
    /// (plus <paramref name="margin"/> edge tolerance) so a ripple originating on another display never leaks
    /// onto the active display as a full-screen edge glow during mid-animation display switches.
    /// </summary>
    public static bool IsOriginWithinCanvas(
        OverlayPoint localOrigin,
        double canvasWidth,
        double canvasHeight,
        double margin = 8.0)
    {
        if (!localOrigin.IsFinite ||
            !double.IsFinite(canvasWidth) || !double.IsFinite(canvasHeight) ||
            !double.IsFinite(margin) ||
            canvasWidth <= 0.0 || canvasHeight <= 0.0)
        {
            return false;
        }

        var canvasBounds = new OverlayRect(0.0, 0.0, canvasWidth, canvasHeight);
        return canvasBounds.InsetBy(-margin, -margin).Contains(localOrigin);
    }

    /// <summary>
    /// Resolves the local clip container (<paramref name="targetWindowLocalRect"/> clipped to the active canvas
    /// with 12pt corners, or full display canvas with 0pt corners when null/outside/too small).
    /// </summary>
    public static ResolvedClickContainer ResolveContainer(
        OverlayRect? targetWindowLocalRect,
        double canvasWidth,
        double canvasHeight)
    {
        double safeW = double.IsFinite(canvasWidth) && canvasWidth > 0.0 ? canvasWidth : 0.0;
        double safeH = double.IsFinite(canvasHeight) && canvasHeight > 0.0 ? canvasHeight : 0.0;
        var fullDisplay = new OverlayRect(0.0, 0.0, safeW, safeH);

        if (targetWindowLocalRect is not { IsFinite: true } rawWindow)
            return new ResolvedClickContainer(fullDisplay, 0.0);

        var clipped = rawWindow.Standardized().Intersect(fullDisplay);
        if (clipped is not { IsValid: true } c || c.Width < 40.0 || c.Height < 40.0)
            return new ResolvedClickContainer(fullDisplay, 0.0);

        bool isFullDisplayCoverage =
            Math.Abs(c.Width - fullDisplay.Width) <= 2.0 &&
            Math.Abs(c.Height - fullDisplay.Height) <= 2.0;

        return new ResolvedClickContainer(c, isFullDisplayCoverage ? 0.0 : WindowCornerRadius);
    }

    /// <summary>
    /// Distance from <paramref name="origin"/> to the farthest corner of <paramref name="containerRect"/>
    /// plus feather margin so the radial wave cleanly washes past every edge for both corner and center clicks.
    /// </summary>
    public static double MaxSweepRadius(
        OverlayPoint origin,
        OverlayRect containerRect,
        double featherMargin = DefaultFeatherMargin)
    {
        var std = containerRect.Standardized();
        double dx = Math.Max(Math.Abs(origin.X - std.Left), Math.Abs(std.Right - origin.X));
        double dy = Math.Max(Math.Abs(origin.Y - std.Top), Math.Abs(std.Bottom - origin.Y));
        double cornerDistance = double.Hypot(dx, dy);
        double safeFeather = double.IsFinite(featherMargin) ? Math.Max(0.0, featherMargin) : 0.0;
        return Math.Max(1.0, cornerDistance + safeFeather);
    }

    public static AuroraClickFrameState Evaluate(
        double elapsedSeconds,
        double durationSeconds,
        OverlayPoint origin,
        OverlayRect containerRect)
    {
        double maxR = MaxSweepRadius(origin, containerRect);
        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0.0 || !double.IsFinite(elapsedSeconds))
        {
            return new AuroraClickFrameState(
                Progress: 1.0,
                ShockwaveRadius: maxR,
                ShockwaveThickness: 0.0,
                ShockwaveOpacity: 0.0,
                ImpactFlashOpacity: 0.0,
                EdgeGlowOpacity: 0.0,
                EdgeGlowAngleDegrees: EdgeGlowTotalSweepDegrees,
                IsFinished: true);
        }

        double clampedElapsed = Math.Max(0.0, elapsedSeconds);
        double t = Math.Min(1.0, clampedElapsed / durationSeconds);
        if (t >= 1.0)
        {
            return new AuroraClickFrameState(
                Progress: 1.0,
                ShockwaveRadius: maxR,
                ShockwaveThickness: 0.0,
                ShockwaveOpacity: 0.0,
                ImpactFlashOpacity: 0.0,
                EdgeGlowOpacity: 0.0,
                EdgeGlowAngleDegrees: EdgeGlowTotalSweepDegrees,
                IsFinished: true);
        }

        // 1. Exponential ease-out radial wave sweep across 0.0 ... ShockwaveEndProgress (0.78)
        double waveT = Math.Clamp(t / ShockwaveEndProgress, 0.0, 1.0);
        double waveEaseOut = 1.0 - Math.Pow(1.0 - waveT, 3.0);
        const double initialRadius = 10.0;
        double shockwaveRadius = initialRadius + (maxR - initialRadius) * waveEaseOut;

        const double minBand = 48.0;
        double peakBand = Math.Min(260.0, Math.Max(120.0, maxR * 0.24));
        double shockwaveThickness = minBand + (peakBand - minBand) * Math.Sin(waveT * Math.PI * 0.65);

        double shockwaveOpacity;
        if (t <= 0.0 || t >= ShockwaveEndProgress)
            shockwaveOpacity = 0.0;
        else if (t < 0.08)
            shockwaveOpacity = Smoothstep(0.0, 0.08, t);
        else if (t <= 0.32)
            shockwaveOpacity = 1.0;
        else
            shockwaveOpacity = 1.0 - Smoothstep(0.32, ShockwaveEndProgress, t);

        // 2. Crisp pinpoint impact flash (0.0 ... ImpactFlashEndProgress = 0.24)
        double impactFlashOpacity;
        if (t >= ImpactFlashEndProgress)
        {
            impactFlashOpacity = 0.0;
        }
        else
        {
            double u = t / ImpactFlashEndProgress;
            impactFlashOpacity = Math.Pow(1.0 - u, 1.8);
        }

        // 3. Flowing window edge-glow illumination (rises 0.08..0.30, peaks 0.30..0.58, fades 0.58..1.0)
        double edgeGlowOpacity;
        if (t <= EdgeGlowRiseStartProgress)
            edgeGlowOpacity = 0.0;
        else if (t < EdgeGlowPeakStartProgress)
            edgeGlowOpacity = Smoothstep(EdgeGlowRiseStartProgress, EdgeGlowPeakStartProgress, t);
        else if (t <= EdgeGlowPeakEndProgress)
            edgeGlowOpacity = 1.0;
        else
            edgeGlowOpacity = 1.0 - Smoothstep(EdgeGlowPeakEndProgress, 1.0, t);

        // Smooth decelerating ~140-degree rotation staying in motion all the way through fade-out.
        double rotationEase = 0.35 * t + 0.65 * (1.0 - Math.Pow(1.0 - t, 2.0));
        double edgeGlowAngleDegrees = rotationEase * EdgeGlowTotalSweepDegrees;

        return new AuroraClickFrameState(
            Progress: t,
            ShockwaveRadius: shockwaveRadius,
            ShockwaveThickness: shockwaveThickness,
            ShockwaveOpacity: shockwaveOpacity,
            ImpactFlashOpacity: impactFlashOpacity,
            EdgeGlowOpacity: edgeGlowOpacity,
            EdgeGlowAngleDegrees: edgeGlowAngleDegrees,
            IsFinished: false);
    }

    /// <summary>
    /// Computes deterministic golden-angle luminous micro-spark particles for <see cref="ClickEffectStyle.Spark"/>
    /// bursts radiating smoothly from <paramref name="origin"/> during early shockwave expansion (<c>t &lt; 0.55</c>).
    /// </summary>
    public static IReadOnlyList<AuroraSparkParticle> ComputeSparkParticles(
        double progress,
        OverlayPoint origin,
        double shockwaveRadius,
        int count = 8)
    {
        if (!double.IsFinite(progress) || progress <= 0.0 || progress >= 0.55 || !origin.IsFinite || count <= 0)
            return Array.Empty<AuroraSparkParticle>();

        const double goldenAngleRad = 2.39996322972865332;
        double u = progress / 0.55;
        double fade = Math.Sin(Math.Min(1.0, u) * Math.PI);
        double reach = Math.Min(160.0, Math.Max(32.0, shockwaveRadius * 0.42));

        var list = new AuroraSparkParticle[count];
        for (int i = 0; i < count; i++)
        {
            double angle = i * goldenAngleRad + progress * 0.85;
            double speedFactor = 0.65 + 0.35 * ((i * 37 % 10) / 9.0);
            double dist = 12.0 + reach * speedFactor * (1.0 - Math.Pow(1.0 - u, 2.2));
            double x = origin.X + Math.Cos(angle) * dist;
            double y = origin.Y + Math.Sin(angle) * dist;
            double radius = Math.Max(1.2, (3.4 - 1.8 * u) * (0.8 + 0.4 * (i % 2)));
            double opacity = Math.Clamp(fade * (0.72 + 0.24 * (i % 2)), 0.0, 1.0);
            list[i] = new AuroraSparkParticle(x, y, radius, opacity, i % 4);
        }

        return list;
    }

    private static double Smoothstep(double edge0, double edge1, double x)
    {
        if (edge1 <= edge0)
            return x >= edge1 ? 1.0 : 0.0;
        double u = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return u * u * (3.0 - 2.0 * u);
    }
}
