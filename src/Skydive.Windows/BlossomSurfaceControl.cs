using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Native Windows WPF hardware-accelerated 6-petal Blossom continuous rosette surface
/// backed by <see cref="DrawingVisual"/> + <see cref="StreamGeometry"/> and strictly demand-driven
/// <see cref="CompositionTarget.Rendering"/> (aligned with macOS PR #58/#59/#61 and 3/3 Windows roundtable consensus).
/// <para>
/// Zero-idle-CPU invariant: <see cref="CompositionTarget.Rendering"/> is hooked ONLY while
/// <see cref="CurrentCadence"/> is non-paused and the control is visible/loaded; silent, muted, dormant,
/// hidden, and settled states immediately unhook rendering so idle CPU/GPU wakeups drop strictly to 0%.
/// </para>
/// </summary>
public sealed class BlossomSurfaceControl : FrameworkElement
{
    private readonly VisualCollection _children;
    private readonly DrawingVisual _visual;
    private BlossomAcousticEngine _acoustic;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private BlossomSurfaceState _surfaceState = new(BlossomProgress: 1.0, BlossomDiameter: 68.0, IsVoiceActive: true);
    private BlossomMoodWeights _mood = new(new BlossomSurfaceState(BlossomProgress: 1.0, BlossomDiameter: 68.0, IsVoiceActive: true));
    private BlossomFlexSpring _flexSpring = new(BlossomFlexState.Zero);
    private BlossomFlexState _flexTarget = BlossomFlexState.Zero;
    private BlossomFrameCadence _currentCadence = BlossomFrameCadence.Paused;

    private bool _reduceMotionOverride;
    private bool _hasReduceMotionOverride;
    private bool _renderingHooked;
    private double _lastFrameSeconds;
    private double _lastRenderTimestampSeconds = double.NegativeInfinity;

    // Color palette matching macOS Blossom Metal surface (Listening cyan, Working iridescent violet-blue, Muted calm slate)
    private static readonly Color ListeningCore = Color.FromRgb(0x6C, 0xEC, 0xFF);
    private static readonly Color ListeningEdge = Color.FromRgb(0x1D, 0xA8, 0xFF);
    private static readonly Color ListeningAccent = Color.FromRgb(0x88, 0xF5, 0xFF);

    private static readonly Color WorkingCore = Color.FromRgb(0xA7, 0x8B, 0xFA);
    private static readonly Color WorkingEdge = Color.FromRgb(0x5B, 0x6C, 0xFF);
    private static readonly Color WorkingAccent = Color.FromRgb(0xF0, 0xAB, 0xFC);

    private static readonly Color MutedCore = Color.FromRgb(0xB8, 0xC2, 0xD1);
    private static readonly Color MutedEdge = Color.FromRgb(0x6B, 0x76, 0x8A);
    private static readonly Color MutedAccent = Color.FromRgb(0xD5, 0xDC, 0xE6);

    public BlossomSurfaceControl()
    {
        _visual = new DrawingVisual();
        _children = new VisualCollection(this) { _visual };
        IsHitTestVisible = false;
        IsVisibleChanged += (_, _) => ReconcileRenderingLoopAndRedraw();
        Loaded += (_, _) => ReconcileRenderingLoopAndRedraw();
        Unloaded += (_, _) => UnhookRendering();
    }

    protected override int VisualChildrenCount => _children.Count;

    protected override Visual GetVisualChild(int index) => _children[index];

    public BlossomSurfaceState SurfaceState => _surfaceState;
    public BlossomFrameCadence CurrentCadence => _currentCadence;
    internal bool IsRenderingHookedForTesting => _renderingHooked;
    internal BlossomMoodWeights CurrentMoodWeightsForTesting => _mood;
    internal BlossomFlexState CurrentFlexStateForTesting => _flexSpring.State;
    internal double OuterRimEnergyForTesting => _acoustic.OuterRimEnergy;

    internal bool EffectiveReduceMotion =>
        _hasReduceMotionOverride ? _reduceMotionOverride : !SystemParameters.ClientAreaAnimation;

    internal void SetReduceMotionOverrideForTesting(bool? reduceMotion)
    {
        if (reduceMotion.HasValue)
        {
            _hasReduceMotionOverride = true;
            _reduceMotionOverride = reduceMotion.Value;
        }
        else
        {
            _hasReduceMotionOverride = false;
        }
        _surfaceState = _surfaceState with { ReduceMotion = EffectiveReduceMotion };
        if (EffectiveReduceMotion)
            _mood = new BlossomMoodWeights(_surfaceState);
        ReconcileRenderingLoopAndRedraw();
    }

