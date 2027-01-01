using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Skydive.Core;

namespace Skydive.Windows;

internal sealed class ActionReviewHud : IDisposable
{
    private const int GwlExStyle = -20;
    private const int NoActivate = 0x08000000, ToolWindow = 0x80, Transparent = 0x20;
    private readonly ActionReviewPrompt _prompt;
    private readonly Ellipse _progress;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly Stopwatch _elapsed = new();
    private bool _disposed;
    internal Guid Id => _prompt.Id;
    internal ReviewControls Controls { get; }
    internal Window Ring { get; }
    internal Window Pill { get; }
    internal bool IsTicking => _timer.IsEnabled;

    internal ActionReviewHud(ActionReviewPrompt prompt, ReviewControls controls)
    {
        _prompt = prompt;
        Controls = controls;
        bool soft = prompt.Target.Kind == ReviewActionKind.Pacing;
        var accent = new SolidColorBrush(soft ? Color.FromRgb(255, 194, 74) : Color.FromRgb(255, 120, 96));
        _progress = new Ellipse
        {
            Stroke = accent, StrokeThickness = 3, Margin = new Thickness(2),
            StrokeDashArray = [48, 48], RenderTransformOrigin = new Point(.5, .5),
            RenderTransform = new RotateTransform(-90)
        };
        var ring = new Grid();
        ring.Children.Add(new Ellipse
        {
            Stroke = new SolidColorBrush(Color.FromArgb(150, 15, 23, 42)),
            StrokeThickness = 5, Margin = new Thickness(1)
        });
        ring.Children.Add(_progress);
        Ring = Surface(ring, 52, 52, interactive: false);

        string description = prompt.Target.Kind switch
        {
            ReviewActionKind.Pacing => "暂停检查",
            ReviewActionKind.Send => "发送",
            ReviewActionKind.Delete => "删除",
            ReviewActionKind.Submit => "提交",
            ReviewActionKind.Payment => "支付或购买",
            _ => throw new ArgumentOutOfRangeException(nameof(prompt))
        };
        var row = new DockPanel { LastChildFill = true };
        var accept = MakeButton(soft ? "继续  Tab" : "确认执行  Ctrl+Enter", true, accent);
        var cancel = MakeButton("取消  Esc", false, new SolidColorBrush(Color.FromRgb(55, 65, 81)));
        DockPanel.SetDock(accept, Dock.Right);
        DockPanel.SetDock(cancel, Dock.Right);
        row.Children.Add(accept);
        row.Children.Add(cancel);
        row.Children.Add(new TextBlock
        {
            Text = $"{description} · {prompt.Target.App}", Foreground = Brushes.White, FontSize = 13,
            FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(6, 0, 10, 0)
        });
        Pill = Surface(new Border
        {
            CornerRadius = new CornerRadius(23), BorderBrush = accent, BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(Color.FromArgb(247, 15, 23, 42)),
            Padding = new Thickness(10, 7, 10, 7), Child = row
        }, soft ? 306 : 382, 48, interactive: true);
        _timer.Tick += Tick;
    }

