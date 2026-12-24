using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Ephemeral one-shot submitted-prompt ink dissolve overlay (280ms upward dissolve or 120ms Reduce Motion fade,
/// aligned with macOS PR #57 <c>SubmittedInkEffect</c>). Hooks <see cref="CompositionTarget.Rendering"/> strictly
/// during playback and immediately unhooks itself on completion for 0% idle CPU.
/// </summary>
public sealed class SubmittedInkOverlay : FrameworkElement
{
    private readonly VisualCollection _children;
    private readonly DrawingVisual _visual;
    private readonly Stopwatch _clock = new();

    private SubmittedInkSnapshot? _activeSnapshot;
    private bool _reduceMotion;
    private bool _renderingHooked;

    public SubmittedInkOverlay()
    {
        _visual = new DrawingVisual();
        _children = new VisualCollection(this) { _visual };
        IsHitTestVisible = false;
        Visibility = Visibility.Collapsed;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
                Stop();
        };
        Unloaded += (_, _) => Stop();
    }

    protected override int VisualChildrenCount => _children.Count;
    protected override Visual GetVisualChild(int index) => _children[index];

    internal bool IsAnimatingForTesting => _renderingHooked && _activeSnapshot is not null;

    public void Play(SubmittedInkSnapshot snapshot, bool? reduceMotionOverride = null)
    {
        if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.Text))
        {
            Stop();
            return;
        }

        _activeSnapshot = snapshot;
        _reduceMotion = reduceMotionOverride ?? !SystemParameters.ClientAreaAnimation;
        Visibility = Visibility.Visible;
        _clock.Restart();
        HookRendering();
        RenderAtElapsed(0.0);
    }

    public void Stop()
    {
        UnhookRendering();
        _activeSnapshot = null;
        _clock.Stop();
        using (DrawingContext dc = _visual.RenderOpen()) { }
        Visibility = Visibility.Collapsed;
    }

    private void HookRendering()
    {
        if (_renderingHooked)
            return;
        _renderingHooked = true;
        CompositionTarget.Rendering += OnRendering;
    }

    private void UnhookRendering()
    {
        if (!_renderingHooked)
            return;
        _renderingHooked = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (_activeSnapshot is null)
        {
            Stop();
            return;
        }

        double elapsed = _clock.Elapsed.TotalSeconds;
        var frame = SubmittedInkCurve.Evaluate(elapsed, SubmittedInkCurve.DefaultDurationSeconds, _reduceMotion);
        if (frame.IsFinished)
        {
            Stop();
            return;
        }

        RenderAtElapsed(elapsed);
    }

    private void RenderAtElapsed(double elapsedSeconds)
    {
        if (_activeSnapshot is not { } snap)
            return;

        var frame = SubmittedInkCurve.Evaluate(elapsedSeconds, SubmittedInkCurve.DefaultDurationSeconds, _reduceMotion);
        double dpiScale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (!double.IsFinite(dpiScale) || dpiScale <= 0)
            dpiScale = 1.0;

        byte alpha = (byte)Math.Clamp(Math.Round(frame.Opacity * 255.0), 0, 255);
        var brush = new SolidColorBrush(Color.FromArgb(alpha, 0x0F, 0x17, 0x2A));
        brush.Freeze();

        var typeface = new Typeface(
            new FontFamily("Segoe UI, Microsoft YaHei UI, Segoe UI Emoji"),
            FontStyles.Normal,
            FontWeights.Normal,
            FontStretches.Normal);

        var formatted = new FormattedText(
            snap.Text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            13.5,
            brush,
            dpiScale)
        {
            MaxTextWidth = Math.Max(40.0, snap.SourceWidthDip ?? 240.0),
            MaxLineCount = 4,
            Trimming = TextTrimming.CharacterEllipsis
        };

        using DrawingContext dc = _visual.RenderOpen();
        // OffsetYDip is already negative for upward drift in WPF (+Y down).
        dc.DrawText(formatted, new Point(2.0, frame.OffsetYDip));
    }
}
