using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Calibrated Aurora &amp; Spark light/dark click-effect palettes matching macOS PR #43 `AuroraClickPalette` 1:1.
/// </summary>
internal readonly record struct AuroraClickPalette(
    Color LeadColor,
    Color CrestColor,
    Color MidColor,
    Color TailColor,
    Color SpecularColor,
    double WaveAlpha,
    double WaveChromaAlpha,
    double RimAlpha,
    double MidGlowAlpha,
    double WideGlowAlpha,
    double ImpactCoreAlpha)
{
    public static AuroraClickPalette Resolve(ClickEffectStyle style, bool isDarkBackdrop) =>
        (style, isDarkBackdrop) switch
        {
            // Spark Dark: golden amber -> coral rose -> violet -> ice cyan (high luminous pop)
            (ClickEffectStyle.Spark, true) => new AuroraClickPalette(
                LeadColor: Color.FromRgb(0xFB, 0xBF, 0x24),
                CrestColor: Color.FromRgb(0xFB, 0x71, 0x85),
                MidColor: Color.FromRgb(0x8B, 0x5C, 0xF6),
                TailColor: Color.FromRgb(0x38, 0xBD, 0xF8),
                SpecularColor: Colors.White,
                WaveAlpha: 0.74,
                WaveChromaAlpha: 0.42,
                RimAlpha: 0.94,
                MidGlowAlpha: 0.62,
                WideGlowAlpha: 0.38,
                ImpactCoreAlpha: 0.96),

            // Spark Light: refined silk translucency keeping light-mode text legible
            (ClickEffectStyle.Spark, false) => new AuroraClickPalette(
                LeadColor: Color.FromRgb(0xFB, 0xBF, 0x24),
                CrestColor: Color.FromRgb(0xFB, 0x71, 0x85),
                MidColor: Color.FromRgb(0x8B, 0x5C, 0xF6),
                TailColor: Color.FromRgb(0x38, 0xBD, 0xF8),
                SpecularColor: Colors.White,
                WaveAlpha: 0.50,
                WaveChromaAlpha: 0.28,
                RimAlpha: 0.86,
                MidGlowAlpha: 0.48,
                WideGlowAlpha: 0.28,
                ImpactCoreAlpha: 0.90),

            // Aurora Dark: vivid neon electric cyan -> royal indigo -> magenta -> sunset coral
            (_, true) => new AuroraClickPalette(
                LeadColor: Color.FromRgb(0x38, 0xBD, 0xF8),
                CrestColor: Color.FromRgb(0x63, 0x66, 0xF1),
                MidColor: Color.FromRgb(0xE8, 0x79, 0xF9),
                TailColor: Color.FromRgb(0xFB, 0x92, 0x3C),
                SpecularColor: Colors.White,
                WaveAlpha: 0.76,
                WaveChromaAlpha: 0.44,
                RimAlpha: 0.94,
                MidGlowAlpha: 0.64,
                WideGlowAlpha: 0.40,
                ImpactCoreAlpha: 0.96),

            // Aurora Light: airy silk pastel cyan -> soft lavender -> rose pink -> warm champagne
            (_, false) => new AuroraClickPalette(
                LeadColor: Color.FromRgb(0x38, 0xBD, 0xF8),
                CrestColor: Color.FromRgb(0xA7, 0x8B, 0xFA),
                MidColor: Color.FromRgb(0xF4, 0x72, 0xB6),
                TailColor: Color.FromRgb(0xFB, 0xBF, 0x24),
                SpecularColor: Colors.White,
                WaveAlpha: 0.48,
                WaveChromaAlpha: 0.26,
                RimAlpha: 0.86,
                MidGlowAlpha: 0.48,
                WideGlowAlpha: 0.26,
                ImpactCoreAlpha: 0.90)
        };

    public Color ColorForSlot(int slot) => (slot & 3) switch
    {
        0 => LeadColor,
        1 => CrestColor,
        2 => MidColor,
        _ => TailColor
    };

    /// <summary>
    /// Samples the 4-stop cyclic conic gradient (`0.00 Lead -> 0.25 Crest -> 0.50 Mid -> 0.75 Tail -> 1.00 Lead`)
    /// at normalized phase `t in [0, 1)`.
    /// </summary>
    public Color SampleCyclicOpaque(double phase)
    {
        double p = phase - Math.Floor(phase);
        double scaled = p * 4.0;
        int idx = (int)scaled;
        double frac = scaled - idx;
        return idx switch
        {
            0 => LerpRgb(LeadColor, CrestColor, frac),
            1 => LerpRgb(CrestColor, MidColor, frac),
            2 => LerpRgb(MidColor, TailColor, frac),
            _ => LerpRgb(TailColor, LeadColor, frac)
        };
    }

    public static Color WithOpacity(Color c, double opacity) =>
        Color.FromArgb((byte)Math.Clamp(Math.Round(opacity * 255.0), 0, 255), c.R, c.G, c.B);

    private static Color LerpRgb(Color a, Color b, double t) =>
        Color.FromRgb(
            (byte)Math.Clamp(Math.Round(a.R + (b.R - a.R) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.G + (b.G - a.G) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.B + (b.B - a.B) * t), 0, 255));
}

