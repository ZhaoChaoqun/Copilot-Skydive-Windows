using System.Numerics;

namespace Skydive.Core;

/// <summary>
/// Deterministic 3-channel dt-invariant acoustic envelope bank powering the 6-petal Blossom surface
/// (aligned 1:1 with macOS PR #58 <c>BlossomAcousticEngine</c>).
/// </summary>
public struct BlossomAcousticEngine
{
    /// <summary>Hardware microphone noise-floor deadband shared by acoustic envelopes and frame pacing.</summary>
    public const float NoiseFloor = 0.004f;

    public double OuterRimEnergy { get; private set; }
    public double SpecularEnergy { get; private set; }
    public double InteriorSwirlEnergy { get; private set; }
    public double IntegratedPhase { get; private set; }

    public static double TargetLevel(
        float voiceLevel,
        bool isVoiceActive,
        bool isWorking,
        bool isMuted,
        bool isDormant)
    {
        if (isMuted || isDormant || (!isVoiceActive && !isWorking) ||
            !float.IsFinite(voiceLevel) || voiceLevel <= NoiseFloor)
        {
            return 0.0;
        }

        double floor = NoiseFloor;
        double normalized = (Math.Min(1.0, (double)voiceLevel) - floor) / (1.0 - floor);
        double level = Math.Sqrt(Math.Max(0.0, normalized));
        return isWorking ? 0.36 * level : level;
    }

    public void Step(
        double dt,
        float voiceLevel,
        bool isVoiceActive,
        bool isWorking,
        bool isMuted = false,
        bool isDormant = false,
        bool reduceMotion = false)
    {
        if (isMuted || isDormant)
        {
            OuterRimEnergy = 0.0;
            SpecularEnergy = 0.0;
            InteriorSwirlEnergy = 0.0;
            return;
        }

        if (!double.IsFinite(dt) || dt <= 0.0)
            return;

        double level = TargetLevel(voiceLevel, isVoiceActive, isWorking, isMuted, isDormant);
        double outer = OuterRimEnergy;
        double spec = SpecularEnergy;
        double swirl = InteriorSwirlEnergy;

        Follow(ref outer, level, dt, attack: 0.030, release: 0.130);
        Follow(ref spec, level, dt, attack: 0.025, release: 0.220);
        double swirlArea = Follow(ref swirl, level, dt, attack: 0.080, release: 0.340);

        OuterRimEnergy = outer;
        SpecularEnergy = spec;
        InteriorSwirlEnergy = swirl;

        if (reduceMotion)
            return;

        double baseSpeed = isWorking ? 1.55 : 0.38;
        IntegratedPhase += baseSpeed * dt + 2.8 * swirlArea;
    }

    private static double Follow(ref double energy, double target, double dt, double attack, double release)
    {
        double tau = target > energy ? attack : release;
        double expm1 = Math.Exp(-dt / tau) - 1.0;
        double delta = (energy - target) * expm1;
        energy += delta;
        return Math.Max(0.0, target * dt - tau * delta);
    }
}

/// <summary>
/// Interactive elastic glass shoulder pull state in normalized surface coordinates (<c>[-1, 1]</c>, <c>+x</c> right, <c>+y</c> up)
/// (aligned 1:1 with macOS PR #61 <c>BlossomFlexState</c>).
/// </summary>
public readonly record struct BlossomFlexState
{
    public static BlossomFlexState Zero => default;

    public double PullPointX { get; }
    public double PullPointY { get; }
    public double PullDisplacementX { get; }
    public double PullDisplacementY { get; }

    public BlossomFlexState(double pullPointX, double pullPointY, double pullDisplacementX, double pullDisplacementY)
    {
        (PullPointX, PullPointY) = ClampUnitBox(pullPointX, pullPointY);
        (PullDisplacementX, PullDisplacementY) = ClampUnitBox(pullDisplacementX, pullDisplacementY);
    }

    public bool IsZero => PullDisplacementX == 0.0 && PullDisplacementY == 0.0;
    public double Magnitude => Math.Sqrt(PullDisplacementX * PullDisplacementX + PullDisplacementY * PullDisplacementY);

    private static (double X, double Y) ClampUnitBox(double x, double y) =>
        double.IsFinite(x) && double.IsFinite(y)
            ? (Math.Clamp(x, -1.0, 1.0), Math.Clamp(y, -1.0, 1.0))
            : (0.0, 0.0);
}

