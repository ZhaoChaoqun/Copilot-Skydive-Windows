namespace Skydive.Core;

public readonly record struct DesktopPixel(int X, int Y);

public readonly record struct ScreenshotMap(
    int ImageWidth, int ImageHeight,
    int DesktopLeft, int DesktopTop, int DesktopWidth, int DesktopHeight)
{
    public bool TryMap(double x, double y, out DesktopPixel pixel)
    {
        pixel = default;
        if (!TryMapAxis(x, ImageWidth, DesktopLeft, DesktopWidth, out int px) ||
            !TryMapAxis(y, ImageHeight, DesktopTop, DesktopHeight, out int py))
            return false;

        pixel = new DesktopPixel(px, py);
        return true;
    }

    private static bool TryMapAxis(double value, int imageSize, int origin, int desktopSize, out int pixel)
    {
        pixel = default;
        if (imageSize <= 0 || desktopSize <= 0 || (long)origin + desktopSize - 1 > int.MaxValue ||
            !double.IsFinite(value) || value < 0 || value >= imageSize)
            return false;

        // Select the containing physical pixel before translating by the signed desktop origin.
        double offset = Math.Floor(value * desktopSize / imageSize);
        if (offset >= desktopSize)
            return false;

        pixel = origin + (int)offset;
        return true;
    }
}
