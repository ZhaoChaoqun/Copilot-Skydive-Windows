using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Skydive.Core;
using WpfPath = System.Windows.Shapes.Path;

namespace Skydive.Windows;

/// <summary>
/// Manages the lightweight 24x24 DIP non-activating interactive hover-close (`×`) button for desktop
/// shapes / shape groups, ink pen strokes, and floating labels (aligned 1:1 with macOS PR #40 `InkCloseHoverController`).
/// Zero idle CPU: polling timer runs ONLY while visible desktop shapes or labels exist on the overlay canvas.
/// Unidirectional SSOT: clicking `×` resolves canonical IDs and invokes <see cref="ShapeGroupDismissed"/> or
/// <see cref="LabelDismissed"/> so canonical storage is pruned and re-projected with zero resurrection.
/// </summary>
internal sealed class InkCloseHoverController : IDisposable
{
    private const int HoverPollIntervalMs = 60;
    private const int HideGraceDelayMs = 220;

    private readonly Dispatcher _dispatcher;
    private readonly Func<IReadOnlyList<InkCloseShapeDescriptor>> _getShapes;
    private readonly Func<IReadOnlyList<InkCloseLabelDescriptor>> _getLabels;
    private readonly Func<OverlayRect> _getActiveDisplayBoundsPhysical;
    private readonly Func<OverlayRect?>? _getActiveDisplayWorkAreaPhysical;
    private readonly Func<IReadOnlyList<OverlayRect>>? _getVisibleDesktopPlattersPhysical;
    private readonly Func<IReadOnlyList<InkClosePlatterDescriptor>>? _getVisibleDesktopPlatterDescriptorsPhysical;
    private readonly Func<double> _getDpiScale;
    private readonly DispatcherTimer _hoverPollTimer;
    private readonly DispatcherTimer _hideGraceTimer;

    private InkCloseButtonWindow? _buttonWindow;
    private InkCloseTarget? _currentTarget;
    private InkCloseHitTester.ShapeIndex? _shapeIndex;
    private bool _capturable = TransientEffectsOverlayWindow.ResolveTransientCapturable();
    private bool _isButtonHovered;
    private bool _disposed;

    public event Action<InkCloseTarget>? ShapeGroupDismissed;
    public event Action<string>? LabelDismissed;
    public event Action<string, FloatingLabelSource?>? LabelDismissedWithSource;
    public event Action<string, FloatingLabelSource?, nint?>? LabelDismissedWithSourceAndDisplay;
    public event Action<string, FloatingLabelSource?, nint?, int?>? LabelDismissedWithSourceDisplayAndOwner;
    public event Action<string, nint?>? PlatterDismissed;
    public event Action<string, nint?, int?>? PlatterDismissedWithOwner;

    public InkCloseHoverController(
        Dispatcher dispatcher,
        Func<IReadOnlyList<InkCloseShapeDescriptor>> getShapes,
        Func<IReadOnlyList<InkCloseLabelDescriptor>> getLabels,
        Func<OverlayRect> getActiveDisplayBoundsPhysical,
        Func<double> getDpiScale,
        Func<OverlayRect?>? getActiveDisplayWorkAreaPhysical = null,
        Func<IReadOnlyList<OverlayRect>>? getVisibleDesktopPlattersPhysical = null,
        Func<IReadOnlyList<InkClosePlatterDescriptor>>? getVisibleDesktopPlatterDescriptorsPhysical = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _getShapes = getShapes ?? throw new ArgumentNullException(nameof(getShapes));
        _getLabels = getLabels ?? throw new ArgumentNullException(nameof(getLabels));
        _getActiveDisplayBoundsPhysical = getActiveDisplayBoundsPhysical ?? throw new ArgumentNullException(nameof(getActiveDisplayBoundsPhysical));
        _getDpiScale = getDpiScale ?? throw new ArgumentNullException(nameof(getDpiScale));
        _getActiveDisplayWorkAreaPhysical = getActiveDisplayWorkAreaPhysical;
        _getVisibleDesktopPlattersPhysical = getVisibleDesktopPlattersPhysical;
        _getVisibleDesktopPlatterDescriptorsPhysical = getVisibleDesktopPlatterDescriptorsPhysical;

        _hoverPollTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(HoverPollIntervalMs)
        };
        _hoverPollTimer.Tick += OnHoverPollTick;

