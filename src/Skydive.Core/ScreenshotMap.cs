namespace Skydive.Core;

public readonly record struct DesktopPixel(int X, int Y);

public readonly record struct PixelRect(int Left, int Top, int Width, int Height)
{
    public long Right => (long)Left + Width;
    public long Bottom => (long)Top + Height;
    public bool IsValid => Width > 0 && Height > 0 && Right - 1 <= int.MaxValue && Bottom - 1 <= int.MaxValue;

    public bool Contains(PixelRect other) =>
        IsValid && other.IsValid && other.Left >= Left && other.Top >= Top &&
        other.Right <= Right && other.Bottom <= Bottom;

    public static bool TryEnclose(double left, double top, double right, double bottom, out PixelRect rect)
    {
        rect = default;
        if (!(left < right && top < bottom) || left < int.MinValue || top < int.MinValue ||
            right > (long)int.MaxValue + 1 || bottom > (long)int.MaxValue + 1)
            return false;

        double x = Math.Floor(left), y = Math.Floor(top);
        double width = Math.Ceiling(right) - x, height = Math.Ceiling(bottom) - y;
        if (width > int.MaxValue || height > int.MaxValue)
            return false;

        rect = new PixelRect((int)x, (int)y, (int)width, (int)height);
        return true;
    }
}

public readonly record struct ScreenshotMap(
    int ImageWidth, int ImageHeight,
    int DesktopLeft, int DesktopTop, int DesktopWidth, int DesktopHeight)
{
    public bool TryMapRegion(PixelRect image, out PixelRect desktop)
    {
        desktop = default;
        if (!new PixelRect(0, 0, ImageWidth, ImageHeight).Contains(image) ||
            !TryMap(image.Left, image.Top, out var first))
            return false;

        // Right and bottom are exclusive edges, not points in the source image.
        long right = DesktopLeft + (image.Right * DesktopWidth + ImageWidth - 1) / ImageWidth;
        long bottom = DesktopTop + (image.Bottom * DesktopHeight + ImageHeight - 1) / ImageHeight;
        return PixelRect.TryEnclose(first.X, first.Y, right, bottom, out desktop);
    }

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