/// <summary>
/// GPU-composited Aurora &amp; Spark radial prism shockwave, structured spark glints, pinpoint click flash,
/// flowing inward-feathered window edge-glow (`跑马灯内发光`), and Classic click ripple overlay layer
/// (aligned 1:1 with macOS PR #43 `AuroraClickEffectOverlayView`).
/// Strictly 0% idle CPU: subscribes to <see cref="CompositionTarget.Rendering"/> ONLY while active ripples exist.
/// </summary>
internal sealed class AuroraClickEffectCanvas : Grid, IDisposable
{
    private const int BorderSegmentCount = 64;
    private const int CrestSegmentCount = 36;

    private readonly List<ActiveRippleEntry> _activeRipples = [];
    private readonly List<RippleVisualSlot> _slots = [];
    private readonly Func<double, double, (double DipX, double DipY)> _physToCanvasDip;
    private readonly Func<(double M11, double M22)> _getDeviceToDipScale;
    private readonly Func<PixelRect?> _getActiveDisplayBoundsPhysical;

    private bool _renderingHooked;
    private bool _disposed;

    public event Action? AllRipplesFinished;

    public AuroraClickEffectCanvas(
        Func<double, double, (double DipX, double DipY)> physToCanvasDip,
        Func<(double M11, double M22)> getDeviceToDipScale,
        Func<PixelRect?> getActiveDisplayBoundsPhysical)
    {
        _physToCanvasDip = physToCanvasDip ?? throw new ArgumentNullException(nameof(physToCanvasDip));
        _getDeviceToDipScale = getDeviceToDipScale ?? throw new ArgumentNullException(nameof(getDeviceToDipScale));
        _getActiveDisplayBoundsPhysical = getActiveDisplayBoundsPhysical ?? throw new ArgumentNullException(nameof(getActiveDisplayBoundsPhysical));

        IsHitTestVisible = false;
        Background = Brushes.Transparent;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        ClipToBounds = true;

        // Pre-allocate up to MaxConcurrentRipples (4) reusable GPU visual slots so clicks trigger zero visual-tree churn.
        for (int i = 0; i < ClickEffectRippleStore.MaxConcurrentRipples; i++)
        {
            var slot = new RippleVisualSlot();
            _slots.Add(slot);
            Children.Add(slot.Container);
        }
    }

    public bool HasActiveRipples => _activeRipples.Count > 0;
    public int ActiveRippleCount => _activeRipples.Count;
    internal bool IsRenderingLoopActive => _renderingHooked;

    public void AddRipple(ClickRipple ripple, PixelRect owningDisplayBoundsPhysical)
    {
        if (_disposed || ripple.Style == ClickEffectStyle.Off || ripple.DurationSeconds <= 0.0)
            return;

        if (_activeRipples.Count >= ClickEffectRippleStore.MaxConcurrentRipples)
            _activeRipples.RemoveRange(0, _activeRipples.Count - ClickEffectRippleStore.MaxConcurrentRipples + 1);

        _activeRipples.Add(new ActiveRippleEntry(ripple, owningDisplayBoundsPhysical));
        EnsureRenderingHooked();
        RenderFrameAt(DateTimeOffset.UtcNow);
    }

    public void Clear()
    {
        bool hadAny = _activeRipples.Count > 0;
        _activeRipples.Clear();
        UnhookRendering();
        ClearAllSlots();
        if (hadAny)
            AllRipplesFinished?.Invoke();
    }

