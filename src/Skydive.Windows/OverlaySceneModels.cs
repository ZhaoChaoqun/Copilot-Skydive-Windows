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
    bool ClosedAll = false,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>
/// Shared overlay color parser extracted from <see cref="DesktopCanvasWindow"/> (PR #40 overlay modularity).
/// </summary>
public static class OverlayColorParser
{
    public static readonly Color DefaultAccentColor = Color.FromRgb(0x38, 0xBD, 0xF8);

    internal static Color? ResolveFillColor(string kind, string? token, Color stroke)
    {
        var fill = token?.Trim().ToLowerInvariant();
        if (fill is "none" or "transparent" or "off")
            return null;
        if (fill is "true" or "solid" or "auto" || (kind == "fill" && string.IsNullOrEmpty(fill)))
            return Color.FromArgb(0x55, stroke.R, stroke.G, stroke.B);
        if (string.IsNullOrEmpty(fill))
            return null;
        var color = Parse(token, stroke);
        if (color.A == 0)
            return null;
        return color.A == 255 && kind == "fill" ? Color.FromArgb(0x66, color.R, color.G, color.B) : color;
    }

    public static Color Parse(string? colorToken, Color? fallback = null)
    {
        Color defaultColor = fallback ?? DefaultAccentColor;
        if (string.IsNullOrWhiteSpace(colorToken))
            return defaultColor;

        // PR #93: Delegate all 148 CSS3 named colors, calibrated Skydive theme swatches, Chinese aliases,
        // hyphen/underscore spellings, clear/transparent, and #RGB/#RRGGBB/#RRGGBBAA hex to SkydiveNamedColors.
        if (SkydiveNamedColors.Resolve(colorToken) is { } resolved)
            return Color.FromArgb(resolved.Alpha, resolved.Red, resolved.Green, resolved.Blue);

        string token = colorToken.Trim().ToLowerInvariant();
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

        return defaultColor;
    }
}

internal sealed record HighlightSceneItem(
    string Id,
    double X1,
    double Y1,
    double X2,
    double Y2,
    string? Label,
    string? Color,
    nint DisplayHandle,
    int? OwnerPid);

