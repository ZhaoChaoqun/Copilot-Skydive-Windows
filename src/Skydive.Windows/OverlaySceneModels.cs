using System.Globalization;
using System.Windows.Media;
using Skydive.Core;

namespace Skydive.Windows;

public sealed record CanvasDescriptor(
    string Id,
    string Title,
    double X,
    double Y,
    double Width,
    double Height,
    bool IsFocused = false,
    nint? DisplayHandle = null,
    double? PictureX = null,
    double? PictureY = null,
    double? PictureWidth = null,
    double? PictureHeight = null)
{
    public string FormatSummary()
    {
        double bx = ClampCoord(PictureX ?? X);
        double by = ClampCoord(PictureY ?? Y);
        double bw = ClampSize(PictureWidth ?? Width);
        double bh = ClampSize(PictureHeight ?? Height);
        int x1 = (int)Math.Round(bx);
        int y1 = (int)Math.Round(by);
        int x2 = (int)Math.Round(bx + bw);
        int y2 = (int)Math.Round(by + bh);
        int w = (int)Math.Round(bw);
        int h = (int)Math.Round(bh);
        string focusTag = IsFocused ? " [focused]" : string.Empty;
        return $"{Id}{focusTag}:\"{Title}\" ({x1},{y1},{x2},{y2}; {w}x{h})";
    }

    private static double ClampCoord(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, -100_000.0, 100_000.0) : 0.0;

    private static double ClampSize(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0.0, 100_000.0) : 0.0;
}

public sealed record CanvasOperationResult(
    string Operation,
    string? CanvasId,
    IReadOnlyList<CanvasDescriptor> Canvases,
    CanvasDescriptor? PreviousCanvas = null,
    CanvasDescriptor? UpdatedCanvas = null,
    bool ClosedAll = false);

/// <summary>
/// Shared overlay color parser extracted from <see cref="DesktopCanvasWindow"/> (PR #40 overlay modularity).
/// </summary>
public static class OverlayColorParser
{
    public static readonly Color DefaultAccentColor = Color.FromRgb(0x38, 0xBD, 0xF8);

    public static Color Parse(string? colorToken, Color? fallback = null)
    {
        Color defaultColor = fallback ?? DefaultAccentColor;
        if (string.IsNullOrWhiteSpace(colorToken))
            return defaultColor;

        string token = colorToken.Trim().ToLowerInvariant();
        switch (token)
        {
            case "red": return Color.FromRgb(0xEF, 0x44, 0x44);
            case "blue": return Color.FromRgb(0x3B, 0x82, 0xF6);
            case "sky": return DefaultAccentColor;
            case "green": return Color.FromRgb(0x22, 0xC5, 0x5E);
            case "yellow": return Color.FromRgb(0xFA, 0xCC, 0x15);
            case "orange": return Color.FromRgb(0xF9, 0x73, 0x16);
            case "amber": return Color.FromRgb(0xF5, 0x9E, 0x0B);
            case "purple": return Color.FromRgb(0xA8, 0x55, 0xF7);
            case "violet": return Color.FromRgb(0x8B, 0x5C, 0xF6);
            case "indigo": return Color.FromRgb(0x63, 0x66, 0xF1);
            case "pink":
            case "magenta": return Color.FromRgb(0xEC, 0x48, 0x99);
            case "cyan": return Color.FromRgb(0x06, 0xB6, 0xD4);
            case "teal":
            case "mint": return Color.FromRgb(0x14, 0xB8, 0xA6);
            case "lime": return Color.FromRgb(0x84, 0xCC, 0x16);
            case "white": return Colors.White;
            case "black": return Color.FromRgb(0x0F, 0x17, 0x2A);
            case "gray":
            case "grey": return Color.FromRgb(0x94, 0xA3, 0xB8);
            case "transparent":
            case "none": return Colors.Transparent;
        }

        if (token.StartsWith('#'))
        {
            string hex = token[1..];
            if (hex.Length == 3 &&
                TryHexNibble(hex[0], out byte r3) &&
                TryHexNibble(hex[1], out byte g3) &&
                TryHexNibble(hex[2], out byte b3))
            {
                return Color.FromRgb((byte)(r3 * 17), (byte)(g3 * 17), (byte)(b3 * 17));
            }
            if (hex.Length == 6 &&
                byte.TryParse(hex.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r6) &&
                byte.TryParse(hex.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g6) &&
                byte.TryParse(hex.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b6))
            {
                return Color.FromRgb(r6, g6, b6);
            }
            if (hex.Length == 8 &&
                byte.TryParse(hex.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte a8) &&
                byte.TryParse(hex.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r8) &&
                byte.TryParse(hex.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g8) &&
                byte.TryParse(hex.AsSpan(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b8))
            {
                return Color.FromArgb(a8, r8, g8, b8);
            }
        }

        if (token.StartsWith("rgb(", StringComparison.Ordinal) || token.StartsWith("rgba(", StringComparison.Ordinal))
        {
            int open = token.IndexOf('(');
            int close = token.IndexOf(')');
            if (open >= 0 && close > open)
            {
                string[] parts = token[(open + 1)..close].Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length is 3 or 4 &&
                    byte.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte r) &&
                    byte.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte g) &&
                    byte.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte b))
                {
                    byte a = 255;
                    if (parts.Length == 4 && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double af) && double.IsFinite(af))
                        a = af <= 1.0 ? (byte)Math.Clamp(Math.Round(af * 255.0), 0, 255) : (byte)Math.Clamp(Math.Round(af), 0, 255);
                    return Color.FromArgb(a, r, g, b);
                }
            }
        }

        try
        {
            if (ColorConverter.ConvertFromString(colorToken.Trim()) is Color parsed)
                return parsed;
        }
        catch
        {
            // Fall through to default luminous sky blue.
        }

        return defaultColor;
    }

    private static bool TryHexNibble(char ch, out byte value)
    {
        if (ch is >= '0' and <= '9') { value = (byte)(ch - '0'); return true; }
        if (ch is >= 'a' and <= 'f') { value = (byte)(ch - 'a' + 10); return true; }
        if (ch is >= 'A' and <= 'F') { value = (byte)(ch - 'A' + 10); return true; }
        value = 0;
        return false;
    }
}