    public void UpdateMode(bool isVoiceActive, bool isWorking, bool isMuted, bool isDormant, bool snapMood = false)
    {
        bool effectiveMuted = !isWorking && isMuted;
        bool effectiveDormant = !isWorking && isDormant;
        float level = (effectiveMuted || effectiveDormant) ? 0f : _surfaceState.VoiceLevel;

        _surfaceState = _surfaceState with
        {
            BlossomProgress = 1.0,
            IsVoiceActive = isVoiceActive,
            IsWorking = isWorking,
            IsMuted = effectiveMuted,
            IsDormant = effectiveDormant,
            VoiceLevel = level,
            ReduceMotion = EffectiveReduceMotion
        };

        if (snapMood || effectiveMuted || effectiveDormant || EffectiveReduceMotion)
            _mood = new BlossomMoodWeights(_surfaceState);
        if (effectiveMuted || effectiveDormant)
            _acoustic = default;

        ReconcileRenderingLoopAndRedraw();
    }

    public void UpdateAudioLevel(float audioLevel)
    {
        float clamped = float.IsFinite(audioLevel) ? Math.Clamp(audioLevel, 0f, 1f) : 0f;
        if (Math.Abs(_surfaceState.VoiceLevel - clamped) < 0.0005f)
            return;

        _surfaceState = _surfaceState with { VoiceLevel = clamped, ReduceMotion = EffectiveReduceMotion };
        // PR #58 (Claude P1): NEVER hard-reset _acoustic on brief silent gaps between spoken words;
        // BlossomAcousticEngine.Step smoothly decays 130-340ms release tails and auto-unhooks at 0 FPS once settled.
        ReconcileRenderingLoopAndRedraw();
    }

    public void SetHovered(bool hovered)
    {
        if (_surfaceState.IsHovering == hovered)
            return;
        _surfaceState = _surfaceState with { IsHovering = hovered };
        ReconcileRenderingLoopAndRedraw();
    }

    public void SetDormant(bool dormant)
    {
        UpdateMode(_surfaceState.IsVoiceActive, _surfaceState.IsWorking, _surfaceState.IsMuted, dormant, snapMood: dormant);
    }

    public void SetDragFlex(BlossomFlexState target)
    {
        _flexTarget = target;
        _surfaceState = _surfaceState with { Flex = target };
        ReconcileRenderingLoopAndRedraw();
    }

    public void ApplyPillBounceImpulse(double vxDelta, double vyDelta, double anchorX = 0.0, double anchorY = 0.0)
    {
        _flexSpring.ApplyImpulse(vxDelta, vyDelta, anchorX, anchorY);
        ReconcileRenderingLoopAndRedraw();
    }

    public void ResetToRest()
    {
        _flexTarget = BlossomFlexState.Zero;
        _flexSpring.Reset();
        _acoustic = default;
        _surfaceState = _surfaceState with
        {
            VoiceLevel = 0f,
            IsHovering = false,
            IsDormant = false,
            Flex = BlossomFlexState.Zero,
            ReduceMotion = EffectiveReduceMotion
        };
        _mood = new BlossomMoodWeights(_surfaceState);
        UnhookRendering();
        _currentCadence = BlossomFrameCadence.Paused;
        RenderFrame();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        RenderFrame();
    }

    private BlossomFrameCadence ResolveCurrentCadence()
    {
        if (!IsVisible)
            return BlossomFrameCadence.Paused;

        var state = _surfaceState with { ReduceMotion = EffectiveReduceMotion };
        var targetMood = new BlossomMoodWeights(state);
        bool moodTransitioning = _mood != targetMood;
        bool flexActive = _flexSpring.IsActive(_flexTarget);

        // Preserve quiet-tail 8fps cadence for low-energy Listening audio matching PR #26 + PR #58 energy discipline
        // while returning strictly to Paused (0fps) at silence/dormant/muted.
        if (!state.IsDormant && !state.IsMuted && !state.IsWorking && !state.ReduceMotion &&
            !moodTransitioning && !flexActive &&
            state.IsVoiceActive)
        {
            var audioBand = SkydiveOrbRenderCadence.Resolve(
                orbState: SkydiveOrbState.Listening,
                isMuted: false,
                isHovered: false,
                audioLevel: state.VoiceLevel,
                isDormant: false);
            if (audioBand == SkydiveOrbRenderCadence.FromFps(SkydiveOrbRenderCadence.QuietBreathingFps))
                return BlossomFrameCadence.Tail;
        }

        return BlossomFrameCadencePolicy.Resolve(
            state: state,
            acoustics: _acoustic,
            isMorphing: false,
            springActive: flexActive,
            moodTransitioning: moodTransitioning,
            flexActive: flexActive);
    }