/// <summary>
/// Frame-rate-independent analytic spring for elastic glass shoulder stretch and underdamped recoil (<c>PillBounce</c>),
/// snapping cleanly to rest so the render loop returns strictly to 0 FPS (aligned 1:1 with macOS PR #61 <c>BlossomFlexSpring</c>).
/// </summary>
public struct BlossomFlexSpring
{
    private const double ActiveTrackingDecay = 28.0;
    private const double ReleaseRecoilDecay = 19.0;
    private const double ReleaseRecoilFrequency = 26.0;
    private const double PositionSnapEpsilon = 0.0005;
    private const double VelocitySnapEpsilon = 0.01;

    public double PullPointX { get; private set; }
    public double PullPointY { get; private set; }
    public double DisplacementX { get; private set; }
    public double DisplacementY { get; private set; }
    public double VelocityX { get; private set; }
    public double VelocityY { get; private set; }

    public BlossomFlexSpring(BlossomFlexState initial)
    {
        PullPointX = initial.IsZero ? 0.0 : initial.PullPointX;
        PullPointY = initial.IsZero ? 0.0 : initial.PullPointY;
        DisplacementX = initial.PullDisplacementX;
        DisplacementY = initial.PullDisplacementY;
        VelocityX = 0.0;
        VelocityY = 0.0;
    }

    public BlossomFlexState State => new(PullPointX, PullPointY, DisplacementX, DisplacementY);
    public bool IsAtRest => DisplacementX == 0.0 && DisplacementY == 0.0 && VelocityX == 0.0 && VelocityY == 0.0;

    public bool IsActive(BlossomFlexState target)
    {
        if (DisplacementX != target.PullDisplacementX || DisplacementY != target.PullDisplacementY ||
            VelocityX != 0.0 || VelocityY != 0.0)
        {
            return true;
        }
        return !target.IsZero && (PullPointX != target.PullPointX || PullPointY != target.PullPointY);
    }

    public void Reset()
    {
        PullPointX = 0.0;
        PullPointY = 0.0;
        DisplacementX = 0.0;
        DisplacementY = 0.0;
        VelocityX = 0.0;
        VelocityY = 0.0;
    }

    public void ApplyImpulse(double vxDelta, double vyDelta, double anchorX, double anchorY)
    {
        if (!double.IsFinite(vxDelta) || !double.IsFinite(vyDelta))
            return;
        var clamped = new BlossomFlexState(anchorX, anchorY, 0.0, 0.0);
        PullPointX = clamped.PullPointX;
        PullPointY = clamped.PullPointY;
        VelocityX += Math.Clamp(vxDelta, -8.0, 8.0);
        VelocityY += Math.Clamp(vyDelta, -8.0, 8.0);
    }