        _hideGraceTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(HideGraceDelayMs)
        };
        _hideGraceTimer.Tick += OnHideGraceTick;
    }

    internal bool IsHoverTimerRunningForTesting => _hoverPollTimer.IsEnabled;
    internal InkCloseTarget? CurrentTargetForTesting => _currentTarget;
    internal Window? CloseWindowForTesting => _buttonWindow;

    public void ApplyCaptureAffinity(bool capturable)
    {
        // PR #110: Hover close (`×`) button is transient UI chrome and stays WDA_EXCLUDEFROMCAPTURE
        // so model screenshots never capture the `×` button (opt-in via SKYDIVE_TRANSIENT_OVERLAY_CAPTURABLE=1).
        _capturable = capturable && TransientEffectsOverlayWindow.ResolveTransientCapturable();
        _buttonWindow?.ApplyCaptureAffinity(_capturable);
    }

    public void SyncMonitor(bool hasVisibleDesktopTargets)
    {
        if (_disposed)
            return;

        if (hasVisibleDesktopTargets)
        {
            if (!_hoverPollTimer.IsEnabled)
                _hoverPollTimer.Start();
            if (_currentTarget is { } active && !IsTargetLive(active))
                HideImmediately();
        }
        else
        {
            _hoverPollTimer.Stop();
            _shapeIndex = null;
            HideImmediately();
        }
    }

    internal void SetActiveTargetForTesting(InkCloseTarget? target) => _currentTarget = target;

    private bool IsTargetLive(InkCloseTarget target) => target.Kind switch
    {
        InkCloseTargetKind.ShapeGroup or InkCloseTargetKind.InkCluster =>
            InkCloseHitTester.IsLiveShapeTarget(target, _getShapes(), Math.Max(1.0, _getDpiScale())),
        InkCloseTargetKind.Label =>
            InkCloseHitTester.IsLiveLabelTarget(target, _getLabels()),
        InkCloseTargetKind.Platter =>
            InkCloseHitTester.IsLivePlatterTarget(target, _getVisibleDesktopPlatterDescriptorsPhysical?.Invoke() ?? Array.Empty<InkClosePlatterDescriptor>()),
        _ => false
    };

    public void InvalidateTarget(nint display, IEnumerable<string> removedIds)
    {
        if (_currentTarget is { } target && (target.DisplayHandle ?? 0) == display &&
            target.CanonicalIds.Intersect(removedIds, StringComparer.OrdinalIgnoreCase).Any())
            HideImmediately();
    }

    public void HideImmediately()
    {
        _hideGraceTimer.Stop();
        _isButtonHovered = false;
        _currentTarget = null;
        if (_buttonWindow is { IsVisible: true } win)
        {
            win.BeginAnimation(UIElement.OpacityProperty, null);
            win.Opacity = 1.0;
            win.Hide();
        }
    }

    /// <summary>
    /// Unidirectional dismissal entrypoint requiring active matching display/owner/instance hover target (macOS PR #141).
    /// Stale or mismatched calls are strict no-ops and never hide a newer target's close button.
    /// </summary>
    public void Dismiss(InkCloseTarget target) => DismissCore(target, requireActiveHover: true);

    internal void DismissDirectForTesting(InkCloseTarget target) => DismissCore(target, requireActiveHover: false);

    private void DismissCore(InkCloseTarget target, bool requireActiveHover)
    {
        if (_disposed || target is null)
            return;

        if (requireActiveHover)
        {
            if (_currentTarget is not { } active || !InkCloseHitTester.IsSameTarget(active, target))
                return;
        }
        else if (_currentTarget is { } active && !InkCloseHitTester.IsSameTarget(active, target))
        {
            return;
        }

        if (!IsTargetLive(target))
        {
            if (_currentTarget is { } stale && InkCloseHitTester.IsSameTarget(stale, target))
                HideImmediately();
            return;
        }

        // Consume active hover target BEFORE invoking subscribers so re-entrant calls cannot double-fire.
        HideImmediately();

        switch (target.Kind)
        {
            case InkCloseTargetKind.ShapeGroup:
            case InkCloseTargetKind.InkCluster:
                ShapeGroupDismissed?.Invoke(target);
                break;

            case InkCloseTargetKind.Label:
            {
                string? labelId = target.CanonicalIds.FirstOrDefault(static id => !string.IsNullOrWhiteSpace(id));
                if (!string.IsNullOrWhiteSpace(labelId))
                {
                    if (LabelDismissedWithSourceDisplayAndOwner is { } full)
                        full(labelId.Trim(), target.LabelSource, target.DisplayHandle, target.OwnerPid);
                    else if (LabelDismissedWithSourceAndDisplay is { } dispSourced)
                        dispSourced(labelId.Trim(), target.LabelSource, target.DisplayHandle);
                    else if (LabelDismissedWithSource is { } sourced)
                        sourced(labelId.Trim(), target.LabelSource);
                    else
                        LabelDismissed?.Invoke(labelId.Trim());
                }
                break;
            }
            case InkCloseTargetKind.Platter:
            {
                string? platterId = target.CanonicalIds.FirstOrDefault(static id => !string.IsNullOrWhiteSpace(id));
                if (!string.IsNullOrWhiteSpace(platterId))
                {
                    if (PlatterDismissedWithOwner is { } owned)
                        owned(platterId.Trim(), target.DisplayHandle, target.OwnerPid);
                    else
                        PlatterDismissed?.Invoke(platterId.Trim(), target.DisplayHandle);
                }
                break;
            }
        }
    }

    private void OnHoverPollTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            _hoverPollTimer.Stop();
            return;
        }

        var shapes = _getShapes();
        var labels = _getLabels();
        var platterDescriptors = _getVisibleDesktopPlatterDescriptorsPhysical?.Invoke() ?? Array.Empty<InkClosePlatterDescriptor>();
        if (shapes.Count == 0 && labels.Count == 0 && platterDescriptors.Count == 0)
        {
            _hoverPollTimer.Stop();
            HideImmediately();
            return;
        }

        if (_isButtonHovered)
        {
            if (_currentTarget is { } activeHovered && !IsTargetLive(activeHovered))
            {
                HideImmediately();
                return;
            }
            _hideGraceTimer.Stop();
            return;
        }

        if (!GetCursorPos(out var pt))
            return;

        var displayBounds = _getActiveDisplayBoundsPhysical();
        if (!displayBounds.IsValid)
            return;

        OverlayRect? workArea = _getActiveDisplayWorkAreaPhysical?.Invoke();
        IReadOnlyList<OverlayRect>? platters = _getVisibleDesktopPlattersPhysical?.Invoke();
        double dpiScale = Math.Max(1.0, _getDpiScale());
        InkCloseTarget? activeTarget = _buttonWindow is { IsVisible: true } ? _currentTarget : null;
        var hit = InkCloseHitTester.HitTest(
            new OverlayPoint(pt.X, pt.Y),
            shapes,
            labels,
            displayBounds,
            scaleFactor: dpiScale,
            workAreaBounds: workArea,
            platterBounds: platters,
            platters: platterDescriptors,
            activeTarget: activeTarget,
            shapeIndex: _shapeIndex ??= new());

        if (hit is not null)
        {
            _hideGraceTimer.Stop();
            _currentTarget = hit;
            ShowButtonForTarget(hit, displayBounds, workArea, dpiScale);
        }
        else if (_buttonWindow is { IsVisible: true } && !_hideGraceTimer.IsEnabled)
        {
            _hideGraceTimer.Start();
        }
    }

    internal void ShowButtonForTarget(InkCloseTarget target, OverlayRect displayBoundsPhys, OverlayRect? workAreaPhys, double dpiScale)
    {
        if (_buttonWindow is null)
        {
            _buttonWindow = new InkCloseButtonWindow(
                onHoverChanged: HandleButtonHoverChanged,
                onDismissClick: PerformCurrentDismiss)
            {
                Capturable = _capturable
            };
        }

        _buttonWindow.UpdateTooltip(target.Tooltip);

        var centerPhys = InkCloseHitTester.CloseButtonCenter(target.Bounds, displayBoundsPhys, scaleFactor: dpiScale, workAreaBounds: workAreaPhys);
        int sizePx = (int)Math.Round(InkCloseHitTester.ClosePanelSize * dpiScale);
        int leftPx = (int)Math.Round(centerPhys.X - sizePx * 0.5);
        int topPx = (int)Math.Round(centerPhys.Y - sizePx * 0.5);

        _buttonWindow.ShowNonActivatingAtPhysical(leftPx, topPx, sizePx, dpiScale);
    }

    private void HandleButtonHoverChanged(bool hovering)
    {
        _isButtonHovered = hovering;
        if (hovering)
            _hideGraceTimer.Stop();
        else if (!_hideGraceTimer.IsEnabled && _buttonWindow is { IsVisible: true })
            _hideGraceTimer.Start();
    }

    private void OnHideGraceTick(object? sender, EventArgs e)
    {
        _hideGraceTimer.Stop();
        if (_disposed || _isButtonHovered)
            return;

        if (_buttonWindow is not { IsVisible: true } win)
        {
            _currentTarget = null;
            return;
        }

        var fade = new DoubleAnimation(win.Opacity, 0.0, new Duration(TimeSpan.FromMilliseconds(140)));
        fade.Completed += (_, _) =>
        {
            if (_disposed || _isButtonHovered)
                return;
            win.Hide();
            win.BeginAnimation(UIElement.OpacityProperty, null);
            win.Opacity = 1.0;
            _currentTarget = null;
        };
        win.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private void PerformCurrentDismiss()
    {
        if (_currentTarget is { } target)
            Dismiss(target);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _hoverPollTimer.Stop();
        _hideGraceTimer.Stop();
        try { _buttonWindow?.Close(); } catch { }
        _buttonWindow = null;
    }

    private sealed class InkCloseButtonWindow : Window
    {
        private readonly Border _circle;
        private readonly WpfPath _xMark;
        private readonly ScaleTransform _scale;
        private bool _hovered;
        private bool _hwndConfigured;
        private bool _capturable = ScreenCaptureService.DefaultOverlayCapturable;
        private nint _hwnd;
        private OverlayRect _buttonBounds;

        public InkCloseButtonWindow(Action<bool> onHoverChanged, Action onDismissClick)
        {
            ShowActivated = false;
            ShowInTaskbar = false;
            Focusable = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Width = InkCloseHitTester.ClosePanelSize;
            Height = InkCloseHitTester.ClosePanelSize;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Cursor = Cursors.Hand;
            ToolTip = "擦除此图形";

            _scale = new ScaleTransform(1.0, 1.0);
            _xMark = new WpfPath
            {
                Data = Geometry.Parse("M 3,3 L 9,9 M 9,3 L 3,9"),
                Stroke = new SolidColorBrush(Color.FromArgb(0xEC, 0xF8, 0xFA, 0xFC)),
                StrokeThickness = 1.65,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Width = 12,
                Height = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            _circle = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = new SolidColorBrush(Color.FromArgb(0xD8, 0x1E, 0x29, 0x3B)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(0.85),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = _scale,
                Effect = new DropShadowEffect
                {
                    Color = Colors.Black,
                    Opacity = 0.28,
                    BlurRadius = 6,
                    ShadowDepth = 2,
                    Direction = 270
                },
                Child = _xMark
            };

            var button = new Grid
            {
                Width = InkCloseHitTester.CloseButtonSize,
                Height = InkCloseHitTester.CloseButtonSize,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Background = Brushes.Transparent,
                Children = { _circle }
            };
            Content = button;
            button.MouseEnter += (_, _) =>
            {
                _hovered = true;
                RefreshStyle();
                onHoverChanged(true);
            };
            button.MouseLeave += (_, _) =>
            {
                _hovered = false;
                RefreshStyle();
                onHoverChanged(false);
            };
            button.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                onDismissClick();
            };
        }

        public bool Capturable
        {
            get => _capturable;
            set => ApplyCaptureAffinity(value);
        }

        public void ApplyCaptureAffinity(bool capturable)
        {
            _capturable = capturable;
            if (_hwnd != nint.Zero)
                ScreenCaptureService.ApplyOverlayCaptureAffinity(_hwnd, capturable);
        }

        public void UpdateTooltip(string tooltip) => ToolTip = tooltip;

        public void ShowNonActivatingAtPhysical(int leftPx, int topPx, int sizePx, double dpiScale)
        {
            double buttonPx = InkCloseHitTester.CloseButtonSize * dpiScale;
            double inset = (sizePx - buttonPx) * 0.5;
            _buttonBounds = new OverlayRect(leftPx + inset, topPx + inset, buttonPx, buttonPx);
            var hwnd = new WindowInteropHelper(this).EnsureHandle();
            Volatile.Write(ref _hwnd, hwnd);
            if (!_hwndConfigured)
            {
                if (HwndSource.FromHwnd(hwnd) is { } src)
                    src.AddHook(WndProc);
                int ex = GetWindowLongW(hwnd, GWL_EXSTYLE);
                SetWindowLongW(hwnd, GWL_EXSTYLE, ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
                ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, _capturable);
                _hwndConfigured = true;
            }

            if (hwnd != nint.Zero)
            {
                SetWindowPos(
                    hwnd,
                    HWND_TOPMOST,
                    leftPx,
                    topPx,
                    sizePx,
                    sizePx,
                    SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            }
            else
            {
                double safeScale = double.IsFinite(dpiScale) && dpiScale > 0.0 ? dpiScale : 1.0;
                Left = Math.Round(leftPx / safeScale);
                Top = Math.Round(topPx / safeScale);
            }

            if (!IsVisible)
            {
                Opacity = 0.0;
                Show();
                ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, _capturable);
                if (hwnd != nint.Zero)
                {
                    SetWindowPos(
                        hwnd,
                        HWND_TOPMOST,
                        leftPx,
                        topPx,
                        sizePx,
                        sizePx,
                        SWP_NOACTIVATE | SWP_NOOWNERZORDER);
                }
                BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(140))));
            }
            else if (Opacity < 0.99)
            {
                BeginAnimation(OpacityProperty, null);
                Opacity = 1.0;
            }
        }

        private void RefreshStyle()
        {
            _circle.Background = new SolidColorBrush(_hovered
                ? Color.FromArgb(0xF5, 0x0F, 0x17, 0x2A)
                : Color.FromArgb(0xD8, 0x1E, 0x29, 0x3B));
            _circle.BorderBrush = new SolidColorBrush(_hovered
                ? Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF));
            _xMark.Stroke = new SolidColorBrush(_hovered
                ? Colors.White
                : Color.FromArgb(0xE0, 0xE2, 0xE8, 0xF0));
            _scale.ScaleX = _hovered ? 1.08 : 1.0;
            _scale.ScaleY = _hovered ? 1.08 : 1.0;
        }

        private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
        {
            // The shadow needs transparent padding, but it must not intercept application clicks.
            if (msg == WM_NCHITTEST)
            {
                var point = new OverlayPoint(unchecked((short)(long)lParam), unchecked((short)((long)lParam >> 16)));
                if (!_buttonBounds.Contains(point))
                {
                    handled = true;
                    return new nint(-1); // HTTRANSPARENT
                }
            }
            if (msg == WM_MOUSEACTIVATE)
            {
                handled = true;
                return MA_NOACTIVATE;
            }
            return nint.Zero;
        }
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private static readonly nint MA_NOACTIVATE = new(3);
    private static readonly nint HWND_TOPMOST = new(-1);
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOOWNERZORDER = 0x0200;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetWindowLongW(nint hwnd, int index);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int SetWindowLongW(nint hwnd, int index, int value);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetWindowPos(nint hwnd, nint hwndInsertAfter, int x, int y, int cx, int cy, uint flags);
}
