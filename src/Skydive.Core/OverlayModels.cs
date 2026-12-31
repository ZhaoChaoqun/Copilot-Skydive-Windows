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

// MARK: - PR #40 + PR #129 InkTracking Per-Group / Spatial InkCluster / Platter Hover Close Models & Hit-Tester

public enum InkCloseTargetKind
{
    ShapeGroup,
    InkCluster,
    Label,
    Platter
}

public sealed record InkCloseTarget(
    InkCloseTargetKind Kind,
    string Key,
    IReadOnlyList<string> CanonicalIds,
    OverlayRect Bounds,
    FloatingLabelSource? LabelSource = null,
    nint? DisplayHandle = null)
{
    public IReadOnlyList<InkCloseShapeDescriptor> Members { get; init; } = [];
    internal int? TargetOwnerPid { get; init; }
    internal object? TargetInstance { get; init; }
    public int? OwnerPid => Members.Count > 0 ? Members[0].OwnerPid : TargetOwnerPid;

    public string Tooltip => Kind switch
    {
        InkCloseTargetKind.Label => "关闭此标签",
        InkCloseTargetKind.Platter => "关闭此浮层卡片",
        InkCloseTargetKind.InkCluster => "擦除此手绘",
        _ => "擦除此图形"
    };
}

public enum InkCloseGeometry { Rectangle, Circle, Arc, Path, Ellipse }

public sealed record InkCloseShapeDescriptor(
    string Id,
    string? Group,
    OverlayRect ScreenBounds,
    nint? DisplayHandle = null,
    bool IsPenStroke = false,
    IReadOnlyList<OverlayPoint>? Points = null,
    double StrokeWidth = 2.0,
    InkCloseGeometry Geometry = InkCloseGeometry.Rectangle,
    bool IsFilled = false,
    int? OwnerPid = null,
    object? Instance = null)
{
    public double StartAngle { get; init; }
    public double EndAngle { get; init; } = 180;
    internal bool IsPath => IsPenStroke || Geometry == InkCloseGeometry.Path;
    internal object IdentityToken => Instance ?? this;
}

public sealed record InkClosePlatterDescriptor(
    string Id,
    OverlayRect ScreenBounds,
    nint? DisplayHandle = null,
    int? OwnerPid = null,
    object? Instance = null);

public sealed record InkCluster(
    string Id,
    IReadOnlyList<string> StrokeIds,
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
    FloatingLabelSource Source = FloatingLabelSource.Drawing,
    int? OwnerPid = null,
    object? Instance = null);

public enum DoubleEscapeOutcome
{
    IgnoredComposing,
    InterruptedActiveTurn,
    ClearedDesktopAnnotations,
    NoOp
}

/// <summary>
/// Pure monotonic double-Escape detector (macOS PR #129): fires on two non-repeat, unmodified, non-synthetic
/// Escape presses within <see cref="WindowSeconds"/> (650ms) and supports a 150ms cross-channel echo suppression
/// window after text-composer Escape dismissal or local Escape handling.
/// </summary>
public sealed class DoubleEscapeDetector
{
    public const double WindowSeconds = 0.65;
    public const double EchoSuppressWindowSeconds = 0.15;

    private readonly Func<double> _monotonicSeconds;
    private readonly object _gate = new();
    private double? _lastEscapeTimestamp;
    private double? _suppressUntilTimestamp;

    public DoubleEscapeDetector(Func<double>? monotonicSeconds = null)
    {
        _monotonicSeconds = monotonicSeconds ?? (() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency);
    }

    public void Reset()
    {
        lock (_gate)
            _lastEscapeTimestamp = null;
    }

    /// <summary>
    /// Resets any armed first-Escape press and suppresses cross-channel Escape echoes for <see cref="EchoSuppressWindowSeconds"/>.
    /// </summary>
    public void SuppressEchoAndReset(double? nowOverride = null)
    {
        double now = nowOverride ?? _monotonicSeconds();
        lock (_gate)
        {
            _lastEscapeTimestamp = null;
            _suppressUntilTimestamp = now + EchoSuppressWindowSeconds;
        }
    }

    /// <summary>
    /// Records an Escape key-down event and returns <c>true</c> iff this press completes a valid double-Escape.
    /// </summary>
    public bool RecordEscapeDown(
        bool isRepeat = false,
        bool hasModifiers = false,
        bool isSynthetic = false,
        bool isComposing = false,
        double? nowOverride = null)
    {
        double now = nowOverride ?? _monotonicSeconds();
        lock (_gate)
        {
            if (isSynthetic)
                return false;
            if (isComposing)
            {
                _lastEscapeTimestamp = null;
                _suppressUntilTimestamp = now + EchoSuppressWindowSeconds;
                return false;
            }
            if (isRepeat)
                return false;
            if (hasModifiers)
            {
                _lastEscapeTimestamp = null;
                return false;
            }
            if (_suppressUntilTimestamp is { } until && now <= until)
            {
                _lastEscapeTimestamp = null;
                return false;
            }

            if (_lastEscapeTimestamp is { } prev && (now - prev) >= 0.0 && (now - prev) <= WindowSeconds)
            {
                _lastEscapeTimestamp = null;
                return true;
            }

            _lastEscapeTimestamp = now;
            return false;
        }
    }