    public void Advance(BlossomFlexState target, double dt)
    {
        if (!double.IsFinite(dt) || dt <= 0.0)
            return;

        double dx = DisplacementX;
        double dy = DisplacementY;
        double vx = VelocityX;
        double vy = VelocityY;

        if (target.IsZero)
        {
            StepAxis(ref dx, ref vx, 0.0, dt, ReleaseRecoilDecay, ReleaseRecoilFrequency);
            StepAxis(ref dy, ref vy, 0.0, dt, ReleaseRecoilDecay, ReleaseRecoilFrequency);
            if (Math.Sqrt(dx * dx + dy * dy) < PositionSnapEpsilon &&
                Math.Sqrt(vx * vx + vy * vy) < VelocitySnapEpsilon)
            {
                Reset();
                return;
            }
            DisplacementX = dx;
            DisplacementY = dy;
            VelocityX = vx;
            VelocityY = vy;
        }
        else
        {
            double anchorAlpha = 1.0 - Math.Exp(-dt * ActiveTrackingDecay);
            PullPointX += (target.PullPointX - PullPointX) * anchorAlpha;
            PullPointY += (target.PullPointY - PullPointY) * anchorAlpha;
            double pDist = Math.Sqrt((PullPointX - target.PullPointX) * (PullPointX - target.PullPointX) +
                                     (PullPointY - target.PullPointY) * (PullPointY - target.PullPointY));
            if (pDist < PositionSnapEpsilon)
            {
                PullPointX = target.PullPointX;
                PullPointY = target.PullPointY;
            }

            StepAxis(ref dx, ref vx, target.PullDisplacementX, dt, ActiveTrackingDecay, 0.0);
            StepAxis(ref dy, ref vy, target.PullDisplacementY, dt, ActiveTrackingDecay, 0.0);
            double dDist = Math.Sqrt((dx - target.PullDisplacementX) * (dx - target.PullDisplacementX) +
                                     (dy - target.PullDisplacementY) * (dy - target.PullDisplacementY));
            if (dDist < PositionSnapEpsilon && Math.Sqrt(vx * vx + vy * vy) < VelocitySnapEpsilon)
            {
                DisplacementX = target.PullDisplacementX;
                DisplacementY = target.PullDisplacementY;
                VelocityX = 0.0;
                VelocityY = 0.0;
                return;
            }
            DisplacementX = dx;
            DisplacementY = dy;
            VelocityX = vx;
            VelocityY = vy;
        }
    }

    private static void StepAxis(
        ref double value,
        ref double velocity,
        double target,
        double dt,
        double decay,
        double frequency)
    {
        double offset = value - target;
        double c = Math.Cos(frequency * dt);
        double s = frequency == 0.0 ? dt : Math.Sin(frequency * dt) / frequency;
        double fade = Math.Exp(-decay * dt);
        value = target + fade * (offset * c + (velocity + decay * offset) * s);
        velocity = fade * (velocity * c - (decay * velocity + (decay * decay + frequency * frequency) * offset) * s);
    }
}

/// <summary>
/// Input state snapshot driving the continuous Capsule (0.0) &lt;-&gt; 6-petal Blossom (1.0) surface
/// (aligned 1:1 with macOS PR #58 + #61 <c>BlossomSurfaceState</c>).
/// </summary>
public readonly record struct BlossomSurfaceState(
    double BlossomProgress = 0.0,
    double CapsuleWidth = 280.0,
    double CapsuleHeight = 48.0,
    double BlossomDiameter = 64.0,
    float VoiceLevel = 0.0f,
    bool IsVoiceActive = false,
    bool IsWorking = false,
    bool IsMuted = false,
    bool IsHovering = false,
    bool IsPressed = false,
    bool IsDormant = false,
    bool ReduceMotion = false,
    bool IsDarkAppearance = false,
    BlossomFlexState Flex = default)
{
    public BlossomFlexState EffectiveFlex => ReduceMotion ? BlossomFlexState.Zero : Flex;

    public double TargetEnergy =>
        BlossomAcousticEngine.TargetLevel(VoiceLevel, IsVoiceActive, IsWorking, IsMuted, IsDormant);
}

/// <summary>
/// Pure 2D point for Blossom parametric contour geometry (<c>+x</c> right, <c>+y</c> up, centered at origin).
/// </summary>
public readonly record struct BlossomPoint(double X, double Y);

