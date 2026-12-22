using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Skydive.Core;

namespace Skydive.Windows;

internal sealed class HighlightWindow : Window
{
    public HighlightWindow()
    {
        ShowActivated = false;
        ShowInTaskbar = false;
        Focusable = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Opacity = 0;
        Content = new Border
        {
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Child = new Border
            {
                BorderBrush = Brushes.DodgerBlue,
                BorderThickness = new Thickness(3),
                CornerRadius = new CornerRadius(4)
            }
        };
    }

    public void ShowAt(PixelRect bounds)
    {
        const int exStyle = -20, noActivate = 0x08000000, transparent = 0x20, toolWindow = 0x80;
        const uint swpNoActivate = 0x10, swpFrameChanged = 0x20;
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        var style = GetWindowLongW(hwnd, exStyle);
        if (style == 0 && Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (SetWindowLongW(hwnd, exStyle, style | noActivate | transparent | toolWindow) == 0 &&
            Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        Show();
        // UIA reports physical desktop pixels. Do not feed them to WPF's DIP properties.
        if (!SetWindowPos(hwnd, -1, bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                swpNoActivate | swpFrameChanged))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        Opacity = 1;
    }

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int SetWindowLongW(nint hwnd, int index, int value);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