internal sealed record HighlightSceneItem(
    string Id,
    double X1,
    double Y1,
    double X2,
    double Y2,
    string? Label,
    string? Color);

internal sealed record CardSceneItem(
    string Id,
    string Title,
    string Body,
    string? Badge);

internal sealed record LabelSceneItem(
    string Id,
    double X,
    double Y,
    string Text,
    string? Color,
    string? Style,
    double? Size,
    bool Emphasized,
    string? Background,
    string? CanvasId,
    bool IsInkText = false,
    bool BackgroundEnabled = true,
    int? AttachedAppPid = null,
    double PictureX = 0,
    double PictureY = 0,
    double PictureWidth = 1280,
    double PictureHeight = 720,
    double PictureFontSize = 17,
    double DesktopLeft = 0,
    double DesktopTop = 0,
    double DesktopWidth = 1280,
    double DesktopHeight = 720,
    nint? DisplayHandle = null,
    bool IsStreaming = false)
{
    public InkCloseLabelDescriptor ToCloseDescriptor()
    {
        double font = Size is > 0 && double.IsFinite(Size.Value) ? Math.Clamp(Size.Value, 8.0, 120.0) : 17.0;
        return new InkCloseLabelDescriptor(
            Id: Id,
            Text: Text,
            AnchorX: X,
            AnchorY: Y,
            FontSize: font,
            BackgroundEnabled: BackgroundEnabled,
            AnchorTopLeft: true,
            DisplayHandle: DisplayHandle);
    }
}

internal sealed record PlatterSceneItem(
    string Id,
    double X1,
    double Y1,
    double X2,
    double Y2,
    string? Tint,
    double CornerRadius,
    string? CanvasId,
    nint? DisplayHandle = null);

internal sealed record CanvasSceneItem(
    string Id,
    string Title,
    double X,
    double Y,
    double Width,
    double Height,
    bool IsFocused = false,
    nint? DisplayHandle = null,
    double? PictureX = null,
    double? PictureY = null,
    double? PictureWidth = null,
    double? PictureHeight = null);

internal sealed class ShapeSceneItem(
    string id,
    string kind,
    List<(double X, double Y)> points,
    double? radius,
    double? startAngle,
    double? endAngle,
    string? color,
    string? fill,
    double strokeWidth,
    string? group,
    string? canvasId,
    nint? displayHandle = null)
{
    public string Id { get; } = id;
    public string Kind { get; } = kind;
    public List<(double X, double Y)> Points { get; } = points;
    public double? Radius { get; set; } = radius;
    public double? StartAngle { get; } = startAngle;
    public double? EndAngle { get; } = endAngle;
    public string? Color { get; } = color;
    public string? Fill { get; } = fill;
    public double StrokeWidth { get; } = strokeWidth;
    public string? Group { get; set; } = group;
    public string? CanvasId { get; } = canvasId;
    public nint? DisplayHandle { get; } = displayHandle;

    public bool IsPenStroke => IsPenKind(Kind);

    public static bool IsPenKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            return false;
        string k = kind.Trim().ToLowerInvariant();
        return k is "pen" or "pen2" or "pen3" or "pen4" or "pen5" or "pen6" or "pen7" or "freehand" or "stroke";
    }

    public OverlayRect ComputeScreenBounds()
    {
        if (Points.Count == 0)
            return new OverlayRect(0, 0, 0, 0);

        if ((Kind is "circle" or "ellipse" or "oval" or "arc") && Radius is > 0)
        {
            double r = Radius.Value;
            double cx = Points[0].X;
            double cy = Points[0].Y;
            return new OverlayRect(cx - r, cy - r, r * 2.0, r * 2.0);
        }

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var p in Points)
        {
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }

        double pad = Math.Max(4.0, StrokeWidth * 0.5);
        return new OverlayRect(
            minX - pad,
            minY - pad,
            Math.Max(pad * 2.0, maxX - minX + pad * 2.0),
            Math.Max(pad * 2.0, maxY - minY + pad * 2.0));
    }

    public InkCloseShapeDescriptor ToCloseDescriptor() =>
        new(Id, Group, ComputeScreenBounds(), DisplayHandle);

    public ShapeSceneItem Clone() => CloneWithId(Id);

    public ShapeSceneItem CloneWithId(string newId) => new(
        newId,
        Kind,
        new List<(double X, double Y)>(Points),
        Radius,
        StartAngle,
        EndAngle,
        Color,
        Fill,
        StrokeWidth,
        Group,
        CanvasId,
        DisplayHandle);
}