/// <summary>
/// Pure parametric 6-petal rosette + Capsule &lt;-&gt; Blossom medial-spine contour &amp; localized C-infinity
/// elastic glass shoulder deformation (aligned 1:1 with macOS PR #58 + #61 <c>BlossomContour</c>).
/// </summary>
public readonly record struct BlossomContour
{
    public const int Segments = 240;
    public const double CleftDepth = 0.16;
    public const double OuterAaSkirt = 1.08;

    public double Radius { get; }
    public double Spine { get; }
    public double Bloom { get; }
    public bool Vertical { get; }
    public BlossomFlexState Flex { get; }

    public BlossomContour(BlossomSurfaceState state)
    {
        double p = Math.Clamp(double.IsFinite(state.BlossomProgress) ? state.BlossomProgress : 0.0, 0.0, 1.0);
        double t = p * p * (3.0 - 2.0 * p);
        double w = Math.Max(1.0, double.IsFinite(state.CapsuleWidth) ? state.CapsuleWidth : 280.0);
        double h = Math.Max(1.0, double.IsFinite(state.CapsuleHeight) ? state.CapsuleHeight : 48.0);
        double diameter = Math.Max(1.0, double.IsFinite(state.BlossomDiameter) ? state.BlossomDiameter : 64.0);
        Vertical = h > w;
        Radius = 0.5 * (Math.Min(w, h) * (1.0 - t) + diameter * t);
        Spine = 0.5 * Math.Abs(w - h) * (1.0 - t);
        Bloom = t * Radius / (Radius + Spine);
        Flex = state.EffectiveFlex;
    }

    public BlossomPoint NominalHalfExtents =>
        new(Vertical ? Radius : Radius + Spine, Vertical ? Radius + Spine : Radius);

    public BlossomPoint PointAt(double angleRadians)
    {
        double turn = angleRadians * (2.0 / Math.PI) - (Vertical ? 1.0 : 0.0);
        double q = turn - 4.0 * Math.Floor(turn / 4.0);
        double rem = q % 2.0;
        if (rem < 0.0) rem += 2.0;
        double f = 1.0 - Math.Abs(1.0 - rem);
        double arc = Radius * Math.PI * 0.5;
        double s = f * (arc + Spine);
        double a = Math.Min(s, arc) / Radius;
        double x = (Spine - Math.Max(0.0, s - arc) + Radius * Math.Cos(a)) * (q > 1.0 && q < 3.0 ? -1.0 : 1.0);
        double y = Radius * Math.Sin(a) * (q > 2.0 ? -1.0 : 1.0);
        var stadium = Vertical ? new BlossomPoint(-y, x) : new BlossomPoint(x, y);

        double valley = 0.5 + 0.5 * Math.Cos(6.0 * angleRadians);
        double scale = 1.0 - CleftDepth * Bloom * valley * (0.46 + 0.54 * valley);
        var basePt = new BlossomPoint(stadium.X * scale, stadium.Y * scale);

        return ApplyShoulderFlex(
            basePt,
            NominalHalfExtents,
            Radius,
            new BlossomPoint(Math.Cos(angleRadians), Math.Sin(angleRadians)),
            Flex);
    }

    public BlossomPoint[] SampleOutline(int segments = Segments)
    {
        int n = Math.Max(16, segments);
        var pts = new BlossomPoint[n];
        double step = 2.0 * Math.PI / n;
        for (int i = 0; i < n; i++)
            pts[i] = PointAt(i * step);
        return pts;
    }

    public BlossomPoint ComputeBoundingHalfExtents(BlossomPoint[]? cachedOutline = null)
    {
        var nominal = NominalHalfExtents;
        if (Flex.IsZero)
            return nominal;
        var samples = cachedOutline ?? SampleOutline();
        double maxX = nominal.X;
        double maxY = nominal.Y;
        for (int i = 0; i < samples.Length; i++)
        {
            double ax = Math.Abs(samples[i].X);
            double ay = Math.Abs(samples[i].Y);
            if (ax > maxX) maxX = ax;
            if (ay > maxY) maxY = ay;
        }
        return new BlossomPoint(maxX, maxY);
    }

    public double FitScale(double viewportWidth, double viewportHeight, BlossomPoint[]? cachedOutline = null)
    {
        if (!double.IsFinite(viewportWidth) || !double.IsFinite(viewportHeight) ||
            viewportWidth <= 0.0 || viewportHeight <= 0.0)
        {
            return 0.0;
        }
        var extents = ComputeBoundingHalfExtents(cachedOutline);
        double sx = (0.5 * viewportWidth) / Math.Max(extents.X * OuterAaSkirt, 1.0);
        double sy = (0.5 * viewportHeight) / Math.Max(extents.Y * OuterAaSkirt, 1.0);
        return Math.Clamp(Math.Min(sx, sy), 0.0, 1.0);
    }

    public static BlossomPoint ApplyShoulderFlex(
        BlossomPoint basePt,
        BlossomPoint nominalHalfExtents,
        double radius,
        BlossomPoint fallbackUnitDirection,
        BlossomFlexState flex)
    {
        if (flex.IsZero)
            return basePt;

        double rawLen = flex.Magnitude;
        if (rawLen <= 1e-6)
            return basePt;
        double mag = Math.Min(1.0, rawLen);
        double dx = flex.PullDisplacementX / rawLen;
        double dy = flex.PullDisplacementY / rawLen;

        double ux = basePt.X / Math.Max(nominalHalfExtents.X, 1e-6);
        double uy = basePt.Y / Math.Max(nominalHalfExtents.Y, 1e-6);
        double uLen = Math.Sqrt(ux * ux + uy * uy);
        double uHatX = uLen > 1e-6 ? ux / uLen : fallbackUnitDirection.X;
        double uHatY = uLen > 1e-6 ? uy / uLen : fallbackUnitDirection.Y;
        double dirAlign = Math.Clamp(uHatX * dx + uHatY * dy, -1.0, 1.0);

        double smoothFront = Math.Pow(0.5 + 0.5 * dirAlign, 1.8);
        double smoothBack = Math.Pow(0.5 - 0.5 * dirAlign, 1.8);

        double anchorFocus;
        double pullSq = flex.PullPointX * flex.PullPointX + flex.PullPointY * flex.PullPointY;
        if (pullSq > 1e-8)
        {
            double dpx = ux - flex.PullPointX;
            double dpy = uy - flex.PullPointY;
            anchorFocus = 0.35 + 0.65 * Math.Exp(-0.95 * (dpx * dpx + dpy * dpy));
        }
        else
        {
            anchorFocus = 0.80;
        }

        double radialScale = 1.0 + mag * (0.14 * smoothFront * anchorFocus - 0.05 * smoothBack * (0.6 + 0.4 * anchorFocus));
        double bend = mag * radius * 0.16 * smoothFront * anchorFocus;
        return new BlossomPoint(basePt.X * radialScale + dx * bend, basePt.Y * radialScale + dy * bend);
    }

    public static BlossomPoint[] FlexedRoundedRectPoints(
        double width,
        double height,
        double cornerRadius,
        BlossomFlexState flex,
        int segments = Segments)
    {
        double safeW = double.IsFinite(width) ? width : 2.0;
        double safeH = double.IsFinite(height) ? height : 2.0;
        double safeR = double.IsFinite(cornerRadius) ? cornerRadius : 1.0;
        double halfW = Math.Max(1.0, safeW * 0.5);
        double halfH = Math.Max(1.0, safeH * 0.5);
        double r = Math.Min(Math.Max(1.0, safeR), Math.Min(halfW, halfH));
        double hx = Math.Max(0.0, halfW - r);
        double hy = Math.Max(0.0, halfH - r);
        double arc = r * Math.PI * 0.5;
        double quarter = Math.Max(1e-6, hy + arc + hx);
        var nominal = new BlossomPoint(halfW, halfH);
        int n = Math.Max(16, segments);
        var pts = new BlossomPoint[n];

        for (int idx = 0; idx < n; idx++)
        {
            double turn = 4.0 * idx / n;
            double q = turn - 4.0 * Math.Floor(turn / 4.0);
            double rem = q % 2.0;
            if (rem < 0.0) rem += 2.0;
            double f = 1.0 - Math.Abs(1.0 - rem);
            double s = f * quarter;
            double px, py;
            if (s <= hy)
            {
                px = halfW;
                py = s;
            }
            else if (s <= hy + arc)
            {
                double a = (s - hy) / r;
                px = hx + r * Math.Cos(a);
                py = hy + r * Math.Sin(a);
            }
            else
            {
                px = Math.Max(0.0, hx - (s - hy - arc));
                py = halfH;
            }

            double signedX = px * (q > 1.0 && q < 3.0 ? -1.0 : 1.0);
            double signedY = py * (q > 2.0 ? -1.0 : 1.0);
            double angle = 2.0 * Math.PI * idx / n;
            pts[idx] = ApplyShoulderFlex(
                new BlossomPoint(signedX, signedY),
                nominal,
                r,
                new BlossomPoint(Math.Cos(angle), Math.Sin(angle)),
                flex);
        }

        return pts;
    }
}

