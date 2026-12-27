using System.Text.Json;

namespace Skydive.Core;

/// <summary>
/// Platform-neutral 2D point in screen or canvas coordinates used by overlay hit-testing and click-effect math.
/// </summary>
public readonly record struct OverlayPoint(double X, double Y)
{
    public bool IsFinite => double.IsFinite(X) && double.IsFinite(Y);
}

/// <summary>
/// Platform-neutral axis-aligned rectangle used by overlay hit-testing and click-effect geometry
/// (aligned with macOS PR #40 `OverlayModels.swift` &amp; PR #43 `AuroraClickEffectView.swift`).
/// </summary>
public readonly record struct OverlayRect(double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;
    public double MidX => Left + Width * 0.5;
    public double MidY => Top + Height * 0.5;

    public bool IsFinite =>
        double.IsFinite(Left) && double.IsFinite(Top) &&
        double.IsFinite(Width) && double.IsFinite(Height);

    public bool IsValid => IsFinite && Width > 0.0 && Height > 0.0;

    public OverlayRect Standardized()
    {
        if (!IsFinite)
            return new OverlayRect(0, 0, 0, 0);

        double x = Width >= 0 ? Left : Left + Width;
        double y = Height >= 0 ? Top : Top + Height;
        return new OverlayRect(x, y, Math.Abs(Width), Math.Abs(Height));
    }

    public bool Contains(OverlayPoint pt)
    {
        if (!IsValid || !pt.IsFinite)
            return false;
        return pt.X >= Left && pt.X <= Right && pt.Y >= Top && pt.Y <= Bottom;
    }

    public OverlayRect InsetBy(double dx, double dy)
    {
        var std = Standardized();
        return new OverlayRect(std.Left + dx, std.Top + dy, std.Width - dx * 2.0, std.Height - dy * 2.0);
    }

    public OverlayRect? Intersect(OverlayRect other)
    {
        var a = Standardized();
        var b = other.Standardized();
        if (!a.IsValid || !b.IsValid)
            return null;

        double left = Math.Max(a.Left, b.Left);
        double top = Math.Max(a.Top, b.Top);
        double right = Math.Min(a.Right, b.Right);
        double bottom = Math.Min(a.Bottom, b.Bottom);
        if (right <= left || bottom <= top)
            return null;

        return new OverlayRect(left, top, right - left, bottom - top);
    }

    public OverlayRect Union(OverlayRect other)
    {
        var a = Standardized();
        var b = other.Standardized();
        if (!a.IsValid) return b;
        if (!b.IsValid) return a;

        double left = Math.Min(a.Left, b.Left);
        double top = Math.Min(a.Top, b.Top);
        double right = Math.Max(a.Right, b.Right);
        double bottom = Math.Max(a.Bottom, b.Bottom);
        return new OverlayRect(left, top, right - left, bottom - top);
    }

    public static OverlayRect FromPixelRect(PixelRect rect) =>
        new(rect.Left, rect.Top, rect.Width, rect.Height);
}

// MARK: - PR #43 Click Effect Style, Persistence & Ripple State

public enum ClickEffectStyle
{
    Aurora,
    Spark,
    Classic,
    Off
}

public static class ClickEffectStyleExtensions
{
    public const string UserSettingsKey = "CopilotSkydive.ClickEffectStyle";

    public static readonly IReadOnlyList<ClickEffectStyle> AllStyles =
    [
        ClickEffectStyle.Aurora,
        ClickEffectStyle.Spark,
        ClickEffectStyle.Classic,
        ClickEffectStyle.Off
    ];

    public static string GetMenuTitle(this ClickEffectStyle style) => style switch
    {
        ClickEffectStyle.Aurora => "极光冲击波（Aurora）",
        ClickEffectStyle.Spark => "星火冲击波（Spark）",
        ClickEffectStyle.Classic => "简约涟漪（Classic）",
        ClickEffectStyle.Off => "关闭",
        _ => "极光冲击波（Aurora）"
    };

    public static double GetDefaultDurationSeconds(this ClickEffectStyle style) => style switch
    {
        ClickEffectStyle.Aurora or ClickEffectStyle.Spark => 1.05,
        ClickEffectStyle.Classic => 0.85,
        ClickEffectStyle.Off => 0.0,
        _ => 1.05
    };

    public static string ToStorageValue(this ClickEffectStyle style) => style switch
    {
        ClickEffectStyle.Aurora => "aurora",
        ClickEffectStyle.Spark => "spark",
        ClickEffectStyle.Classic => "classic",
        ClickEffectStyle.Off => "off",
        _ => "aurora"
    };

    public static ClickEffectStyle ParseOrDefault(string? raw, ClickEffectStyle fallback = ClickEffectStyle.Aurora) =>
        TryParse(raw, out var parsed) ? parsed : fallback;

