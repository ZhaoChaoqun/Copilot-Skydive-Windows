using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Permanently click-through, non-activating companion floating panel rendering immediate <c>&lt;200ms</c>
/// live voice partial transcript, transcribing indicator (<c>"转写中…"</c>), and turn acknowledgement
/// feedback anchored cleanly beneath <see cref="HudWindow"/> without altering orb panel geometry
/// (aligned 1:1 with macOS PR #50 <c>TranscriptFeedbackFloatingPanel</c> + <c>TranscriptFeedbackPillRootView</c>).
/// </summary>
public sealed class TranscriptFeedbackWindow : Window, IDisposable
{
    public const double PillMaxWidthDip = 320.0;
    public const double PillHeightDip = 30.0;
    public const double PanelPadXDip = 16.0;
    public const double PanelPadYDip = 10.0;
    public const double GapBelowHudDip = 6.0;

    public static Size FixedPanelSizeDip => new(PillMaxWidthDip + PanelPadXDip * 2.0, PillHeightDip + PanelPadYDip * 2.0);

    private static readonly FontFamily UiFontFamily = new("Segoe UI, Microsoft YaHei UI, Segoe UI Emoji");
    private static readonly SolidColorBrush AccentCyanBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x06, 0xB6, 0xD4)));
    private static readonly SolidColorBrush AccentBlueBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)));
    private static readonly SolidColorBrush PillBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF)));
    private static readonly SolidColorBrush PillBorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xD8, 0xE2, 0xE8, 0xF0)));
    private static readonly SolidColorBrush PillTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A)));

    private readonly Border _pillBorder;
    private readonly Ellipse _statusDot;
    private readonly TextBlock _textBlock;
    private nint _hwnd;
    private bool _hwndConfigured;
    private bool _capturable = ScreenCaptureService.DefaultOverlayCapturable;
    private bool _disposed;

    public TranscriptFeedbackWindow()
    {
        ShowActivated = false;
        ShowInTaskbar = false;
        Focusable = false;
        IsHitTestVisible = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = UiFontFamily;

        var size = FixedPanelSizeDip;
        Width = size.Width;
        Height = size.Height;

        _statusDot = new Ellipse
        {
            Width = 7.0,
            Height = 7.0,
            Fill = AccentCyanBrush,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        _textBlock = new TextBlock
        {
            FontFamily = UiFontFamily,
            FontSize = 12.0,
            FontWeight = FontWeights.Medium,
            Foreground = PillTextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            MaxWidth = PillMaxWidthDip - 36.0,
            VerticalAlignment = VerticalAlignment.Center
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(_statusDot);
        row.Children.Add(_textBlock);

        _pillBorder = new Border
        {
            Height = PillHeightDip,
            MaxWidth = PillMaxWidthDip,
            CornerRadius = new CornerRadius(15.0),
            Padding = new Thickness(12, 0, 12, 0),
            Background = PillBgBrush,
            BorderBrush = PillBorderBrush,
            BorderThickness = new Thickness(1.0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Effect = new DropShadowEffect
            {
                Color = Color.FromRgb(0x0F, 0x17, 0x2A),
                Opacity = 0.18,
                BlurRadius = 14,
                ShadowDepth = 3,
                Direction = 270
            },
            Child = row
        };

        var root = new Grid
        {
            Background = Brushes.Transparent,
            IsHitTestVisible = false,
            Margin = new Thickness(PanelPadXDip, PanelPadYDip, PanelPadXDip, PanelPadYDip)
        };
        root.Children.Add(_pillBorder);
        Content = root;
    }

    public bool Capturable
    {
        get => _capturable;
        set => ApplyCaptureAffinity(value);
    }

    internal string DisplayedTextForTesting => _textBlock.Text;

    internal nint EnsureHandleForTesting()
    {
        nint handle = nint.Zero;
        RunOnUi(() =>
        {
            EnsureWindowConfiguredOnUi();
            handle = new WindowInteropHelper(this).Handle;
        });
        return handle;
    }

    /// <summary>
    /// Pure visibility gate enforcing strict macOS PR #50 rules: visible ONLY when <see cref="HudWindow"/>
    /// is shown in <see cref="SkydiveHudMode.ListeningOrb"/> or <see cref="SkydiveHudMode.WorkingOrb"/>,
    /// the leaf <see cref="TranscriptHudSnapshot"/> is visible, and no error card is displayed
    /// (NEVER visible on <see cref="SkydiveHudMode.IdleCapsule"/> or <see cref="SkydiveHudMode.Composing"/>).
    /// </summary>
    public static bool ShouldShow(
        bool isHudVisible,
        SkydiveHudMode hudMode,
        TranscriptHudSnapshot feedback,
        bool hasErrorCard) =>
        isHudVisible &&
        feedback.IsVisible &&
        hudMode is SkydiveHudMode.ListeningOrb or SkydiveHudMode.WorkingOrb &&
        !hasErrorCard;

    /// <summary>
    /// Computes the fixed-size DIP screen rect for the companion transcript feedback pill centered beneath
    /// <paramref name="hudFrameDip"/> without resizing <see cref="HudWindow"/> (aligned with macOS PR #50).
    /// </summary>
    public static Rect ComputeFrameDip(Rect hudFrameDip, Rect? workAreaDip)
    {
        Size size = FixedPanelSizeDip;
        double originX = Math.Round(hudFrameDip.Left + hudFrameDip.Width * 0.5 - size.Width * 0.5);
        double originY = Math.Round(hudFrameDip.Bottom + GapBelowHudDip - PanelPadYDip);

        if (workAreaDip is { IsEmpty: false } work)
        {
            double minX = work.Left - PanelPadXDip + 8.0;
            double maxX = work.Right - size.Width + PanelPadXDip - 8.0;
            if (minX <= maxX)
                originX = Math.Clamp(originX, minX, maxX);

            double maxY = work.Bottom - size.Height + PanelPadYDip - 8.0;
            if (originY > maxY)
                originY = Math.Max(work.Top - PanelPadYDip + 8.0, maxY);
        }

        return new Rect(originX, originY, size.Width, size.Height);
    }

    public void ApplyCaptureAffinity(bool capturable)
    {
        _capturable = capturable;
        RunOnUi(() =>
        {
            if (_disposed)
                return;
            nint hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != nint.Zero)
                ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, capturable);
        });
    }

    public void SyncState(
        bool isHudVisible,
        SkydiveHudMode hudMode,
        TranscriptHudSnapshot feedback,
        bool hasErrorCard,
        Rect hudFrameDip,
        Rect? workAreaDip)
    {
        RunOnUi(() =>
        {
            if (_disposed)
                return;

            if (!ShouldShow(isHudVisible, hudMode, feedback, hasErrorCard))
            {
                if (IsVisible)
                    Hide();
                return;
            }

            _textBlock.Text = feedback.Text;
            _statusDot.Fill = feedback.Phase switch
            {
                TranscriptHudPhase.ListeningPartial => AccentCyanBrush,
                TranscriptHudPhase.Transcribing => AccentBlueBrush,
                TranscriptHudPhase.Acknowledged => AccentBlueBrush,
                _ => AccentCyanBrush
            };

            Rect target = ComputeFrameDip(hudFrameDip, workAreaDip);
            if (Math.Abs(Left - target.Left) > 0.5) Left = target.Left;
            if (Math.Abs(Top - target.Top) > 0.5) Top = target.Top;

            EnsureWindowConfiguredOnUi();
            if (!IsVisible)
            {
                Show();
                nint hwnd = Volatile.Read(ref _hwnd);
                if (hwnd != nint.Zero)
                    ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, _capturable);
            }
        });
    }

    private void EnsureWindowConfiguredOnUi()
    {
        nint hwnd = new WindowInteropHelper(this).EnsureHandle();
        Volatile.Write(ref _hwnd, hwnd);
        if (!_hwndConfigured)
        {
            if (HwndSource.FromHwnd(hwnd) is { } src)
                src.AddHook(WndProc);

            int style = GetWindowLongW(hwnd, GWL_EXSTYLE);
            SetWindowLongW(hwnd, GWL_EXSTYLE, style | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW);
            ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, _capturable);
            _hwndConfigured = true;
        }
    }

    private void RunOnUi(Action action)
    {
        if (_disposed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        if (Dispatcher.CheckAccess())
            action();
        else
            Dispatcher.Invoke(action);
    }

    protected override void OnClosed(EventArgs e)
    {
        _disposed = true;
        Volatile.Write(ref _hwnd, nint.Zero);
        base.OnClosed(e);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Volatile.Write(ref _hwnd, nint.Zero);

        void CloseSafe()
        {
            try { Close(); } catch { }
        }

        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        if (Dispatcher.CheckAccess())
            CloseSafe();
        else
            try { Dispatcher.Invoke(CloseSafe); } catch { }
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    private static nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_MOUSEACTIVATE)
        {
            handled = true;
            return MA_NOACTIVATE;
        }
        if (msg == WM_NCHITTEST)
        {
            handled = true;
            return HTTRANSPARENT;
        }
        return nint.Zero;
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_NCHITTEST = 0x0084;
    private static readonly nint MA_NOACTIVATE = new(3);
    private static readonly nint HTTRANSPARENT = new(-1);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetWindowLongW(nint hwnd, int index);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int SetWindowLongW(nint hwnd, int index, int value);
}
