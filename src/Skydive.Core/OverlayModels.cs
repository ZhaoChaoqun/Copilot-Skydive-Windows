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
    OverlayRect Bounds)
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
    nint? DisplayHandle = null);

/// <summary>
/// Pure per-group hover-close (`×`) hit-tester for desktop shapes, grouped strokes, and floating labels
/// (aligned 1:1 with macOS PR #40 `InkCloseHitTester`).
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
        double scaleFactor = 1.0)
    {
        double scale = double.IsFinite(scaleFactor) && scaleFactor > 0.0 ? scaleFactor : 1.0;
        double fontPx = Math.Clamp(label.FontSize, 8.0, 120.0) * scale;
        double padH = label.BackgroundEnabled ? Math.Clamp(fontPx * 0.65, 10.0 * scale, 24.0 * scale) : 4.0 * scale;
        double padV = label.BackgroundEnabled ? Math.Clamp(fontPx * 0.30, 5.0 * scale, 12.0 * scale) : 2.0 * scale;

        double anchorX = Math.Clamp(label.AnchorX, displayBounds.Left, displayBounds.Right);
        double anchorY = Math.Clamp(label.AnchorY, displayBounds.Top, displayBounds.Bottom);

        double maxBoxWidth;
        if (label.AnchorTopLeft)
        {
            double availableRight = Math.Max(24.0 * scale, displayBounds.Right - anchorX);
            maxBoxWidth = Math.Min(availableRight, Math.Max(80.0 * scale, displayBounds.Width - 36.0 * scale));
        }
        else
        {
            double localX = anchorX - displayBounds.Left;
            double halfSpan = Math.Min(localX - 16.0 * scale, displayBounds.Width - localX - 16.0 * scale);
            maxBoxWidth = Math.Min(displayBounds.Width, Math.Max(120.0 * scale, Math.Min(displayBounds.Width - 32.0 * scale, halfSpan * 2.0)));
        }

        double maxTextWidth = Math.Max(24.0 * scale, maxBoxWidth - padH * 2.0);
        string text = label.Text ?? string.Empty;
        string[] logicalLines = text.Split('\n');
        int totalWrappedLines = 0;
        double longestLineWidth = 0.0;
        foreach (string line in logicalLines)
        {
            double lineWidth = 0.0;
            foreach (char ch in line)
                lineWidth += ch <= 0x7F ? fontPx * 0.60 : fontPx;

            int wrapped = Math.Max(1, (int)Math.Ceiling(lineWidth / maxTextWidth));
            totalWrappedLines += wrapped;
            longestLineWidth = Math.Max(longestLineWidth, Math.Min(lineWidth, maxTextWidth));
        }
        totalWrappedLines = Math.Max(1, totalWrappedLines);

        double minBoxWidth = Math.Min(maxBoxWidth, Math.Max(48.0 * scale, fontPx * 1.5 + padH * 2.0));
        double estW = Math.Min(maxBoxWidth, Math.Max(minBoxWidth, longestLineWidth + padH * 2.0));
        double estH = Math.Max(28.0 * scale, totalWrappedLines * (fontPx * 1.25) + padV * 2.0);

        if (label.AnchorTopLeft)
        {
            double clampedW = Math.Min(estW, Math.Max(24.0 * scale, displayBounds.Right - anchorX));
            double clampedH = Math.Min(estH, Math.Max(24.0 * scale, displayBounds.Bottom - anchorY));
            return new OverlayRect(anchorX, anchorY, clampedW, clampedH);
        }

        double cW = Math.Min(estW, Math.Max(24.0 * scale, displayBounds.Width));
        double cH = Math.Min(estH, Math.Max(24.0 * scale, displayBounds.Height));
        double originX = Math.Clamp(anchorX - cW * 0.5, displayBounds.Left, displayBounds.Right - cW);
        double originY = Math.Clamp(anchorY - cH * 0.5, displayBounds.Top, displayBounds.Bottom - cH);
        return new OverlayRect(originX, originY, cW, cH);
    }

    public static OverlayPoint CloseButtonCenter(
        OverlayRect bounds,
        OverlayRect displayBounds,
        double scaleFactor = 1.0)
    {
        double scale = double.IsFinite(scaleFactor) && scaleFactor > 0.0 ? scaleFactor : 1.0;
        double sz = CloseButtonSize * scale;
        double half = sz * 0.5;
        double rawX = bounds.Right + 6.0 * scale;
        double rawY = bounds.Top - 6.0 * scale;
        double minX = displayBounds.Left + half + 6.0 * scale;
        double maxX = Math.Max(minX, displayBounds.Right - half - 6.0 * scale);
        double minY = displayBounds.Top + half + 30.0 * scale;
        double maxY = Math.Max(minY, displayBounds.Bottom - half - 6.0 * scale);
        return new OverlayPoint(
            Math.Clamp(rawX, minX, maxX),
            Math.Clamp(rawY, minY, maxY));
    }

    public static InkCloseTarget? HitTest(
        OverlayPoint cursorPoint,
        IReadOnlyList<InkCloseShapeDescriptor> shapes,
        IReadOnlyList<InkCloseLabelDescriptor> labels,
        OverlayRect displayBounds,
        double scaleFactor = 1.0)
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
            var bounds = EstimatedLabelBounds(label, displayBounds, scale);
            var closeCenter = CloseButtonCenter(bounds, displayBounds, scale);
            var closeRect = new OverlayRect(
                closeCenter.X - closeSize * 0.75,
                closeCenter.Y - closeSize * 0.75,
                closeSize * 1.5,
                closeSize * 1.5);

            if (bounds.InsetBy(-slop, -slop).Contains(cursorPoint) || closeRect.Contains(cursorPoint))
            {
                return new InkCloseTarget(
                    InkCloseTargetKind.Label,
                    $"label:{label.Id.Trim().ToLowerInvariant()}",
                    [label.Id],
                    bounds);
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
            var closeCenter = CloseButtonCenter(bounds, displayBounds, scale);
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