    public void RecordNonEscapeKeyDown() => Reset();
}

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
/// Composite semantic identity for drawn shapes and ink strokes (macOS PR #109 + #141 strict desktop PID isolation).
public readonly record struct DrawnShapeSemanticKey(string ShapeId, string? CanvasId, nint? DisplayHandle, int? OwnerPid = null)
{
    public static DrawnShapeSemanticKey Create(string? shapeId, string? canvasId, nint? displayHandle, int? ownerPid = null) =>
        new(
            NormalizeId(shapeId),
            NormalizeOptionalId(canvasId),
            displayHandle is { } d && d != 0 ? d : null,
            string.IsNullOrWhiteSpace(canvasId) ? ownerPid : null);

    private static string NormalizeId(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim().ToLowerInvariant();

    private static string? NormalizeOptionalId(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : raw.Trim().ToLowerInvariant();
}

/// Desktop labels (drawing and ink) are scoped by display and owning app; canvas labels are scoped by canvas ID (macOS PR #141).
public readonly record struct FloatingLabelSemanticKey(
    FloatingLabelSource Source,
    string LabelId,
    string? CanvasId,
    nint? DisplayHandle,
    int? OwnerPid = null)
{
    public static FloatingLabelSemanticKey Create(
        FloatingLabelSource source,
        string? labelId,
        string? canvasId,
        nint? displayHandle,
        int? ownerPid = null) =>
        new(
            source,
            string.IsNullOrWhiteSpace(labelId) ? string.Empty : labelId.Trim().ToLowerInvariant(),
            string.IsNullOrWhiteSpace(canvasId) ? null : canvasId.Trim().ToLowerInvariant(),
            displayHandle is { } d && d != 0 ? d : null,
            string.IsNullOrWhiteSpace(canvasId) ? ownerPid : null);
}

/// Composite semantic identity for glass platters (macOS PR #109 + #141 strict desktop PID isolation).
public readonly record struct GlassPlatterSemanticKey(string PlatterId, string? CanvasId, nint? DisplayHandle, int? OwnerPid = null)
{
    public static GlassPlatterSemanticKey Create(string? platterId, string? canvasId, nint? displayHandle, int? ownerPid = null) =>
        new(
            string.IsNullOrWhiteSpace(platterId) ? string.Empty : platterId.Trim().ToLowerInvariant(),
            string.IsNullOrWhiteSpace(canvasId) ? null : canvasId.Trim().ToLowerInvariant(),
            displayHandle is { } d && d != 0 ? d : null,
            string.IsNullOrWhiteSpace(canvasId) ? ownerPid : null);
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
        int maxCount,
        Func<TKey, (string? CanvasId, nint? DisplayHandle)>? scope = null)
        where TKey : notnull
    {
        if (desired is null || desired.Count == 0 || maxCount <= 0)
            return Array.Empty<T>();

        var seen = new HashSet<TKey>();
        Dictionary<(string?, nint?), int>? counts = scope is null ? null : [];
        var dedupedReversed = new List<T>(Math.Min(desired.Count, maxCount));
        for (int i = desired.Count - 1; i >= 0; i--)
        {
            var item = desired[i];
            var key = keySelector(item);
            if (!seen.Add(key))
                continue;
            if (scope is not null && counts is not null)
            {
                var bucket = scope(key);
                int count = counts.GetValueOrDefault(bucket);
                if (count >= maxCount)
                    continue;
                counts[bucket] = count + 1;
            }
            dedupedReversed.Add(item);
            if (scope is null && dedupedReversed.Count >= maxCount)
                break;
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
    OverlayRect EstimatedRect,
    bool IsMultiline = false,
    double EffectiveTextWidth = 0.0,
    bool ShowTrailingInline = false);

public static class FloatingLabelLayoutResolver
{
    public static (double Horizontal, double Vertical) PillPadding(
        bool backgroundEnabled,
        double fontSizeScaled,
        double scale,
        bool isMultiline = false)
    {
        double safeScale = double.IsFinite(scale) && scale > 0.0 ? scale : 1.0;
        if (!backgroundEnabled)
            return (4.0 * safeScale, 2.0 * safeScale);

        double unscaledFont = (double.IsFinite(fontSizeScaled) && fontSizeScaled > 0.0 ? fontSizeScaled : 17.0) / safeScale;
        double h = unscaledFont >= 48.0 ? 28.0 : (unscaledFont >= 28.0 ? 22.0 : 16.0);
        double v = isMultiline
            ? (unscaledFont >= 48.0 ? 18.0 : (unscaledFont >= 28.0 ? 14.0 : 11.0))
            : (unscaledFont >= 48.0 ? 14.0 : (unscaledFont >= 28.0 ? 11.0 : 7.0));
        return (h * safeScale, v * safeScale);
    }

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
        var (w, h, _, _, _) = EstimateBadgeSizeWithMultiline(text, fontSizeScaled, backgroundEnabled, maxTextWidth, scale);
        return (w, h);
    }

    private static (double Width, double Height, bool IsMultiline, double TextWrapWidth, bool ShowTrailing) EstimateBadgeSizeWithMultiline(
        string? text,
        double fontSizeScaled,
        bool backgroundEnabled,
        double maxTextWidth,
        double scale,
        double trailingInlineWidth = 0.0,
        Func<string, double, (double Width, double Height, bool IsMultiline)>? textMeasurer = null)
    {
        var (padH, _) = PillPadding(backgroundEnabled, fontSizeScaled, scale, isMultiline: false);
        double safeTextWidth = Math.Max(24.0 * scale, maxTextWidth);
        bool showTrailing = double.IsFinite(trailingInlineWidth) && trailingInlineWidth > 0.0 &&
                            safeTextWidth - trailingInlineWidth >= 24.0 * scale;
        double effectiveTrailingW = showTrailing ? trailingInlineWidth : 0.0;
        double wrapWidth = Math.Max(24.0 * scale, safeTextWidth - effectiveTrailingW);
        string raw = text ?? string.Empty;

        double maxBoxW = safeTextWidth + padH * 2.0;
        double minBoxW = Math.Min(maxBoxW, Math.Max(48.0 * scale, fontSizeScaled * 1.5 + padH * 2.0));

        if (textMeasurer is not null)
        {
            var (measuredW, measuredH, measuredMulti) = textMeasurer(raw, wrapWidth);
            double safeMeasuredW = double.IsFinite(measuredW) ? Math.Max(0.0, Math.Min(wrapWidth, measuredW)) : 0.0;
            double safeMeasuredH = double.IsFinite(measuredH) ? Math.Max(fontSizeScaled * 1.15, measuredH) : fontSizeScaled * 1.35;
            var (_, padVMeasured) = PillPadding(backgroundEnabled, fontSizeScaled, scale, measuredMulti);
            double estWMeasured = Math.Min(maxBoxW, Math.Max(minBoxW, safeMeasuredW + effectiveTrailingW + padH * 2.0));
            double estHMeasured = Math.Max(24.0 * scale, safeMeasuredH + padVMeasured * 2.0);
            return (estWMeasured, estHMeasured, measuredMulti, wrapWidth, showTrailing);
        }

        string[] logicalLines = raw.Split('\n');
        int totalWrappedLines = 0;
        double longestLineWidth = 0.0;
        foreach (string line in logicalLines)
        {
            double lineWidth = 0.0;
            foreach (char ch in line)
                lineWidth += ch <= 0x7F ? fontSizeScaled * 0.60 : fontSizeScaled;

            int wrapped = Math.Max(1, (int)Math.Ceiling(lineWidth / wrapWidth));
            totalWrappedLines += wrapped;
            longestLineWidth = Math.Max(longestLineWidth, Math.Min(lineWidth, wrapWidth));
        }
        totalWrappedLines = Math.Max(1, totalWrappedLines);
        bool isMultiline = logicalLines.Length > 1 || totalWrappedLines > 1;
        var (_, padV) = PillPadding(backgroundEnabled, fontSizeScaled, scale, isMultiline);

        double lineHeight = fontSizeScaled * 1.35;
        double estW = Math.Min(maxBoxW, Math.Max(minBoxW, longestLineWidth + effectiveTrailingW + padH * 2.0));
        double estH = Math.Max(24.0 * scale, totalWrappedLines * lineHeight + padV * 2.0);
        return (estW, estH, isMultiline, wrapWidth, showTrailing);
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
        double scaleFactor = 1.0,
        double trailingInlineWidth = 0.0,
        Func<string, double, (double Width, double Height, bool IsMultiline)>? textMeasurer = null)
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
        var size0 = EstimateBadgeSizeWithMultiline(text, fontPx, backgroundEnabled, maxW0, scale, trailingInlineWidth, textMeasurer);
        double y1 = ClampY(size0.Height);

        double maxW1 = ResolveMaxTextWidth(clampedX, y1, anchorTopLeft, backgroundEnabled, fontPx, safeRect, clampToDesktopInsets, platterRects, scale);
        double finalMaxW;
        (double Width, double Height, bool IsMultiline, double TextWrapWidth, bool ShowTrailing) finalSize;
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
            var size1 = EstimateBadgeSizeWithMultiline(text, fontPx, backgroundEnabled, maxW1, scale, trailingInlineWidth, textMeasurer);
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
                var conservativeSize = EstimateBadgeSizeWithMultiline(text, fontPx, backgroundEnabled, conservativeW, scale, trailingInlineWidth, textMeasurer);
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

        return new FloatingLabelResolvedLayout(
            clampedX, finalY, finalMaxW, finalSize.Width, finalSize.Height, estimatedRect,
            finalSize.IsMultiline, finalSize.TextWrapWidth, finalSize.ShowTrailing);
    }
}

/// </summary>
public static class InkCloseHitTester
{
    public const double CloseButtonSize = 24.0;
    public const double ClosePanelSize = CloseButtonSize + 2 * 12.0;
    public const double HoverSlop = 16.0;
    public const double InkClusterGap = 36.0;
    public const double VisibleEdgeInset = 22.0;
    public const double PlatterContainmentSlop = 4.0;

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

    public static bool IsDesktopPenStrokeId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;
        string trimmed = id.Trim();
        return trimmed.StartsWith("ink_", StringComparison.OrdinalIgnoreCase) &&
               !trimmed.StartsWith("ink_text_", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSpatialClusterCandidate(InkCloseShapeDescriptor shape) =>
        shape.ScreenBounds.IsFinite && !string.IsNullOrWhiteSpace(shape.Id) &&
        // Non-circular WPF ovals have no Wire circle radius; keep these custom overlays independent.
        shape.Geometry != InkCloseGeometry.Ellipse &&
        string.IsNullOrWhiteSpace(shape.Group) &&
        !shape.Id.TrimStart().StartsWith("ink_text_", StringComparison.OrdinalIgnoreCase);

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
        double inset = VisibleEdgeInset * scale;
        double rawX = bounds.Right + 6.0 * scale;
        double rawY = bounds.Top - 6.0 * scale;

        double clampedX = safeBounds.Width <= inset * 2.0
            ? safeBounds.Left + safeBounds.Width * 0.5
            : Math.Clamp(rawX, safeBounds.Left + inset, safeBounds.Right - inset);
        double clampedY = safeBounds.Height <= inset * 2.0
            ? safeBounds.Top + safeBounds.Height * 0.5
            : Math.Clamp(rawY, safeBounds.Top + inset, safeBounds.Bottom - inset);
        return new OverlayPoint(clampedX, clampedY);
    }

    public static OverlayRect CloseButtonHitRect(
        OverlayRect bounds,
        OverlayRect displayBounds,
        double scaleFactor = 1.0,
        OverlayRect? workAreaBounds = null)
    {
        double scale = double.IsFinite(scaleFactor) && scaleFactor > 0.0 ? scaleFactor : 1.0;
        double closeSize = CloseButtonSize * scale;
        var center = CloseButtonCenter(bounds, displayBounds, scale, workAreaBounds);
        return new OverlayRect(
            center.X - closeSize * 0.75,
            center.Y - closeSize * 0.75,
            closeSize * 1.5,
            closeSize * 1.5);
    }

    public static double PointToSegmentDistanceSquared(OverlayPoint p, OverlayPoint a, OverlayPoint b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double lenSq = dx * dx + dy * dy;
        if (lenSq <= 1e-9)
        {
            double px = p.X - a.X;
            double py = p.Y - a.Y;
            return px * px + py * py;
        }
        double t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0.0, 1.0);
        double projX = a.X + t * dx;
        double projY = a.Y + t * dy;
        double ex = p.X - projX;
        double ey = p.Y - projY;
        return ex * ex + ey * ey;
    }

    public static double SegmentToSegmentDistanceSquared(OverlayPoint a1, OverlayPoint a2, OverlayPoint b1, OverlayPoint b2)
    {
        if (SegmentsIntersect(a1, a2, b1, b2))
            return 0.0;

        double d1 = PointToSegmentDistanceSquared(a1, b1, b2);
        double d2 = PointToSegmentDistanceSquared(a2, b1, b2);
        double d3 = PointToSegmentDistanceSquared(b1, a1, a2);
        double d4 = PointToSegmentDistanceSquared(b2, a1, a2);
        return Math.Min(Math.Min(d1, d2), Math.Min(d3, d4));
    }

    private static bool SegmentsIntersect(OverlayPoint p1, OverlayPoint p2, OverlayPoint q1, OverlayPoint q2)
    {
        double o1 = Cross(p1, p2, q1);
        double o2 = Cross(p1, p2, q2);
        double o3 = Cross(q1, q2, p1);
        double o4 = Cross(q1, q2, p2);

        if ((o1 > 0 && o2 < 0 || o1 < 0 && o2 > 0) &&
            (o3 > 0 && o4 < 0 || o3 < 0 && o4 > 0))
            return true;

        const double eps = 1e-9;
        if (Math.Abs(o1) <= eps && OnSegment(p1, q1, p2)) return true;
        if (Math.Abs(o2) <= eps && OnSegment(p1, q2, p2)) return true;
        if (Math.Abs(o3) <= eps && OnSegment(q1, p1, q2)) return true;
        if (Math.Abs(o4) <= eps && OnSegment(q1, p2, q2)) return true;
        return false;
    }

    private static double Cross(OverlayPoint o, OverlayPoint a, OverlayPoint b) =>
        (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    private static bool OnSegment(OverlayPoint a, OverlayPoint p, OverlayPoint b) =>
        p.X >= Math.Min(a.X, b.X) - 1e-9 && p.X <= Math.Max(a.X, b.X) + 1e-9 &&
        p.Y >= Math.Min(a.Y, b.Y) - 1e-9 && p.Y <= Math.Max(a.Y, b.Y) + 1e-9;

    public static double RectToRectDistanceSquared(OverlayRect a, OverlayRect b)
    {
        var ra = a.Standardized();
        var rb = b.Standardized();
        double dx = Math.Max(0.0, Math.Max(rb.Left - ra.Right, ra.Left - rb.Right));
        double dy = Math.Max(0.0, Math.Max(rb.Top - ra.Bottom, ra.Top - rb.Bottom));
        return dx * dx + dy * dy;
    }

    public static double PointToPolylineDistanceSquared(OverlayPoint point, IReadOnlyList<OverlayPoint> polyline)
    {
        if (polyline.Count == 0)
            return double.PositiveInfinity;
        if (polyline.Count == 1)
        {
            double dx = point.X - polyline[0].X;
            double dy = point.Y - polyline[0].Y;
            return dx * dx + dy * dy;
        }
        double best = double.PositiveInfinity;
        for (int i = 0; i < polyline.Count - 1; i++)
        {
            double d = PointToSegmentDistanceSquared(point, polyline[i], polyline[i + 1]);
            if (d < best)
                best = d;
            if (best <= 1e-9)
                return 0.0;
        }
        return best;
    }

    public static double PolylineDistanceSquared(IReadOnlyList<OverlayPoint> a, IReadOnlyList<OverlayPoint> b)
    {
        if (a.Count == 0 || b.Count == 0)
            return double.PositiveInfinity;
        if (a.Count == 1 && b.Count == 1)
        {
            double dx = a[0].X - b[0].X;
            double dy = a[0].Y - b[0].Y;
            return dx * dx + dy * dy;
        }
        if (a.Count == 1)
            return PointToPolylineDistanceSquared(a[0], b);
        if (b.Count == 1)
            return PointToPolylineDistanceSquared(b[0], a);

        double best = double.PositiveInfinity;
        for (int i = 0; i < a.Count - 1; i++)
        {
            var a1 = a[i];
            var a2 = a[i + 1];
            for (int j = 0; j < b.Count - 1; j++)
            {
                double d = SegmentToSegmentDistanceSquared(a1, a2, b[j], b[j + 1]);
                if (d < best)
                    best = d;
                if (best <= 1e-9)
                    return 0.0;
            }
        }
        return best;
    }

    private readonly record struct ClusterGeometry(InkCloseShapeDescriptor Shape, IReadOnlyList<OverlayPoint> Outline)
    {
        public static ClusterGeometry Create(InkCloseShapeDescriptor shape)
        {
            if (shape.IsPath)
                return new(shape, shape.Points ?? []);
            if (shape.Geometry is InkCloseGeometry.Circle or InkCloseGeometry.Arc)
                return new(shape, []);
            var b = shape.ScreenBounds.Standardized();
            return new(shape, [new(b.Left, b.Top), new(b.Right, b.Top), new(b.Right, b.Bottom),
                new(b.Left, b.Bottom), new(b.Left, b.Top)]);
        }

        private bool ContainsFill(OverlayPoint p) => Shape.IsFilled &&
            (Shape.IsPath ? InPolygon(p, Outline) : Shape.ScreenBounds.Contains(p));

        public bool WithinGap(ClusterGeometry other, double gap)
        {
            if (RectToRectDistanceSquared(Shape.ScreenBounds, other.Shape.ScreenBounds) > gap * gap)
                return false;
            if (Shape.Geometry == InkCloseGeometry.Arc)
                return ArcWithinGap(other, gap);
            if (other.Shape.Geometry == InkCloseGeometry.Arc)
                return other.ArcWithinGap(this, gap);
            if (Shape.Geometry == InkCloseGeometry.Circle)
                return CircleWithinGap(other, gap);
            if (other.Shape.Geometry == InkCloseGeometry.Circle)
                return other.CircleWithinGap(this, gap);
            if (Outline.Count == 0 || other.Outline.Count == 0)
                return false;
            return ContainsFill(other.Outline[0]) || other.ContainsFill(Outline[0]) ||
                   PolylineDistanceSquared(Outline, other.Outline) <= gap * gap;
        }

        private bool ArcWithinGap(ClusterGeometry other, double gap)
        {
            var arc = new CircularArc(Shape);
            if (other.Shape.Geometry is InkCloseGeometry.Arc or InkCloseGeometry.Circle)
                return arc.Touches(new CircularArc(other.Shape), gap);
            return other.ContainsFill(arc.Start) || arc.Touches(other.Outline, gap);
        }

        private bool CircleWithinGap(ClusterGeometry other, double gap)
        {
            var b = Shape.ScreenBounds;
            var center = new OverlayPoint(b.MidX, b.MidY);
            double radius = b.Width * 0.5;
            if (other.Shape.Geometry == InkCloseGeometry.Circle)
            {
                var c = other.Shape.ScreenBounds;
                double d = double.Hypot(b.MidX - c.MidX, b.MidY - c.MidY);
                double r = c.Width * 0.5;
                return d <= radius + r + gap &&
                       (Shape.IsFilled || d + r + gap >= radius) &&
                       (other.Shape.IsFilled || d + radius + gap >= r);
            }

            // The distances on a continuous outline form an interval. A hollow rim also needs
            // the farthest vertex to reach the inside edge of the tolerance band.
            double outer = radius + gap;
            if (!other.ContainsFill(center) &&
                PointToPolylineDistanceSquared(center, other.Outline) > outer * outer)
                return false;
            if (Shape.IsFilled || radius <= gap)
                return true;
            double inner = radius - gap;
            foreach (var pt in other.Outline)
            {
                double dx = pt.X - center.X, dy = pt.Y - center.Y;
                if (dx * dx + dy * dy >= inner * inner)
                    return true;
            }
            return false;
        }
    }

    private static bool InPolygon(OverlayPoint p, IReadOnlyList<OverlayPoint> points)
    {
        if (points.Count < 3)
            return false;
        bool inside = false;
        var prev = points[^1];
        foreach (var next in points)
        {
            if ((prev.Y > p.Y) != (next.Y > p.Y) &&
                p.X < prev.X + (p.Y - prev.Y) * (next.X - prev.X) / (next.Y - prev.Y))
                inside = !inside;
            prev = next;
        }
        return inside;
    }

    // An arc's gap region is an annular sector plus its two endpoint disks. Testing the
    // boundaries avoids treating the chords of a coarse polyline as part of a large arc.
    private readonly struct CircularArc
    {
        private readonly OverlayPoint _center;
        private readonly double _radius;
        private readonly double _start;
        private readonly double _sweep;
        private readonly bool _disk;

        public CircularArc(InkCloseShapeDescriptor shape)
        {
            var b = shape.ScreenBounds;
            _center = new(b.MidX, b.MidY);
            _radius = b.Width * 0.5;
            _start = shape.StartAngle * (Math.PI / 180);
            _sweep = shape.Geometry == InkCloseGeometry.Circle ? Math.Tau :
                (shape.EndAngle - shape.StartAngle) * (Math.PI / 180);
            _disk = shape.Geometry == InkCloseGeometry.Circle && shape.IsFilled;
        }

        public OverlayPoint Start => At(_start);
        private OverlayPoint End => At(_start + _sweep);
        private OverlayPoint At(double angle) =>
            new(_center.X + _radius * Math.Cos(angle), _center.Y + _radius * Math.Sin(angle));

        private bool Covers(OverlayPoint p)
        {
            double angle = Math.Atan2(p.Y - _center.Y, p.X - _center.X);
            double delta = (_sweep < 0 ? _start - angle : angle - _start) % Math.Tau;
            return (delta < 0 ? delta + Math.Tau : delta) <= Math.Abs(_sweep);
        }

        public bool Touches(OverlayPoint p, double gap)
        {
            if (!Covers(p))
                return PointToSegmentDistanceSquared(p, Start, Start) <= gap * gap ||
                       PointToSegmentDistanceSquared(p, End, End) <= gap * gap;
            double d = double.Hypot(p.X - _center.X, p.Y - _center.Y);
            return d <= _radius + gap && (_disk || d >= _radius - gap);
        }

        public bool Touches(IReadOnlyList<OverlayPoint> path, double gap)
        {
            if (path.Count == 0)
                return false;
            if (Touches(path[0], gap) || PointToPolylineDistanceSquared(Start, path) <= gap * gap ||
                PointToPolylineDistanceSquared(End, path) <= gap * gap)
                return true;
            for (int i = 1; i < path.Count; i++)
            {
                if (Crosses(path[i - 1], path[i], _radius + gap) ||
                    (_radius > gap && Crosses(path[i - 1], path[i], _radius - gap)))
                    return true;
            }
            return false;
        }

        private bool Crosses(OverlayPoint a, OverlayPoint b, double radius)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double length2 = dx * dx + dy * dy;
            if (length2 == 0)
                return false;
            double t = ((_center.X - a.X) * dx + (_center.Y - a.Y) * dy) / length2;
            double x = a.X + t * dx, y = a.Y + t * dy;
            double height2 = radius * radius - ((x - _center.X) * (x - _center.X) + (y - _center.Y) * (y - _center.Y));
            if (height2 < 0)
                return false;
            double offset = Math.Sqrt(height2 / length2);
            return (t - offset is >= 0 and <= 1 && Covers(new(x - offset * dx, y - offset * dy))) ||
                   (t + offset is >= 0 and <= 1 && Covers(new(x + offset * dx, y + offset * dy)));
        }

        public bool Touches(CircularArc other, double gap) =>
            Touches(other.Start, gap) || Touches(other.End, gap) ||
            other.Touches(Start, gap) || other.Touches(End, gap) ||
            Crosses(other, _radius + gap) || (_radius > gap && Crosses(other, _radius - gap));

        private bool Crosses(CircularArc other, double radius)
        {
            double dx = other._center.X - _center.X, dy = other._center.Y - _center.Y;
            double d = double.Hypot(dx, dy);
            // Concentric arcs can overlap only if at least one endpoint already matched.
            if (d == 0 || d > radius + other._radius || d < Math.Abs(radius - other._radius))
                return false;
            double along = (radius * radius - other._radius * other._radius + d * d) / (2 * d);
            double offset = Math.Sqrt(Math.Max(0, radius * radius - along * along)) / d;
            double x = _center.X + along * dx / d, y = _center.Y + along * dy / d;
            var left = new OverlayPoint(x - offset * dy, y + offset * dx);
            var right = new OverlayPoint(x + offset * dy, y - offset * dx);
            return (Covers(left) && other.Covers(left)) || (Covers(right) && other.Covers(right));
        }
    }

    public static bool PointHitsShape(OverlayPoint cursorPoint, InkCloseShapeDescriptor shape, double slop)
    {
        if (!shape.ScreenBounds.IsFinite)
            return false;
        var expanded = shape.ScreenBounds.Standardized().InsetBy(-slop, -slop);
        if (!expanded.Contains(cursorPoint))
            return false;

        double halfStroke = Math.Max(1.0, double.IsFinite(shape.StrokeWidth) ? shape.StrokeWidth * 0.5 : 1.0);
        double maxDist = slop + halfStroke;
        if (shape.Geometry == InkCloseGeometry.Arc)
            return new CircularArc(shape).Touches(cursorPoint, maxDist);
        if (shape.IsPath)
        {
            return shape.Points is { Count: > 0 } pts &&
                ((shape.IsFilled && InPolygon(cursorPoint, pts)) || PointToPolylineDistanceSquared(cursorPoint, pts) <= maxDist * maxDist);
        }
        if (shape.Geometry == InkCloseGeometry.Circle)
            return double.Hypot(cursorPoint.X - shape.ScreenBounds.MidX, cursorPoint.Y - shape.ScreenBounds.MidY)
                <= shape.ScreenBounds.Width * 0.5 + maxDist;
        if (shape.Geometry == InkCloseGeometry.Ellipse)
            return double.Hypot((cursorPoint.X - expanded.MidX) / (expanded.Width * 0.5),
                                (cursorPoint.Y - expanded.MidY) / (expanded.Height * 0.5)) <= 1;
        return true;
    }

    public static bool PlatterContainsLabel(
        OverlayRect platterBounds,
        OverlayPoint labelAnchor,
        OverlayRect labelBounds,
        double scaleFactor = 1.0)
    {
        if (!platterBounds.IsFinite)
            return false;
        double scale = double.IsFinite(scaleFactor) && scaleFactor > 0.0 ? scaleFactor : 1.0;
        var expanded = platterBounds.Standardized().InsetBy(-PlatterContainmentSlop * scale, -PlatterContainmentSlop * scale);
        var center = new OverlayPoint(
            labelBounds.Left + labelBounds.Width * 0.5,
            labelBounds.Top + labelBounds.Height * 0.5);
        return expanded.Contains(labelAnchor) || expanded.Contains(center);
    }

    /// <summary>
    /// Groups desktop drawings by proximity within a single display and application attachment.
    /// </summary>
    public static IReadOnlyList<InkCluster> ClusterInkStrokes(
        IReadOnlyList<InkCloseShapeDescriptor> shapes,
        double scaleFactor = 1.0) =>
        BuildSpatialClusters(shapes, scaleFactor).Select(c => c.Cluster).ToArray();

    private static List<(int TopIndex, InkCluster Cluster, InkCloseShapeDescriptor[] Members)> BuildSpatialClusters(
        IReadOnlyList<InkCloseShapeDescriptor> shapes, double scaleFactor)
    {
        if (shapes is null || shapes.Count == 0)
            return [];

        double scale = double.IsFinite(scaleFactor) && scaleFactor > 0.0 ? scaleFactor : 1.0;
        double gap = InkClusterGap * scale;

        var candidates = new List<(int OriginalIndex, ClusterGeometry Geometry)>(shapes.Count);
        for (int i = 0; i < shapes.Count; i++)
        {
            if (IsSpatialClusterCandidate(shapes[i]))
                candidates.Add((i, ClusterGeometry.Create(shapes[i])));
        }

        int n = candidates.Count;
        if (n == 0)
            return [];

        int[] parent = new int[n];
        for (int i = 0; i < n; i++)
            parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(int x, int y)
        {
            int rx = Find(x);
            int ry = Find(y);
            if (rx == ry)
                return;
            if (rx < ry)
                parent[ry] = rx;
            else
                parent[rx] = ry;
        }

        for (int i = 0; i < n; i++)
        {
            var si = candidates[i].Geometry.Shape;
            nint di = si.DisplayHandle ?? 0;
            for (int j = i + 1; j < n; j++)
            {
                var sj = candidates[j].Geometry.Shape;
                if ((sj.DisplayHandle ?? 0) != di || si.OwnerPid != sj.OwnerPid)
                    continue;
                if (Find(i) == Find(j))
                    continue;
                if (candidates[i].Geometry.WithinGap(candidates[j].Geometry, gap))
                    Union(i, j);
            }
        }

        var membersByRoot = new Dictionary<int, List<(int OriginalIndex, InkCloseShapeDescriptor Shape)>>();
        for (int i = 0; i < n; i++)
        {
            int root = Find(i);
            if (!membersByRoot.TryGetValue(root, out var list))
            {
                list = [];
                membersByRoot[root] = list;
            }
            list.Add((candidates[i].OriginalIndex, candidates[i].Geometry.Shape));
        }

        var ordered = new List<(int TopIndex, InkCluster Cluster, InkCloseShapeDescriptor[] Members)>(membersByRoot.Count);
        foreach (var members in membersByRoot.Values)
        {
            var ids = new string[members.Count];
            var shapesInCluster = new InkCloseShapeDescriptor[members.Count];
            OverlayRect unionBounds = members[0].Shape.ScreenBounds.Standardized();
            for (int k = 0; k < members.Count; k++)
            {
                shapesInCluster[k] = members[k].Shape;
                ids[k] = members[k].Shape.Id;
                unionBounds = unionBounds.Union(members[k].Shape.ScreenBounds.Standardized());
            }

            string clusterId = $"ink_cluster:{members[0].Shape.Id.Trim().ToLowerInvariant()}";
            ordered.Add((members[^1].OriginalIndex, new InkCluster(clusterId, ids, unionBounds, members[0].Shape.DisplayHandle), shapesInCluster));
        }

        ordered.Sort(static (a, b) => a.TopIndex.CompareTo(b.TopIndex));
        return ordered;
    }

    private static bool SameDisplayScope(nint? a, nint? b) =>
        (a ?? 0) == (b ?? 0) || (a is null or 0) || (b is null or 0);

    private static InkClosePlatterDescriptor? FindEnclosingPlatter(
        InkCloseLabelDescriptor label,
        OverlayRect labelBounds,
        IReadOnlyList<InkClosePlatterDescriptor> platters,
        double scale)
    {
        if (platters.Count == 0)
            return null;
        var anchor = new OverlayPoint(label.AnchorX, label.AnchorY);
        for (int i = platters.Count - 1; i >= 0; i--)
        {
            var platter = platters[i];
            if (!SameDisplayScope(label.DisplayHandle, platter.DisplayHandle))
                continue;
            if (PlatterContainsLabel(platter.ScreenBounds, anchor, labelBounds, scale))
                return platter;
        }
        return null;
    }

    private static InkCloseTarget MakePlatterTarget(InkClosePlatterDescriptor platter) =>
        new(
            InkCloseTargetKind.Platter,
            $"platter:{platter.Id.Trim().ToLowerInvariant()}",
            [platter.Id],
            platter.ScreenBounds.Standardized(),
            LabelSource: null,
            DisplayHandle: platter.DisplayHandle)
        {
            TargetOwnerPid = platter.OwnerPid,
            TargetInstance = platter.Instance
        };

    private static InkCloseTarget MakeLabelTarget(InkCloseLabelDescriptor label, OverlayRect bounds) =>
        new(
            InkCloseTargetKind.Label,
            $"label:{label.Source.ToString().ToLowerInvariant()}:{label.Id.Trim().ToLowerInvariant()}",
            [label.Id],
            bounds,
            label.Source,
            label.DisplayHandle)
        {
            TargetOwnerPid = label.OwnerPid,
            TargetInstance = label.Instance
        };

    private static InkCloseTarget? ResolveLiveActiveTarget(
        InkCloseTarget activeTarget,
        IReadOnlyList<InkCloseLabelDescriptor> labels,
        IReadOnlyList<InkClosePlatterDescriptor> platters,
        IReadOnlyList<OverlayRect>? layoutPlatterRects,
        OverlayRect displayBounds,
        double scale,
        OverlayRect? workAreaBounds,
        IReadOnlyList<InkCloseTarget> shapeTargets)
    {
        switch (activeTarget.Kind)
        {
            case InkCloseTargetKind.Platter:
            {
                string id = activeTarget.CanonicalIds.Count > 0 ? activeTarget.CanonicalIds[0] : string.Empty;
                for (int i = platters.Count - 1; i >= 0; i--)
                {
                    var p = platters[i];
                    if (MatchesPlatterDescriptor(activeTarget, id, p))
                        return MakePlatterTarget(p);
                }
                return null;
            }
            case InkCloseTargetKind.Label:
            {
                string id = activeTarget.CanonicalIds.Count > 0 ? activeTarget.CanonicalIds[0] : string.Empty;
                for (int i = labels.Count - 1; i >= 0; i--)
                {
                    var l = labels[i];
                    if (MatchesLabelDescriptor(activeTarget, id, l))
                    {
                        var bounds = EstimatedLabelBounds(l, displayBounds, scale, workAreaBounds, layoutPlatterRects);
                        if (FindEnclosingPlatter(l, bounds, platters, scale) is not null)
                            return null;
                        return MakeLabelTarget(l, bounds);
                    }
                }
                return null;
            }
            case InkCloseTargetKind.InkCluster:
            case InkCloseTargetKind.ShapeGroup:
                return shapeTargets.FirstOrDefault(t => SameShapeTarget(activeTarget, t));
            default:
                return null;
        }
    }

    private static bool MatchesPlatterDescriptor(InkCloseTarget target, string id, InkClosePlatterDescriptor p) =>
        string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase) &&
        target.DisplayHandle == p.DisplayHandle &&
        target.OwnerPid == p.OwnerPid &&
        (target.TargetInstance is null || ReferenceEquals(target.TargetInstance, p.Instance));

    private static bool MatchesLabelDescriptor(InkCloseTarget target, string id, InkCloseLabelDescriptor l) =>
        string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase) &&
        (target.LabelSource is null || target.LabelSource == l.Source) &&
        target.DisplayHandle == l.DisplayHandle &&
        target.OwnerPid == l.OwnerPid &&
        (target.TargetInstance is null || ReferenceEquals(target.TargetInstance, l.Instance));

    // WPF keeps a stable scene item instance for the lifetime of one unchanged drawing, even when
    // live face-tracking produces fresh translated descriptors. Comparing stable item identity
    // preserves hover target continuity while still rejecting removed-and-redrawn same-ID items.
    private static bool SameShapeMemberIdentity(InkCloseShapeDescriptor a, InkCloseShapeDescriptor b) =>
        ReferenceEquals(a.IdentityToken, b.IdentityToken);

    private static bool SameShapeTarget(InkCloseTarget previous, InkCloseTarget live)
    {
        if (previous.Kind != live.Kind ||
            previous.Key != live.Key ||
            previous.DisplayHandle != live.DisplayHandle ||
            previous.OwnerPid != live.OwnerPid ||
            !previous.CanonicalIds.SequenceEqual(live.CanonicalIds, StringComparer.OrdinalIgnoreCase) ||
            previous.Members.Count != live.Members.Count)
        {
            return false;
        }

        for (int i = 0; i < previous.Members.Count; i++)
        {
            if (!SameShapeMemberIdentity(previous.Members[i], live.Members[i]))
                return false;
        }

        return true;
    }

    public static bool IsSameTarget(InkCloseTarget a, InkCloseTarget b) =>
        a.Kind is InkCloseTargetKind.ShapeGroup or InkCloseTargetKind.InkCluster
            ? SameShapeTarget(a, b)
            : a.Kind == b.Kind &&
              a.Key == b.Key &&
              a.DisplayHandle == b.DisplayHandle &&
              a.OwnerPid == b.OwnerPid &&
              a.LabelSource == b.LabelSource &&
              a.CanonicalIds.SequenceEqual(b.CanonicalIds, StringComparer.OrdinalIgnoreCase) &&
              ReferenceEquals(a.TargetInstance, b.TargetInstance);

    public static bool IsLiveShapeTarget(InkCloseTarget target, IReadOnlyList<InkCloseShapeDescriptor> shapes, double scaleFactor) =>
        BuildUnifiedShapeTargets(shapes, scaleFactor).Any(live => SameShapeTarget(target, live));

    public static bool IsLiveLabelTarget(InkCloseTarget target, IReadOnlyList<InkCloseLabelDescriptor> labels)
    {
        if (target.Kind != InkCloseTargetKind.Label || target.CanonicalIds.Count == 0)
            return false;
        string id = target.CanonicalIds[0];
        for (int i = labels.Count - 1; i >= 0; i--)
        {
            if (MatchesLabelDescriptor(target, id, labels[i]))
                return true;
        }
        return false;
    }

    public static bool IsLivePlatterTarget(InkCloseTarget target, IReadOnlyList<InkClosePlatterDescriptor> platters)
    {
        if (target.Kind != InkCloseTargetKind.Platter || target.CanonicalIds.Count == 0)
            return false;
        string id = target.CanonicalIds[0];
        for (int i = platters.Count - 1; i >= 0; i--)
        {
            if (MatchesPlatterDescriptor(target, id, platters[i]))
                return true;
        }
        return false;
    }

    private static IReadOnlyList<InkCloseTarget> BuildUnifiedShapeTargets(
        IReadOnlyList<InkCloseShapeDescriptor> shapes,
        double scale)
    {
        if (shapes.Count == 0)
            return [];

        var ordered = new List<(int TopIndex, InkCloseTarget Target)>();
        foreach (var (top, cluster, members) in BuildSpatialClusters(shapes, scale))
        {
            bool spatial = members.Length > 1 || (members[0].IsPenStroke && IsDesktopPenStrokeId(members[0].Id));
            ordered.Add((top, new InkCloseTarget(
                spatial ? InkCloseTargetKind.InkCluster : InkCloseTargetKind.ShapeGroup,
                spatial ? cluster.Id : ClusterKey(members[0]), cluster.StrokeIds, cluster.ScreenBounds,
                DisplayHandle: cluster.DisplayHandle) { Members = members }));
        }

        var explicitGroups = shapes.Select((shape, index) => (shape, index))
            .Where(x => x.shape.ScreenBounds.IsFinite && !string.IsNullOrWhiteSpace(x.shape.Id) && !IsSpatialClusterCandidate(x.shape))
            .GroupBy(x => (Key: ClusterKey(x.shape), x.shape.DisplayHandle, x.shape.OwnerPid));
        foreach (var group in explicitGroups)
        {
            var members = group.Select(x => x.shape).ToArray();
            var bounds = members.Aggregate(default(OverlayRect), (b, member) => b.Union(member.ScreenBounds));
            ordered.Add((group.Last().index, new InkCloseTarget(InkCloseTargetKind.ShapeGroup, group.Key.Key,
                members.Select(m => m.Id).ToArray(), bounds, DisplayHandle: group.Key.DisplayHandle) { Members = members }));
        }

        ordered.Sort(static (a, b) => a.TopIndex.CompareTo(b.TopIndex));
        return ordered.Select(x => x.Target).ToArray();
    }

    // One per hover controller. Reuse the proximity graph while only the pointer moves.
    public sealed class ShapeIndex
    {
        private double _scale;
        private InkCloseShapeDescriptor[] _snapshot = [];
        private IReadOnlyList<InkCloseTarget> _targets = [];

        internal IReadOnlyList<InkCloseTarget> Resolve(IReadOnlyList<InkCloseShapeDescriptor> shapes, double scale)
        {
            if (_scale == scale && _snapshot.SequenceEqual(shapes, ReferenceEqualityComparer.Instance))
                return _targets;
            _targets = BuildUnifiedShapeTargets(shapes, scale);
            _snapshot = [.. shapes];
            _scale = scale;
            return _targets;
        }
    }

    public static InkCloseTarget? HitTest(
        OverlayPoint cursorPoint,
        IReadOnlyList<InkCloseShapeDescriptor> shapes,
        IReadOnlyList<InkCloseLabelDescriptor> labels,
        OverlayRect displayBounds,
        double scaleFactor = 1.0,
        OverlayRect? workAreaBounds = null,
        IReadOnlyList<OverlayRect>? platterBounds = null,
        IReadOnlyList<InkClosePlatterDescriptor>? platters = null,
        InkCloseTarget? activeTarget = null,
        ShapeIndex? shapeIndex = null)
    {
        if (!cursorPoint.IsFinite || !displayBounds.IsValid)
            return null;

        double scale = double.IsFinite(scaleFactor) && scaleFactor > 0.0 ? scaleFactor : 1.0;
        double slop = HoverSlop * scale;

        var livePlatters = platters ?? Array.Empty<InkClosePlatterDescriptor>();
        IReadOnlyList<OverlayRect>? effectivePlatterRects = platterBounds;
        if (effectivePlatterRects is null && livePlatters.Count > 0)
        {
            var rects = new OverlayRect[livePlatters.Count];
            for (int i = 0; i < livePlatters.Count; i++)
                rects[i] = livePlatters[i].ScreenBounds.Standardized();
            effectivePlatterRects = rects;
        }

        var shapeTargets = shapeIndex?.Resolve(shapes, scale) ?? BuildUnifiedShapeTargets(shapes, scale);

        // Priority 0: Currently visible close button wins FIRST once verified still live,
        // so hovering onto an already-visible × button can never be stolen by a higher z-order stroke or dot!
        if (activeTarget is not null)
        {
            var liveActive = ResolveLiveActiveTarget(
                activeTarget, labels, livePlatters, effectivePlatterRects, displayBounds, scale, workAreaBounds, shapeTargets);
            if (liveActive is not null)
            {
                var activeCloseRect = CloseButtonHitRect(liveActive.Bounds, displayBounds, scale, workAreaBounds);
                if (activeCloseRect.Contains(cursorPoint))
                    return liveActive;
            }
        }

        // Priority 1: Direct hit inside a desktop glass platter (top-most first).
        for (int i = livePlatters.Count - 1; i >= 0; i--)
        {
            var platter = livePlatters[i];
            if (!platter.ScreenBounds.IsFinite)
                continue;
            var std = platter.ScreenBounds.Standardized();
            if (std.Contains(cursorPoint))
                return MakePlatterTarget(platter);
        }

        // Priority 2: Top-most floating labels; labels enclosed by a desktop platter promote to that owning platter,
        // while standalone labels (e.g. desktop `ink text1`) remain independently dismissible.
        // Only Priority 0 checks closeRect (never phantom-hitting an unshown × button outside slop!).
        for (int i = labels.Count - 1; i >= 0; i--)
        {
            var label = labels[i];
            var bounds = EstimatedLabelBounds(label, displayBounds, scale, workAreaBounds, effectivePlatterRects);

            if (bounds.InsetBy(-slop, -slop).Contains(cursorPoint))
            {
                if (FindEnclosingPlatter(label, bounds, livePlatters, scale) is { } enclosing)
                    return MakePlatterTarget(enclosing);

                return MakeLabelTarget(label, bounds);
            }
        }

        // Priority 3: Platter hover slop (checked AFTER standalone labels so an adjacent standalone pill wins).
        for (int i = livePlatters.Count - 1; i >= 0; i--)
        {
            var platter = livePlatters[i];
            if (!platter.ScreenBounds.IsFinite)
                continue;
            var std = platter.ScreenBounds.Standardized();
            if (std.InsetBy(-slop, -slop).Contains(cursorPoint))
                return MakePlatterTarget(platter);
        }

        // Priority 4: test each member, never the empty corners of a cluster's union bounds.
        for (int i = shapeTargets.Count - 1; i >= 0; i--)
        {
            var target = shapeTargets[i];
            var members = target.Members;
            for (int m = members.Count - 1; m >= 0; m--)
            {
                if (PointHitsShape(cursorPoint, members[m], slop))
                    return target;
            }
        }

        return null;
    }
}