    private Button MakeButton(string text, bool approve, Brush background)
    {
        var button = new Button
        {
            Content = text, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(3, 0, 0, 0),
            Focusable = false, IsTabStop = false, FontSize = 12, FontWeight = FontWeights.SemiBold,
            BorderThickness = new Thickness(0), Background = background,
            Foreground = approve ? Brushes.Black : Brushes.White
        };
        bool armed = false;
        button.PreviewMouseLeftButtonDown += (_, e) => armed = Controls.ConsumeButton(e.Timestamp, up: false);
        button.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (armed && button.IsMouseOver && Controls.ConsumeButton(e.Timestamp, up: true))
                Controls.Resolve(approve);
            armed = false;
        };
        return button;
    }

    private static Window Surface(UIElement content, double width, double height, bool interactive) => new()
    {
        WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
        ResizeMode = ResizeMode.NoResize, Width = width, Height = height, ShowActivated = false,
        Topmost = true, ShowInTaskbar = false, Focusable = false, IsHitTestVisible = interactive, Content = content
    };

    internal bool Show(DesktopPixel? userPointer = null)
    {
        var point = _prompt.Target.Point;
        int ringSize = (int)Math.Round(Ring.Width * ScreenCaptureService.GetMonitorDpiScaleForPoint(point));
        // A click review should be reachable without travelling across the desktop or placing
        // a live approval button under the pointer. The ring always marks the actual target.
        var anchor = userPointer ?? point;
        var work = ScreenCaptureService.GetMonitorWorkAreaForPoint(anchor);
        var bounds = userPointer.HasValue && (!work.IsValid || !ClickEffectWindowFilter.ContainsPixel(work, anchor))
            ? ScreenCaptureService.GetMonitorBoundsForPoint(anchor)
            : work;
        double scale = ScreenCaptureService.GetMonitorDpiScaleForPoint(anchor);
        int width = Math.Min(bounds.Width, (int)Math.Round(Pill.Width * scale));
        int height = Math.Min(bounds.Height, (int)Math.Round(Pill.Height * scale));
        if (!bounds.IsValid || height > bounds.Height || width < 260 * scale)
            return false;
        int left = Math.Clamp(anchor.X - width / 2, bounds.Left, (int)(bounds.Right - width));
        int gap = userPointer.HasValue ? (int)Math.Ceiling(4 * scale) : ringSize / 2 + (int)Math.Round(8 * scale);
        int below = anchor.Y + gap;
        int above = anchor.Y - gap - height;
        bool coversTarget = ClickEffectWindowFilter.ContainsPixel(new(left, below, width, height), point);
        int top = below + height > bounds.Bottom || (coversTarget && above >= bounds.Top) ? above : below;
        top = Math.Clamp(top, bounds.Top, (int)(bounds.Bottom - height));
        if (userPointer is { } cursor)
        {
            var pill = new PixelRect(left, top, width, height);
            if (ClickEffectWindowFilter.ContainsPixel(pill, cursor) || ClickEffectWindowFilter.ContainsPixel(pill, point))
                return false;
        }
        if (!Place(Ring, point.X - ringSize / 2, point.Y - ringSize / 2, ringSize, ringSize, true) ||
            !Place(Pill, left, top, width, height, false))
            return false;
        _elapsed.Start();
        _timer.Start();
        return true;
    }

    private static bool Place(Window window, int x, int y, int width, int height, bool transparent)
    {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        if (HwndSource.FromHwnd(hwnd) is not { } source)
            return false;
        source.AddHook(PreventActivation);
        int required = NoActivate | ToolWindow | (transparent ? Transparent : 0);
        SetWindowLongW(hwnd, GwlExStyle, GetWindowLongW(hwnd, GwlExStyle) | required);
        if ((GetWindowLongW(hwnd, GwlExStyle) & required) != required || !ScreenCaptureService.ExcludeWindowFromCapture(hwnd))
            return false;
        window.Opacity = 0;
        window.Show();
        if (!SetWindowPos(hwnd, new nint(-1), x, y, width, height, 0x0010 | 0x0200) ||
            !ScreenCaptureService.ExcludeWindowFromCapture(hwnd))
            return false;
        window.Opacity = 1;
        return true;
    }

    private static nint PreventActivation(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg != 0x21) return 0; // WM_MOUSEACTIVATE
        handled = true;
        return 3; // MA_NOACTIVATE
    }

    private void Tick(object? sender, EventArgs e)
    {
        double progress = Math.Clamp(_elapsed.Elapsed / _prompt.Duration, 0, 1);
        _progress.StrokeDashOffset = 48 * progress;
        if (progress >= 1)
            _timer.Stop();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= Tick;
        Pill.Close();
        Ring.Close();
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int SetWindowLongW(nint hwnd, int index, int value);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);
}