    public static bool TryParse(string? raw, out ClickEffectStyle style)
    {
        if (!string.IsNullOrWhiteSpace(raw))
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "aurora":
                    style = ClickEffectStyle.Aurora;
                    return true;
                case "spark":
                    style = ClickEffectStyle.Spark;
                    return true;
                case "classic":
                    style = ClickEffectStyle.Classic;
                    return true;
                case "off" or "none" or "0" or "false":
                    style = ClickEffectStyle.Off;
                    return true;
            }
        }

        style = ClickEffectStyle.Aurora;
        return false;
    }
}

/// <summary>
/// Persists user click-effect style preferences in a small local JSON settings file
/// (aligned with macOS PR #43 `ClickEffectStyle.loadSaved/save` UserDefaults persistence),
/// honoring an explicit <c>SKYDIVE_CLICK_EFFECT_STYLE</c> environment override when present.
/// </summary>
public static class ClickEffectPreferencesStore
{
    public static string DefaultSettingsFilePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CopilotSkydive",
            "settings.json");

    public static ClickEffectStyle LoadSaved(
        string? settingsFilePath = null,
        Func<string, string?>? envReader = null)
    {
        var envOverride = SkydiveEnvConfig.ResolveClickEffectStyle(envReader);
        if (envOverride.HasValue)
            return envOverride.Value;

        string path = string.IsNullOrWhiteSpace(settingsFilePath) ? DefaultSettingsFilePath : settingsFilePath;
        try
        {
            if (!File.Exists(path))
                return ClickEffectStyle.Aurora;

            string json = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(ClickEffectStyleExtensions.UserSettingsKey, out var prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                return ClickEffectStyleExtensions.ParseOrDefault(prop.GetString(), ClickEffectStyle.Aurora);
            }
        }
        catch
        {
            // Fall through safely to default Aurora style on corrupt/unreadable settings file.
        }

        return ClickEffectStyle.Aurora;
    }

    public static void Save(ClickEffectStyle style, string? settingsFilePath = null)
    {
        string path = string.IsNullOrWhiteSpace(settingsFilePath) ? DefaultSettingsFilePath : settingsFilePath;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (File.Exists(path))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in doc.RootElement.EnumerateObject())
                            values[prop.Name] = prop.Value.Clone();
                    }
                }
                catch
                {
                    // Replace corrupt settings file cleanly.
                }
            }

            using var styleDoc = JsonDocument.Parse(JsonSerializer.Serialize(style.ToStorageValue()));
            values[ClickEffectStyleExtensions.UserSettingsKey] = styleDoc.RootElement.Clone();

            string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(values, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Best-effort preference persistence; never fail UI actions if disk is read-only.
        }
    }
}

/// <summary>
/// Immutable click-effect ripple event (aligned 1:1 with macOS PR #43 `ClickRipple`).
/// Coordinates are stored in global physical desktop pixels.
/// </summary>
public sealed record ClickRipple(
    Guid Id,
    double ScreenX,
    double ScreenY,
    PixelRect? TargetWindowRect,
    bool IsDarkBackdrop,
    ClickEffectStyle Style,
    DateTimeOffset CreatedAtUtc,
    double DurationSeconds)
{
    public static ClickRipple Create(
        double screenX,
        double screenY,
        PixelRect? targetWindowRect = null,
        bool isDarkBackdrop = false,
        ClickEffectStyle style = ClickEffectStyle.Aurora,
        DateTimeOffset? createdAtUtc = null,
        double? durationSeconds = null)
    {
        double resolvedDuration = durationSeconds is { } explicitDuration && double.IsFinite(explicitDuration)
            ? Math.Max(0.0, explicitDuration)
            : style.GetDefaultDurationSeconds();

        return new ClickRipple(
            Id: Guid.NewGuid(),
            ScreenX: double.IsFinite(screenX) ? screenX : 0.0,
            ScreenY: double.IsFinite(screenY) ? screenY : 0.0,
            TargetWindowRect: targetWindowRect is { IsValid: true } validRect ? validRect : null,
            IsDarkBackdrop: isDarkBackdrop,
            Style: style,
            CreatedAtUtc: createdAtUtc ?? DateTimeOffset.UtcNow,
            DurationSeconds: resolvedDuration);
    }
}

/// <summary>
/// Pure, single-broadcast ring-capped store for active click ripples (aligned with macOS PR #43 review fixes):
/// - Caps active concurrent ripples at <see cref="MaxConcurrentRipples"/> (4), evicting oldest in a single broadcast.
/// - Always increments <see cref="ClickPulseCount"/> even when style is <see cref="ClickEffectStyle.Off"/>.
/// - Guards <see cref="TryRemove"/> against redundant broadcasts when a ripple was already evicted or cleared.
/// </summary>
public sealed class ClickEffectRippleStore
{
    public const int MaxConcurrentRipples = 4;

    private readonly object _gate = new();
    private List<ClickRipple> _ripples = [];
    private ClickEffectStyle _style;
    private ulong _clickPulseCount;