    private void ReconcileRenderingLoopAndRedraw()
    {
        if (!IsVisible)
        {
            UnhookRendering();
            _currentCadence = BlossomFrameCadence.Paused;
            return;
        }

        var cadence = ResolveCurrentCadence();
        _currentCadence = cadence;

        if (cadence == BlossomFrameCadence.Paused)
        {
            UnhookRendering();
            RenderFrame();
            return;
        }

        HookRendering();
        RenderFrame();
    }

    private void HookRendering()
    {
        if (_renderingHooked)
            return;
        _renderingHooked = true;
        _lastFrameSeconds = _clock.Elapsed.TotalSeconds;
        _lastRenderTimestampSeconds = double.NegativeInfinity;
        CompositionTarget.Rendering += OnCompositionRendering;
    }

    private void UnhookRendering()
    {
        if (!_renderingHooked)
            return;
        _renderingHooked = false;
        CompositionTarget.Rendering -= OnCompositionRendering;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (!_renderingHooked || !IsVisible)
        {
            UnhookRendering();
            _currentCadence = BlossomFrameCadence.Paused;
            return;
        }

        double now = _clock.Elapsed.TotalSeconds;
        double minInterval = _currentCadence switch
        {
            BlossomFrameCadence.Interactive => 1.0 / 60.0,
            BlossomFrameCadence.Active => 1.0 / 30.0,
            BlossomFrameCadence.Tail => 1.0 / 8.0,
            _ => 0.0
        };
        if (minInterval > 0.0 && (now - _lastRenderTimestampSeconds) < (minInterval - 0.0015))
            return;

        double dt = Math.Clamp(now - _lastFrameSeconds, 0.0, 0.05);
        _lastFrameSeconds = now;
        _lastRenderTimestampSeconds = now;

        AdvanceSimulation(dt);
        RenderFrame();

        // Self-pause the instant mood, flex spring, and acoustic tails settle!
        var nextCadence = ResolveCurrentCadence();
        _currentCadence = nextCadence;
        if (nextCadence == BlossomFrameCadence.Paused)
            UnhookRendering();
    }

    internal void AdvanceSimulationForTesting(double dt)
    {
        AdvanceSimulation(dt);
        _currentCadence = ResolveCurrentCadence();
        if (_currentCadence == BlossomFrameCadence.Paused)
            UnhookRendering();
        RenderFrame();
    }

    private void AdvanceSimulation(double dt)
    {
        if (dt <= 0.0)
            return;

        var state = _surfaceState with { ReduceMotion = EffectiveReduceMotion };
        _mood.Advance(new BlossomMoodWeights(state), dt);
        _flexSpring.Advance(_flexTarget, dt);
        _acoustic.Step(
            dt: dt,
            voiceLevel: state.VoiceLevel,
            isVoiceActive: state.IsVoiceActive,
            isWorking: state.IsWorking,
            isMuted: state.IsMuted,
            isDormant: state.IsDormant,
            reduceMotion: state.ReduceMotion);
    }

