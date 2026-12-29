namespace Skydive.Core;

/// <summary>
/// Discrete choreography phases for `ink text1` and narration pill entrance/streaming/settle animations
/// (aligned 1:1 with macOS PR #50 `InkTextPillAnimation.swift`).
/// </summary>
public enum InkTextPillPhase
{
    RingAppear,
    PillMorph,
    Streaming,
    MetaballDetach,
    Settled
}

/// <summary>
/// Pure visual frame snapshot evaluated at any elapsed timestamp for an `ink text1` pill.
/// </summary>
public readonly record struct InkTextPillFrameState(
    InkTextPillPhase Phase,
    bool IsAnimating,
    double RevealedCharProgress,
    int RevealedCharCount,
    double RingAppearOpacity,
    double RingAppearBlur,
    double RingScale,
    double RingInnerWhiteRatio,
    double PillMorphProgress,
    double TextOpacity,
    double MetaballDetachProgress,
    double TrailingWhiteDotRatio,
    bool DetachedDotVisible,
    double DetachedDotOpacity,
    double DetachedDotScale,
    double DetachedDotBlur)
{
    public static InkTextPillFrameState Settled(int characterCount)
    {
        int count = Math.Max(0, characterCount);
        return new InkTextPillFrameState(
            Phase: InkTextPillPhase.Settled,
            IsAnimating: false,
            RevealedCharProgress: count,
            RevealedCharCount: count,
            RingAppearOpacity: 1.0,
            RingAppearBlur: 0.0,
            RingScale: 1.0,
            RingInnerWhiteRatio: 0.0,
            PillMorphProgress: 1.0,
            TextOpacity: 1.0,
            MetaballDetachProgress: 1.0,
            TrailingWhiteDotRatio: 0.0,
            DetachedDotVisible: false,
            DetachedDotOpacity: 0.0,
            DetachedDotScale: 0.0,
            DetachedDotBlur: 0.0);
    }
}

/// <summary>
/// Frozen entrance/streaming cancel fade-out snapshot for an early-cancelled streaming `ink text1` pill
/// (avoids snapping to <see cref="InkTextPillPhase.Settled"/> or flashing full text when cancelled mid-entrance).
/// </summary>
public readonly record struct InkTextPillCancelExitState(
    InkTextPillFrameState Frame,
    double Opacity,
    double Scale);