    public ClickEffectRippleStore(ClickEffectStyle initialStyle = ClickEffectStyle.Aurora)
    {
        _style = initialStyle;
    }

    public event Action<IReadOnlyList<ClickRipple>>? RipplesChanged;

    public ClickEffectStyle Style
    {
        get { lock (_gate) return _style; }
        set { lock (_gate) _style = value; }
    }

    public ulong ClickPulseCount
    {
        get { lock (_gate) return _clickPulseCount; }
    }

    public IReadOnlyList<ClickRipple> Snapshot
    {
        get { lock (_gate) return _ripples.ToArray(); }
    }

    public int Count
    {
        get { lock (_gate) return _ripples.Count; }
    }

    public ClickRipple? Trigger(
        double screenX,
        double screenY,
        PixelRect? targetWindowRect = null,
        bool isDarkBackdrop = false,
        ClickEffectStyle? overrideStyle = null,
        DateTimeOffset? createdAtUtc = null,
        double? durationSeconds = null)
    {
        ClickRipple ripple;
        IReadOnlyList<ClickRipple> snapshot;

        lock (_gate)
        {
            unchecked { _clickPulseCount++; }
            ClickEffectStyle effective = overrideStyle ?? _style;
            if (effective == ClickEffectStyle.Off)
                return null;

            ripple = ClickRipple.Create(
                screenX,
                screenY,
                targetWindowRect,
                isDarkBackdrop,
                effective,
                createdAtUtc,
                durationSeconds);

            var updated = new List<ClickRipple>(Math.Min(_ripples.Count + 1, MaxConcurrentRipples));
            int skip = Math.Max(0, _ripples.Count - MaxConcurrentRipples + 1);
            for (int i = skip; i < _ripples.Count; i++)
                updated.Add(_ripples[i]);
            updated.Add(ripple);

            _ripples = updated;
            snapshot = updated.ToArray();
        }

        RipplesChanged?.Invoke(snapshot);
        return ripple;
    }

    public bool TryRemove(Guid rippleId)
    {
        IReadOnlyList<ClickRipple>? snapshot = null;
        lock (_gate)
        {
            int idx = _ripples.FindIndex(r => r.Id == rippleId);
            if (idx < 0)
                return false;

            var updated = new List<ClickRipple>(_ripples.Count - 1);
            for (int i = 0; i < _ripples.Count; i++)
            {
                if (i != idx)
                    updated.Add(_ripples[i]);
            }
            _ripples = updated;
            snapshot = updated.ToArray();
        }

        RipplesChanged?.Invoke(snapshot);
        return true;
    }

    public int PruneExpired(DateTimeOffset nowUtc, double graceSeconds = 0.0)
    {
        IReadOnlyList<ClickRipple>? snapshot = null;
        int removed = 0;
        double safeGrace = double.IsFinite(graceSeconds) ? Math.Max(0.0, graceSeconds) : 0.0;

        lock (_gate)
        {
            if (_ripples.Count == 0)
                return 0;

            var kept = new List<ClickRipple>(_ripples.Count);
            foreach (var r in _ripples)
            {
                double elapsed = (nowUtc - r.CreatedAtUtc).TotalSeconds;
                if (elapsed >= r.DurationSeconds + safeGrace)
                    removed++;
                else
                    kept.Add(r);
            }

            if (removed == 0)
                return 0;

            _ripples = kept;
            snapshot = kept.ToArray();
        }

        RipplesChanged?.Invoke(snapshot);
        return removed;
    }

    public void Clear()
    {
        bool hadAny;
        lock (_gate)
        {
            hadAny = _ripples.Count > 0;
            if (!hadAny)
                return;
            _ripples = [];
        }

        RipplesChanged?.Invoke(Array.Empty<ClickRipple>());
    }
}

// MARK: - PR #40 InkTracking Per-Group Hover Close Models & Hit-Tester (Pure & Unit-Testable)

public enum InkCloseTargetKind
{
    ShapeGroup,
    Label
}

public sealed record InkCloseTarget(
    InkCloseTargetKind Kind,
    string Key,
    IReadOnlyList<string> CanonicalIds,
    OverlayRect Bounds,
    FloatingLabelSource? LabelSource = null)
{
    public string Tooltip => Kind == InkCloseTargetKind.Label ? "关闭此标签" : "擦除此图形";
}

public sealed record InkCloseShapeDescriptor(
    string Id,
    string? Group,
    OverlayRect ScreenBounds,
    nint? DisplayHandle = null);

public sealed record InkCloseLabelDescriptor(
    string Id,
    string Text,
    double AnchorX,
    double AnchorY,
    double FontSize,
    bool BackgroundEnabled,
    bool AnchorTopLeft = true,
    nint? DisplayHandle = null,
    FloatingLabelSource Source = FloatingLabelSource.Drawing);

