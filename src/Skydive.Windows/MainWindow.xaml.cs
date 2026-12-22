using System.Globalization;
using System.Windows;
using Skydive.Core;

namespace Skydive.Windows;

public partial class MainWindow : Window
{
    private static readonly ScreenshotMap Sample = new(960, 720, -1920, -240, 1920, 1080);

    public MainWindow()
    {
        InitializeComponent();
        FrameInfo.Text =
            $"截图 {Sample.ImageWidth} × {Sample.ImageHeight} → 桌面区域 {Sample.DesktopWidth} × {Sample.DesktopHeight}\n" +
            $"左上角 ({Sample.DesktopLeft}, {Sample.DesktopTop})，横向 {(double)Sample.DesktopWidth / Sample.ImageWidth:0.##} 倍，纵向 {(double)Sample.DesktopHeight / Sample.ImageHeight:0.##} 倍";
        XInput.TextChanged += (_, _) => UpdateResult();
        YInput.TextChanged += (_, _) => UpdateResult();
        UpdateResult();
    }

    private void UpdateResult()
    {
        if (!double.TryParse(XInput.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ||
            !double.TryParse(YInput.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double y) ||
            !double.IsFinite(x) || !double.IsFinite(y))
        {
            Result.Text = "请输入有限数字，小数点请用英文句点。";
            return;
        }

        Result.Text = Sample.TryMap(x, y, out var pixel)
            ? $"({pixel.X}, {pixel.Y})"
            : $"超出截图范围：0 ≤ X < {Sample.ImageWidth}，0 ≤ Y < {Sample.ImageHeight}。";
    }
}