/// <summary>
/// Pure, deterministic timing evaluator for `ink text1` pill entrance (~265ms), live SSE streaming hold,
/// metaball detachment, 67ms left-to-right wipe exit, and smooth early-cancel fade-out
/// (aligned 1:1 with macOS PR #50 `InkTextPillTiming`).
/// </summary>
public sealed record InkTextPillTiming(
    double RingAppearDuration = 0.095,
    double PillMorphDuration = 0.170,
    double BaseStreamDuration = 0.240,
    double PerCharStreamDuration = 0.018,
    double MaxStreamDuration = 0.850,
    double MetaballDetachDuration = 0.120,
    double PostDetachHoldDuration = 0.060,
    double DetachedDotFadeDuration = 0.090,
    double WipeExitDuration = 0.067)
{
    public static InkTextPillTiming Default { get; } = new();

    /// <summary>End of the initial ring-appear + mini-pill morph choreography (~265ms).</summary>
    public double MiniPillEnd => RingAppearDuration + PillMorphDuration;

    public double StreamDuration(int characterCount)
    {
        int count = Math.Max(1, characterCount);
        return Math.Clamp(BaseStreamDuration + count * PerCharStreamDuration, BaseStreamDuration, MaxStreamDuration);
    }

    public double StreamEnd(int characterCount) => MiniPillEnd + StreamDuration(characterCount);

    public double DetachEnd(int characterCount) => StreamEnd(characterCount) + MetaballDetachDuration;

    public double HoldEnd(int characterCount) => DetachEnd(characterCount) + PostDetachHoldDuration;

    public double TotalDuration(int characterCount) => HoldEnd(characterCount) + DetachedDotFadeDuration;

    /// <summary>
    /// Evaluates the exact animation snapshot at <paramref name="rawElapsed"/> seconds since pill appearance.
    /// When <paramref name="isStreaming"/> is <c>true</c>, overlaps the ~265ms entrance choreography with incoming
    /// SSE generation and holds smoothly inside <see cref="InkTextPillPhase.Streaming"/> (with the trailing white
    /// dot alive) until finalized (<c>isStreaming == false</c>), never detaching prematurely mid-line.
    /// </summary>
    public InkTextPillFrameState Evaluate(double rawElapsed, int rawCount, bool isStreaming)
    {
        double t = Math.Max(0.0, double.IsFinite(rawElapsed) ? rawElapsed : 0.0);
        if (!isStreaming)
            return Evaluate(t, rawCount);

        if (t < MiniPillEnd)
            return Evaluate(t, Math.Max(1, rawCount));

        if (rawCount <= 0)
        {
            return new InkTextPillFrameState(
                Phase: InkTextPillPhase.Streaming,
                IsAnimating: true,
                RevealedCharProgress: 0.0,
                RevealedCharCount: 0,
                RingAppearOpacity: 1.0,
                RingAppearBlur: 0.0,
                RingScale: 1.0,
                RingInnerWhiteRatio: 0.0,
                PillMorphProgress: 1.0,
                TextOpacity: 0.0,
                MetaballDetachProgress: 0.0,
                TrailingWhiteDotRatio: 1.0,
                DetachedDotVisible: true,
                DetachedDotOpacity: 1.0,
                DetachedDotScale: 1.0,
                DetachedDotBlur: 0.0);
        }

        double tStreamEnd = StreamEnd(rawCount);
        if (t >= tStreamEnd)
        {
            return new InkTextPillFrameState(
                Phase: InkTextPillPhase.Streaming,
                IsAnimating: true,
                RevealedCharProgress: rawCount,
                RevealedCharCount: rawCount,
                RingAppearOpacity: 1.0,
                RingAppearBlur: 0.0,
                RingScale: 1.0,
                RingInnerWhiteRatio: 0.0,
                PillMorphProgress: 1.0,
                TextOpacity: 1.0,
                MetaballDetachProgress: 0.0,
                TrailingWhiteDotRatio: 1.0,
                DetachedDotVisible: true,
                DetachedDotOpacity: 1.0,
                DetachedDotScale: 1.0,
                DetachedDotBlur: 0.0);
        }

        return Evaluate(t, rawCount);
    }

    public InkTextPillFrameState Evaluate(double rawElapsed, int rawCount)
    {
        double t = Math.Max(0.0, double.IsFinite(rawElapsed) ? rawElapsed : 0.0);
        int count = Math.Max(1, rawCount);

        if (t < RingAppearDuration)
        {
            double p = Clamp01(t / Math.Max(1e-6, RingAppearDuration));
            double eased = EaseOutQuad(p);
            return new InkTextPillFrameState(
                Phase: InkTextPillPhase.RingAppear,
                IsAnimating: true,
                RevealedCharProgress: 0.0,
                RevealedCharCount: 0,
                RingAppearOpacity: eased,
                RingAppearBlur: (1.0 - eased) * 4.0,
                RingScale: 0.72 + 0.28 * eased,
                RingInnerWhiteRatio: 1.0,
                PillMorphProgress: 0.0,
                TextOpacity: 0.0,
                MetaballDetachProgress: 0.0,
                TrailingWhiteDotRatio: 0.0,
                DetachedDotVisible: false,
                DetachedDotOpacity: 0.0,
                DetachedDotScale: 0.0,
                DetachedDotBlur: 0.0);
        }

        if (t < MiniPillEnd)
        {
            double p = Clamp01((t - RingAppearDuration) / Math.Max(1e-6, PillMorphDuration));
            double eased = EaseInOutQuad(p);
            return new InkTextPillFrameState(
                Phase: InkTextPillPhase.PillMorph,
                IsAnimating: true,
                RevealedCharProgress: 0.0,
                RevealedCharCount: 0,
                RingAppearOpacity: 1.0,
                RingAppearBlur: 0.0,
                RingScale: 1.0,
                RingInnerWhiteRatio: Math.Max(0.0, 1.0 - eased),
                PillMorphProgress: eased,
                TextOpacity: 0.0,
                MetaballDetachProgress: 0.0,
                TrailingWhiteDotRatio: eased,
                DetachedDotVisible: true,
                DetachedDotOpacity: eased,
                DetachedDotScale: 0.8 + 0.2 * eased,
                DetachedDotBlur: 0.0);
        }

        double streamEnd = StreamEnd(count);
        if (t < streamEnd)
        {
            double p = Clamp01((t - MiniPillEnd) / Math.Max(1e-6, streamEnd - MiniPillEnd));
            double revealed = p * count;
            return new InkTextPillFrameState(
                Phase: InkTextPillPhase.Streaming,
                IsAnimating: true,
                RevealedCharProgress: revealed,
                RevealedCharCount: Math.Min(count, (int)Math.Floor(revealed)),
                RingAppearOpacity: 1.0,
                RingAppearBlur: 0.0,
                RingScale: 1.0,
                RingInnerWhiteRatio: 0.0,
                PillMorphProgress: 1.0,
                TextOpacity: 1.0,
                MetaballDetachProgress: 0.0,
                TrailingWhiteDotRatio: 1.0,
                DetachedDotVisible: true,
                DetachedDotOpacity: 1.0,
                DetachedDotScale: 1.0,
                DetachedDotBlur: 0.0);
        }

        double detachEnd = DetachEnd(count);
        if (t < detachEnd)
        {
            double p = Clamp01((t - streamEnd) / Math.Max(1e-6, MetaballDetachDuration));
            double eased = EaseInOutQuad(p);
            return new InkTextPillFrameState(
                Phase: InkTextPillPhase.MetaballDetach,
                IsAnimating: true,
                RevealedCharProgress: count,
                RevealedCharCount: count,
                RingAppearOpacity: 1.0,
                RingAppearBlur: 0.0,
                RingScale: 1.0,
                RingInnerWhiteRatio: 0.0,
                PillMorphProgress: 1.0,
                TextOpacity: 1.0,
                MetaballDetachProgress: eased,
                TrailingWhiteDotRatio: 1.0 - eased,
                DetachedDotVisible: true,
                DetachedDotOpacity: 1.0,
                DetachedDotScale: 1.0,
                DetachedDotBlur: 0.0);
        }

        double holdEnd = HoldEnd(count);
        if (t < holdEnd)
        {
            return new InkTextPillFrameState(
                Phase: InkTextPillPhase.MetaballDetach,
                IsAnimating: true,
                RevealedCharProgress: count,
                RevealedCharCount: count,
                RingAppearOpacity: 1.0,
                RingAppearBlur: 0.0,
                RingScale: 1.0,
                RingInnerWhiteRatio: 0.0,
                PillMorphProgress: 1.0,
                TextOpacity: 1.0,
                MetaballDetachProgress: 1.0,
                TrailingWhiteDotRatio: 0.0,
                DetachedDotVisible: true,
                DetachedDotOpacity: 1.0,
                DetachedDotScale: 1.0,
                DetachedDotBlur: 0.0);
        }

        double totalEnd = TotalDuration(count);
        if (t < totalEnd)
        {
            double p = Clamp01((t - holdEnd) / Math.Max(1e-6, DetachedDotFadeDuration));
            double eased = EaseOutQuad(p);
            return new InkTextPillFrameState(
                Phase: InkTextPillPhase.MetaballDetach,
                IsAnimating: true,
                RevealedCharProgress: count,
                RevealedCharCount: count,
                RingAppearOpacity: 1.0,
                RingAppearBlur: 0.0,
                RingScale: 1.0,
                RingInnerWhiteRatio: 0.0,
                PillMorphProgress: 1.0,
                TextOpacity: 1.0,
                MetaballDetachProgress: 1.0,
                TrailingWhiteDotRatio: 0.0,
                DetachedDotVisible: true,
                DetachedDotOpacity: 1.0 - eased,
                DetachedDotScale: 1.0 - 0.35 * eased,
                DetachedDotBlur: 3.0 * eased);
        }

        return InkTextPillFrameState.Settled(count);
    }

    public double EvaluateWipeExit(double rawExitElapsed)
    {
        double p = Clamp01((double.IsFinite(rawExitElapsed) ? rawExitElapsed : 0.0) / Math.Max(1e-6, WipeExitDuration));
        return EaseInOutQuad(p);
    }

    /// <summary>
    /// Evaluates a clean fade-out snapshot when a streaming `ink text1` pill is cancelled/erased before
    /// finalization (especially while still inside its <c>&lt;265ms</c> entrance choreography), preserving
    /// the frozen entrance/streaming frame without snapping to <see cref="InkTextPillPhase.Settled"/> or flashing full text.
    /// </summary>
    public InkTextPillCancelExitState EvaluateStreamingCancelExit(
        double rawExitElapsed,
        double streamElapsedAtCancel,
        int rawCount)
    {
        double p = Clamp01((double.IsFinite(rawExitElapsed) ? rawExitElapsed : 0.0) / Math.Max(1e-6, WipeExitDuration));
        double eased = EaseOutQuad(p);
        double opacity = Math.Max(0.0, 1.0 - eased);
        double scale = 1.0 - 0.12 * eased;
        var frozenFrame = Evaluate(
            Math.Max(0.0, double.IsFinite(streamElapsedAtCancel) ? streamElapsedAtCancel : 0.0),
            rawCount,
            isStreaming: true);
        return new InkTextPillCancelExitState(frozenFrame, opacity, scale);
    }

    private static double Clamp01(double x) => Math.Clamp(double.IsFinite(x) ? x : 0.0, 0.0, 1.0);
    private static double EaseOutQuad(double t) => 1.0 - (1.0 - t) * (1.0 - t);
    private static double EaseInOutQuad(double t) => t < 0.5 ? 2.0 * t * t : 1.0 - Math.Pow(-2.0 * t + 2.0, 2.0) * 0.5;
}

