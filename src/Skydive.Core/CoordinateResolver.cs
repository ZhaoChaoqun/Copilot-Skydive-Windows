namespace Skydive.Core;

public readonly record struct ResolvedPoint(
    double ImageX,
    double ImageY,
    double FullImageX,
    double FullImageY,
    DesktopPixel DesktopPixel);

public readonly record struct ResolvedRect(
    PixelRect ImageRect,
    PixelRect FullImageRect,
    PixelRect DesktopRect);

public sealed class CoordinateResolver
{
    public static CoordinateResolver Default { get; } = new();

    public bool TryResolvePoint(double x, double y, CapturedFrame frame, out ResolvedPoint resolved) =>
        TryResolvePoint(x, y, frame, normalized: false, out resolved);

    public bool TryResolvePoint(double x, double y, CapturedFrame frame, bool normalized, out ResolvedPoint resolved)
    {
        resolved = default;
        if (!ValidateFrameGeometry(frame) || !double.IsFinite(x) || !double.IsFinite(y))
            return false;

        double ix = x;
        double iy = y;
        if (normalized)
        {
            if (x < 0 || y < 0 || x > 1 || y > 1)
                return false;
            ix = x * frame.ImageWidth;
            iy = y * frame.ImageHeight;
        }

        if (!double.IsFinite(ix) || !double.IsFinite(iy) ||
            ix < 0 || ix >= frame.ImageWidth ||
            iy < 0 || iy >= frame.ImageHeight)
        {
            return false;
        }

        double fx;
        double fy;
        ScreenshotMap map;
        if (frame.IsZoomed)
        {
            if (!TryGetValidZoomRoi(frame, out var roi))
                return false;

            fx = roi.Left + (ix * roi.Width / frame.ImageWidth);
            fy = roi.Top + (iy * roi.Height / frame.ImageHeight);
            if (!double.IsFinite(fx) || !double.IsFinite(fy) ||
                fx < roi.Left || fx >= roi.Right ||
                fy < roi.Top || fy >= roi.Bottom)
            {
                return false;
            }

            map = CreateFullScreenshotMap(frame);
        }
        else
        {
            fx = ix;
            fy = iy;
            map = frame.ToScreenshotMap();
        }

        if (!map.TryMap(fx, fy, out var desktopPixel))
            return false;

        resolved = new ResolvedPoint(ix, iy, fx, fy, desktopPixel);
        return true;
    }

    public ResolvedPoint ResolvePoint(double x, double y, CapturedFrame frame, bool normalized = false)
    {
        if (!TryResolvePoint(x, y, frame, normalized, out var resolved))
        {
            string dims = frame is null ? "null" : $"{frame.ImageWidth}x{frame.ImageHeight}";
            throw new AssistantException($"Point ({x}, {y}) is out of bounds or invalid for frame {dims}.");
        }
        return resolved;
    }

    public ResolvedPoint ResolveMove(MoveAction move, CapturedFrame frame, (double X, double Y)? currentAnchor = null)
    {
        ArgumentNullException.ThrowIfNull(move);
        if (!ValidateFrameGeometry(frame))
            throw new AssistantException("Captured frame has invalid geometry.");
        if (!double.IsFinite(move.X) || !double.IsFinite(move.Y))
            throw new AssistantException("Move coordinates must be finite numbers.");
        if (move.Speed is { } speed && (!double.IsFinite(speed) || speed < 1.0))
            throw new AssistantException("Move speed must be a finite number >= 1.");

        double ix;
        double iy;
        if (move.RelativeX || move.RelativeY)
        {
            if (currentAnchor is not { } anchor)
                throw new AssistantException("Relative move requires an existing anchor on the current frame.");
            if (!double.IsFinite(anchor.X) || !double.IsFinite(anchor.Y))
                throw new AssistantException("Current frame anchor is invalid.");

            ix = move.RelativeX ? anchor.X + move.X : move.X;
            iy = move.RelativeY ? anchor.Y + move.Y : move.Y;
        }
        else if (move.Normalized)
        {
            if (move.X < 0 || move.Y < 0 || move.X > 1 || move.Y > 1)
                throw new AssistantException("Normalized move coordinates must be in [0, 1].");

            ix = move.X * frame.ImageWidth;
            iy = move.Y * frame.ImageHeight;
        }
        else
        {
            ix = move.X;
            iy = move.Y;
        }

        if (!TryResolvePoint(ix, iy, frame, normalized: false, out var resolved))
            throw new AssistantException($"Move target ({ix}, {iy}) is outside the {frame.ImageWidth}x{frame.ImageHeight} frame bounds.");

        return resolved;
    }