    internal void RenderFrameAtForTesting(DateTimeOffset nowUtc) => RenderFrameAt(nowUtc);

    private void EnsureRenderingHooked()
    {
        if (_renderingHooked || _disposed)
            return;
        CompositionTarget.Rendering += OnCompositionRendering;
        _renderingHooked = true;
    }

    private void UnhookRendering()
    {
        if (!_renderingHooked)
            return;
        CompositionTarget.Rendering -= OnCompositionRendering;
        _renderingHooked = false;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            UnhookRendering();
            return;
        }
        RenderFrameAt(DateTimeOffset.UtcNow);
    }

    private void RenderFrameAt(DateTimeOffset nowUtc)
    {
        if (_activeRipples.Count == 0)
        {
            ClearAllSlots();
            UnhookRendering();
            return;
        }

        // Remove expired ripples first so rendering stops cleanly at t >= 1.0 (0% idle CPU invariant).
        for (int i = _activeRipples.Count - 1; i >= 0; i--)
        {
            double elapsed = (nowUtc - _activeRipples[i].Ripple.CreatedAtUtc).TotalSeconds;
            if (!double.IsFinite(elapsed) || elapsed >= _activeRipples[i].Ripple.DurationSeconds)
                _activeRipples.RemoveAt(i);
        }

        if (_activeRipples.Count == 0)
        {
            ClearAllSlots();
            UnhookRendering();
            AllRipplesFinished?.Invoke();
            return;
        }

        var (m11, m22) = _getDeviceToDipScale();
        PixelRect? activeDisplayBoundsPhys = _getActiveDisplayBoundsPhysical();

        for (int slotIdx = 0; slotIdx < _slots.Count; slotIdx++)
        {
            var slot = _slots[slotIdx];
            if (slotIdx >= _activeRipples.Count)
            {
                slot.Clear();
                continue;
            }

            var entry = _activeRipples[slotIdx];
            RenderEntryIntoSlot(entry, slot, nowUtc, m11, m22, activeDisplayBoundsPhys);
        }
    }

    private void RenderEntryIntoSlot(
        ActiveRippleEntry entry,
        RippleVisualSlot slot,
        DateTimeOffset nowUtc,
        double m11,
        double m22,
        PixelRect? activeDisplayBoundsPhys)
    {
        var ripple = entry.Ripple;
        double elapsed = (nowUtc - ripple.CreatedAtUtc).TotalSeconds;
        var originDipTuple = _physToCanvasDip(ripple.ScreenX, ripple.ScreenY);
        var originCanvasDip = new Point(originDipTuple.DipX, originDipTuple.DipY);

        // Cross-display guard (PR #43 adversarial review fix):
        // If an active display handle is tracked and the ripple originated outside the active display,
        // skip drawing so a Display 1 ripple never bleeds onto Display 2 as a full-screen edge glow.
        PixelRect displayPhys = entry.OwningDisplayBoundsPhysical;
        if (activeDisplayBoundsPhys is { IsValid: true } activePhys)
        {
            var activeOriginDip = _physToCanvasDip(activePhys.Left, activePhys.Top);
            double activeW = activePhys.Width * m11;
            double activeH = activePhys.Height * m22;
            var localInActive = new OverlayPoint(
                originCanvasDip.X - activeOriginDip.DipX,
                originCanvasDip.Y - activeOriginDip.DipY);
            if (!AuroraClickEffectMath.IsOriginWithinCanvas(localInActive, activeW, activeH))
            {
                slot.Clear();
                return;
            }
            displayPhys = activePhys;
        }

        var dispTopLeft = _physToCanvasDip(displayPhys.Left, displayPhys.Top);
        double dispWidthDip = Math.Max(1.0, displayPhys.Width * m11);
        double dispHeightDip = Math.Max(1.0, displayPhys.Height * m22);
        var localOriginInDisplay = new OverlayPoint(
            originCanvasDip.X - dispTopLeft.DipX,
            originCanvasDip.Y - dispTopLeft.DipY);

        if (!AuroraClickEffectMath.IsOriginWithinCanvas(localOriginInDisplay, dispWidthDip, dispHeightDip))
        {
            slot.Clear();
            return;
        }

        if (ripple.Style == ClickEffectStyle.Classic)
        {
            RenderClassicRipple(slot, originCanvasDip, elapsed, ripple.DurationSeconds, new Rect(dispTopLeft.DipX, dispTopLeft.DipY, dispWidthDip, dispHeightDip));
            return;
        }

        OverlayRect? targetLocalRect = null;
        if (ripple.TargetWindowRect is { IsValid: true } targetPhys)
        {
            var winTopLeft = _physToCanvasDip(targetPhys.Left, targetPhys.Top);
            targetLocalRect = new OverlayRect(
                winTopLeft.DipX - dispTopLeft.DipX,
                winTopLeft.DipY - dispTopLeft.DipY,
                targetPhys.Width * m11,
                targetPhys.Height * m22);
        }

        var container = AuroraClickEffectMath.ResolveContainer(targetLocalRect, dispWidthDip, dispHeightDip);
        var frame = AuroraClickEffectMath.Evaluate(elapsed, ripple.DurationSeconds, localOriginInDisplay, container.Rect);
        if (frame.IsFinished)
        {
            slot.Clear();
            return;
        }

        var containerCanvasRect = new Rect(
            dispTopLeft.DipX + container.Rect.Left,
            dispTopLeft.DipY + container.Rect.Top,
            container.Rect.Width,
            container.Rect.Height);

        var palette = AuroraClickPalette.Resolve(ripple.Style, ripple.IsDarkBackdrop);
        slot.SetClip(containerCanvasRect, container.CornerRadius);

        // 1. Radial Prism Shockwave + Pinpoint Click Flash + Spark micro-glints (crisp layer)
        using (var dc = slot.WaveHost.RenderOpen())
        {
            if (frame.ShockwaveOpacity > 0.001)
            {
                double rOuter = Math.Max(2.0, frame.ShockwaveRadius);
                double rInner = Math.Max(0.0, rOuter - frame.ShockwaveThickness);
                double waveAlpha = frame.ShockwaveOpacity * palette.WaveAlpha;
                double bandSpan = rOuter - rInner;

                double StopAt(double s) => Math.Clamp((rInner + s * bandSpan) / rOuter, 0.0, 1.0);

                var stops = new GradientStopCollection
                {
                    new(Colors.Transparent, StopAt(0.00)),
                    new(AuroraClickPalette.WithOpacity(palette.TailColor, waveAlpha * 0.42), StopAt(0.22)),
                    new(AuroraClickPalette.WithOpacity(palette.MidColor, waveAlpha * 0.84), StopAt(0.48)),
                    new(AuroraClickPalette.WithOpacity(palette.CrestColor, waveAlpha * 0.96), StopAt(0.72)),
                    new(AuroraClickPalette.WithOpacity(palette.LeadColor, waveAlpha * 0.80), StopAt(0.88)),
                    new(AuroraClickPalette.WithOpacity(palette.SpecularColor, waveAlpha * 0.44), StopAt(0.95)),
                    new(Colors.Transparent, 1.00)
                };
                var radialBrush = new RadialGradientBrush(stops)
                {
                    MappingMode = BrushMappingMode.Absolute,
                    Center = originCanvasDip,
                    GradientOrigin = originCanvasDip,
                    RadiusX = rOuter,
                    RadiusY = rOuter
                };
                radialBrush.Freeze();
                dc.DrawRectangle(radialBrush, null, containerCanvasRect);
            }

            // Pinpoint Click Flash (0..240ms)
            if (frame.ImpactFlashOpacity > 0.001)
            {
                double flash = frame.ImpactFlashOpacity;
                double expand = 1.0 - flash;

                double coreRadius = 18.0 + 22.0 * expand;
                var coreStops = new GradientStopCollection
                {
                    new(AuroraClickPalette.WithOpacity(palette.SpecularColor, flash * palette.ImpactCoreAlpha), 0.0),
                    new(AuroraClickPalette.WithOpacity(palette.LeadColor, flash * 0.68), 0.38),
                    new(AuroraClickPalette.WithOpacity(palette.CrestColor, flash * 0.24), 0.72),
                    new(Colors.Transparent, 1.0)
                };
                var coreBrush = new RadialGradientBrush(coreStops)
                {
                    MappingMode = BrushMappingMode.Absolute,
                    Center = originCanvasDip,
                    GradientOrigin = originCanvasDip,
                    RadiusX = coreRadius,
                    RadiusY = coreRadius
                };
                coreBrush.Freeze();
                dc.DrawEllipse(coreBrush, null, originCanvasDip, coreRadius, coreRadius);

                double ringRadius = 8.0 + 38.0 * expand;
                var ringBrush = new LinearGradientBrush(
                    AuroraClickPalette.WithOpacity(palette.SpecularColor, flash * 0.92),
                    AuroraClickPalette.WithOpacity(palette.LeadColor, flash * 0.85),
                    new Point(0, 0),
                    new Point(1, 1));
                ringBrush.Freeze();
                var ringPen = new Pen(ringBrush, 1.2 + 1.6 * flash);
                ringPen.Freeze();
                dc.DrawEllipse(null, ringPen, originCanvasDip, ringRadius, ringRadius);
            }

            // Spark style: subtle deterministic luminous prism glints riding out from the impact origin
            if (ripple.Style == ClickEffectStyle.Spark && frame.Progress < 0.55)
            {
                var sparks = AuroraClickEffectMath.ComputeSparkParticles(
                    frame.Progress,
                    new OverlayPoint(originCanvasDip.X, originCanvasDip.Y),
                    frame.ShockwaveRadius);
                foreach (var sp in sparks)
                {
                    var spColor = palette.ColorForSlot(sp.ColorSlot);
                    var spBrush = new RadialGradientBrush(
                        AuroraClickPalette.WithOpacity(palette.SpecularColor, sp.Opacity * 0.92),
                        AuroraClickPalette.WithOpacity(spColor, 0.0));
                    spBrush.Freeze();
                    var pt = new Point(sp.X, sp.Y);
                    dc.DrawEllipse(spBrush, null, pt, sp.Radius * 2.2, sp.Radius * 2.2);
                    var coreDot = new SolidColorBrush(AuroraClickPalette.WithOpacity(spColor, sp.Opacity * 0.95));
                    coreDot.Freeze();
                    dc.DrawEllipse(coreDot, null, pt, sp.Radius * 0.85, sp.Radius * 0.85);
                }
            }
        }

        // 2. Iridescent angular refraction shimmer riding along the shockwave crest (blurred layer)
        double chromaAlpha = frame.ShockwaveOpacity * palette.WaveChromaAlpha;
        if (frame.ShockwaveOpacity > 0.001 && chromaAlpha > 0.005)
        {
            double rOuter = Math.Max(2.0, frame.ShockwaveRadius);
            double crestRadius = Math.Max(4.0, rOuter - frame.ShockwaveThickness * 0.24);
            double crestStrokeWidth = Math.Max(10.0, frame.ShockwaveThickness * 0.34);

            slot.CrestBlurHost.Opacity = chromaAlpha;
            using var dc = slot.CrestBlurHost.RenderOpen();
            DrawConicCircle(dc, originCanvasDip, crestRadius, crestStrokeWidth, palette, frame.EdgeGlowAngleDegrees * 0.85);
        }
        else
        {
            slot.CrestBlurHost.Clear();
        }

        // 3. Apple Intelligence Flowing Inward Window Edge-Glow (跑马灯内发光) across 3 GPU layers
        if (frame.EdgeGlowOpacity > 0.001)
        {
            double glow = frame.EdgeGlowOpacity;
            double angle = frame.EdgeGlowAngleDegrees;
            var center = new Point(
                containerCanvasRect.Left + containerCanvasRect.Width * 0.5,
                containerCanvasRect.Top + containerCanvasRect.Height * 0.5);

            // 3a. Soft wide inward ambient halo (blur 26)
            var wideRect = Deflate(containerCanvasRect, 2.0);
            if (wideRect.Width > 8.0 && wideRect.Height > 8.0)
            {
                slot.WideGlowHost.Opacity = glow * palette.WideGlowAlpha;
                using var dc = slot.WideGlowHost.RenderOpen();
                DrawConicRoundedRectBorder(dc, wideRect, Math.Max(0.0, container.CornerRadius - 2.0), center, 24.0, palette, angle);
            }
            else
            {
                slot.WideGlowHost.Clear();
            }

            // 3b. Luminous mid inner bloom (blur 10)
            var midRect = Deflate(containerCanvasRect, 1.5);
            if (midRect.Width > 6.0 && midRect.Height > 6.0)
            {
                slot.MidGlowHost.Opacity = glow * palette.MidGlowAlpha;
                using var dc = slot.MidGlowHost.RenderOpen();
                DrawConicRoundedRectBorder(dc, midRect, Math.Max(0.0, container.CornerRadius - 1.5), center, 10.5, palette, angle);
            }
            else
            {
                slot.MidGlowHost.Clear();
            }

            // 3c. Crisp 2.5pt luminous inner rim + dual rotating white specular highlights
            var rimRect = Deflate(containerCanvasRect, 1.25);
            if (rimRect.Width > 4.0 && rimRect.Height > 4.0)
            {
                slot.RimHost.Opacity = 1.0;
                using var dc = slot.RimHost.RenderOpen();
                dc.PushOpacity(glow * palette.RimAlpha);
                DrawConicRoundedRectBorder(dc, rimRect, Math.Max(0.0, container.CornerRadius - 1.25), center, 2.5, palette, angle);
                dc.Pop();

                DrawSpecularRoundedRectRim(dc, rimRect, Math.Max(0.0, container.CornerRadius - 1.25), center, 1.25, palette.SpecularColor, glow, angle);
            }
            else
            {
                slot.RimHost.Clear();
            }
        }
        else
        {
            slot.WideGlowHost.Clear();
            slot.MidGlowHost.Clear();
            slot.RimHost.Clear();
        }
    }

    private static void RenderClassicRipple(
        RippleVisualSlot slot,
        Point originDip,
        double elapsed,
        double duration,
        Rect displayDipRect)
    {
        double t = Math.Clamp(elapsed / Math.Max(0.001, duration), 0.0, 1.0);
        if (t >= 1.0)
        {
            slot.Clear();
            return;
        }

        double ease = 1.0 - Math.Pow(1.0 - t, 3.0);
        double fade = 1.0 - t;
        double radius = 10.0 + 38.0 * ease;

        slot.SetClip(displayDipRect, 0.0);
        slot.CrestBlurHost.Clear();
        slot.WideGlowHost.Clear();
        slot.MidGlowHost.Clear();
        slot.RimHost.Clear();

        using var dc = slot.WaveHost.RenderOpen();
        var fill = new SolidColorBrush(Color.FromArgb((byte)Math.Round(fade * 0x38), 0x38, 0xBD, 0xF8));
        fill.Freeze();
        var stroke = new SolidColorBrush(Color.FromArgb((byte)Math.Round(fade * 0xE6), 0x7D, 0xD3, 0xFC));
        stroke.Freeze();
        var pen = new Pen(stroke, 2.4 - 0.8 * t);
        pen.Freeze();
        dc.DrawEllipse(fill, pen, originDip, radius, radius);
    }

    private static void DrawConicCircle(
        DrawingContext dc,
        Point center,
        double radius,
        double lineWidth,
        AuroraClickPalette palette,
        double angleOffsetDegrees)
    {
        double step = 2.0 * Math.PI / CrestSegmentCount;
        for (int i = 0; i < CrestSegmentCount; i++)
        {
            double a0 = i * step;
            double a1 = (i + 1) * step;
            double midDeg = ((a0 + a1) * 0.5) * 180.0 / Math.PI;
            double phase = NormalizePhaseDegrees(midDeg - angleOffsetDegrees);
            var brush = new SolidColorBrush(palette.SampleCyclicOpaque(phase));
            brush.Freeze();
            var pen = new Pen(brush, lineWidth)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            pen.Freeze();

            var p0 = new Point(center.X + radius * Math.Cos(a0), center.Y + radius * Math.Sin(a0));
            var p1 = new Point(center.X + radius * Math.Cos(a1), center.Y + radius * Math.Sin(a1));
            dc.DrawLine(pen, p0, p1);
        }
    }

    private static void DrawConicRoundedRectBorder(
        DrawingContext dc,
        Rect rect,
        double cornerRadius,
        Point center,
        double lineWidth,
        AuroraClickPalette palette,
        double angleOffsetDegrees)
    {
        var pts = SampleRoundedRectPerimeter(rect, cornerRadius, BorderSegmentCount);
        for (int i = 0; i < pts.Length; i++)
        {
            Point p0 = pts[i];
            Point p1 = pts[(i + 1) % pts.Length];
            double midX = (p0.X + p1.X) * 0.5;
            double midY = (p0.Y + p1.Y) * 0.5;
            double angleDeg = Math.Atan2(midY - center.Y, midX - center.X) * 180.0 / Math.PI;
            double phase = NormalizePhaseDegrees(angleDeg - angleOffsetDegrees);

            var brush = new SolidColorBrush(palette.SampleCyclicOpaque(phase));
            brush.Freeze();
            var pen = new Pen(brush, lineWidth)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            pen.Freeze();
            dc.DrawLine(pen, p0, p1);
        }
    }

    private static void DrawSpecularRoundedRectRim(
        DrawingContext dc,
        Rect rect,
        double cornerRadius,
        Point center,
        double lineWidth,
        Color specularColor,
        double glow,
        double angleOffsetDegrees)
    {
        var pts = SampleRoundedRectPerimeter(rect, cornerRadius, BorderSegmentCount);
        for (int i = 0; i < pts.Length; i++)
        {
            Point p0 = pts[i];
            Point p1 = pts[(i + 1) % pts.Length];
            double midX = (p0.X + p1.X) * 0.5;
            double midY = (p0.Y + p1.Y) * 0.5;
            double angleDeg = Math.Atan2(midY - center.Y, midX - center.X) * 180.0 / Math.PI;
            double phase = NormalizePhaseDegrees(angleDeg - angleOffsetDegrees);
            double specAlpha = EvaluateSpecularAlpha(phase) * glow;
            if (specAlpha <= 0.008)
                continue;

            var brush = new SolidColorBrush(AuroraClickPalette.WithOpacity(specularColor, specAlpha));
            brush.Freeze();
            var pen = new Pen(brush, lineWidth)
            {
                StartLineCap = PenLineCap.Flat,
                EndLineCap = PenLineCap.Flat
            };
            pen.Freeze();
            dc.DrawLine(pen, p0, p1);
        }
    }

    private static double EvaluateSpecularAlpha(double phase)
    {
        // Matches macOS specular stops: 0.00 -> 0.34, 0.16 -> 0.0, 0.50 -> 0.0, 0.66 -> 0.24, 0.82 -> 0.0, 1.00 -> 0.34
        if (phase < 0.16)
            return 0.34 * (1.0 - phase / 0.16);
        if (phase < 0.50)
            return 0.0;
        if (phase < 0.66)
            return 0.24 * ((phase - 0.50) / 0.16);
        if (phase < 0.82)
            return 0.24 * (1.0 - (phase - 0.66) / 0.16);
        return 0.34 * ((phase - 0.82) / 0.18);
    }

    private static Point[] SampleRoundedRectPerimeter(Rect rect, double radius, int totalSamples)
    {
        double r = Math.Clamp(radius, 0.0, Math.Min(rect.Width, rect.Height) * 0.5);
        double straightW = Math.Max(0.0, rect.Width - 2.0 * r);
        double straightH = Math.Max(0.0, rect.Height - 2.0 * r);
        double arcLen = 0.5 * Math.PI * r;
        double perimeter = 2.0 * straightW + 2.0 * straightH + 4.0 * arcLen;
        if (perimeter <= 1e-6)
            return [rect.TopLeft, rect.TopRight, rect.BottomRight, rect.BottomLeft];

        var pts = new Point[totalSamples];
        double s1 = straightW;
        double s2 = s1 + arcLen;
        double s3 = s2 + straightH;
        double s4 = s3 + arcLen;
        double s5 = s4 + straightW;
        double s6 = s5 + arcLen;
        double s7 = s6 + straightH;

        for (int i = 0; i < totalSamples; i++)
        {
            double d = perimeter * i / totalSamples;
            if (d < s1)
            {
                pts[i] = new Point(rect.Left + r + d, rect.Top);
            }
            else if (d < s2 && arcLen > 0)
            {
                double a = -Math.PI * 0.5 + (d - s1) / r;
                pts[i] = new Point(rect.Right - r + r * Math.Cos(a), rect.Top + r + r * Math.Sin(a));
            }
            else if (d < s3)
            {
                pts[i] = new Point(rect.Right, rect.Top + r + (d - s2));
            }
            else if (d < s4 && arcLen > 0)
            {
                double a = (d - s3) / r;
                pts[i] = new Point(rect.Right - r + r * Math.Cos(a), rect.Bottom - r + r * Math.Sin(a));
            }
            else if (d < s5)
            {
                pts[i] = new Point(rect.Right - r - (d - s4), rect.Bottom);
            }
            else if (d < s6 && arcLen > 0)
            {
                double a = Math.PI * 0.5 + (d - s5) / r;
                pts[i] = new Point(rect.Left + r + r * Math.Cos(a), rect.Bottom - r + r * Math.Sin(a));
            }
            else if (d < s7)
            {
                pts[i] = new Point(rect.Left, rect.Bottom - r - (d - s6));
            }
            else if (arcLen > 0)
            {
                double a = Math.PI + (d - s7) / r;
                pts[i] = new Point(rect.Left + r + r * Math.Cos(a), rect.Top + r + r * Math.Sin(a));
            }
            else
            {
                pts[i] = rect.TopLeft;
            }
        }

        return pts;
    }

    private static double NormalizePhaseDegrees(double deg)
    {
        double m = deg % 360.0;
        if (m < 0.0) m += 360.0;
        return m / 360.0;
    }

    private static Rect Deflate(Rect rect, double inset)
    {
        double w = Math.Max(0.0, rect.Width - inset * 2.0);
        double h = Math.Max(0.0, rect.Height - inset * 2.0);
        return new Rect(rect.Left + inset, rect.Top + inset, w, h);
    }

    private void ClearAllSlots()
    {
        foreach (var slot in _slots)
            slot.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _activeRipples.Clear();
        UnhookRendering();
        ClearAllSlots();
    }

    private readonly record struct ActiveRippleEntry(ClickRipple Ripple, PixelRect OwningDisplayBoundsPhysical);

    private sealed class RippleVisualSlot
    {
        public Grid Container { get; }
        public DrawingVisualHost WaveHost { get; }
        public DrawingVisualHost CrestBlurHost { get; }
        public DrawingVisualHost WideGlowHost { get; }
        public DrawingVisualHost MidGlowHost { get; }
        public DrawingVisualHost RimHost { get; }

        public RippleVisualSlot()
        {
            WaveHost = new DrawingVisualHost();
            CrestBlurHost = new DrawingVisualHost
            {
                Effect = new BlurEffect { Radius = 18.0, RenderingBias = RenderingBias.Performance }
            };
            WideGlowHost = new DrawingVisualHost
            {
                Effect = new BlurEffect { Radius = 26.0, RenderingBias = RenderingBias.Performance }
            };
            MidGlowHost = new DrawingVisualHost
            {
                Effect = new BlurEffect { Radius = 10.0, RenderingBias = RenderingBias.Performance }
            };
            RimHost = new DrawingVisualHost();

            Container = new Grid
            {
                IsHitTestVisible = false,
                Background = Brushes.Transparent,
                Visibility = Visibility.Collapsed
            };
            Container.Children.Add(WaveHost);
            Container.Children.Add(CrestBlurHost);
            Container.Children.Add(WideGlowHost);
            Container.Children.Add(MidGlowHost);
            Container.Children.Add(RimHost);
        }

        public void SetClip(Rect rect, double cornerRadius)
        {
            Container.Visibility = Visibility.Visible;
            var geom = new RectangleGeometry(rect, cornerRadius, cornerRadius);
            geom.Freeze();
            Container.Clip = geom;
        }

        public void Clear()
        {
            if (Container.Visibility == Visibility.Collapsed)
                return;
            WaveHost.Clear();
            CrestBlurHost.Clear();
            WideGlowHost.Clear();
            MidGlowHost.Clear();
            RimHost.Clear();
            Container.Clip = null;
            Container.Visibility = Visibility.Collapsed;
        }
    }

    private sealed class DrawingVisualHost : FrameworkElement
    {
        private readonly DrawingVisual _visual = new();

        public DrawingVisualHost()
        {
            IsHitTestVisible = false;
            AddVisualChild(_visual);
            AddLogicalChild(_visual);
        }

        protected override int VisualChildrenCount => 1;
        protected override Visual GetVisualChild(int index) => index == 0 ? _visual : throw new ArgumentOutOfRangeException(nameof(index));

        public DrawingContext RenderOpen() => _visual.RenderOpen();

        public void Clear()
        {
            using var dc = _visual.RenderOpen();
        }
    }
}