/// <summary>
/// Proportional frame geometry for the `ink text1` pill entrance ring, streaming pill, and trailing metaball dot
/// (aligned 1:1 with macOS PR #131 `InkTextPillGeometry.compute`: scales proportionally with
/// <c>singleLinePillHeight</c> anchored at the 40pt reference with zero fixed upper ceilings).
/// </summary>
public readonly record struct InkTextPillGeometry(
    OverlayRect PillRect,
    double PillCornerRadius,
    OverlayPoint RightCapCenter,
    double RightCapRadius,
    OverlayPoint DotCenter,
    double DotOuterRadius,
    double DotInnerWhiteRadius,
    bool BridgeActive,
    double BridgeProgress,
    double OverhangWidth,
    double StreamingDotReserve,
    double RingDiameter)
{
    public static (double DotDiameter, double DotGap, double TotalBudget) ComputeStreamingDotMetrics(double singleLinePillHeight)
    {
        double baseH = Math.Max(28.0, double.IsFinite(singleLinePillHeight) ? singleLinePillHeight : 40.0);
        double dotRadius = Math.Max(7.5, baseH * 0.24);
        double dotDiameter = Math.Max(6.0, dotRadius * 0.62 * 2.0);
        double dotGap = Math.Max(4.0, dotRadius * 0.45);
        return (dotDiameter, dotGap, dotDiameter + dotGap);
    }

    public static InkTextPillGeometry Compute(
        InkTextPillFrameState frame,
        double settledPillWidth,
        double settledPillHeight,
        double singleLinePillHeight,
        double interpolatedTextWidth,
        double interpolatedTextHeight,
        double horizontalPadding,
        double verticalPadding,
        double? singleLineTextHeight = null)
    {
        double finalW = Math.Max(44.0, double.IsFinite(settledPillWidth) ? settledPillWidth : 44.0);
        double finalH = Math.Max(28.0, double.IsFinite(settledPillHeight) ? settledPillHeight : 28.0);
        double rawSingleH = double.IsFinite(singleLinePillHeight) ? singleLinePillHeight : finalH;
        double baseH = Math.Min(finalH, Math.Max(28.0, rawSingleH));
        double safePadV = double.IsFinite(verticalPadding) ? Math.Max(0.0, verticalPadding) : 7.0;
        double resolvedLineHeight = Math.Max(
            12.0,
            singleLineTextHeight is { } slh && double.IsFinite(slh)
                ? slh
                : Math.Max(12.0, baseH - safePadV * 2.0));

        // Proportional scaling anchored to the standard 40pt pill reference (macOS PR #131 + PR #167):
        // dotRadius = 0.24 * baseH (9.6pt at 40pt), dotGap = 0.165 * baseH (6.6pt at 40pt) -> +25.8pt overhang.
        double dotRadius = Math.Max(7.5, baseH * 0.24);
        double dotGap = Math.Max(5.0, baseH * 0.165);
        double overhangMargin = Math.Max(6.0, baseH * 0.15);
        double overhang = dotGap + dotRadius * 2.0 + overhangMargin;

        // Hollow entrance ring diameter (~68% of single-line pill height, ~27.2pt at 40pt pill)
        double ringDiameter = Math.Max(22.0, baseH * 0.68);
        double ringRadius = ringDiameter * 0.5;
        double ringCenterY = baseH * 0.5;
        double ringCenterX = Math.Max(ringRadius, baseH * 0.5);

        // Internal white dot clearance inside the right end of the pill while streaming
        double streamingDotReserve = dotRadius * 1.9 + Math.Max(8.0, baseH * 0.20);
        // PR #167: Multi-line corner radius cap aligned with original Skydive's 20pt rounded card at 40pt baseline,
        // scaling proportionally (0.50 * baseH) on large pills so 1-line capsule -> multi-line card morphs seamlessly.
        double multiLineMaxCornerRadius = Math.Max(20.0, baseH * 0.50);

        double ResolvedCornerRadius(double h) =>
            h <= baseH * 1.3
                ? Math.Min(multiLineMaxCornerRadius, h * 0.5)
                : Math.Min(multiLineMaxCornerRadius, h * 0.36);

        double TrailingDotY(OverlayRect rect, double cornerRadius)
        {
            double midY = rect.Top + rect.Height * 0.5;
            if (rect.Height <= baseH * 1.3)
                return midY;
            double capR = Math.Min(cornerRadius, Math.Min(rect.Width, rect.Height) * 0.5);
            double rawLastLineY = rect.Bottom - safePadV - resolvedLineHeight * 0.5;
            double minY = rect.Top + capR;
            double maxY = Math.Max(minY, rect.Bottom - capR);
            return Math.Clamp(rawLastLineY, minY, maxY);
        }

        OverlayRect pillRect;
        double pillCornerRadius;
        OverlayPoint dotCenter;
        double dotOuterRadius;
        double dotInnerWhiteRadius;
        bool bridgeActive;
        double bridgeProgress;

        switch (frame.Phase)
        {
            case InkTextPillPhase.RingAppear:
            {
                double r = ringRadius * Math.Max(0.05, frame.RingScale);
                pillRect = new OverlayRect(ringCenterX - r, ringCenterY - r, r * 2.0, r * 2.0);
                pillCornerRadius = r;
                dotCenter = new OverlayPoint(ringCenterX, ringCenterY);
                dotOuterRadius = r;
                dotInnerWhiteRadius = r * frame.RingInnerWhiteRatio;
                bridgeActive = false;
                bridgeProgress = 0.0;
                break;
            }

            case InkTextPillPhase.PillMorph:
            {
                double e = Math.Clamp(frame.PillMorphProgress, 0.0, 1.0);
                double miniPillW = Math.Min(finalW + streamingDotReserve, Math.Max(baseH * 1.35, 52.0));
                double curW = Lerp(ringDiameter, miniPillW, e);
                double curH = Lerp(ringDiameter, baseH, e);
                double curX = Lerp(ringCenterX - ringRadius, 0.0, e);
                double curY = (baseH - curH) * 0.5;
                pillRect = new OverlayRect(curX, curY, curW, curH);
                pillCornerRadius = curH * 0.5;
                double innerDotX = pillRect.Right - curH * 0.42;
                dotCenter = new OverlayPoint(Lerp(ringCenterX, innerDotX, e), pillRect.Top + pillRect.Height * 0.5);
                dotOuterRadius = Lerp(ringRadius, dotRadius, e);
                dotInnerWhiteRadius = dotOuterRadius * frame.RingInnerWhiteRatio;
                bridgeActive = false;
                bridgeProgress = 0.0;
                break;
            }

            case InkTextPillPhase.Streaming:
            {
                double minW = Math.Max(baseH * 1.35, 52.0);
                double rawStreamW = interpolatedTextWidth + horizontalPadding * 2.0 + streamingDotReserve;
                double curW = Math.Min(finalW + streamingDotReserve * 0.55, Math.Max(minW, rawStreamW));
                double rawStreamH = interpolatedTextHeight + safePadV * 2.0;
                double curH = Math.Min(finalH, Math.Max(baseH, rawStreamH));
                pillRect = new OverlayRect(0.0, 0.0, curW, curH);
                pillCornerRadius = ResolvedCornerRadius(curH);
                double streamingDotInset = Math.Min(curH * 0.42, dotRadius + Math.Max(9.0, baseH * 0.225));
                dotCenter = new OverlayPoint(pillRect.Right - streamingDotInset, TrailingDotY(pillRect, pillCornerRadius));
                dotOuterRadius = dotRadius;
                dotInnerWhiteRadius = dotRadius * 0.62;
                bridgeActive = false;
                bridgeProgress = 0.0;
                break;
            }

            case InkTextPillPhase.MetaballDetach:
            {
                double p = Math.Clamp(frame.MetaballDetachProgress, 0.0, 1.0);
                if (p >= 1.0)
                {
                    pillRect = new OverlayRect(0.0, 0.0, finalW, finalH);
                    pillCornerRadius = ResolvedCornerRadius(finalH);
                    dotCenter = new OverlayPoint(finalW + dotGap + dotRadius, TrailingDotY(pillRect, pillCornerRadius));
                    dotOuterRadius = dotRadius * Math.Max(0.0, frame.DetachedDotScale);
                    dotInnerWhiteRadius = 0.0;
                    bridgeActive = false;
                    bridgeProgress = 0.0;
                }
                else
                {
                    double moveEase = EaseInOutCubic(p);
                    double widthRelax = EaseOutCubic(Math.Min(1.0, p / 0.55));
                    double curW = Lerp(finalW + streamingDotReserve * 0.55, finalW, widthRelax);
                    pillRect = new OverlayRect(0.0, 0.0, curW, finalH);
                    pillCornerRadius = ResolvedCornerRadius(finalH);

                    double startDotInset = Math.Min(finalH * 0.40, dotRadius + Math.Max(8.0, baseH * 0.20));
                    double startDotX = pillRect.Right - startDotInset;
                    double endDotX = finalW + dotGap + dotRadius;
                    double snapAmplitude = Math.Max(1.1, baseH * 0.0275);
                    double snapOvershoot = p > 0.78 ? Math.Sin(((p - 0.78) / 0.22) * Math.PI) * snapAmplitude : 0.0;
                    double curDotX = Lerp(startDotX, endDotX, moveEase) + snapOvershoot;
                    dotCenter = new OverlayPoint(curDotX, TrailingDotY(pillRect, pillCornerRadius));
                    dotOuterRadius = dotRadius;
                    dotInnerWhiteRadius = dotRadius * 0.62 * frame.TrailingWhiteDotRatio;
                    bridgeActive = p < 0.80;
                    bridgeProgress = Math.Clamp(p / 0.80, 0.0, 1.0);
                }
                break;
            }

            default: // Settled
            {
                pillRect = new OverlayRect(0.0, 0.0, finalW, finalH);
                pillCornerRadius = ResolvedCornerRadius(finalH);
                dotCenter = new OverlayPoint(finalW + dotGap + dotRadius, TrailingDotY(pillRect, pillCornerRadius));
                dotOuterRadius = dotRadius * Math.Max(0.0, frame.DetachedDotScale);
                dotInnerWhiteRadius = 0.0;
                bridgeActive = false;
                bridgeProgress = 0.0;
                break;
            }
        }

        double rightCapRadius = Math.Min(pillCornerRadius, Math.Min(pillRect.Width, pillRect.Height) * 0.5);
        double rightCapCenterY = frame.Phase is InkTextPillPhase.RingAppear or InkTextPillPhase.PillMorph
            ? pillRect.Top + pillRect.Height * 0.5
            : dotCenter.Y;
        var rightCapCenter = new OverlayPoint(pillRect.Right - rightCapRadius, rightCapCenterY);

        return new InkTextPillGeometry(
            PillRect: pillRect,
            PillCornerRadius: pillCornerRadius,
            RightCapCenter: rightCapCenter,
            RightCapRadius: rightCapRadius,
            DotCenter: dotCenter,
            DotOuterRadius: dotOuterRadius,
            DotInnerWhiteRadius: dotInnerWhiteRadius,
            BridgeActive: bridgeActive,
            BridgeProgress: bridgeProgress,
            OverhangWidth: overhang,
            StreamingDotReserve: streamingDotReserve,
            RingDiameter: ringDiameter);
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
    private static double EaseOutCubic(double t) => 1.0 - Math.Pow(1.0 - t, 3.0);
    private static double EaseInOutCubic(double t) => t < 0.5 ? 4.0 * t * t * t : 1.0 - Math.Pow(-2.0 * t + 2.0, 3.0) * 0.5;
}

/// <summary>
/// Content-scaled dwell duration policy for finalized unnamed desktop ephemeral <c>ink text1</c> replies
/// (aligned 1:1 with macOS PR #167 <c>InkTextAutoDismissPolicy</c>: ~6s short 1-line, ~12-15s 4-5 line list, capped 24s).
/// </summary>
public sealed record InkTextAutoDismissPolicy(
    double BaseDwellSeconds = 5.5,
    double PerCharacterSeconds = 0.05,
    double PerExtraLineSeconds = 1.0,
    double MinDwellSeconds = 6.0,
    double MaxDwellSeconds = 24.0)
{
    public static InkTextAutoDismissPolicy Default { get; } = new();

    public double DwellDuration(string? text)
    {
        double baseDwell = double.IsFinite(BaseDwellSeconds) ? Math.Max(0.0, BaseDwellSeconds) : 5.5;
        double perChar = double.IsFinite(PerCharacterSeconds) ? Math.Max(0.0, PerCharacterSeconds) : 0.05;
        double perExtraLine = double.IsFinite(PerExtraLineSeconds) ? Math.Max(0.0, PerExtraLineSeconds) : 1.0;
        double minDwell = double.IsFinite(MinDwellSeconds) ? Math.Max(0.01, MinDwellSeconds) : 6.0;
        double maxDwell = double.IsFinite(MaxDwellSeconds) ? Math.Max(minDwell, MaxDwellSeconds) : Math.Max(minDwell, 24.0);

        string trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return minDwell;

        int charCount = new System.Globalization.StringInfo(trimmed).LengthInTextElements;
        string normalized = trimmed.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        int lineCount = Math.Max(1, normalized.Split('\n').Length);
        int extraLines = Math.Max(0, lineCount - 1);
        double raw = baseDwell + charCount * perChar + extraLines * perExtraLine;
        return Math.Clamp(raw, minDwell, maxDwell);
    }
}