/// <summary>
/// Origin layer of a floating label, distinguishing vector `label` drawings from `ink text1` overlays
/// without relying on string ID prefixes (aligned 1:1 with macOS PR #109 `FloatingLabelSource`).
/// </summary>
public enum FloatingLabelSource
{
    Drawing,
    Ink
}

/// Composite semantic identity for shapes so unchanged primitives preserve view identity across re-syncs
/// and same-ID items on different canvases or displays never clobber each other (macOS PR #109).
public readonly record struct DrawnShapeSemanticKey(string ShapeId, string? CanvasId, nint? DisplayHandle)
{
    public static DrawnShapeSemanticKey Create(string? shapeId, string? canvasId, nint? displayHandle) =>
        new(
            NormalizeId(shapeId),
            NormalizeOptionalId(canvasId),
            displayHandle is { } d && d != 0 ? d : null);

    private static string NormalizeId(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim().ToLowerInvariant();

    private static string? NormalizeOptionalId(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : raw.Trim().ToLowerInvariant();
}

/// Composite semantic identity for floating labels keyed by `(Source, LabelId, CanvasId, DisplayHandle)`
/// so same-ID `.drawing` and `.ink` labels coexist without overwriting or colliding (macOS PR #109).
public readonly record struct FloatingLabelSemanticKey(
    FloatingLabelSource Source,
    string LabelId,
    string? CanvasId,
    nint? DisplayHandle)
{
    public static FloatingLabelSemanticKey Create(
        FloatingLabelSource source,
        string? labelId,
        string? canvasId,
        nint? displayHandle) =>
        new(
            source,
            string.IsNullOrWhiteSpace(labelId) ? string.Empty : labelId.Trim().ToLowerInvariant(),
            string.IsNullOrWhiteSpace(canvasId) ? null : canvasId.Trim().ToLowerInvariant(),
            displayHandle is { } d && d != 0 ? d : null);
}

/// Composite semantic identity for glass platters (macOS PR #109).
public readonly record struct GlassPlatterSemanticKey(string PlatterId, string? CanvasId, nint? DisplayHandle)
{
    public static GlassPlatterSemanticKey Create(string? platterId, string? canvasId, nint? displayHandle) =>
        new(
            string.IsNullOrWhiteSpace(platterId) ? string.Empty : platterId.Trim().ToLowerInvariant(),
            string.IsNullOrWhiteSpace(canvasId) ? null : canvasId.Trim().ToLowerInvariant(),
            displayHandle is { } d && d != 0 ? d : null);
}

/// Deterministic, idempotent overlay collection reconciler implementing macOS PR #109 capacity bounds
/// (`512` shapes / `48` labels / `16` platters) and canonical z-order deduplication.
public static class OverlayCollectionReconciler
{
    public const int MaxDrawnShapes = 512;
    public const int MaxFloatingLabels = 48;
    public const int MaxGlassPlatters = 16;

    /// Deduplicates <paramref name="desired"/> keeping each key's latest occurrence at its canonical z-order
    /// position, then bounds deterministically to the latest <paramref name="maxCount"/> suffix.
    public static IReadOnlyList<T> Reconcile<T, TKey>(
        IReadOnlyList<T> desired,
        Func<T, TKey> keySelector,
        int maxCount)
        where TKey : notnull
    {
        if (desired is null || desired.Count == 0 || maxCount <= 0)
            return Array.Empty<T>();

        var seen = new HashSet<TKey>();
        var dedupedReversed = new List<T>(Math.Min(desired.Count, maxCount));
        for (int i = desired.Count - 1; i >= 0; i--)
        {
            var item = desired[i];
            if (seen.Add(keySelector(item)))
            {
                dedupedReversed.Add(item);
                if (dedupedReversed.Count >= maxCount)
                    break;
            }
        }

        dedupedReversed.Reverse();
        return dedupedReversed;
    }
}

public enum InkPenGeometryKind
{
    Empty,
    Dot,
    Path
}

public readonly record struct InkPenGeometry(
    InkPenGeometryKind Kind,
    double CenterX,
    double CenterY,
    double Diameter,
    IReadOnlyList<(double X, double Y)> Points);

/// Classifies `.pen` stroke vertices into `Empty`, `Dot` (single-point or zero-span coincident vertices),
/// or `Path` (`>= 2` spatially distinct vertices), shared 1:1 by WPF rendering and screen-bounds hit-testing
/// (aligned 1:1 with macOS PR #109 `InkPathBuilder.resolvePenGeometry`).
public static class InkPenGeometryResolver
{
    public const double DotSpanThreshold = 0.5;
    public const double MinDotDiameter = 2.0;

    public static InkPenGeometry Resolve(
        IReadOnlyList<(double X, double Y)>? points,
        double lineWidth,
        double scaleFactor = 1.0)
    {
        if (points is null || points.Count == 0)
            return new InkPenGeometry(InkPenGeometryKind.Empty, 0, 0, 0, Array.Empty<(double, double)>());

        double scale = double.IsFinite(scaleFactor) && scaleFactor > 0.0 ? scaleFactor : 1.0;
        double safeWidth = double.IsFinite(lineWidth) && lineWidth > 0.0 ? lineWidth : MinDotDiameter;
        double threshold = DotSpanThreshold * scale;

        var first = points[0];
        bool hasSpan = false;
        for (int i = 1; i < points.Count; i++)
        {
            double dist = double.Hypot(points[i].X - first.X, points[i].Y - first.Y);
            if (double.IsFinite(dist) && dist >= threshold)
            {
                hasSpan = true;
                break;
            }
        }

        if (!hasSpan)
        {
            double diameter = Math.Max(MinDotDiameter * scale, safeWidth * scale);
            return new InkPenGeometry(InkPenGeometryKind.Dot, first.X, first.Y, diameter, points);
        }

        return new InkPenGeometry(InkPenGeometryKind.Path, first.X, first.Y, 0, points);
    }

    public static OverlayRect ComputeScreenBounds(
        IReadOnlyList<(double X, double Y)>? points,
        double lineWidth,
        double scaleFactor = 1.0)
    {
        double scale = double.IsFinite(scaleFactor) && scaleFactor > 0.0 ? scaleFactor : 1.0;
        var geom = Resolve(points, lineWidth, scale);
        switch (geom.Kind)
        {
            case InkPenGeometryKind.Empty:
                return new OverlayRect(0, 0, 0, 0);
            case InkPenGeometryKind.Dot:
            {
                double r = geom.Diameter * 0.5;
                return new OverlayRect(geom.CenterX - r, geom.CenterY - r, geom.Diameter, geom.Diameter);
            }
            default:
            {
                double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
                double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
                foreach (var p in geom.Points)
                {
                    if (p.X < minX) minX = p.X;
                    if (p.Y < minY) minY = p.Y;
                    if (p.X > maxX) maxX = p.X;
                    if (p.Y > maxY) maxY = p.Y;
                }
                double minSpan = MinDotDiameter * scale;
                return new OverlayRect(
                    minX,
                    minY,
                    Math.Max(minSpan, maxX - minX),
                    Math.Max(minSpan, maxY - minY));
            }
        }
    }
}

/// Unified resolved layout for a desktop or canvas floating label shared by WPF rendering, hover-close hit-testing,
/// and plain left-click dismissal so taskbar clamping and platter wrapping never drift (macOS PR #109).
public readonly record struct FloatingLabelResolvedLayout(
    double AnchorX,
    double AnchorY,
    double MaxTextWidth,
    double EstimatedWidth,
    double EstimatedHeight,
    OverlayRect EstimatedRect);

public static class FloatingLabelLayoutResolver
{
    public static (double Horizontal, double Vertical) PillPadding(bool backgroundEnabled, double fontSizeScaled, double scale) =>
        backgroundEnabled
            ? (Math.Clamp(fontSizeScaled * 0.65, 10.0 * scale, 24.0 * scale),
               Math.Clamp(fontSizeScaled * 0.30, 5.0 * scale, 12.0 * scale))
            : (4.0 * scale, 2.0 * scale);

    public static OverlayRect ResolveSafeRect(
        OverlayRect displayBounds,
        OverlayRect? workAreaBounds,
        bool clampToDesktopInsets)
    {
        if (!clampToDesktopInsets || workAreaBounds is not { IsValid: true } work)
            return displayBounds;

        double left = Math.Max(displayBounds.Left, work.Left);
        double top = Math.Max(displayBounds.Top, work.Top);
        double right = Math.Min(displayBounds.Right, work.Right);
        double bottom = Math.Min(displayBounds.Bottom, work.Bottom);
        if (right <= left || bottom <= top)
            return displayBounds;
        return new OverlayRect(left, top, right - left, bottom - top);
    }

    public static double ResolveMaxTextWidth(
        double clampedX,
        double probeY,
        bool anchorTopLeft,
        bool backgroundEnabled,
        double fontSizeScaled,
        OverlayRect safeRect,
        bool clampToDesktopInsets,
        IReadOnlyList<OverlayRect>? platterRects,
        double scale)
    {
        var (padH, _) = PillPadding(backgroundEnabled, fontSizeScaled, scale);
        OverlayRect? enclosingPlatter = null;
        if (platterRects is { Count: > 0 })
        {
            double tol = 4.0 * scale;
            var probe = new OverlayPoint(clampedX, probeY);
            for (int i = platterRects.Count - 1; i >= 0; i--)
            {
                if (platterRects[i].InsetBy(-tol, -tol).Contains(probe))
                {
                    enclosingPlatter = platterRects[i];
                    break;
                }
            }
        }

        double minW = 48.0 * scale;
        if (anchorTopLeft)
        {
            double rightMargin = (clampToDesktopInsets ? 18.0 : 12.0) * scale;
            double screenRightEdge = safeRect.Right - rightMargin;
            if (enclosingPlatter is { } platter)
            {
                double effectiveRight = Math.Min(platter.Right - 14.0 * scale, screenRightEdge);
                return Math.Max(minW, effectiveRight - clampedX - padH * 2.0);
            }
            return Math.Max(minW, screenRightEdge - clampedX - padH * 2.0);
        }

        if (enclosingPlatter is { } p)
        {
            double effectiveLeft = Math.Max(p.Left, safeRect.Left + 16.0 * scale);
            double effectiveRight = Math.Min(p.Right, safeRect.Right - 16.0 * scale);
            double halfSpan = Math.Min(clampedX - effectiveLeft, effectiveRight - clampedX);
            return Math.Max(minW, halfSpan * 2.0 - 20.0 * scale - padH * 2.0);
        }

        double half = Math.Min(clampedX - (safeRect.Left + 16.0 * scale), safeRect.Right - clampedX - 16.0 * scale);
        return Math.Max(minW, Math.Min(safeRect.Width - 32.0 * scale, half * 2.0) - padH * 2.0);
    }

    public static (double Width, double Height) EstimateBadgeSize(
        string? text,
        double fontSizeScaled,
        bool backgroundEnabled,
        double maxTextWidth,
        double scale)
    {
        var (padH, padV) = PillPadding(backgroundEnabled, fontSizeScaled, scale);
        double safeTextWidth = Math.Max(24.0 * scale, maxTextWidth);
        string raw = text ?? string.Empty;
        string[] logicalLines = raw.Split('\n');
        int totalWrappedLines = 0;
        double longestLineWidth = 0.0;
        foreach (string line in logicalLines)
        {
            double lineWidth = 0.0;
            foreach (char ch in line)
                lineWidth += ch <= 0x7F ? fontSizeScaled * 0.60 : fontSizeScaled;

            int wrapped = Math.Max(1, (int)Math.Ceiling(lineWidth / safeTextWidth));
            totalWrappedLines += wrapped;
            longestLineWidth = Math.Max(longestLineWidth, Math.Min(lineWidth, safeTextWidth));
        }
        totalWrappedLines = Math.Max(1, totalWrappedLines);

        double lineHeight = fontSizeScaled * 1.35;
        double maxBoxW = safeTextWidth + padH * 2.0;
        double minBoxW = Math.Min(maxBoxW, Math.Max(48.0 * scale, fontSizeScaled * 1.5 + padH * 2.0));
        double estW = Math.Min(maxBoxW, Math.Max(minBoxW, longestLineWidth + padH * 2.0));
        double estH = Math.Max(24.0 * scale, totalWrappedLines * lineHeight + padV * 2.0);
        return (estW, estH);
    }

    public static FloatingLabelResolvedLayout ResolveLayout(
        string? text,
        double rawX,
        double rawY,
        double fontSize,
        bool backgroundEnabled,
        bool anchorTopLeft,
        OverlayRect displayBounds,
        OverlayRect? workAreaBounds = null,
        bool clampToDesktopInsets = true,
        double topInset = 0.0,
        IReadOnlyList<OverlayRect>? platterRects = null,
        double scaleFactor = 1.0)
    {
        double scale = double.IsFinite(scaleFactor) && scaleFactor > 0.0 ? scaleFactor : 1.0;
        double fontPx = Math.Clamp(double.IsFinite(fontSize) ? fontSize : 17.0, 8.0, 120.0) * scale;
        var safeRect = ResolveSafeRect(displayBounds, workAreaBounds, clampToDesktopInsets);
        double safeRawX = double.IsFinite(rawX) ? rawX : safeRect.Left;
        double safeRawY = double.IsFinite(rawY) ? rawY : safeRect.Top;

        double clampedX;
        if (anchorTopLeft)
        {
            double leftMargin = (clampToDesktopInsets ? 12.0 : 8.0) * scale;
            double minX = safeRect.Left + leftMargin;
            double rightReserve = clampToDesktopInsets
                ? Math.Min(160.0 * scale, Math.Max(48.0 * scale, safeRect.Width - leftMargin * 2.0))
                : Math.Min(96.0 * scale, Math.Max(36.0 * scale, safeRect.Width - leftMargin * 2.0));
            double maxX = Math.Max(minX, safeRect.Right - rightReserve);
            clampedX = Math.Clamp(safeRawX, minX, maxX);
        }
        else
        {
            double edgeMargin = (clampToDesktopInsets ? 44.0 : 24.0) * scale;
            double minX = safeRect.Left + edgeMargin;
            double maxX = Math.Max(minX, safeRect.Right - edgeMargin);
            clampedX = Math.Clamp(safeRawX, minX, maxX);
        }

        double edgeV = (clampToDesktopInsets ? 12.0 : 8.0) * scale;
        double topInsetScaled = Math.Max(0.0, topInset) * scale;

        double ClampY(double badgeHeight)
        {
            if (anchorTopLeft)
            {
                double minY = Math.Max(displayBounds.Top + topInsetScaled, safeRect.Top + edgeV);
                double maxY = Math.Max(minY, safeRect.Bottom - edgeV - badgeHeight);
                return Math.Clamp(safeRawY, minY, maxY);
            }
            double halfH = badgeHeight * 0.5;
            double minYCenter = Math.Max(
                displayBounds.Top + topInsetScaled + 10.0 * scale,
                safeRect.Top + Math.Max((clampToDesktopInsets ? 20.0 : 12.0) * scale, halfH + edgeV));
            double maxYCenter = Math.Max(minYCenter, safeRect.Bottom - edgeV - halfH);
            return Math.Clamp(safeRawY, minYCenter, maxYCenter);
        }

        double probeY0 = Math.Clamp(safeRawY, safeRect.Top + edgeV, Math.Max(safeRect.Top + edgeV, safeRect.Bottom - edgeV));
        double maxW0 = ResolveMaxTextWidth(clampedX, probeY0, anchorTopLeft, backgroundEnabled, fontPx, safeRect, clampToDesktopInsets, platterRects, scale);
        var size0 = EstimateBadgeSize(text, fontPx, backgroundEnabled, maxW0, scale);
        double y1 = ClampY(size0.Height);

        double maxW1 = ResolveMaxTextWidth(clampedX, y1, anchorTopLeft, backgroundEnabled, fontPx, safeRect, clampToDesktopInsets, platterRects, scale);
        double finalMaxW;
        (double Width, double Height) finalSize;
        double finalY;
        double eps = 0.5 * scale;

        if (Math.Abs(maxW1 - maxW0) <= eps)
        {
            finalMaxW = maxW0;
            finalSize = size0;
            finalY = y1;
        }
        else
        {
            var size1 = EstimateBadgeSize(text, fontPx, backgroundEnabled, maxW1, scale);
            double y2 = ClampY(size1.Height);
            double maxW2 = ResolveMaxTextWidth(clampedX, y2, anchorTopLeft, backgroundEnabled, fontPx, safeRect, clampToDesktopInsets, platterRects, scale);
            if (Math.Abs(maxW2 - maxW1) <= eps)
            {
                finalMaxW = maxW2;
                finalSize = size1;
                finalY = y2;
            }
            else
            {
                double conservativeW = Math.Min(maxW1, maxW2);
                var conservativeSize = EstimateBadgeSize(text, fontPx, backgroundEnabled, conservativeW, scale);
                finalMaxW = conservativeW;
                finalSize = conservativeSize;
                finalY = ClampY(conservativeSize.Height);
            }
        }

        OverlayRect estimatedRect;
        if (anchorTopLeft)
        {
            double rectW = Math.Min(finalSize.Width, Math.Max(24.0 * scale, safeRect.Right - clampedX));
            double rectH = Math.Min(finalSize.Height, Math.Max(24.0 * scale, safeRect.Bottom - finalY));
            estimatedRect = new OverlayRect(clampedX, finalY, rectW, rectH);
        }
        else
        {
            double rectW = Math.Min(finalSize.Width, Math.Max(24.0 * scale, safeRect.Width));
            double rectH = Math.Min(finalSize.Height, Math.Max(24.0 * scale, safeRect.Height));
            double originX = Math.Clamp(clampedX - rectW * 0.5, safeRect.Left, Math.Max(safeRect.Left, safeRect.Right - rectW));
            double originY = Math.Clamp(finalY - rectH * 0.5, safeRect.Top, Math.Max(safeRect.Top, safeRect.Bottom - rectH));
            estimatedRect = new OverlayRect(originX, originY, rectW, rectH);
        }

        return new FloatingLabelResolvedLayout(clampedX, finalY, finalMaxW, finalSize.Width, finalSize.Height, estimatedRect);
    }
}

/// </summary>
public static class InkCloseHitTester
{
    public const double CloseButtonSize = 24.0;
    public const double HoverSlop = 16.0;

    public static string ClusterKey(string id, string? group)
    {
        if (!string.IsNullOrWhiteSpace(group))
            return $"group:{group.Trim().ToLowerInvariant()}";
        if (!string.IsNullOrWhiteSpace(id))
            return $"id:{id.Trim().ToLowerInvariant()}";
        return "id:";
    }

    public static string ClusterKey(InkCloseShapeDescriptor shape) =>
        ClusterKey(shape.Id, shape.Group);

    public static OverlayRect EstimatedLabelBounds(
        InkCloseLabelDescriptor label,
        OverlayRect displayBounds,
        double scaleFactor = 1.0,
        OverlayRect? workAreaBounds = null,
        IReadOnlyList<OverlayRect>? platterBounds = null)
    {
        var layout = FloatingLabelLayoutResolver.ResolveLayout(
            text: label.Text,
            rawX: label.AnchorX,
            rawY: label.AnchorY,
            fontSize: label.FontSize,
            backgroundEnabled: label.BackgroundEnabled,
            anchorTopLeft: label.AnchorTopLeft,
            displayBounds: displayBounds,
            workAreaBounds: workAreaBounds,
            clampToDesktopInsets: true,
            topInset: 0.0,
            platterRects: platterBounds,
            scaleFactor: scaleFactor);
        return layout.EstimatedRect;
    }

    public static OverlayPoint CloseButtonCenter(
        OverlayRect bounds,
        OverlayRect displayBounds,
        double scaleFactor = 1.0,
        OverlayRect? workAreaBounds = null)
    {
        double scale = double.IsFinite(scaleFactor) && scaleFactor > 0.0 ? scaleFactor : 1.0;
        var safeBounds = FloatingLabelLayoutResolver.ResolveSafeRect(displayBounds, workAreaBounds, clampToDesktopInsets: true);
        double sz = CloseButtonSize * scale;
        double half = sz * 0.5;
        double rawX = bounds.Right + 6.0 * scale;
        double rawY = bounds.Top - 6.0 * scale;
        double minX = safeBounds.Left + half + 6.0 * scale;
        double maxX = Math.Max(minX, safeBounds.Right - half - 6.0 * scale);
        double minY = safeBounds.Top + half + 30.0 * scale;
        double maxY = Math.Max(minY, safeBounds.Bottom - half - 6.0 * scale);
        return new OverlayPoint(
            Math.Clamp(rawX, minX, maxX),
            Math.Clamp(rawY, minY, maxY));
    }

    public static InkCloseTarget? HitTest(
        OverlayPoint cursorPoint,
        IReadOnlyList<InkCloseShapeDescriptor> shapes,
        IReadOnlyList<InkCloseLabelDescriptor> labels,
        OverlayRect displayBounds,
        double scaleFactor = 1.0,
        OverlayRect? workAreaBounds = null,
        IReadOnlyList<OverlayRect>? platterBounds = null)
    {
        if (!cursorPoint.IsFinite || !displayBounds.IsValid)
            return null;

        double scale = double.IsFinite(scaleFactor) && scaleFactor > 0.0 ? scaleFactor : 1.0;
        double slop = HoverSlop * scale;
        double closeSize = CloseButtonSize * scale;

        // 1. Prefer top-most floating labels (reverse z-order)
        for (int i = labels.Count - 1; i >= 0; i--)
        {
            var label = labels[i];
            var bounds = EstimatedLabelBounds(label, displayBounds, scale, workAreaBounds, platterBounds);
            var closeCenter = CloseButtonCenter(bounds, displayBounds, scale, workAreaBounds);
            var closeRect = new OverlayRect(
                closeCenter.X - closeSize * 0.75,
                closeCenter.Y - closeSize * 0.75,
                closeSize * 1.5,
                closeSize * 1.5);

            if (bounds.InsetBy(-slop, -slop).Contains(cursorPoint) || closeRect.Contains(cursorPoint))
            {
                return new InkCloseTarget(
                    InkCloseTargetKind.Label,
                    $"label:{label.Source.ToString().ToLowerInvariant()}:{label.Id.Trim().ToLowerInvariant()}",
                    [label.Id],
                    bounds,
                    label.Source);
            }
        }

        // 2. Cluster shapes by group / shapeID (preserving z-order, most recent group wins)
        var order = new List<string>(shapes.Count);
        var groupedIds = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var groupedBounds = new Dictionary<string, OverlayRect>(StringComparer.Ordinal);

        foreach (var shape in shapes)
        {
            if (!shape.ScreenBounds.IsFinite)
                continue;

            string key = ClusterKey(shape);
            var stdBounds = shape.ScreenBounds.Standardized();
            if (!groupedIds.TryGetValue(key, out var list))
            {
                order.Add(key);
                groupedIds[key] = [shape.Id];
                groupedBounds[key] = stdBounds;
            }
            else
            {
                list.Add(shape.Id);
                groupedBounds[key] = groupedBounds[key].Union(stdBounds);
            }
        }

        for (int i = order.Count - 1; i >= 0; i--)
        {
            string key = order[i];
            var ids = groupedIds[key];
            var bounds = groupedBounds[key];
            var closeCenter = CloseButtonCenter(bounds, displayBounds, scale, workAreaBounds);
            var closeRect = new OverlayRect(
                closeCenter.X - closeSize * 0.75,
                closeCenter.Y - closeSize * 0.75,
                closeSize * 1.5,
                closeSize * 1.5);

            if (bounds.InsetBy(-slop, -slop).Contains(cursorPoint) || closeRect.Contains(cursorPoint))
            {
                return new InkCloseTarget(
                    InkCloseTargetKind.ShapeGroup,
                    key,
                    ids.ToArray(),
                    bounds);
            }
        }

        return null;
    }
}