/// <summary>Smooth ~212ms mood blend weights (aligned 1:1 with macOS PR #58 <c>BlossomMoodWeights</c>).</summary>
public struct BlossomMoodWeights : IEquatable<BlossomMoodWeights>
{
    public double Listening { get; private set; }
    public double Working { get; private set; }
    public double Muted { get; private set; }

    public BlossomMoodWeights(BlossomSurfaceState state)
    {
        bool isDormantIdle = state.IsDormant && !state.IsVoiceActive && !state.IsWorking && !state.IsMuted;
        bool isMuted = state.IsMuted || (state.IsDormant && !isDormantIdle);
        Muted = isMuted ? 1.0 : 0.0;
        Working = (!isMuted && !state.IsDormant && state.IsWorking) ? 1.0 : 0.0;
        Listening = (!isMuted && !state.IsDormant && !state.IsWorking && state.IsVoiceActive) ? 1.0 : 0.0;
    }

    public void Advance(BlossomMoodWeights target, double dt)
    {
        if (!double.IsFinite(dt) || dt <= 0.0)
            return;
        double decay = Math.Exp(-dt / 0.040) - 1.0;
        Listening = Step(Listening, target.Listening, decay);
        Working = Step(Working, target.Working, decay);
        Muted = Step(Muted, target.Muted, decay);
    }