internal sealed record CardSceneItem(
    string Id,
    string Title,
    string Body,
    string? Badge,
    nint DisplayHandle,
    int? OwnerPid);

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
    bool IsStreaming = false,
    string? PersistentName = null,
    bool HasAutoContrast = false,
    Guid? InkId = null,
    bool TrackFace = false)
{
    public FloatingLabelSource Source => IsInkText ? FloatingLabelSource.Ink : FloatingLabelSource.Drawing;

    public FloatingLabelSemanticKey SemanticKey =>
        FloatingLabelSemanticKey.Create(Source, Id, CanvasId, DisplayHandle, AttachedAppPid);

    public FaceAnchorKey? FaceAnchorKey =>
        TrackFace && CanvasId is null && DisplayHandle is { } dh && dh != 0
            ? Skydive.Core.FaceAnchorKey.Create(
                dh,
                AttachedAppPid,
                IsInkText ? FaceAnchorTargetKind.InkText : FaceAnchorTargetKind.DrawingLabel,
                Id)
            : null;

    public InkCloseLabelDescriptor ToCloseDescriptor(double offsetX = 0.0, double offsetY = 0.0)
    {
        double baseSize = Style?.Trim().ToLowerInvariant() switch
        {
            "largetitle" => 34.0,
            "title" or "title1" => 28.0,
            "title2" => 22.0,
            "title3" => 20.0,
            "headline" => 17.0,
            "subheadline" => 15.0,
            "callout" => 16.0,
            "footnote" => 13.0,
            "caption" or "caption1" => 12.0,
            "caption2" => 11.0,
            _ => 17.0
        };
        double font = Size is > 0 && double.IsFinite(Size.Value) ? Math.Clamp(Size.Value, 8.0, 120.0) : baseSize;
        double dx = double.IsFinite(offsetX) ? offsetX : 0.0;
        double dy = double.IsFinite(offsetY) ? offsetY : 0.0;
        return new InkCloseLabelDescriptor(
            Id: Id,
            Text: Text,
            AnchorX: X + dx,
            AnchorY: Y + dy,
            FontSize: font,
            BackgroundEnabled: BackgroundEnabled,
            AnchorTopLeft: true,
            DisplayHandle: DisplayHandle,
            Source: Source,
            OwnerPid: AttachedAppPid,
            Instance: this);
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
    nint? DisplayHandle = null,
    int? OwnerPid = null)
{
    public GlassPlatterSemanticKey SemanticKey =>
        GlassPlatterSemanticKey.Create(Id, CanvasId, DisplayHandle, OwnerPid);

    public OverlayRect ScreenBounds =>
        new OverlayRect(X1, Y1, Math.Max(0, X2 - X1), Math.Max(0, Y2 - Y1)).Standardized();

    public bool Replaces(PlatterSceneItem previous)
    {
        if (CanvasId is not null || previous.CanvasId is not null || DisplayHandle != previous.DisplayHandle)
            return false;

        // PR #141 strict desktop PID isolation: App B must never take over or delete App A's platter,
        // and unknown (null) OwnerPid never acts as a wildcard over an owned platter.
        if (previous.OwnerPid != OwnerPid)
            return false;
        var old = previous.ScreenBounds;
        var current = ScreenBounds;
        if (SemanticKey == previous.SemanticKey)
            return old != current;
        if (old.Intersect(current) is not { } overlap)
            return false;

        double intersection = overlap.Width * overlap.Height;
        double oldArea = old.Width * old.Height;
        double newArea = current.Width * current.Height;
        return intersection >= 0.30 * (oldArea + newArea - intersection) ||
               intersection >= 0.85 * Math.Min(oldArea, newArea);
    }

    public InkClosePlatterDescriptor ToCloseDescriptor() =>
        new(Id, ScreenBounds, DisplayHandle, OwnerPid, this);
}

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
    double? PictureHeight = null,
    OverlayRect? DisplayDesktopBounds = null,
    double? DisplayPictureWidth = null,
    double? DisplayPictureHeight = null);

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
    nint? displayHandle = null,
    int? ownerPid = null,
    InkStrokeRecord? sourceInkStroke = null,
    bool trackFace = false)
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
    public int? OwnerPid { get; } = ownerPid;
    public InkStrokeRecord? SourceInkStroke { get; set; } = sourceInkStroke;
    public bool TrackFace { get; } = trackFace && canvasId is null;
    public Guid? InkStrokeInstanceId => SourceInkStroke?.InstanceId;
    public long Revision { get; private set; } = 1;
    private InkCloseShapeDescriptor? _closeDescriptor;
    private double _closeScale;
    private double _closeOffsetX;
    private double _closeOffsetY;

    public FaceAnchorKey? FaceAnchorKey =>
        TrackFace && CanvasId is null && DisplayHandle is { } dh && dh != 0
            ? Skydive.Core.FaceAnchorKey.Create(
                dh,
                OwnerPid,
                IsPenStroke ? FaceAnchorTargetKind.InkStroke : FaceAnchorTargetKind.DrawingShape,
                Id)
            : null;

    public void MarkMutated()
    {
        Revision++;
        _closeDescriptor = null;
    }

    public DrawnShapeSemanticKey SemanticKey =>
        DrawnShapeSemanticKey.Create(Id, CanvasId, DisplayHandle, OwnerPid);

    public bool IsPenStroke => IsPenKind(Kind);

    public static bool IsPenKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            return false;
        string k = kind.Trim().ToLowerInvariant();
        return k is "pen" or "pen2" or "pen3" or "pen4" or "pen5" or "pen6" or "pen7" or "freehand" or "stroke";
    }

    public OverlayRect ComputeScreenBounds(double dpiScale = 1.0)
    {
        if (Points.Count == 0)
            return new OverlayRect(0, 0, 0, 0);

        if (IsPenStroke)
            return InkPenGeometryResolver.ComputeScreenBounds(Points, StrokeWidth, dpiScale);

        bool ellipse = Kind is "circle" or "ellipse" or "oval";
        if (Kind == "arc" || (ellipse && (Radius is > 0 || Points.Count == 1)))
        {
            var (cx, cy) = Points[0];
            double r = Radius is > 0 ? Radius.Value :
                Points.Count >= 2 ? Math.Max(6 * dpiScale, double.Hypot(Points[1].X - cx, Points[1].Y - cy)) :
                (ellipse ? 24 : 40) * dpiScale;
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

        if (ellipse)
            return new OverlayRect(minX, minY, Math.Max(4 * dpiScale, maxX - minX), Math.Max(4 * dpiScale, maxY - minY));
        if (Kind is "rect" or "box" or "rectangle" or "fill")
            return new OverlayRect(minX, minY, maxX - minX, maxY - minY);

        double pad = Math.Max(4.0, StrokeWidth * 0.5);
        return new OverlayRect(
            minX - pad,
            minY - pad,
            Math.Max(pad * 2.0, maxX - minX + pad * 2.0),
            Math.Max(pad * 2.0, maxY - minY + pad * 2.0));
    }

    public InkCloseShapeDescriptor ToCloseDescriptor(double dpiScale = 1.0, double offsetX = 0.0, double offsetY = 0.0)
    {
        double scale = double.IsFinite(dpiScale) && dpiScale > 0.0 ? dpiScale : 1.0;
        double dx = double.IsFinite(offsetX) ? offsetX : 0.0;
        double dy = double.IsFinite(offsetY) ? offsetY : 0.0;
        if (_closeDescriptor is { } cached &&
            cached.Group == Group &&
            _closeScale == scale &&
            _closeOffsetX == dx &&
            _closeOffsetY == dy)
        {
            return cached;
        }

        var rawBounds = ComputeScreenBounds(scale);
        var bounds = dx == 0.0 && dy == 0.0
            ? rawBounds
            : new OverlayRect(rawBounds.Left + dx, rawBounds.Top + dy, rawBounds.Width, rawBounds.Height);
        InkCloseGeometry geometry = Kind switch
        {
            "circle" or "ellipse" or "oval" => bounds.Width == bounds.Height ? InkCloseGeometry.Circle : InkCloseGeometry.Ellipse,
            "arc" when Math.Abs((EndAngle ?? 180) - (StartAngle ?? 0)) >= 359.99 => InkCloseGeometry.Circle,
            "arc" => InkCloseGeometry.Arc,
            "fill" when Points.Count >= 3 => InkCloseGeometry.Path,
            "rect" or "box" or "rectangle" or "fill" => InkCloseGeometry.Rectangle,
            _ => InkCloseGeometry.Path
        };
        var fillColor = OverlayColorParser.ResolveFillColor(Kind, Fill, OverlayColorParser.Parse(Color));
        bool filled = geometry == InkCloseGeometry.Path
            ? Points.Count >= 3 && (Kind == "fill" ? fillColor is not { A: 0 } :
                (Kind is "polygon" or "polyline" && fillColor is { A: > 0 }))
            : fillColor is { A: > 0 };
        OverlayPoint[]? path = null;
        if (geometry == InkCloseGeometry.Path)
        {
            bool close = (filled || Kind == "polygon") && Points.Count >= 3 && Points[0] != Points[^1];
            path = new OverlayPoint[Points.Count + (close ? 1 : 0)];
            for (int i = 0; i < Points.Count; i++)
                path[i] = new(Points[i].X + dx, Points[i].Y + dy);
            if (close)
                path[^1] = path[0];
        }
        _closeScale = scale;
        _closeOffsetX = dx;
        _closeOffsetY = dy;
        return _closeDescriptor = new InkCloseShapeDescriptor(Id, Group, bounds, DisplayHandle,
            IsPenStroke, path, Math.Clamp(StrokeWidth, 1, 48) * scale, geometry, filled, OwnerPid, Instance: this)
        {
            StartAngle = StartAngle ?? 0.0,
            EndAngle = EndAngle ?? 180.0
        };
    }

    public ShapeSceneItem Clone() => new(
        Id,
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
        DisplayHandle,
        OwnerPid,
        SourceInkStroke,
        TrackFace);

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
        DisplayHandle,
        OwnerPid,
        sourceInkStroke: null,
        trackFace: TrackFace);
}