    private void RenderFrame()
    {
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        if (!double.IsFinite(w) || !double.IsFinite(h) || w < 8 || h < 8)
            return;

        double cx = w * 0.5;
        double cy = h * 0.5;
        double outerEnergy = _acoustic.OuterRimEnergy;
        double specEnergy = _acoustic.SpecularEnergy;
        double swirlEnergy = _acoustic.InteriorSwirlEnergy;
        double phase = _acoustic.IntegratedPhase;

        bool reduceMotion = EffectiveReduceMotion;
        double breathAmp = reduceMotion ? 0.0 : (_surfaceState.IsWorking ? 0.022 : 0.014);
        double breathScale = 1.0 + breathAmp * Math.Sin(phase * 1.35) + Math.Min(0.085, outerEnergy * 0.095);
        double hoverScale = _surfaceState.IsHovering ? 1.04 : 1.0;

        double baseDiameter = Math.Min(w, h) * 0.69;
        var renderState = _surfaceState with
        {
            BlossomProgress = 1.0,
            BlossomDiameter = baseDiameter * breathScale * hoverScale,
            Flex = _flexSpring.State,
            ReduceMotion = reduceMotion
        };
        var contour = new BlossomContour(renderState);
        BlossomPoint[] outline = contour.SampleOutline();
        double fit = contour.FitScale(w, h, outline);

        // Subtle organic rotation only while Working or actively speaking (zero under Reduce Motion or Muted/Dormant).
        double rotationRad = reduceMotion
            ? 0.0
            : (_mood.Working * (phase * 0.42) + _mood.Listening * (swirlEnergy * 0.14 * Math.Sin(phase * 0.85)));

        Color coreColor = BlendMoodColor(ListeningCore, WorkingCore, MutedCore);
        Color edgeColor = BlendMoodColor(ListeningEdge, WorkingEdge, MutedEdge);
        Color accentColor = BlendMoodColor(ListeningAccent, WorkingAccent, MutedAccent);

        using DrawingContext dc = _visual.RenderOpen();

        // 1. Ambient luminous radial aura (strictly contained inside viewport bounds)
        double auraRadius = Math.Min(w, h) * (0.45 + 0.04 * outerEnergy);
        byte auraAlpha = (byte)Math.Clamp(
            Math.Round(255.0 * (0.14 * _mood.Muted + 0.28 * _mood.Listening + 0.34 * _mood.Working + 0.18 * outerEnergy)),
            18,
            150);
        var auraBrush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        auraBrush.GradientStops.Add(new GradientStop(Color.FromArgb(auraAlpha, coreColor.R, coreColor.G, coreColor.B), 0.18));
        auraBrush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(auraAlpha / 2), edgeColor.R, edgeColor.G, edgeColor.B), 0.58));
        auraBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, edgeColor.R, edgeColor.G, edgeColor.B), 1.0));
        auraBrush.Freeze();
        dc.DrawEllipse(auraBrush, null, new Point(cx, cy), auraRadius, auraRadius);

        // 2. Acoustic outer petal halo silhouette while Listening (responds smoothly to vocal energy)
        if (_mood.Listening > 0.05 && outerEnergy > 0.01)
        {
            double rippleScale = fit * (1.03 + 0.12 * outerEnergy);
            StreamGeometry rippleGeo = BuildClosedGeometry(outline, cx, cy, rippleScale, rotationRad);
            byte rippleAlpha = (byte)Math.Clamp(Math.Round(255.0 * _mood.Listening * (0.20 + 0.55 * outerEnergy)), 0, 210);
            var ripplePen = new Pen(
                FreezeBrush(new SolidColorBrush(Color.FromArgb(rippleAlpha, accentColor.R, accentColor.G, accentColor.B))),
                1.35);
            ripplePen.Freeze();
            dc.DrawGeometry(null, ripplePen, rippleGeo);
        }

        // 3. Primary 6-petal optical glass rosette geometry
        StreamGeometry petalGeo = BuildClosedGeometry(outline, cx, cy, fit, rotationRad);

        double glowShiftX = 0.5 + 0.11 * Math.Cos(phase * 0.75 + 0.6) * (0.4 + 0.6 * _mood.Working + 0.4 * swirlEnergy);
        double glowShiftY = 0.42 + 0.10 * Math.Sin(phase * 0.75 + 0.6) * (0.4 + 0.6 * _mood.Working + 0.4 * swirlEnergy);
        byte fillOpacity = (byte)(_mood.Muted > 0.5 ? 215 : 244);

        var bodyBrush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(Math.Clamp(glowShiftX, 0.25, 0.75), Math.Clamp(glowShiftY, 0.22, 0.72)),
            RadiusX = 0.62,
            RadiusY = 0.62
        };
        bodyBrush.GradientStops.Add(new GradientStop(Color.FromArgb(fillOpacity, 0xFF, 0xFF, 0xFF), 0.0));
        bodyBrush.GradientStops.Add(new GradientStop(Color.FromArgb(fillOpacity, coreColor.R, coreColor.G, coreColor.B), 0.46));
        bodyBrush.GradientStops.Add(new GradientStop(Color.FromArgb(fillOpacity, edgeColor.R, edgeColor.G, edgeColor.B), 0.86));
        bodyBrush.GradientStops.Add(new GradientStop(Color.FromArgb(fillOpacity, accentColor.R, accentColor.G, accentColor.B), 1.0));
        bodyBrush.Freeze();

        var rimBrush = new LinearGradientBrush(
            Color.FromArgb(235, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(175, accentColor.R, accentColor.G, accentColor.B),
            new Point(0.1, 0.0),
            new Point(0.9, 1.0));
        rimBrush.Freeze();
        var rimPen = new Pen(rimBrush, 1.35 + 0.45 * specEnergy);
        rimPen.Freeze();

        dc.DrawGeometry(bodyBrush, rimPen, petalGeo);

        // 4. Inner translucent petal shimmer + luminous optical core
        StreamGeometry innerGeo = BuildClosedGeometry(outline, cx, cy, fit * 0.66, rotationRad);
        byte innerAlpha = (byte)Math.Clamp(Math.Round(120 + 65 * specEnergy + 30 * _mood.Working), 90, 210);
        var innerBrush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.45),
            GradientOrigin = new Point(0.45, 0.35),
            RadiusX = 0.58,
            RadiusY = 0.58
        };
        innerBrush.GradientStops.Add(new GradientStop(Color.FromArgb(innerAlpha, 0xFF, 0xFF, 0xFF), 0.0));
        innerBrush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(innerAlpha / 2), accentColor.R, accentColor.G, accentColor.B), 0.55));
        innerBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, coreColor.R, coreColor.G, coreColor.B), 1.0));
        innerBrush.Freeze();
        dc.DrawGeometry(innerBrush, null, innerGeo);

        // 5. Top-left glass specular crescent highlight (tactile optical lens reflection)
        double baseRadius = contour.Radius;
        double specRx = baseRadius * fit * 0.44;
        double specRy = baseRadius * fit * 0.24;
        byte specAlpha = (byte)Math.Clamp(Math.Round(110 + 75 * specEnergy), 85, 195);
        var specBrush = new LinearGradientBrush(
            Color.FromArgb(specAlpha, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0, 0xFF, 0xFF, 0xFF),
            new Point(0.5, 0.0),
            new Point(0.5, 1.0));
        specBrush.Freeze();
        dc.DrawEllipse(specBrush, null, new Point(cx - baseRadius * fit * 0.14, cy - baseRadius * fit * 0.32), specRx, specRy);
    }

    private Color BlendMoodColor(Color listening, Color working, Color muted)
    {
        double sum = _mood.Listening + _mood.Working + _mood.Muted;
        if (sum <= 1e-6)
            return listening;
        double r = (listening.R * _mood.Listening + working.R * _mood.Working + muted.R * _mood.Muted) / sum;
        double g = (listening.G * _mood.Listening + working.G * _mood.Working + muted.G * _mood.Muted) / sum;
        double b = (listening.B * _mood.Listening + working.B * _mood.Working + muted.B * _mood.Muted) / sum;
        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round(r), 0, 255),
            (byte)Math.Clamp(Math.Round(g), 0, 255),
            (byte)Math.Clamp(Math.Round(b), 0, 255));
    }

    private static StreamGeometry BuildClosedGeometry(
        BlossomPoint[] outline,
        double cx,
        double cy,
        double scale,
        double rotationRad)
    {
        var geo = new StreamGeometry();
        double cos = Math.Cos(rotationRad);
        double sin = Math.Sin(rotationRad);

        Point Map(BlossomPoint p)
        {
            double rx = p.X * cos - p.Y * sin;
            double ry = p.X * sin + p.Y * cos;
            // BlossomContour uses +Y up; WPF uses +Y down.
            return new Point(cx + rx * scale, cy - ry * scale);
        }

        using (StreamGeometryContext ctx = geo.Open())
        {
            if (outline.Length > 0)
            {
                ctx.BeginFigure(Map(outline[0]), isFilled: true, isClosed: true);
                var points = new Point[outline.Length - 1];
                for (int i = 1; i < outline.Length; i++)
                    points[i - 1] = Map(outline[i]);
                ctx.PolyLineTo(points, isStroked: true, isSmoothJoin: true);
            }
        }
        geo.Freeze();
        return geo;
    }

    private static SolidColorBrush FreezeBrush(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