    public double MaxDelta(BlossomMoodWeights target) =>
        Math.Max(Math.Abs(Listening - target.Listening),
            Math.Max(Math.Abs(Working - target.Working), Math.Abs(Muted - target.Muted)));

    private static double Step(double value, double target, double decay)
    {
        double next = value + (value - target) * decay;
        return Math.Abs(next - target) < 0.005 ? target : next;
    }

    public bool Equals(BlossomMoodWeights other) =>
        Listening == other.Listening && Working == other.Working && Muted == other.Muted;
    public override bool Equals(object? obj) => obj is BlossomMoodWeights other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Listening, Working, Muted);
    public static bool operator ==(BlossomMoodWeights left, BlossomMoodWeights right) => left.Equals(right);
    public static bool operator !=(BlossomMoodWeights left, BlossomMoodWeights right) => !left.Equals(right);
}

/// <summary>Strict 0 FPS idle frame cadence policy for the Blossom surface (aligned with macOS PR #58 + #61).</summary>
public enum BlossomFrameCadence
{
    Paused = 0,
    Tail = 8,
    Active = 30,
    Interactive = 60
}

public static class BlossomFrameCadencePolicy
{
    public static BlossomFrameCadence Resolve(
        BlossomSurfaceState state,
        BlossomAcousticEngine acoustics = default,
        bool isMorphing = false,
        bool springActive = false,
        bool moodTransitioning = false,
        bool flexActive = false)
    {
        if (state.IsDormant)
            return BlossomFrameCadence.Paused;
        if (!state.ReduceMotion && (isMorphing || springActive || flexActive))
            return BlossomFrameCadence.Interactive;
        if (!state.ReduceMotion && moodTransitioning)
            return BlossomFrameCadence.Active;
        if (state.IsMuted)
            return BlossomFrameCadence.Paused;

        double target = state.TargetEnergy;
        if (!state.ReduceMotion && (state.IsWorking || target > 0.0))
            return BlossomFrameCadence.Active;

        double diff = Math.Max(
            Math.Abs(acoustics.OuterRimEnergy - target),
            Math.Max(Math.Abs(acoustics.SpecularEnergy - target), Math.Abs(acoustics.InteriorSwirlEnergy - target)));
        if (diff > 0.09 || (target > 0.0 && diff > 0.001))
            return BlossomFrameCadence.Active;
        return diff > 0.001 ? BlossomFrameCadence.Tail : BlossomFrameCadence.Paused;
    }
}