    public ResolvedRect ResolveRect(double x1, double y1, double x2, double y2, CapturedFrame frame)
    {
        if (!ValidateFrameGeometry(frame))
            throw new AssistantException("Captured frame has invalid geometry.");
        if (!double.IsFinite(x1) || !double.IsFinite(y1) || !double.IsFinite(x2) || !double.IsFinite(y2))
            throw new AssistantException("Rectangle coordinates must be finite numbers.");

        bool isNormalized =
            x1 >= 0 && y1 >= 0 && x2 <= 1 && y2 <= 1 && x1 < x2 && y1 < y2 &&
            ((x1 > 0 && x1 < 1) || (y1 > 0 && y1 < 1) || (x2 > 0 && x2 < 1) || (y2 > 0 && y2 < 1));

        double ix1 = isNormalized ? x1 * frame.ImageWidth : x1;
        double iy1 = isNormalized ? y1 * frame.ImageHeight : y1;
        double ix2 = isNormalized ? x2 * frame.ImageWidth : x2;
        double iy2 = isNormalized ? y2 * frame.ImageHeight : y2;

        if (ix1 < 0 || iy1 < 0 || ix2 <= ix1 || iy2 <= iy1 ||
            ix2 > frame.ImageWidth || iy2 > frame.ImageHeight)
        {
            throw new AssistantException($"Rectangle ({x1}, {y1}, {x2}, {y2}) is outside the {frame.ImageWidth}x{frame.ImageHeight} frame bounds.");
        }

        if (!PixelRect.TryEnclose(ix1, iy1, ix2, iy2, out var imageRect) ||
            !new PixelRect(0, 0, frame.ImageWidth, frame.ImageHeight).Contains(imageRect))
        {
            throw new AssistantException("Unable to enclose rectangle within frame pixel bounds.");
        }

        PixelRect fullImageRect;
        ScreenshotMap map;
        if (frame.IsZoomed)
        {
            if (!TryGetValidZoomRoi(frame, out var roi))
                throw new AssistantException("Zoomed frame is missing a valid ZoomRegionInFullImage.");

            double fx1 = roi.Left + (ix1 * roi.Width / frame.ImageWidth);
            double fy1 = roi.Top + (iy1 * roi.Height / frame.ImageHeight);
            double fx2 = ix2 == frame.ImageWidth ? roi.Right : roi.Left + (ix2 * roi.Width / frame.ImageWidth);
            double fy2 = iy2 == frame.ImageHeight ? roi.Bottom : roi.Top + (iy2 * roi.Height / frame.ImageHeight);

            if (!PixelRect.TryEnclose(fx1, fy1, fx2, fy2, out fullImageRect) ||
                !new PixelRect(0, 0, frame.EffectiveFullWidth, frame.EffectiveFullHeight).Contains(fullImageRect))
            {
                throw new AssistantException("Resolved zoom rectangle falls outside the full unzoomed frame.");
            }

            map = CreateFullScreenshotMap(frame);
        }
        else
        {
            fullImageRect = imageRect;
            map = frame.ToScreenshotMap();
        }

        if (!map.TryMapRegion(fullImageRect, out var desktopRect))
            throw new AssistantException("Unable to map rectangle to physical desktop coordinates.");

        return new ResolvedRect(imageRect, fullImageRect, desktopRect);
    }

    public PixelRect ResolveZoomRoi(ZoomAction zoom, CapturedFrame currentFrame)
    {
        ArgumentNullException.ThrowIfNull(zoom);
        return ResolveRect(zoom.X1, zoom.Y1, zoom.X2, zoom.Y2, currentFrame).FullImageRect;
    }

    private static bool ValidateFrameGeometry(CapturedFrame? frame) =>
        frame is not null &&
        frame.ImageWidth > 0 &&
        frame.ImageHeight > 0 &&
        frame.EffectiveFullWidth > 0 &&
        frame.EffectiveFullHeight > 0 &&
        frame.DesktopBounds.IsValid;

    private static bool TryGetValidZoomRoi(CapturedFrame frame, out PixelRect roi)
    {
        roi = default;
        if (frame.ZoomRegionInFullImage is not { } candidate || !candidate.IsValid)
            return false;

        var fullBounds = new PixelRect(0, 0, frame.EffectiveFullWidth, frame.EffectiveFullHeight);
        if (!fullBounds.Contains(candidate))
            return false;

        roi = candidate;
        return true;
    }

    private static ScreenshotMap CreateFullScreenshotMap(CapturedFrame frame) =>
        new(
            frame.EffectiveFullWidth,
            frame.EffectiveFullHeight,
            frame.DesktopBounds.Left,
            frame.DesktopBounds.Top,
            frame.DesktopBounds.Width,
            frame.DesktopBounds.Height);
}
