using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Skydive.Core;
using WpfPath = System.Windows.Shapes.Path;

namespace Skydive.Windows;

/// <summary>
/// Full-desktop click-through, non-activating WPF overlay canvas with configurable screen-capture affinity.
/// All scene items are stored in physical desktop pixels and projected into WPF DIPs at render time.
/// </summary>
public sealed class DesktopCanvasWindow : Window
{
    private const int MaxHighlights = 12;
    private const int MaxCards = 4;
    private const int MaxUndoSnapshots = 50;

    private static readonly Color DefaultAccentColor = OverlayColorParser.DefaultAccentColor;
    private static readonly FontFamily UiFontFamily = new("Segoe UI, Microsoft YaHei UI, Segoe UI Emoji");

    private readonly Grid _rootGrid;
    private readonly Canvas _canvasLayer;
    private readonly Canvas _platterLayer;
    private readonly Canvas _shapeLayer;
    private readonly Canvas _labelLayer;
    private readonly Canvas _cardLayer;
    private readonly TransientEffectsOverlayWindow _transientEffects;
    private readonly Canvas _highlightLayer;
    private readonly AuroraClickEffectCanvas _clickEffectLayer;
    private readonly Canvas _exitingLabelLayer;
    private readonly InkCloseHoverController _inkCloseController;
    private readonly HashSet<FloatingLabelSemanticKey> _animatedLabelKeys = new();
    private readonly Dictionary<FloatingLabelSemanticKey, double> _labelAppearTimesSec = new();
    private readonly Dictionary<string, List<LabelSceneItem>> _stashedFormalLabelsByStreamingId = new(StringComparer.OrdinalIgnoreCase);
    // Uncommitted ink pen previews live strictly outside `_shapes` so they never pollute Undo snapshots,
    // never overwrite committed shapes on cancel, and never evict committed shapes at the 512 cap.
    private readonly Dictionary<DrawnShapeSemanticKey, ShapeSceneItem> _previewShapesByKey = [];
    private readonly KeyedLayerCache<string> _canvasLayerCache = new();
    private readonly KeyedLayerCache<GlassPlatterSemanticKey> _platterLayerCache = new();
    private readonly KeyedLayerCache<DrawnShapeSemanticKey> _shapeLayerCache = new();
    private readonly KeyedLayerCache<FloatingLabelSemanticKey> _labelLayerCache = new();
    private readonly ConditionalWeakTable<UIElement, TranslateTransform> _faceTransforms = new();
    private readonly Dictionary<FaceAnchorKey, (double Dx, double Dy)> _faceOffsetsPhys = [];
    private bool _hasAnyAppliedFaceTransform;
    private long _appliedFaceOffsetEpoch;
    private string _lastReconciledFaceAnchorSignature = string.Empty;
    private long _persistentVisualRevision;
    private long _lastFlushedVisualRevision;

    internal event Action<IReadOnlyList<FaceTrackedAnchorDescriptor>, FaceDisplayGeometry?>? FaceAnchorsChanged;

    private sealed class KeyedLayerCache<TKey> where TKey : notnull
    {
        private readonly Dictionary<TKey, (string Fingerprint, UIElement Element)> _entries = new();

        public int RebuildCount { get; private set; }

        public bool TryGetElement(TKey key, out UIElement element)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                element = entry.Element;
                return true;
            }
            element = null!;
            return false;
        }

        public void Clear(Canvas layer)
        {
            layer.Children.Clear();
            _entries.Clear();
        }

        public void Reconcile(Canvas layer, IReadOnlyList<(TKey Key, string Fingerprint, Func<bool, UIElement> Build)> desired)
        {
            var activeKeys = new HashSet<TKey>(desired.Count);
            foreach (var item in desired)
                activeKeys.Add(item.Key);

            foreach (var staleKey in _entries.Keys.Where(k => !activeKeys.Contains(k)).ToArray())
            {
                layer.Children.Remove(_entries[staleKey].Element);
                _entries.Remove(staleKey);
            }

            for (int idx = 0; idx < desired.Count; idx++)
            {
                var (key, fingerprint, build) = desired[idx];
                UIElement element;
                if (_entries.TryGetValue(key, out var existing))
                {
                    if (string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
                    {
                        element = existing.Element;
                    }
                    else
                    {
                        layer.Children.Remove(existing.Element);
                        element = build(false);
                        _entries[key] = (fingerprint, element);
                        RebuildCount++;
                    }
                }
                else
                {
                    element = build(true);
                    _entries[key] = (fingerprint, element);
                    RebuildCount++;
                }

                if (idx < layer.Children.Count && ReferenceEquals(layer.Children[idx], element))
                    continue;

                if (layer.Children.Contains(element))
                    layer.Children.Remove(element);

                if (idx >= layer.Children.Count)
                    layer.Children.Add(element);
                else
                    layer.Children.Insert(idx, element);
            }
        }
    }

    public const int LeftToRightWipeExitDurationMs = 67;
    public const double FloatingCanvasCornerRadius = 20.0;

    private readonly List<HighlightSceneItem> _highlights = [];
    private readonly List<CardSceneItem> _cards = [];
    private readonly List<LabelSceneItem> _labels = [];
    private readonly List<ShapeSceneItem> _shapes = [];
    private readonly List<PlatterSceneItem> _platters = [];
    private readonly List<CanvasSceneItem> _canvases = [];

    private readonly Stack<List<ShapeSceneItem>> _shapeUndoStack = new();
    private List<ShapeSceneItem> _shapeClipboard = [];

    private readonly record struct EphemeralInkDismissEntry(
        ulong Token,
        double DeadlineSec,
        double DwellSec,
        Guid? InkId,
        nint? DisplayHandle);

    private readonly Dictionary<FloatingLabelSemanticKey, EphemeralInkDismissEntry> _ephemeralInkDeadlines = new();
    private ulong _ephemeralInkDismissTokenCounter;
    private double? _armedEphemeralDismissDeadlineSec;
    private bool _pruningExpiredEphemeral;
    private int _ephemeralTimerStartCountForTesting;
    private readonly DispatcherTimer _ephemeralInkDismissTimer;

    internal Func<double>? MonotonicClockForTesting { get; set; }
    internal InkTextAutoDismissPolicy AutoDismissPolicy { get; set; } = InkTextAutoDismissPolicy.Default;
    internal int ActiveEphemeralInkDismissCountForTesting => RunOnUi(() => _ephemeralInkDeadlines.Count);
    internal bool IsEphemeralInkDismissTimerEnabledForTesting => RunOnUi(() => _ephemeralInkDismissTimer.IsEnabled);
    internal int EphemeralTimerStartCountForTesting => RunOnUi(() => _ephemeralTimerStartCountForTesting);

    internal double? GetScheduledEphemeralInkDwellForTesting(string id) => RunOnUi(() =>
    {
        if (string.IsNullOrWhiteSpace(id))
            return (double?)null;
        string trimmed = id.Trim();
        var match = _labels.LastOrDefault(l => string.Equals(l.Id, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? _stashedFormalLabelsByStreamingId.Values.SelectMany(static s => s)
                .LastOrDefault(l => string.Equals(l.Id, trimmed, StringComparison.OrdinalIgnoreCase));
        return match is not null && _ephemeralInkDeadlines.TryGetValue(match.SemanticKey, out var entry)
            ? entry.DwellSec
            : (double?)null;
    });

    internal int ExpireDueEphemeralInkTextsForTesting() => RunOnUi(ExpireDueEphemeralInkTextsOnUi);

    private int _nextHighlightSeq = 1;
    private int _nextCardSeq = 1;
    private int _nextLabelSeq = 1;
    private int _nextShapeSeq = 1;
    private int _nextPlatterSeq = 1;
    private int _nextCanvasSeq = 1;

    private bool _capturable = ScreenCaptureService.DefaultOverlayCapturable;
    private bool _hwndConfigured;
    private bool _isDisposed;
    private int _surfaceOriginPhysX;
    private int _surfaceOriginPhysY;
    private int? _activeExternalAppPid;
    private nint _activeDisplayHandle;
    private PixelRect? _activeDisplayBoundsPhys;
    private PixelRect? _activeDisplayWorkAreaOverrideForTesting;

    private LowLevelMouseProc? _mouseHookProc;
    private nint _mouseHookHandle;

    private volatile string _cachedVisibleSummary = string.Empty;
    private volatile bool _hasEphemeralDesktopInkTexts;

    /// <summary>
    /// Raised when the user dismisses a desktop shape or grouped shape cluster via the hover-close (`×`) button
    /// (PR #40 Issue #34 unidirectional single source of truth).
    /// </summary>
    public event Action<IReadOnlySet<string>>? ShapeGroupDismissed;
    public event Action<IReadOnlySet<string>, nint?>? ShapeGroupDismissedWithDisplay;

    /// <summary>
    /// Raised when the user dismisses a floating label / ink text1 pill via the hover-close (`×`) button (PR #40).
    /// </summary>
    public event Action<string>? LabelDismissed;
    public event Action<string, FloatingLabelSource?>? LabelDismissedWithSource;
    public event Action<string, FloatingLabelSource?, nint?>? LabelDismissedWithSourceAndDisplay;
    public event Action<string, FloatingLabelSource?, nint?, int?>? LabelDismissedWithSourceDisplayAndOwner;

    /// <summary>
    /// Raised when the user dismisses a desktop glass platter via the hover-close (`×`) button (macOS PR #129).
    /// Carries ONLY canonical platter identity `(platterId, displayHandle)` so canonical removal owns label containment.
    /// </summary>
    public event Action<string, nint?>? PlatterDismissed;
    public event Action<string, nint?, int?>? PlatterDismissedWithOwner;

    /// <summary>
    /// Raised when a live streaming <c>ink text1</c> pill is dismissed by user hover-close or click (PR #50).
    /// </summary>
    public event Action<string>? StreamingInkTextDismissed;
    internal event Action<nint?, string?, IReadOnlySet<Guid>>? InkTextsRemoved;
    internal event Action<nint, int?, IReadOnlySet<string>, IReadOnlySet<string>?>? DesktopStrokesDismissed;
    internal event Action<nint?, string?, int?, string>? StrictStrokeReplaced;

    /// <summary>
    /// Active captured display handle used to scope desktop shapes, labels, and platters per display
    /// (Issue #35 / PR #41: switching Display 1 -> Display 2 -> Display 1 preserves survivors and never resurrects dismissed items).
    /// </summary>
    public nint ActiveDisplayHandle
    {
        get => _activeDisplayHandle;
        set
        {
            RunOnUi(() =>
            {
                if (_activeDisplayHandle == value)
                    return;
                _inkCloseController.HideImmediately();
                _activeDisplayHandle = value;
                _activeDisplayBoundsPhys = value != 0 && ScreenCaptureService.TryGetMonitorBounds(value, out var b) ? b : null;
                CommitSceneChangeOnUi();
            });
        }
    }

    internal PixelRect? ActiveDisplayBoundsPhysical
    {
        get => _activeDisplayBoundsPhys;
        set => RunOnUi(() => _activeDisplayBoundsPhys = value is { IsValid: true } v ? v : null);
    }

    internal PixelRect? ActiveDisplayWorkAreaOverrideForTesting
    {
        get => _activeDisplayWorkAreaOverrideForTesting;
        set => RunOnUi(() =>
        {
            _activeDisplayWorkAreaOverrideForTesting = value is { IsValid: true } v ? v : null;
            CommitSceneChangeOnUi();
        });
    }

    internal int ShapeLayerRebuildCountForTesting => RunOnUi(() => _shapeLayerCache.RebuildCount);
    internal int LabelLayerRebuildCountForTesting => RunOnUi(() => _labelLayerCache.RebuildCount);
    internal int PlatterLayerRebuildCountForTesting => RunOnUi(() => _platterLayerCache.RebuildCount);

    internal UIElement? GetShapeVisualElementForTesting(string shapeId, string? canvasId = null, nint? displayHandle = null) => RunOnUi(() =>
    {
        var key = DrawnShapeSemanticKey.Create(shapeId, canvasId, displayHandle ?? (canvasId is null && _activeDisplayHandle != 0 ? _activeDisplayHandle : null));
        if (_shapeLayerCache.TryGetElement(key, out var el))
            return el;
        // Fallback match by normalized ID when caller omits explicit displayHandle
        var match = _shapes.LastOrDefault(s => string.Equals(s.Id, shapeId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(s.CanvasId, canvasId, StringComparison.OrdinalIgnoreCase));
        return match is not null && _shapeLayerCache.TryGetElement(match.SemanticKey, out var fallbackEl) ? fallbackEl : null;
    });

    internal FloatingLabelResolvedLayout? GetRenderedLabelLayoutForTesting(string labelId, FloatingLabelSource source = FloatingLabelSource.Ink) => RunOnUi(() =>
    {
        var item = _labels.LastOrDefault(l =>
            l.Source == source &&
            string.Equals(l.Id, labelId, StringComparison.OrdinalIgnoreCase));
        if (item is null)
            return (FloatingLabelResolvedLayout?)null;
        var (m11, m22) = GetDeviceToDipScaleOnUi();
        return ResolveLabelLayoutPhysicalOnUi(item, m11, m22);
    });

    internal (double EffectiveDipWidth, double MeasuredBottomPhys, double ArrangedBottomPhys) InspectMixedDpiStreamingWidthParityForTesting(
        string text, double fontSize, double rawX, double rawY, double m11, double m22, double? targetDpiScaleOverride = null) => RunOnUi(() =>
    {
        double? prev = ActiveMonitorDpiScaleOverrideForTesting;
        if (targetDpiScaleOverride.HasValue)
            ActiveMonitorDpiScaleOverrideForTesting = targetDpiScaleOverride;
        try
        {
            var item = new LabelSceneItem(
                "probe_mixed", rawX, rawY, text, Color: "white", Style: null, Size: fontSize, Emphasized: false,
                Background: "black", CanvasId: null, IsInkText: true, BackgroundEnabled: true, AttachedAppPid: null,
                PictureX: rawX, PictureY: rawY, PictureWidth: 1280, PictureHeight: 720, PictureFontSize: fontSize,
                DesktopLeft: 0, DesktopTop: 0, DesktopWidth: 1280, DesktopHeight: 720, DisplayHandle: null, IsStreaming: true);
            var layout = ResolveLabelLayoutPhysicalOnUi(item, m11, m22);
            var (visual, _) = BuildLabelVisual(item, precomputedLayout: layout, m11: m11, m22: m22);
            visual.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            visual.Arrange(new Rect(new Point(0, 0), visual.DesiredSize));
            double effDip = layout.EffectiveTextWidth * m11;
            double arrangedBottomPhys = layout.AnchorY + visual.ActualHeight / Math.Max(0.25, m22);
            return (effDip, layout.EstimatedRect.Bottom, arrangedBottomPhys);
        }
        finally
        {
            ActiveMonitorDpiScaleOverrideForTesting = prev;
        }
    });

    internal OverlayRect? GetArrangedLabelVisualRectPhysicalForTesting(string labelId, FloatingLabelSource source = FloatingLabelSource.Ink) => RunOnUi(() =>
    {
        var item = _labels.LastOrDefault(l =>
            l.Source == source &&
            string.Equals(l.Id, labelId, StringComparison.OrdinalIgnoreCase));
        if (item is null)
            return (OverlayRect?)null;
        var (m11, m22) = GetDeviceToDipScaleOnUi();
        var layout = ResolveLabelLayoutPhysicalOnUi(item, m11, m22);
        var (visual, _) = BuildLabelVisual(item, precomputedLayout: layout, m11: m11, m22: m22);
        visual.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        visual.Arrange(new Rect(new Point(0, 0), visual.DesiredSize));
        double invX = 1.0 / Math.Max(0.25, m11);
        double invY = 1.0 / Math.Max(0.25, m22);
        return new OverlayRect(layout.AnchorX, layout.AnchorY, visual.ActualWidth * invX, visual.ActualHeight * invY);
    });

    public bool HasActiveClickRipples => RunOnUi(() => _clickEffectLayer.HasActiveRipples);
    internal bool IsClickEffectRenderingActiveForTesting => RunOnUi(() => _clickEffectLayer.IsRenderingLoopActive);
    internal AuroraClickEffectCanvas ClickEffectCanvasForTesting => _clickEffectLayer;
    internal TransientEffectsOverlayWindow TransientEffectsWindowForTesting => _transientEffects;
    internal long PersistentVisualRevisionForTesting => Volatile.Read(ref _persistentVisualRevision);
    internal bool HasPendingPersistentPublish =>
        Volatile.Read(ref _persistentVisualRevision) != Volatile.Read(ref _lastFlushedVisualRevision);
    internal InkCloseHoverController InkCloseControllerForTesting => _inkCloseController;

    /// <summary>
    /// Ensures any pending persistent overlay mutations (floating canvases, platters, committed shapes/ink/labels)
    /// have completed a WPF Render pass (waited at Loaded priority, strictly below Render) + DWM vsync before
    /// model screenshot capture (PR #110). Monotonic CAS update prevents concurrent captures from regressing revision.
    /// Zero cost (0ms) when no persistent overlay changed since the last capture!
    /// </summary>
    public async Task<bool> EnsurePublishedForCaptureAsync(
        CancellationToken ct = default,
        Action? onRenderCompleteBeforeDwmFlush = null)
    {
        if (_isDisposed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return false;

        long rev = Volatile.Read(ref _persistentVisualRevision);
        if (rev == Volatile.Read(ref _lastFlushedVisualRevision))
            return false;

        ct.ThrowIfCancellationRequested();
        try
        {
            if (Dispatcher.CheckAccess())
            {
                UpdateLayout();
            }
            else
            {
                await Dispatcher.InvokeAsync(static () => { }, System.Windows.Threading.DispatcherPriority.Loaded, ct).Task.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }

        // Codex R2 P1: Capture WGC arrival sequence AFTER WPF's Render/Loaded pass completes and strictly
        // BEFORE DwmFlush() so frames arriving during Dispatcher wait can never be misclassified as post-flush!
        onRenderCompleteBeforeDwmFlush?.Invoke();
        try { _ = DwmFlush(); } catch { /* Best-effort DWM composition barrier */ }
        // Monotonic max CAS so overlapping captures can never regress _lastFlushedVisualRevision backward.
        while (true)
        {
            long observed = Volatile.Read(ref _lastFlushedVisualRevision);
            if (observed >= rev)
                break;
            if (Interlocked.CompareExchange(ref _lastFlushedVisualRevision, rev, observed) == observed)
                break;
        }
        return true;
    }

    internal (string? Color, string? Background)? GetCachedInkContrast(
        string id, string? persistentName, string? canvasId, int? ownerPid)
    {
        nint? display = canvasId is null && _activeDisplayHandle != 0 ? _activeDisplayHandle : null;
        var prior = _labels.LastOrDefault(l => l.HasAutoContrast && l.AttachedAppPid == ownerPid &&
            SameScope(l.CanvasId, l.DisplayHandle, canvasId, display) &&
            (string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase) ||
             (persistentName is not null && string.Equals(l.PersistentName, persistentName, StringComparison.OrdinalIgnoreCase))));
        return prior is null ? null : (prior.Color, prior.Background);
    }

    internal bool TryFindOverlappingDesktopInkContrast(
        double pictureX,
        double pictureY,
        string text,
        double? fontSize,
        bool backgroundEnabled,
        double pictureWidth,
        nint? displayHandle,
        string? excludeId,
        int? ownerPid,
        out (string? Color, string? Background) inherited)
    {
        (string? Color, string? Background) found = default;
        bool matched = RunOnUi(() =>
        {
            var candidateBounds = InkTextLayout.EstimatePictureBounds(
                pictureX, pictureY, text, fontSize, backgroundEnabled, pictureWidth);
            for (int i = _labels.Count - 1; i >= 0; i--)
            {
                var existing = _labels[i];
                if (!existing.IsInkText || existing.IsStreaming || !string.IsNullOrWhiteSpace(existing.CanvasId))
                    continue;
                if (!InkTextLayout.IsAttachmentVisible(existing.AttachedAppPid, ownerPid) ||
                    !IsLabelVisibleForActiveApp(existing) || !IsLabelVisibleForActiveDisplay(existing))
                    continue;
                if (!string.IsNullOrWhiteSpace(excludeId) &&
                    string.Equals(existing.Id, excludeId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (existing.DisplayHandle != displayHandle)
                    continue;

                var existingBounds = InkTextLayout.EstimatePictureBounds(
                    existing.PictureX, existing.PictureY, existing.Text, existing.PictureFontSize, existing.BackgroundEnabled, existing.PictureWidth);
                if (existingBounds.Intersects(candidateBounds))
                {
                    found = (existing.Color, existing.Background);
                    return true;
                }
            }
            return false;
        });
        inherited = found;
        return matched;
    }

    public bool RemoveShapesBySemanticKeys(
        IReadOnlyCollection<DrawnShapeSemanticKey> keys,
        bool pushUndo = false) => RunOnUi(() =>
    {
        if (keys is null || keys.Count == 0)
            return false;

        var keySet = keys is HashSet<DrawnShapeSemanticKey> hs ? hs : new HashSet<DrawnShapeSemanticKey>(keys);
        bool hasCommitted = _shapes.Any(s => keySet.Contains(s.SemanticKey));
        bool hasPreview = keySet.Any(_previewShapesByKey.ContainsKey);
        if (!hasCommitted && !hasPreview)
            return false;

        if (pushUndo && hasCommitted)
            PushShapeUndoSnapshotOnUi();
        int removed = hasCommitted ? _shapes.RemoveAll(s => keySet.Contains(s.SemanticKey)) : 0;
        bool removedPreview = false;
        foreach (var key in keySet)
            removedPreview |= _previewShapesByKey.Remove(key);
        if (removed > 0 || removedPreview)
        {
            CommitSceneChangeOnUi();
            return true;
        }
        return false;
    });

    internal bool RemoveShapesByStrokeInstanceIds(
        IReadOnlyCollection<Guid> instanceIds,
        bool pushUndo = true) => RunOnUi(() =>
    {
        if (instanceIds is null || instanceIds.Count == 0)
            return false;

        var idSet = instanceIds is HashSet<Guid> hs ? hs : new HashSet<Guid>(instanceIds);
        bool hasCommitted = _shapes.Any(s => s.InkStrokeInstanceId is { } sid && idSet.Contains(sid));
        if (!hasCommitted)
            return false;

        if (pushUndo)
            PushShapeUndoSnapshotOnUi();
        int removed = _shapes.RemoveAll(s => s.InkStrokeInstanceId is { } sid && idSet.Contains(sid));
        if (removed > 0)
        {
            CommitSceneChangeOnUi();
            return true;
        }
        return false;
    });

    internal bool RemovePreviewShapesBySemanticKeysOnUi(IReadOnlyCollection<DrawnShapeSemanticKey> keys) => RunOnUi(() =>
    {
        if (keys is null || keys.Count == 0 || _previewShapesByKey.Count == 0)
            return false;
        bool removed = false;
        foreach (var key in keys)
            removed |= _previewShapesByKey.Remove(key);
        if (removed)
            CommitSceneChangeOnUi();
        return removed;
    });

    internal void FinalizeSealedStrokeKeysOnUi(IReadOnlyCollection<DrawnShapeSemanticKey> sealedKeys) => RunOnUi(() =>
    {
        if (sealedKeys is null || sealedKeys.Count == 0)
            return;

        var discarded = new List<LabelSceneItem>();
        bool anyCommitted = false;
        foreach (var key in sealedKeys)
        {
            // Seal ONLY if the live preview still exists in `_previewShapesByKey` (never resurrect cleared strokes!).
            if (!_previewShapesByKey.Remove(key, out var sealedShape))
                continue;
            if (!anyCommitted)
                PushShapeUndoSnapshotOnUi();
            anyCommitted = true;

            if (!string.IsNullOrWhiteSpace(sealedShape.Id))
            {
                ReplaceCrossKindSameIdOnUi(
                    sealedShape.Id,
                    sealedShape.CanvasId,
                    sealedShape.DisplayHandle,
                    sealedShape.OwnerPid,
                    removeShapes: false,
                    removeLabels: true,
                    removePlatters: true,
                    notifyStroke: false,
                    discarded: discarded);
            }

            int existingIndex = _shapes.FindIndex(s => s.SemanticKey == sealedShape.SemanticKey);
            if (existingIndex >= 0)
            {
                var existing = _shapes[existingIndex];
                if (sealedShape.Group is null && existing.Group is not null)
                    sealedShape.Group = existing.Group;
                _shapes.RemoveAt(existingIndex);
            }
            _shapes.Add(sealedShape);
            TrimCanonicalListByActiveScope(_shapes,
                s => SameScope(s.CanvasId, s.DisplayHandle, sealedShape.CanvasId, sealedShape.DisplayHandle),
                OverlayCollectionReconciler.MaxDrawnShapes);
        }

        if (anyCommitted)
        {
            CommitSceneChangeOnUi();
            if (discarded.Count > 0)
                NotifyRemovedInkOnUi(discarded);
        }
    });

    public void SyncOverlayState() => RunOnUi(() => CommitSceneChangeOnUi());

    /// <summary>
    /// Removes a dismissed group of shape/ink-pen IDs from canonical storage, searching the active display
    /// first and only falling back to other displays if no match exists on the active display
    /// (aligned 1:1 with macOS PR #40 Issue #34 multi-display isolation).
    /// </summary>
    public bool RemoveShapeGroup(IReadOnlySet<string> shapeIds, bool pushUndo = true, bool desktopOnly = false, nint? displayHandle = null, bool exactDisplayMatch = false) => RunOnUi(() =>
    {
        if (shapeIds is null || shapeIds.Count == 0)
            return false;

        var normalized = new HashSet<string>(
            shapeIds.Where(static id => !string.IsNullOrWhiteSpace(id)).Select(static id => id.Trim()),
            StringComparer.OrdinalIgnoreCase);
        if (normalized.Count == 0)
            return false;

        bool ScopeOk(ShapeSceneItem s) => !desktopOnly || string.IsNullOrWhiteSpace(s.CanvasId);
        bool explicitDisplay = exactDisplayMatch || (displayHandle is { } d && d != 0);
        nint targetDisplay = displayHandle is { } dh && dh != 0 ? dh : (exactDisplayMatch ? 0 : _activeDisplayHandle);

        bool anyRemoved = false;
        if (exactDisplayMatch || targetDisplay != 0)
        {
            bool DisplayMatches(ShapeSceneItem s) => exactDisplayMatch
                ? (s.DisplayHandle ?? 0) == targetDisplay
                : (explicitDisplay
                    ? s.DisplayHandle == targetDisplay
                    : (s.DisplayHandle == targetDisplay || s.DisplayHandle is null || s.DisplayHandle.Value == 0));
            bool activeMatch = _shapes.Any(s => ScopeOk(s) && normalized.Contains(s.Id) && DisplayMatches(s));
            if (activeMatch)
            {
                if (pushUndo)
                    PushShapeUndoSnapshotOnUi();
                int removed = _shapes.RemoveAll(s => ScopeOk(s) && normalized.Contains(s.Id) && DisplayMatches(s));
                anyRemoved = removed > 0;
            }
        }

        if (!anyRemoved && !explicitDisplay)
        {
            bool fallbackMatch = _shapes.Any(s => ScopeOk(s) && normalized.Contains(s.Id));
            if (fallbackMatch)
            {
                if (pushUndo)
                    PushShapeUndoSnapshotOnUi();
                anyRemoved = _shapes.RemoveAll(s => ScopeOk(s) && normalized.Contains(s.Id)) > 0;
            }
        }

        if (anyRemoved)
            CommitSceneChangeOnUi();
        return anyRemoved;
    });

    /// <summary>
    /// Removes a dismissed floating label / ink text1 pill by ID, optional source, desktop-only scope, and optional
    /// explicit display handle so same-ID `.drawing`/`.ink` or multi-display/canvas labels never cross-delete.
    /// </summary>
    public bool RemoveLabel(string labelId, FloatingLabelSource? source = null, bool desktopOnly = false, nint? displayHandle = null, bool exactDisplayMatch = false, int? ownerPid = null, bool matchOwner = false) => RunOnUi(() =>
    {
        if (string.IsNullOrWhiteSpace(labelId))
            return false;
        string trimmed = labelId.Trim();

        bool Matches(LabelSceneItem l) =>
            (!desktopOnly || string.IsNullOrWhiteSpace(l.CanvasId)) &&
            string.Equals(l.Id, trimmed, StringComparison.OrdinalIgnoreCase) &&
            IsLabelVisibleForActiveApp(l) &&
            (!matchOwner || l.AttachedAppPid == ownerPid) &&
            (source is null || l.Source == source.Value);

        bool explicitDisplay = exactDisplayMatch || (displayHandle is { } d && d != 0);
        nint targetDisplay = displayHandle is { } dh && dh != 0 ? dh : (exactDisplayMatch ? 0 : _activeDisplayHandle);

        int idx = -1;
        if (exactDisplayMatch || targetDisplay != 0)
        {
            idx = _labels.FindLastIndex(l =>
                Matches(l) &&
                (exactDisplayMatch
                    ? (l.DisplayHandle ?? 0) == targetDisplay
                    : (explicitDisplay
                        ? l.DisplayHandle == targetDisplay
                        : (l.DisplayHandle == targetDisplay || l.DisplayHandle is null || l.DisplayHandle.Value == 0))));
        }
        if (idx < 0 && !explicitDisplay)
            idx = _labels.FindLastIndex(Matches);
        if (idx < 0)
            return false;

        DismissLabelOnUi(_labels[idx]);
        return true;
    });

    private void DiscardLabelOnUi(LabelSceneItem item, List<LabelSceneItem> discarded)
    {
        discarded.Add(item);
        _animatedLabelKeys.Remove(item.SemanticKey);
        _labelAppearTimesSec.Remove(item.SemanticKey);
        if (!item.IsStreaming || !_stashedFormalLabelsByStreamingId.Remove(item.Id, out var stash))
            return;
        foreach (var prior in stash)
        {
            _labelAppearTimesSec.Remove(prior.SemanticKey);
            discarded.Add(prior);
        }
    }

    private void DismissLabelOnUi(LabelSceneItem item)
    {
        _labels.Remove(item);
        StartExitForLabelsOnUi([item]);
        var discarded = new List<LabelSceneItem>();
        DiscardLabelOnUi(item, discarded);
        CommitSceneChangeOnUi();
        NotifyRemovedInkOnUi(discarded);
    }

    /// <summary>
    /// Atomically removes a dismissed desktop glass platter and every desktop label on the same display whose
    /// anchor or estimated bounds center falls inside it (and not inside any other surviving desktop platter on
    /// that display), pruning displaced streaming stashes so dismissed labels can never resurrect (macOS PR #129).
    /// </summary>
    public (bool RemovedPlatter, IReadOnlyList<string> RemovedLabelIds, IReadOnlyList<string> RemovedStreamingIds) RemovePlatterAndContainedLabels(
        string platterId,
        nint? displayHandle = null,
        bool exactDisplayMatch = false,
        int? ownerPid = null,
        bool matchOwner = false) => RunOnUi(() =>
    {
        if (string.IsNullOrWhiteSpace(platterId))
            return (false, (IReadOnlyList<string>)Array.Empty<string>(), (IReadOnlyList<string>)Array.Empty<string>());

        string trimmed = platterId.Trim();
        bool explicitDisplay = exactDisplayMatch || (displayHandle is { } d && d != 0);
        nint scopedDisplay = displayHandle is { } dh && dh != 0 ? dh : (exactDisplayMatch ? 0 : _activeDisplayHandle);

        bool Matches(PlatterSceneItem p) =>
            p.CanvasId is null &&
            string.Equals(p.Id, trimmed, StringComparison.OrdinalIgnoreCase) &&
            (!matchOwner || p.OwnerPid == ownerPid);
        var target = _platters.FindLast(p => Matches(p) && (p.DisplayHandle ?? 0) == scopedDisplay);
        if (target is null && !explicitDisplay)
            target = _platters.FindLast(Matches);
        if (target is null)
            return (false, (IReadOnlyList<string>)Array.Empty<string>(), (IReadOnlyList<string>)Array.Empty<string>());

        Predicate<int?>? ownerFilter = matchOwner
            ? pid => pid == target.OwnerPid
            : null;
        var removed = RemovePlattersOnUi([target], replacing: false, ownerFilter);
        CommitSceneChangeOnUi();
        NotifyRemovedInkOnUi(removed);
        return (true, (IReadOnlyList<string>)removed.Select(l => l.Id).ToArray(),
            (IReadOnlyList<string>)removed.Where(l => l.IsStreaming).Select(l => l.Id).ToArray());
    });

    private List<LabelSceneItem> RemovePlattersOnUi(
        List<PlatterSceneItem> victims, bool replacing, Predicate<int?>? canRemoveOwner = null)
    {
        // Decide membership against the old scene. Neither another victim nor the incoming card protects a label.
        nint? display = victims[0].DisplayHandle;
        string? canvasId = victims[0].CanvasId;
        var before = _platters.Where(p => SameScope(p.CanvasId, p.DisplayHandle, canvasId, display)).ToArray();
        var surviving = before.Except(victims).ToArray();
        var allPlatterRects = before.Select(p => p.ScreenBounds).ToArray();
        var (m11, m22) = GetDeviceToDipScaleOnUi();
        double dpiScale = GetActiveMonitorDpiScaleOnUi(display ?? (canvasId is null ? 0 : _activeDisplayHandle), m11, m22);
        var displayBounds = GetActiveDisplayOverlayBoundsPhysicalOnUi();
        var workArea = GetActiveDisplayWorkAreaOverlayPhysicalOnUi();

        bool ShouldRemoveLabel(LabelSceneItem label)
        {
            if (!SameScope(label.CanvasId, label.DisplayHandle, canvasId, display) ||
                canRemoveOwner?.Invoke(label.AttachedAppPid) == false ||
                (replacing && label.PersistentName is not null))
                return false;

            var (ldx, ldy) = GetFaceOffsetPhysicalOnUi(label.FaceAnchorKey);
            var desc = label.ToCloseDescriptor(ldx, ldy);
            var labelBounds = canvasId is null
                ? InkCloseHitTester.EstimatedLabelBounds(desc, displayBounds, dpiScale, workArea, allPlatterRects)
                : ResolveLabelLayoutPhysicalOnUi(label, m11, m22).EstimatedRect;
            var anchor = new OverlayPoint(desc.AnchorX, desc.AnchorY);
            // PR #141 strict owner isolation: on desktop, each platter strictly governs labels of its own OwnerPid
            // (unowned null platter never deletes App A/B owned labels; cross-app capacity eviction cleans the victim's own labels).
            bool Contains(PlatterSceneItem card) =>
                (canvasId is not null || card.OwnerPid == label.AttachedAppPid) &&
                InkCloseHitTester.PlatterContainsLabel(card.ScreenBounds, anchor, labelBounds, dpiScale);
            return victims.Any(old => Contains(old) && !surviving.Any(other =>
                (canvasId is not null || old.OwnerPid == other.OwnerPid) && Contains(other)));
        }

        var removedLabels = PruneLabelsOnUi(ShouldRemoveLabel, animate: !replacing);
        _platters.RemoveAll(victims.Contains);
        return removedLabels;
    }

    private List<LabelSceneItem> PruneLabelsOnUi(Predicate<LabelSceneItem> matches, bool animate)
    {
        var removedLabels = new List<LabelSceneItem>();
        void Prune(List<LabelSceneItem> labels)
        {
            labels.RemoveAll(label =>
            {
                if (!matches(label))
                    return false;
                removedLabels.Add(label);
                _animatedLabelKeys.Remove(label.SemanticKey);
                _labelAppearTimesSec.Remove(label.SemanticKey);
                return true;
            });
        }

        Prune(_labels);
        if (animate)
            StartExitForLabelsOnUi(removedLabels);
        foreach (string key in _stashedFormalLabelsByStreamingId.Keys.ToArray())
        {
            var stashed = _stashedFormalLabelsByStreamingId[key];
            Prune(stashed);
            if (stashed.Count == 0)
                _stashedFormalLabelsByStreamingId.Remove(key);
        }
        foreach (var preview in removedLabels.Where(static l => l.IsStreaming).ToArray())
            removedLabels.AddRange(RestoreStashedFormalLabelsOnUi(preview.Id));
        return removedLabels;
    }

    private void NotifyRemovedInkOnUi(List<LabelSceneItem> removed)
    {
        // A user-supplied name can look like a stream's abbreviated display ID. Only retire actual ink records.
        foreach (var group in removed.Where(l => l.InkId.HasValue).GroupBy(l => (l.DisplayHandle, l.CanvasId)))
            InkTextsRemoved?.Invoke(group.Key.DisplayHandle, group.Key.CanvasId,
                group.Select(l => l.InkId!.Value).ToHashSet());
        foreach (var preview in removed.Where(l => l.IsStreaming))
            StreamingInkTextDismissed?.Invoke(preview.Id);
    }

    public IReadOnlySet<string> GetOpenCanvasIds() => RunOnUi(() =>
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in _canvases)
        {
            if (!string.IsNullOrWhiteSpace(c.Id))
                ids.Add(c.Id.Trim());
        }
        return (IReadOnlySet<string>)ids;
    });

    public bool HasDesktopAnnotations => RunOnUi(() =>
    {
        if (_highlights.Count > 0 || _cards.Count > 0)
            return true;
        var openCanvasIds = new HashSet<string>(_canvases.Select(static c => c.Id), StringComparer.OrdinalIgnoreCase);
        static bool IsPreserved(string? canvasId, HashSet<string> open) =>
            !string.IsNullOrWhiteSpace(canvasId) && open.Contains(canvasId.Trim());

        if (_shapes.Any(s => !IsPreserved(s.CanvasId, openCanvasIds)))
            return true;
        if (_labels.Any(l => !IsPreserved(l.CanvasId, openCanvasIds)))
            return true;
        if (_platters.Any(p => !IsPreserved(p.CanvasId, openCanvasIds)))
            return true;
        foreach (var list in _stashedFormalLabelsByStreamingId.Values)
        {
            if (list.Any(l => !IsPreserved(l.CanvasId, openCanvasIds)))
                return true;
        }
        return false;
    });

    /// <summary>
    /// Clears all desktop annotations (highlights, cards, desktop shapes/labels/platters, desktop undo/clipboard,
    /// desktop stashed streaming labels, click ripples) while strictly preserving open floating Canvas windows
    /// and all Canvas-owned shapes/labels/platters (macOS PR #129).
    /// </summary>
    public (bool Changed, IReadOnlyList<string> RemovedLabelIds, IReadOnlyList<string> RemovedStreamingIds) ClearDesktopAnnotationsPreservingCanvases()
    {
        var result = ClearDesktopAnnotations(null);
        return (result.Changed, result.RemovedLabelIds, result.RemovedStreamingIds);
    }

    internal (bool Changed, int Removed, IReadOnlyList<string> RemovedLabelIds, IReadOnlyList<string> RemovedStreamingIds)
        ClearDesktopAnnotations(nint? displayHandle) => RunOnUi(() =>
    {
        var openCanvasIds = GetOpenCanvasIds();
        bool IsTarget(nint? display) => displayHandle is null || (display ?? 0) == displayHandle;
        bool ShouldClear(string? canvasId, nint? display) =>
            IsTarget(display) && (canvasId is null || !openCanvasIds.Contains(canvasId));
        bool ClearShape(ShapeSceneItem shape) => ShouldClear(shape.CanvasId, shape.DisplayHandle);
        int removed = _highlights.RemoveAll(h => IsTarget(h.DisplayHandle)) +
                      _cards.RemoveAll(c => IsTarget(c.DisplayHandle));
        bool changed = removed > 0;

        var removedLabels = new List<LabelSceneItem>();
        var removedLabelIds = new List<string>();
        var removedStreamingIds = new List<string>();
        for (int i = _labels.Count - 1; i >= 0; i--)
        {
            var label = _labels[i];
            if (ShouldClear(label.CanvasId, label.DisplayHandle))
            {
                removedLabels.Add(label);
                removedLabelIds.Add(label.Id);
                if (label.IsStreaming)
                    removedStreamingIds.Add(label.Id);
                _animatedLabelKeys.Remove(label.SemanticKey);
                _labelAppearTimesSec.Remove(label.SemanticKey);
                _labels.RemoveAt(i);
                changed = true;
            }
        }

        if (_stashedFormalLabelsByStreamingId.Count > 0)
        {
            foreach (string key in _stashedFormalLabelsByStreamingId.Keys.ToArray())
            {
                var stashed = _stashedFormalLabelsByStreamingId[key];
                int before = stashed.Count;
                stashed.RemoveAll(l => ShouldClear(l.CanvasId, l.DisplayHandle));
                if (stashed.Count != before)
                    changed = true;
                if (stashed.Count == 0)
                    _stashedFormalLabelsByStreamingId.Remove(key);
            }
        }

        removed += removedLabels.Count + _shapes.RemoveAll(ClearShape) +
                   _platters.RemoveAll(p => ShouldClear(p.CanvasId, p.DisplayHandle));
        if (removed > 0)
            changed = true;

        changed |= PruneShapeHistoryOnUi(ClearShape);

        if (displayHandle is null && _clickEffectLayer.HasActiveRipples)
        {
            _clickEffectLayer.Clear();
            changed = true;
        }

        if (removedLabels.Count > 0)
            StartExitForLabelsOnUi(removedLabels);

        if (changed)
            CommitSceneChangeOnUi();

        return (changed, removed, (IReadOnlyList<string>)removedLabelIds, (IReadOnlyList<string>)removedStreamingIds);
    });

    private int PrunePreviewShapesCountOnUi(Predicate<ShapeSceneItem> matches)
    {
        if (_previewShapesByKey.Count == 0)
            return 0;
        int removed = 0;
        foreach (var kv in _previewShapesByKey.ToArray())
        {
            if (matches(kv.Value))
            {
                _previewShapesByKey.Remove(kv.Key);
                removed++;
            }
        }
        return removed;
    }

    private bool PrunePreviewShapesOnUi(Predicate<ShapeSceneItem> matches) =>
        PrunePreviewShapesCountOnUi(matches) > 0;

    private bool PruneShapeHistoryOnUi(Predicate<ShapeSceneItem> clearShape)
    {
        bool changed = _shapeClipboard.RemoveAll(clearShape) > 0;
        changed |= PrunePreviewShapesOnUi(clearShape);

        // PR #129 R2 P2 #4: Filter undo stack by full geometry/style/arc fingerprint and retain ALL intermediate
        // empty-canvas snapshots (folding ONLY consecutive identical states) so multi-step Canvas Undo never skips empty states!
        if (_shapeUndoStack.Count > 0)
        {
            var snapshots = _shapeUndoStack.ToArray(); // top-first
            _shapeUndoStack.Clear();
            static string ShapeSignature(ShapeSceneItem s)
            {
                var sb = new System.Text.StringBuilder(80);
                sb.Append(s.DisplayHandle ?? 0).Append('|').Append(s.OwnerPid).Append('|').Append(s.Id).Append('|').Append(s.Kind).Append('|').Append(s.CanvasId ?? string.Empty)
                  .Append('|').Append(s.InkStrokeInstanceId?.ToString("N") ?? string.Empty)
                  .Append('|').Append(s.Color ?? string.Empty).Append('|').Append(s.Fill ?? string.Empty)
                  .Append('|').Append(s.StrokeWidth.ToString("G9", System.Globalization.CultureInfo.InvariantCulture))
                  .Append('|').Append(s.Radius?.ToString("G9", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty)
                  .Append('|').Append(s.StartAngle?.ToString("G9", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty)
                  .Append('|').Append(s.EndAngle?.ToString("G9", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty)
                  .Append('|').Append(s.Group ?? string.Empty);
                foreach (var pt in s.Points)
                    sb.Append(';').Append(pt.X.ToString("G9", System.Globalization.CultureInfo.InvariantCulture))
                      .Append(',').Append(pt.Y.ToString("G9", System.Globalization.CultureInfo.InvariantCulture));
                return sb.ToString();
            }
            static string SnapshotKey(IReadOnlyList<ShapeSceneItem> list) =>
                list.Count == 0 ? "<empty>" : string.Join("||", list.Select(ShapeSignature));

            var kept = new List<List<ShapeSceneItem>>();
            string? prevKey = null;
            for (int i = snapshots.Length - 1; i >= 0; i--)
            {
                var filtered = snapshots[i].Where(s => !clearShape(s)).ToList();
                if (filtered.Count != snapshots[i].Count)
                    changed = true;
                string key = SnapshotKey(filtered);
                if (string.Equals(key, prevKey, StringComparison.Ordinal))
                    continue;
                kept.Add(filtered);
                prevKey = key;
            }
            string liveKey = SnapshotKey(_shapes);
            while (kept.Count > 0 && string.Equals(SnapshotKey(kept[^1]), liveKey, StringComparison.Ordinal))
                kept.RemoveAt(kept.Count - 1);
            foreach (var snap in kept)
                _shapeUndoStack.Push(snap);
        }

        return changed;
    }

    /// <summary>
    /// Removes a dismissed glass platter by ID (active display first, then fallback across displays).
    /// </summary>
    public bool RemovePlatter(string platterId) => RunOnUi(() =>
    {
        if (string.IsNullOrWhiteSpace(platterId))
            return false;
        string trimmed = platterId.Trim();

        int removed = 0;
        if (_activeDisplayHandle != 0)
        {
            removed = _platters.RemoveAll(p =>
                string.Equals(p.Id, trimmed, StringComparison.OrdinalIgnoreCase) &&
                (p.DisplayHandle == _activeDisplayHandle || p.DisplayHandle is null || p.DisplayHandle.Value == 0));
        }
        if (removed == 0)
            removed = _platters.RemoveAll(p => string.Equals(p.Id, trimmed, StringComparison.OrdinalIgnoreCase));

        if (removed > 0)
        {
            CommitSceneChangeOnUi();
            return true;
        }
        return false;
    });

    public void TriggerClickRipple(ClickRipple ripple, PixelRect? owningDisplayBoundsPhysical = null) => RunOnUi(() =>
    {
        if (_isDisposed || ripple is null || ripple.Style == ClickEffectStyle.Off || ripple.DurationSeconds <= 0.0)
            return;

        PixelRect displayBounds = owningDisplayBoundsPhysical is { IsValid: true } explicitBounds
            ? explicitBounds
            : (_activeDisplayBoundsPhys is { IsValid: true } activeBounds
                ? activeBounds
                : ScreenCaptureService.GetMonitorBoundsForPoint(new DesktopPixel(
                    (int)Math.Round(ripple.ScreenX),
                    (int)Math.Round(ripple.ScreenY))));

        _transientEffects.EnsureReadyAndSyncBoundsOnUi();
        _clickEffectLayer.AddRipple(ripple, displayBounds);
    });

    public void ClearClickRipples() => RunOnUi(() =>
    {
        _clickEffectLayer.Clear();
        _transientEffects.SyncVisibilityOnUi();
    });

    internal void PruneExpiredClickRipples() => RunOnUi(() =>
    {
        if (!_isDisposed && _clickEffectLayer.HasActiveRipples)
            _clickEffectLayer.RenderFrameAtForTesting(DateTimeOffset.UtcNow);
    });

    internal void DismissInkCloseTargetForTesting(InkCloseTarget target) => RunOnUi(() =>
    {
        _inkCloseController.DismissDirectForTesting(target);
    });

    internal bool SetShapeGroupForTesting(string shapeId, string group) => RunOnUi(() =>
    {
        var shape = _shapes.FirstOrDefault(s =>
            string.Equals(s.Id, shapeId, StringComparison.OrdinalIgnoreCase) &&
            IsShapeVisibleForActiveDisplay(s));
        if (shape is null)
            return false;
        shape.Group = string.IsNullOrWhiteSpace(group) ? null : group.Trim();
        CommitSceneChangeOnUi();
        return true;
    });

    internal IReadOnlyList<InkCloseShapeDescriptor> GetVisibleDesktopShapeDescriptorsForTesting() => RunOnUi(GetVisibleDesktopShapeDescriptorsOnUi);
    internal IReadOnlyList<InkCloseLabelDescriptor> GetVisibleDesktopLabelDescriptorsForTesting() => RunOnUi(GetVisibleDesktopLabelDescriptorsOnUi);
    internal IReadOnlyList<InkClosePlatterDescriptor> GetVisibleDesktopPlatterDescriptorsForTesting() => RunOnUi(GetVisibleDesktopPlatterDescriptorsOnUi);
    internal nint EnsureHandleForTesting() => RunOnUi(() =>
    {
        EnsureOverlayWindowReadyOnUi();
        return new WindowInteropHelper(this).Handle;
    });

    internal int ActivePreviewShapeCountForTesting => RunOnUi(() => _previewShapesByKey.Count);

    internal IReadOnlyList<string> GetVisibleShapeIds() => RunOnUi(() =>
        EnumerateEffectiveShapesOnUi().Where(IsShapeVisibleForActiveDisplay).Select(static s => s.Id).ToArray());

    internal IReadOnlyList<(string Id, string Kind, int? OwnerPid)> GetVisibleShapeSummariesForTesting() => RunOnUi(() =>
        EnumerateEffectiveShapesOnUi().Where(IsShapeVisibleForActiveDisplay).Select(static s => (s.Id, s.Kind, s.OwnerPid)).ToArray());

    private IEnumerable<ShapeSceneItem> EnumerateEffectiveShapesOnUi()
    {
        if (_previewShapesByKey.Count == 0)
        {
            foreach (var s in _shapes)
                yield return s;
            yield break;
        }
        var yielded = new HashSet<DrawnShapeSemanticKey>();
        foreach (var s in _shapes)
        {
            yielded.Add(s.SemanticKey);
            yield return _previewShapesByKey.TryGetValue(s.SemanticKey, out var preview) ? preview : s;
        }
        foreach (var kv in _previewShapesByKey)
        {
            if (!yielded.Contains(kv.Key))
                yield return kv.Value;
        }
    }

    internal IReadOnlyList<string> GetVisibleLabelIds() => RunOnUi(() =>
        _labels.Where(l => IsLabelVisibleForActiveApp(l) && IsLabelVisibleForActiveDisplay(l)).Select(static l => l.Id).ToArray());

    internal IReadOnlyList<string> GetVisiblePlatterIds() => RunOnUi(() =>
        _platters.Where(IsPlatterVisibleForActiveDisplay).Select(static p => p.Id).ToArray());

    internal IReadOnlyList<string> GetShapeIdsForDisplay(nint displayHandle) => RunOnUi(() =>
        _shapes.Where(s => s.DisplayHandle == displayHandle).Select(static s => s.Id).ToArray());

    /// <summary>
    /// Current active external (non-Skydive) application PID used to scope visibility of desktop `ink text1` pills
    /// (`null` in headless tests keeps all desktop pills visible, matching macOS PR #25).
    /// </summary>
    public int? ActiveExternalAppPid
    {
        get => _activeExternalAppPid;
        set
        {
            int? normalized = value is > 0 && value != Environment.ProcessId ? value : null;
            RunOnUi(() =>
            {
                if (_activeExternalAppPid == normalized)
                    return;
                _inkCloseController.HideImmediately();
                _activeExternalAppPid = normalized;
                if (_labels.Any(static l => (l.IsInkText || l.TrackFace) && string.IsNullOrWhiteSpace(l.CanvasId)) ||
                    _shapes.Any(static s => s.TrackFace && string.IsNullOrWhiteSpace(s.CanvasId)) ||
                    _previewShapesByKey.Values.Any(static s => s.TrackFace && string.IsNullOrWhiteSpace(s.CanvasId)))
                    CommitSceneChangeOnUi();
                else
                    SyncHoverMonitorOnUi();
            });
        }
    }

    public bool Capturable
    {
        get => _capturable;
        set => ApplyCaptureAffinity(value);
    }

    public void ApplyCaptureAffinity(bool capturable)
    {
        _capturable = capturable;
        RunOnUi(() =>
        {
            if (_isDisposed)
                return;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != nint.Zero)
                ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, capturable);
            _inkCloseController.ApplyCaptureAffinity(capturable);
        });
    }

    public DesktopCanvasWindow()
    {
        ShowActivated = false;
        ShowInTaskbar = false;
        Focusable = false;
        IsHitTestVisible = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        FontFamily = UiFontFamily;

        _canvasLayer = CreateLayerCanvas();
        _platterLayer = CreateLayerCanvas();
        _shapeLayer = CreateLayerCanvas();
        _labelLayer = CreateLayerCanvas();
        _cardLayer = CreateLayerCanvas();

        _transientEffects = new TransientEffectsOverlayWindow(() => _activeDisplayBoundsPhys);
        _highlightLayer = _transientEffects.HighlightLayer;
        _clickEffectLayer = _transientEffects.ClickEffectLayer;
        _exitingLabelLayer = _transientEffects.ExitingLabelLayer;

        _ephemeralInkDismissTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
        _ephemeralInkDismissTimer.Tick += OnEphemeralInkDismissTimerTick;

        _inkCloseController = new InkCloseHoverController(
            Dispatcher,
            getShapes: GetVisibleDesktopShapeDescriptorsOnUi,
            getLabels: GetVisibleDesktopLabelDescriptorsOnUi,
            getActiveDisplayBoundsPhysical: GetActiveDisplayOverlayBoundsPhysicalOnUi,
            getDpiScale: () => GetActiveMonitorDpiScaleOnUi(_activeDisplayHandle),
            getActiveDisplayWorkAreaPhysical: GetActiveDisplayWorkAreaOverlayPhysicalOnUi,
            getVisibleDesktopPlattersPhysical: GetVisibleDesktopPlatterRectsPhysicalOnUi,
            getVisibleDesktopPlatterDescriptorsPhysical: GetVisibleDesktopPlatterDescriptorsOnUi);
        _inkCloseController.ShapeGroupDismissed += OnInkCloseShapeGroupDismissedOnUi;
        _inkCloseController.LabelDismissed += OnInkCloseLabelDismissedOnUi;
        _inkCloseController.LabelDismissedWithSource += OnInkCloseLabelDismissedWithSourceOnUi;
        _inkCloseController.LabelDismissedWithSourceAndDisplay += OnInkCloseLabelDismissedWithSourceAndDisplayOnUi;
        _inkCloseController.LabelDismissedWithSourceDisplayAndOwner += OnInkCloseLabelDismissedWithSourceDisplayAndOwnerOnUi;
        _inkCloseController.PlatterDismissed += OnInkClosePlatterDismissedOnUi;
        _inkCloseController.PlatterDismissedWithOwner += OnInkClosePlatterDismissedWithOwnerOnUi;

        _rootGrid = new Grid
        {
            IsHitTestVisible = false,
            Background = Brushes.Transparent,
            ClipToBounds = true
        };
        _rootGrid.Children.Add(_canvasLayer);
        _rootGrid.Children.Add(_platterLayer);
        _rootGrid.Children.Add(_shapeLayer);
        _rootGrid.Children.Add(_labelLayer);
        _rootGrid.Children.Add(_cardLayer);

        Content = _rootGrid;
    }

    private double GetActiveMonitorDpiScaleOnUi(nint displayHandle)
    {
        var (m11, m22) = GetDeviceToDipScaleOnUi();
        return GetActiveMonitorDpiScaleOnUi(displayHandle, m11, m22);
    }

    internal double? ActiveMonitorDpiScaleOverrideForTesting { get; set; }

    private double GetActiveMonitorDpiScaleOnUi(nint displayHandle, double fallbackM11, double fallbackM22)
    {
        if (ActiveMonitorDpiScaleOverrideForTesting is { } forced && double.IsFinite(forced) && forced >= 0.75)
            return forced;
        if (ScreenCaptureService.TryGetMonitorDpiScaleExact(displayHandle) is { } monitorScale &&
            double.IsFinite(monitorScale) && monitorScale >= 0.75)
        {
            return monitorScale;
        }
        double avg = (fallbackM11 + fallbackM22) * 0.5;
        return avg > 0 ? 1.0 / avg : 1.0;
    }

    private void OnInkCloseShapeGroupDismissedOnUi(InkCloseTarget target)
    {
        var (m11, m22) = GetDeviceToDipScaleOnUi();
        double dpiScale = GetActiveMonitorDpiScaleOnUi(_activeDisplayHandle, m11, m22);
        var liveDescriptors = GetVisibleDesktopShapeDescriptorsOnUi();
        if (!InkCloseHitTester.IsLiveShapeTarget(target, liveDescriptors, dpiScale))
            return;

        HashSet<ShapeSceneItem>? exactMembers = null;
        if (target.Members.Count > 0 && target.Members.All(static m => m.Instance is ShapeSceneItem))
        {
            exactMembers = new HashSet<ShapeSceneItem>(ReferenceEqualityComparer.Instance);
            foreach (var m in target.Members)
                exactMembers.Add((ShapeSceneItem)m.Instance!);
        }

        var ids = target.CanonicalIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool MatchesLive(ShapeSceneItem s) =>
            exactMembers is not null
                ? exactMembers.Contains(s)
                : s.CanvasId is null && s.DisplayHandle == target.DisplayHandle &&
                  s.OwnerPid == target.OwnerPid && ids.Contains(s.Id);
        bool MatchesHistory(ShapeSceneItem s) =>
            s.CanvasId is null && s.DisplayHandle == target.DisplayHandle &&
            s.OwnerPid == target.OwnerPid && ids.Contains(s.Id);
        int removedCommitted = _shapes.RemoveAll(MatchesLive);
        bool removedPreview = PrunePreviewShapesOnUi(MatchesLive);
        if (removedCommitted == 0 && !removedPreview)
            return;
        PruneShapeHistoryOnUi(MatchesHistory);
        DesktopStrokesDismissed?.Invoke(target.DisplayHandle ?? 0, target.OwnerPid, ids, ids);
        CommitSceneChangeOnUi();
        ShapeGroupDismissedWithDisplay?.Invoke(ids, target.DisplayHandle);
        ShapeGroupDismissed?.Invoke(ids);
    }

    private void OnInkCloseLabelDismissedOnUi(string labelId) =>
        OnInkCloseLabelDismissedWithSourceAndDisplayOnUi(labelId, null, null);

    private void OnInkClosePlatterDismissedOnUi(string platterId, nint? displayHandle) =>
        OnInkClosePlatterDismissedWithOwnerOnUi(platterId, displayHandle, ownerPid: null, matchOwner: false);

    private void OnInkClosePlatterDismissedWithOwnerOnUi(string platterId, nint? displayHandle, int? ownerPid) =>
        OnInkClosePlatterDismissedWithOwnerOnUi(platterId, displayHandle, ownerPid, matchOwner: true);

    private void OnInkClosePlatterDismissedWithOwnerOnUi(string platterId, nint? displayHandle, int? ownerPid, bool matchOwner)
    {
        if (matchOwner && PlatterDismissedWithOwner is { } ownedHandler)
            ownedHandler(platterId, displayHandle, ownerPid);
        else if (PlatterDismissed is { } handler)
            handler(platterId, displayHandle);
        else
            RemovePlatterAndContainedLabels(platterId, displayHandle, exactDisplayMatch: true, ownerPid: ownerPid, matchOwner: matchOwner);
    }

    private void OnInkCloseLabelDismissedWithSourceOnUi(string labelId, FloatingLabelSource? source) =>
        OnInkCloseLabelDismissedWithSourceDisplayAndOwnerOnUi(labelId, source, null, null, matchOwner: false);

    private void OnInkCloseLabelDismissedWithSourceAndDisplayOnUi(string labelId, FloatingLabelSource? source, nint? displayHandle) =>
        OnInkCloseLabelDismissedWithSourceDisplayAndOwnerOnUi(labelId, source, displayHandle, null, matchOwner: false);

    private void OnInkCloseLabelDismissedWithSourceDisplayAndOwnerOnUi(string labelId, FloatingLabelSource? source, nint? displayHandle, int? ownerPid) =>
        OnInkCloseLabelDismissedWithSourceDisplayAndOwnerOnUi(labelId, source, displayHandle, ownerPid, matchOwner: true);

    private void OnInkCloseLabelDismissedWithSourceDisplayAndOwnerOnUi(string labelId, FloatingLabelSource? source, nint? displayHandle, int? ownerPid, bool matchOwner)
    {
        // PR #109 R1 P1 + PR #129 R1 P2 #3 + PR #141: ALWAYS route through OverlayPresenter subscriber carrying composite
        // `(labelId, source, displayHandle, ownerPid)` so the ink engine and rendered scene stay strictly display/owner scoped.
        if (matchOwner && LabelDismissedWithSourceDisplayAndOwner is { } fullHandler)
        {
            fullHandler(labelId, source, displayHandle, ownerPid);
            return;
        }
        if (LabelDismissedWithSourceAndDisplay is { } dispSourced)
        {
            dispSourced(labelId, source, displayHandle);
            return;
        }
        if (LabelDismissedWithSource is { } sourcedHandler)
        {
            sourcedHandler(labelId, source);
            return;
        }
        if (LabelDismissed is { } handler)
        {
            handler(labelId);
            return;
        }
        RemoveLabel(labelId, source, desktopOnly: true, displayHandle: displayHandle, exactDisplayMatch: true, ownerPid: ownerPid, matchOwner: matchOwner);
    }

    private IReadOnlyList<ShapeSceneItem> GetReconciledVisibleShapesOnUi() =>
        OverlayCollectionReconciler.Reconcile(
            _shapes.Where(IsShapeVisibleForActiveDisplay).ToArray(),
            static s => s.SemanticKey,
            OverlayCollectionReconciler.MaxDrawnShapes,
            static key => (key.CanvasId, key.DisplayHandle));

    private IReadOnlyList<LabelSceneItem> GetReconciledVisibleLabelsOnUi() =>
        OverlayCollectionReconciler.Reconcile(
            _labels.Where(l => IsLabelVisibleForActiveApp(l) && IsLabelVisibleForActiveDisplay(l)).ToArray(),
            static l => l.SemanticKey,
            OverlayCollectionReconciler.MaxFloatingLabels,
            static key => (key.CanvasId, key.DisplayHandle));

    private IReadOnlyList<PlatterSceneItem> GetReconciledVisiblePlattersOnUi() =>
        OverlayCollectionReconciler.Reconcile(
            _platters.Where(IsPlatterVisibleForActiveDisplay).ToArray(),
            static p => p.SemanticKey,
            OverlayCollectionReconciler.MaxGlassPlatters,
            static key => (key.CanvasId, key.DisplayHandle));

    private IReadOnlyList<InkCloseShapeDescriptor> GetVisibleDesktopShapeDescriptorsOnUi()
    {
        var (m11, m22) = GetDeviceToDipScaleOnUi();
        double dpiScale = GetActiveMonitorDpiScaleOnUi(_activeDisplayHandle, m11, m22);
        var reconciled = GetReconciledVisibleShapesOnUi();
        if (_previewShapesByKey.Count == 0)
        {
            return reconciled
                .Where(CanDismissShape)
                .Select(s =>
                {
                    var (dx, dy) = GetFaceOffsetPhysicalOnUi(s.FaceAnchorKey);
                    return s.ToCloseDescriptor(dpiScale, dx, dy);
                })
                .ToArray();
        }

        var result = new List<InkCloseShapeDescriptor>(reconciled.Count + _previewShapesByKey.Count);
        var seen = new HashSet<DrawnShapeSemanticKey>();
        foreach (var shape in reconciled)
        {
            seen.Add(shape.SemanticKey);
            var effective = _previewShapesByKey.TryGetValue(shape.SemanticKey, out var preview) ? preview : shape;
            if (CanDismissShape(effective))
            {
                var (dx, dy) = GetFaceOffsetPhysicalOnUi(effective.FaceAnchorKey);
                result.Add(effective.ToCloseDescriptor(dpiScale, dx, dy));
            }
        }
        foreach (var kv in _previewShapesByKey)
        {
            if (!seen.Contains(kv.Key) && CanDismissShape(kv.Value))
            {
                var (dx, dy) = GetFaceOffsetPhysicalOnUi(kv.Value.FaceAnchorKey);
                result.Add(kv.Value.ToCloseDescriptor(dpiScale, dx, dy));
            }
        }
        return result;
    }

    private bool CanDismissShape(ShapeSceneItem s) => s.CanvasId is null && (s.DisplayHandle ?? 0) == _activeDisplayHandle &&
        (s.OwnerPid is null || s.OwnerPid == _activeExternalAppPid);

    private IReadOnlyList<InkCloseLabelDescriptor> GetVisibleDesktopLabelDescriptorsOnUi() =>
        GetReconciledVisibleLabelsOnUi()
            .Where(static l => string.IsNullOrWhiteSpace(l.CanvasId))
            .Select(l =>
            {
                var (dx, dy) = GetFaceOffsetPhysicalOnUi(l.FaceAnchorKey);
                return l.ToCloseDescriptor(dx, dy);
            })
            .ToArray();

    private IReadOnlyList<OverlayRect> GetVisibleDesktopPlatterRectsPhysicalOnUi() =>
        GetReconciledVisiblePlattersOnUi()
            .Where(static p => string.IsNullOrWhiteSpace(p.CanvasId))
            .Select(static p => p.ScreenBounds)
            .ToArray();

    private IReadOnlyList<InkClosePlatterDescriptor> GetVisibleDesktopPlatterDescriptorsOnUi() =>
        GetReconciledVisiblePlattersOnUi()
            .Where(static p => string.IsNullOrWhiteSpace(p.CanvasId))
            .Select(static p => p.ToCloseDescriptor())
            .ToArray();

    private OverlayRect GetActiveDisplayOverlayBoundsPhysicalOnUi()
    {
        if (_activeDisplayBoundsPhys is { IsValid: true } b)
            return OverlayRect.FromPixelRect(b);

        var work = GetPrimaryWorkAreaPhysical();
        return OverlayRect.FromPixelRect(work);
    }

    private OverlayRect? GetActiveDisplayWorkAreaOverlayPhysicalOnUi()
    {
        if (_activeDisplayWorkAreaOverrideForTesting is { IsValid: true } testWork)
            return OverlayRect.FromPixelRect(testWork);
        if (_activeDisplayHandle != 0 && ScreenCaptureService.TryGetMonitorWorkArea(_activeDisplayHandle, out var queried))
            return OverlayRect.FromPixelRect(queried);
        if (_activeDisplayBoundsPhys is { IsValid: true } bounds)
        {
            var center = new DesktopPixel(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
            var monitorWork = ScreenCaptureService.GetMonitorWorkAreaForPoint(center);
            if (monitorWork.IsValid)
                return OverlayRect.FromPixelRect(monitorWork);
        }
        var primary = GetPrimaryWorkAreaPhysical();
        return primary.IsValid ? OverlayRect.FromPixelRect(primary) : null;
    }

    private static Canvas CreateLayerCanvas() => new()
    {
        IsHitTestVisible = false,
        Background = Brushes.Transparent,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch
    };

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!_isDisposed && HasAnyVisibleItems())
        {
            SyncSurfaceBoundsOnUi();
            RenderSceneOnUi();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _ephemeralInkDismissTimer.Stop();
        _ephemeralInkDismissTimer.Tick -= OnEphemeralInkDismissTimerTick;
        _armedEphemeralDismissDeadlineSec = null;
        _ephemeralInkDeadlines.Clear();
        _isDisposed = true;
        _faceOffsetsPhys.Clear();
        _lastReconciledFaceAnchorSignature = string.Empty;
        FaceAnchorsChanged?.Invoke([], null);
        UninstallLeftClickHookOnUi();
        _inkCloseController.Dispose();
        _transientEffects.Dispose();
        base.OnClosed(e);
    }

    private T RunOnUi<T>(Func<T> func)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished || _isDisposed)
            return default!;
        if (Dispatcher.CheckAccess())
            return func();
        return Dispatcher.Invoke(func);
    }

    private void RunOnUi(Action action)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished || _isDisposed)
            return;
        if (Dispatcher.CheckAccess())
            action();
        else
            Dispatcher.Invoke(action);
    }

    public string AddHighlight(HighlightAction action, int? ownerPid = null) => RunOnUi(() =>
    {
        double x1 = Math.Min(action.X1, action.X2);
        double y1 = Math.Min(action.Y1, action.Y2);
        double x2 = Math.Max(action.X1, action.X2);
        double y2 = Math.Max(action.Y1, action.Y2);

        string id = string.IsNullOrWhiteSpace(action.Id) ? $"hl-{_nextHighlightSeq++}" : action.Id.Trim();
        var item = new HighlightSceneItem(id, x1, y1, x2, y2, action.Label, action.Color, _activeDisplayHandle, ownerPid);

        int existingIndex = _highlights.FindIndex(h => h.DisplayHandle == _activeDisplayHandle &&
            string.Equals(h.Id, id, StringComparison.OrdinalIgnoreCase));
        if (existingIndex >= 0)
            _highlights[existingIndex] = item;
        else
        {
            _highlights.Add(item);
            TrimCanonicalListByActiveScope(_highlights, h => h.DisplayHandle == _activeDisplayHandle, MaxHighlights);
        }

        CommitSceneChangeOnUi(persistentChanged: false);
        return id;
    });

    public int ClearHighlights() => RunOnUi(() =>
    {
        int removed = _highlights.Count;
        if (removed == 0) return 0;
        _highlights.Clear();
        CommitSceneChangeOnUi(persistentChanged: false);
        return removed;
    });

    public string ShowCard(ShowCardAction action, int? ownerPid = null) => RunOnUi(() =>
    {
        string id = string.IsNullOrWhiteSpace(action.Id) ? $"card-{_nextCardSeq++}" : action.Id.Trim();
        var item = new CardSceneItem(id, action.Title ?? string.Empty, action.Body ?? string.Empty, action.Badge, _activeDisplayHandle, ownerPid);

        int existingIndex = _cards.FindIndex(c => c.DisplayHandle == _activeDisplayHandle &&
            string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        if (existingIndex >= 0)
            _cards[existingIndex] = item;
        else
        {
            _cards.Add(item);
            TrimCanonicalListByActiveScope(_cards, c => c.DisplayHandle == _activeDisplayHandle, MaxCards);
        }

        CommitSceneChangeOnUi();
        return id;
    });

    public int ClearCards() => RunOnUi(() =>
    {
        int removed = _cards.Count;
        if (removed == 0) return 0;
        _cards.Clear();
        CommitSceneChangeOnUi();
        return removed;
    });

    internal string? FindEnclosingCanvasId(double physX, double physY) => RunOnUi(() =>
    {
        for (int i = _canvases.Count - 1; i >= 0; i--)
        {
            var c = _canvases[i];
            if (!MatchesActiveDisplay(c.DisplayHandle, null))
                continue;
            if (physX >= c.X && physX <= c.X + c.Width && physY >= c.Y && physY <= c.Y + c.Height)
                return c.Id;
        }
        return null;
    });

    public string AddLabel(
        LabelAction action,
        int? attachedAppPid = null,
        double? pictureX = null,
        double? pictureY = null,
        double? pictureWidth = null,
        double? pictureHeight = null,
        double? pictureFontSize = null,
        double desktopLeft = 0,
        double desktopTop = 0,
        double desktopWidth = 1280,
        double desktopHeight = 720,
        bool isStreaming = false,
        string? persistentName = null,
        bool hasAutoContrast = false,
        Guid? inkId = null,
        bool allowImplicitCanvasAttachment = true) => RunOnUi(() =>
    {
        string id = AllocateId(action.Id, "label", ref _nextLabelSeq, candidate =>
        {
            bool Taken(LabelSceneItem l) => string.Equals(l.Id, candidate, StringComparison.OrdinalIgnoreCase) ||
                                           string.Equals(l.PersistentName, candidate, StringComparison.OrdinalIgnoreCase);
            return _labels.Any(Taken) || _stashedFormalLabelsByStreamingId.Values.Any(list => list.Any(Taken));
        });
        string? effectiveCanvasId = !string.IsNullOrWhiteSpace(action.CanvasId)
            ? action.CanvasId.Trim()
            : (allowImplicitCanvasAttachment && action.IsInkText ? FindEnclosingCanvasId(action.X, action.Y) : null);
        int? effectiveAttachedPid = effectiveCanvasId is null && attachedAppPid is > 0 && attachedAppPid != Environment.ProcessId
            ? attachedAppPid
            : null;

        double picX = pictureX ?? action.X;
        double picY = pictureY ?? action.Y;
        double picW = pictureWidth is > 0 ? pictureWidth.Value : 1280.0;
        double picH = pictureHeight is > 0 ? pictureHeight.Value : 720.0;
        double picFont = pictureFontSize is > 0 ? pictureFontSize.Value : (action.Size ?? (action.IsInkText ? 17.0 : 17.0));
        double deskW = desktopWidth > 0 ? desktopWidth : picW;
        double deskH = desktopHeight > 0 ? desktopHeight : picH;

        var item = new LabelSceneItem(
            id,
            action.X,
            action.Y,
            action.Text ?? string.Empty,
            action.Color,
            action.Style,
            action.Size,
            action.Emphasized,
            action.Background,
            effectiveCanvasId,
            action.IsInkText,
            action.BackgroundEnabled,
            effectiveAttachedPid,
            picX,
            picY,
            picW,
            picH,
            picFont,
            desktopLeft,
            desktopTop,
            deskW,
            deskH,
            DisplayHandle: effectiveCanvasId is null && _activeDisplayHandle != 0 ? _activeDisplayHandle : null,
            IsStreaming: isStreaming,
            PersistentName: persistentName,
            HasAutoContrast: hasAutoContrast,
            InkId: inkId,
            TrackFace: action.TrackFace && effectiveCanvasId is null);

        var discarded = new List<LabelSceneItem>();
        // PR #25 + #50: overlap replacement for `ink text1` entries using estimated picture-space pill bounds.
        // While streaming (`isStreaming == true`), stash overlapping formal committed labels rather than deleting them
        // permanently so cancelling/aborting before finalization restores prior formal labels cleanly!
        if (item.IsInkText)
        {
            var newBounds = InkTextLayout.EstimatePictureBounds(
                item.PictureX, item.PictureY, item.Text, item.PictureFontSize, item.BackgroundEnabled, item.PictureWidth);
            OverlayRect? newPhysBoundsCache = null;
            double m11 = 1.0, m22 = 1.0;
            bool dpiLoaded = false;
            OverlayRect GetActualPhysicalRect(LabelSceneItem l)
            {
                if (!dpiLoaded)
                {
                    var dpi = VisualTreeHelper.GetDpi(this);
                    m11 = 1.0 / Math.Max(0.25, dpi.DpiScaleX);
                    m22 = 1.0 / Math.Max(0.25, dpi.DpiScaleY);
                    dpiLoaded = true;
                }
                return ResolveLabelLayoutPhysicalOnUi(l, m11, m22).EstimatedRect;
            }

            bool IntersectsItem(LabelSceneItem candidate)
            {
                // PR #167 R1/R2: Desktop `ink text1` pills ALWAYS compare their actual WPF physical layout
                // rectangles (measured via TextBlock.Measure with exact 16/7 vs 16/11 padding & trailing dot)
                // so same-frame 4-line cards and soft-wrapped tokens never miss overlap or leak hidden timers!
                if (item.CanvasId is null)
                {
                    var a = newPhysBoundsCache ??= GetActualPhysicalRect(item);
                    var b = GetActualPhysicalRect(candidate);
                    return a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;
                }
                var candPic = InkTextLayout.EstimatePictureBounds(
                    candidate.PictureX, candidate.PictureY, candidate.Text, candidate.PictureFontSize, candidate.BackgroundEnabled, candidate.PictureWidth);
                return candPic.Intersects(newBounds);
            }

            List<LabelSceneItem>? stash = null;
            if (isStreaming && _stashedFormalLabelsByStreamingId.TryGetValue(id, out var existingStash))
                stash = existingStash;

            for (int i = _labels.Count - 1; i >= 0; i--)
            {
                var existing = _labels[i];
                if (!existing.IsInkText || string.Equals(existing.Id, id, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.Equals(existing.CanvasId, item.CanvasId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (existing.CanvasId is null && existing.DisplayHandle != item.DisplayHandle)
                    continue;
                if (!InkTextLayout.IsAttachmentVisible(existing.AttachedAppPid, item.AttachedAppPid))
                    continue;
                if (existing.PersistentName is { } name &&
                    (isStreaming || !string.Equals(name, item.PersistentName, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (existing.PersistentName is not null || IntersectsItem(existing))
                {
                    if (isStreaming && !existing.IsStreaming)
                    {
                        stash ??= [];
                        if (!stash.Any(s => s.SemanticKey == existing.SemanticKey))
                            stash.Add(existing);
                    }
                    else
                    {
                        DiscardLabelOnUi(existing, discarded);
                    }
                    _animatedLabelKeys.Remove(existing.SemanticKey);
                    _labels.RemoveAt(i);
                }
            }

            if (isStreaming)
            {
                if (stash is { Count: > 0 })
                    _stashedFormalLabelsByStreamingId[id] = stash;
            }
            else if (_stashedFormalLabelsByStreamingId.Remove(id, out var finalizedStash) && finalizedStash is { Count: > 0 })
            {
                // PR #127 Round-1 P1 #1 + v1.57 #167 R1 P1 #2: Restore only non-expired stashed formal labels
                // that no longer intersect the finalized bounds; retire already-expired stashed replies immediately!
                double restoreNow = NowSeconds();
                foreach (var stashed in finalizedStash)
                {
                    if (IsEphemeralDesktopTurnReply(stashed) &&
                        (!_ephemeralInkDeadlines.TryGetValue(stashed.SemanticKey, out var stashedEntry) ||
                         stashedEntry.DeadlineSec <= restoreNow + 1e-6))
                    {
                        _ephemeralInkDeadlines.Remove(stashed.SemanticKey);
                        DiscardLabelOnUi(stashed, discarded);
                        continue;
                    }
                    if (_labels.Any(l => l.SemanticKey == stashed.SemanticKey))
                        continue;
                    if (!IntersectsItem(stashed))
                        _labels.Add(stashed);
                    else
                        DiscardLabelOnUi(stashed, discarded);
                }
            }
        }

        string? explicitNamedId = !isStreaming
            ? (item.IsInkText
                ? (!string.IsNullOrWhiteSpace(persistentName) ? persistentName.Trim() : null)
                : (!string.IsNullOrWhiteSpace(action.Id) ? action.Id.Trim() : null))
            : null;
        if (explicitNamedId is not null)
        {
            ReplaceCrossKindSameIdOnUi(
                explicitNamedId,
                item.CanvasId,
                item.DisplayHandle,
                item.AttachedAppPid,
                removeShapes: true,
                removeLabels: true,
                removePlatters: true,
                notifyStroke: true,
                discarded: discarded,
                preserveLabelSource: item.Source);
        }

        int existingIndex = _labels.FindIndex(l => l.SemanticKey == item.SemanticKey);
        if (existingIndex >= 0)
        {
            var prior = _labels[existingIndex];
            _labels.RemoveAt(existingIndex);
            _ephemeralInkDeadlines.Remove(prior.SemanticKey);
            if (!isStreaming && !prior.IsStreaming && prior.InkId != item.InkId)
                DiscardLabelOnUi(prior, discarded);
        }
        else if (!_labelAppearTimesSec.ContainsKey(item.SemanticKey))
            _labelAppearTimesSec[item.SemanticKey] = NowSeconds();
        _labels.Add(item);
        // Codex R2 P1: Streaming previews must NEVER evict committed formal labels at the 48-label cap!
        if (!isStreaming)
            TrimCanonicalListByActiveScope(_labels, l => !l.IsStreaming &&
                SameScope(l.CanvasId, l.DisplayHandle, item.CanvasId, item.DisplayHandle),
                OverlayCollectionReconciler.MaxFloatingLabels, evicted => DiscardLabelOnUi(evicted, discarded));

        if (IsEphemeralDesktopTurnReply(item))
            ScheduleEphemeralInkDismissOnUi(item);
        else
            _ephemeralInkDeadlines.Remove(item.SemanticKey);

        CommitSceneChangeOnUi();
        if (discarded.Count > 0)
            NotifyRemovedInkOnUi(discarded);
        return id;
    });

    private double NowSeconds() => MonotonicClockForTesting?.Invoke() ?? MonotonicNowSeconds();

    private static bool IsEphemeralDesktopTurnReply(LabelSceneItem item) =>
        item.IsInkText &&
        !item.IsStreaming &&
        string.IsNullOrWhiteSpace(item.CanvasId) &&
        string.IsNullOrWhiteSpace(item.PersistentName);

    private void ScheduleEphemeralInkDismissOnUi(LabelSceneItem item)
    {
        double dwell = AutoDismissPolicy.DwellDuration(item.Text);
        double deadline = NowSeconds() + dwell;
        ulong token = ++_ephemeralInkDismissTokenCounter;
        _ephemeralInkDeadlines[item.SemanticKey] = new EphemeralInkDismissEntry(
            token, deadline, dwell, item.InkId, item.DisplayHandle);
    }

    private List<LabelSceneItem> PruneExpiredEphemeralInkTextsOnUi(bool animate)
    {
        if (_isDisposed || _pruningExpiredEphemeral || _ephemeralInkDeadlines.Count == 0)
            return [];

        double now = NowSeconds();
        var dueKeys = new HashSet<FloatingLabelSemanticKey>();
        foreach (var (key, entry) in _ephemeralInkDeadlines)
        {
            if (entry.DeadlineSec <= now + 1e-6)
                dueKeys.Add(key);
        }

        if (dueKeys.Count == 0)
            return [];

        _pruningExpiredEphemeral = true;
        try
        {
            foreach (var key in dueKeys)
                _ephemeralInkDeadlines.Remove(key);

            return PruneLabelsOnUi(
                l => dueKeys.Contains(l.SemanticKey) && IsEphemeralDesktopTurnReply(l),
                animate: animate);
        }
        finally
        {
            _pruningExpiredEphemeral = false;
        }
    }

    private void ReconcileEphemeralInkDeadlinesOnUi()
    {
        var expired = PruneExpiredEphemeralInkTextsOnUi(animate: true);

        if (_ephemeralInkDeadlines.Count > 0)
        {
            var liveEligibleKeys = new HashSet<FloatingLabelSemanticKey>();
            foreach (var l in _labels)
            {
                if (IsEphemeralDesktopTurnReply(l))
                    liveEligibleKeys.Add(l.SemanticKey);
            }
            foreach (var stashedList in _stashedFormalLabelsByStreamingId.Values)
            {
                foreach (var l in stashedList)
                {
                    if (IsEphemeralDesktopTurnReply(l))
                        liveEligibleKeys.Add(l.SemanticKey);
                }
            }

            foreach (var key in _ephemeralInkDeadlines.Keys.ToArray())
            {
                if (!liveEligibleKeys.Contains(key))
                    _ephemeralInkDeadlines.Remove(key);
            }
        }

        RescheduleEphemeralInkDismissTimerOnUi();
        if (expired.Count > 0)
            NotifyRemovedInkOnUi(expired);
    }

    private void RescheduleEphemeralInkDismissTimerOnUi()
    {
        if (_isDisposed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished || _ephemeralInkDeadlines.Count == 0)
        {
            _ephemeralInkDismissTimer.Stop();
            _armedEphemeralDismissDeadlineSec = null;
            return;
        }

        double minDeadline = double.PositiveInfinity;
        foreach (var entry in _ephemeralInkDeadlines.Values)
        {
            if (entry.DeadlineSec < minDeadline)
                minDeadline = entry.DeadlineSec;
        }

        // PR #167 R1 P1 #2: Keep the active timer running untouched when the earliest deadline has not changed
        // so high-frequency streaming commits can NEVER starve or push back expiration!
        if (_ephemeralInkDismissTimer.IsEnabled &&
            _armedEphemeralDismissDeadlineSec is { } armed &&
            Math.Abs(armed - minDeadline) <= 1e-6)
        {
            return;
        }

        double remaining = minDeadline - NowSeconds();
        double clampedSec = Math.Clamp(double.IsFinite(remaining) ? remaining : 6.0, 0.015, 3600.0);
        _ephemeralInkDismissTimer.Stop();
        _ephemeralInkDismissTimer.Interval = TimeSpan.FromSeconds(clampedSec);
        _armedEphemeralDismissDeadlineSec = minDeadline;
        _ephemeralTimerStartCountForTesting++;
        _ephemeralInkDismissTimer.Start();
    }

    private void OnEphemeralInkDismissTimerTick(object? sender, EventArgs e)
    {
        _ephemeralInkDismissTimer.Stop();
        _armedEphemeralDismissDeadlineSec = null;
        if (_isDisposed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        _ = ExpireDueEphemeralInkTextsOnUi();
    }

    private int ExpireDueEphemeralInkTextsOnUi()
    {
        if (_isDisposed || _ephemeralInkDeadlines.Count == 0)
        {
            _ephemeralInkDismissTimer.Stop();
            _armedEphemeralDismissDeadlineSec = null;
            return 0;
        }

        var removed = PruneExpiredEphemeralInkTextsOnUi(animate: true);
        if (removed.Count > 0)
        {
            CommitSceneChangeOnUi();
            NotifyRemovedInkOnUi(removed);
        }
        else
        {
            RescheduleEphemeralInkDismissTimerOnUi();
        }
        return removed.Count;
    }

    /// <summary>
    /// Cancels a specific unfinalized streaming <c>ink text1</c> label (<c>IsStreaming == true</c>),
    /// restores any overlapping formal labels stashed when that preview started, and fades out smoothly (PR #50).
    /// </summary>
    public bool CancelStreamingInkText(string id) => RunOnUi(() =>
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;
        string trimmed = id.Trim();
        var departing = _labels.Where(l => l.IsStreaming && string.Equals(l.Id, trimmed, StringComparison.OrdinalIgnoreCase)).ToList();
        bool hadStash = _stashedFormalLabelsByStreamingId.ContainsKey(trimmed);
        if (departing.Count == 0 && !hadStash)
            return false;

        foreach (var item in departing)
        {
            _labels.Remove(item);
            _animatedLabelKeys.Remove(item.SemanticKey);
        }
        var expiredStashed = RestoreStashedFormalLabelsOnUi(trimmed);
        if (departing.Count > 0)
            StartExitForLabelsOnUi(departing);
        CommitSceneChangeOnUi();
        if (expiredStashed.Count > 0)
            NotifyRemovedInkOnUi(expiredStashed);
        return true;
    });

    /// <summary>
    /// Cancels all unfinalized streaming <c>ink text1</c> previews across all displays and restores
    /// any stashed formal labels without disturbing already-finalized pills (PR #50).
    /// </summary>
    public IReadOnlyList<string> CancelAllStreamingInkTexts() => RunOnUi(() =>
    {
        var departing = _labels.Where(static l => l.IsStreaming).ToList();
        var stashOnlyIds = _stashedFormalLabelsByStreamingId.Keys.ToList();
        if (departing.Count == 0 && stashOnlyIds.Count == 0)
            return (IReadOnlyList<string>)Array.Empty<string>();

        var removedIds = new List<string>(departing.Count);
        var expiredStashed = new List<LabelSceneItem>();
        foreach (var item in departing)
        {
            _labels.Remove(item);
            _animatedLabelKeys.Remove(item.SemanticKey);
            removedIds.Add(item.Id);
            expiredStashed.AddRange(RestoreStashedFormalLabelsOnUi(item.Id));
        }
        foreach (string orphanId in stashOnlyIds)
            expiredStashed.AddRange(RestoreStashedFormalLabelsOnUi(orphanId));

        if (departing.Count > 0)
            StartExitForLabelsOnUi(departing);
        CommitSceneChangeOnUi();
        if (expiredStashed.Count > 0)
            NotifyRemovedInkOnUi(expiredStashed);
        return (IReadOnlyList<string>)removedIds;
    });

    private List<LabelSceneItem> RestoreStashedFormalLabelsOnUi(string streamingId)
    {
        if (!_stashedFormalLabelsByStreamingId.Remove(streamingId, out var stashed) || stashed.Count == 0)
            return [];
        var expired = new List<LabelSceneItem>();
        double now = NowSeconds();
        foreach (var prior in stashed)
        {
            if (IsEphemeralDesktopTurnReply(prior) &&
                (!_ephemeralInkDeadlines.TryGetValue(prior.SemanticKey, out var entry) ||
                 entry.DeadlineSec <= now + 1e-6))
            {
                _ephemeralInkDeadlines.Remove(prior.SemanticKey);
                DiscardLabelOnUi(prior, expired);
                continue;
            }
            if (!_labels.Any(l => l.SemanticKey == prior.SemanticKey))
                _labels.Add(prior);
        }
        return expired;
    }

    /// <summary>
    /// Retires transient turn replies on every display. Named ink and canvas contents are not turn replies.
    /// </summary>
    public IReadOnlyList<string> ClearDesktopInkTexts() => RunOnUi(() =>
    {
        bool removedStashed = false;
        foreach (string key in _stashedFormalLabelsByStreamingId.Keys.ToArray())
        {
            var priorList = _stashedFormalLabelsByStreamingId[key];
            var keptStashed = priorList
                .Where(static l => !l.IsInkText || l.PersistentName is not null || l.CanvasId is not null)
                .ToList();
            if (keptStashed.Count != priorList.Count)
                removedStashed = true;
            if (keptStashed.Count == 0)
                _stashedFormalLabelsByStreamingId.Remove(key);
            else
                _stashedFormalLabelsByStreamingId[key] = keptStashed;
        }

        var departing = _labels.Where(static l => l.IsInkText && l.PersistentName is null && l.CanvasId is null).ToList();
        if (departing.Count == 0)
        {
            if (removedStashed)
                ReconcileEphemeralInkDeadlinesOnUi();
            return (IReadOnlyList<string>)Array.Empty<string>();
        }

        var removedIds = new List<string>(departing.Count);
        foreach (var item in departing)
        {
            _labels.Remove(item);
            _animatedLabelKeys.Remove(item.SemanticKey);
            _stashedFormalLabelsByStreamingId.Remove(item.Id);
            removedIds.Add(item.Id);
        }

        StartExitForLabelsOnUi(departing);
        CommitSceneChangeOnUi();
        return (IReadOnlyList<string>)removedIds;
    });

    /// <summary>
    /// Plain left-click hit test in picture coordinates: dismisses the topmost visible desktop `ink text1` pill
    /// whose estimated pill bounds (expanded by <paramref name="tolerance"/>) contain (picX, picY) (PR #25).
    /// </summary>
    public string? DismissDesktopInkTextAtPicture(double picX, double picY, double tolerance = 8.0) => RunOnUi(() =>
    {
        if (!double.IsFinite(picX) || !double.IsFinite(picY))
            return null;

        var (m11, m22) = GetDeviceToDipScaleOnUi();
        LabelSceneItem? toleranceMatch = null;
        for (int i = _labels.Count - 1; i >= 0; i--)
        {
            var entry = _labels[i];
            if (!entry.IsInkText || entry.CanvasId is not null || !IsLabelVisibleForActiveDisplay(entry))
                continue;
            if (!InkTextLayout.IsAttachmentVisible(entry.AttachedAppPid, _activeExternalAppPid))
                continue;

            bool exactHit;
            bool tolHit;
            if (entry.PictureWidth > 0 && entry.PictureHeight > 0 && entry.DesktopWidth > 0 && entry.DesktopHeight > 0)
            {
                double sx = entry.DesktopWidth / entry.PictureWidth;
                double sy = entry.DesktopHeight / entry.PictureHeight;
                var physPt = new OverlayPoint(entry.DesktopLeft + picX * sx, entry.DesktopTop + picY * sy);
                double tolPhys = Math.Max(0.0, tolerance) * ((sx + sy) * 0.5);
                var rawRect = ResolveLabelLayoutPhysicalOnUi(entry, m11, m22).EstimatedRect;
                var (ldx, ldy) = GetFaceOffsetPhysicalOnUi(entry.FaceAnchorKey);
                var rect = ldx == 0.0 && ldy == 0.0
                    ? rawRect
                    : new OverlayRect(rawRect.Left + ldx, rawRect.Top + ldy, rawRect.Width, rawRect.Height);
                exactHit = rect.Contains(physPt);
                tolHit = !exactHit && tolPhys > 0.0 && rect.InsetBy(-tolPhys, -tolPhys).Contains(physPt);
            }
            else
            {
                var (ldx, ldy) = GetFaceOffsetPhysicalOnUi(entry.FaceAnchorKey);
                var baseRect = InkTextLayout.EstimatePictureBounds(
                    entry.PictureX + ldx, entry.PictureY + ldy, entry.Text, entry.PictureFontSize, entry.BackgroundEnabled, entry.PictureWidth);
                exactHit = baseRect.Contains(picX, picY);
                tolHit = !exactHit && tolerance > 0.0 && baseRect.Inflate(tolerance, tolerance).Contains(picX, picY);
            }
            if (exactHit)
            {
                DismissLabelOnUi(entry);
                return entry.Id;
            }
            if (toleranceMatch is null && tolHit)
                toleranceMatch = entry;
        }

        if (toleranceMatch is not null)
        {
            DismissLabelOnUi(toleranceMatch);
            return toleranceMatch.Id;
        }

        return null;
    });

    /// <summary>
    /// Plain left-click hit test in physical desktop pixel coordinates (used by the non-blocking WH_MOUSE_LL hook):
    /// uses the unified taskbar-clamped <see cref="FloatingLabelLayoutResolver"/> physical rect (aligned with PR #109)
    /// so rendered pill bounds and click-to-dismiss hit testing never disagree near the taskbar or platters.
    /// </summary>
    public string? DismissDesktopInkTextAtPhysical(
        double physX,
        double physY,
        double tolerancePic = 8.0,
        bool toleranceIsPhysical = false) => RunOnUi(() =>
    {
        if (!double.IsFinite(physX) || !double.IsFinite(physY))
            return null;

        var (m11, m22) = GetDeviceToDipScaleOnUi();
        double targetDpiScale = GetActiveMonitorDpiScaleOnUi(_activeDisplayHandle, m11, m22);
        double tolPhys = toleranceIsPhysical
            ? Math.Max(0.0, tolerancePic)
            : Math.Max(0.0, tolerancePic) * targetDpiScale;
        var clickPt = new OverlayPoint(physX, physY);

        var visibleLabels = GetReconciledVisibleLabelsOnUi();
        LabelSceneItem? toleranceMatch = null;
        for (int i = visibleLabels.Count - 1; i >= 0; i--)
        {
            var entry = visibleLabels[i];
            if (!entry.IsInkText || !string.IsNullOrWhiteSpace(entry.CanvasId))
                continue;

            var rawRect = ResolveLabelLayoutPhysicalOnUi(entry, m11, m22).EstimatedRect;
            var (ldx, ldy) = GetFaceOffsetPhysicalOnUi(entry.FaceAnchorKey);
            var rect = ldx == 0.0 && ldy == 0.0
                ? rawRect
                : new OverlayRect(rawRect.Left + ldx, rawRect.Top + ldy, rawRect.Width, rawRect.Height);
            if (rect.Contains(clickPt))
            {
                DismissLabelOnUi(entry);
                return entry.Id;
            }
            if (toleranceMatch is null && tolPhys > 0.0 && rect.InsetBy(-tolPhys, -tolPhys).Contains(clickPt))
                toleranceMatch = entry;
        }

        if (toleranceMatch is not null)
        {
            DismissLabelOnUi(toleranceMatch);
            return toleranceMatch.Id;
        }

        return null;
    });

    internal IReadOnlyList<string> GetVisibleDesktopInkLabelTexts() => RunOnUi(() =>
        _labels
            .Where(l => l.IsInkText && l.CanvasId is null && IsLabelVisibleForActiveDisplay(l) &&
                        InkTextLayout.IsAttachmentVisible(l.AttachedAppPid, _activeExternalAppPid))
            .Select(static l => l.Text)
            .ToArray());

    internal IReadOnlyList<string> GetAllInkLabelTexts() => RunOnUi(() =>
        _labels.Where(static l => l.IsInkText).Select(static l => l.Text).ToArray());

    internal int? GetInkLabelAttachedPid(string text) => RunOnUi(() =>
        _labels.FirstOrDefault(l => l.IsInkText && string.Equals(l.Text, text, StringComparison.Ordinal))?.AttachedAppPid);

    internal IReadOnlyList<string> GetCanvasInkLabelTexts(string canvasId) => RunOnUi(() =>
        _labels
            .Where(l => l.IsInkText && string.Equals(l.CanvasId, canvasId, StringComparison.OrdinalIgnoreCase))
            .Select(static l => l.Text)
            .ToArray());

    public int ClearLabels() => RunOnUi(() =>
    {
        int removed = _labels.Count;
        _stashedFormalLabelsByStreamingId.Clear();
        if (removed == 0) return 0;
        var departing = _labels.ToList();
        _labels.Clear();
        _animatedLabelKeys.Clear();
        StartExitForLabelsOnUi(departing);
        CommitSceneChangeOnUi();
        return removed;
    });

    public string DrawShape(DrawShapeAction action, bool pushUndo = true, bool isPreview = false, int? ownerPid = null) =>
        RunOnUi(() => DrawShapeOnUi(action, pushUndo, isPreview, ownerPid, ResolveShapeCanvasId(action)).Id);

    private string? ResolveShapeCanvasId(DrawShapeAction action) =>
        !string.IsNullOrWhiteSpace(action.CanvasId) ? action.CanvasId.Trim() :
        ShapeSceneItem.IsPenKind(action.Kind) && action.Points is [var first, ..]
            ? FindEnclosingCanvasId(first.X, first.Y) : null;

    // A resolved null is the desktop, not a request to hit-test again after a board moves.
    internal string ProjectStrokeOnUi(DrawShapeAction action, InkStrokeRecord stroke, bool committed) =>
        DrawShapeOnUi(action, committed, !committed, stroke.OwnerPid, stroke.CanvasId, stroke).Id;

    internal ShapeSceneItem? DrawAnimationFrameOnUi(DrawShapeAction action, ShapeSceneItem? previous, int? ownerPid)
    {
        // A clear or replacement between frames retires this exact animation, not its same-ID successor.
        if (previous is not null && (!_shapes.Contains(previous) ||
            (previous.CanvasId is null && (previous.DisplayHandle ?? 0) != _activeDisplayHandle)))
            return null;
        string? canvasId = previous is null ? ResolveShapeCanvasId(action) : previous.CanvasId;
        return DrawShapeOnUi(action, pushUndo: previous is null, isPreview: false, ownerPid, canvasId);
    }

    private ShapeSceneItem DrawShapeOnUi(DrawShapeAction action, bool pushUndo, bool isPreview, int? ownerPid, string? canvasId, InkStrokeRecord? sourceInkStroke = null)
    {
        string kind = string.IsNullOrWhiteSpace(action.Kind) ? "line" : action.Kind.Trim().ToLowerInvariant();
        var pts = action.Points is { Count: > 0 } ? new List<(double X, double Y)>(action.Points) : new List<(double X, double Y)>();
        if (kind == "polyline" && SkydiveWireProtocol.IsVisibleFillToken(action.Fill) &&
            !SkydiveWireProtocol.HasNonZeroPolygonArea(pts))
        {
            throw new AssistantException("Filled polyline requires at least 3 non-collinear points.");
        }

        if (pushUndo)
            PushShapeUndoSnapshotOnUi();

        string id = string.IsNullOrWhiteSpace(action.Id)
            ? (ShapeSceneItem.IsPenKind(kind) ? $"ink_{Guid.NewGuid().ToString("N")[..8]}" : $"shape-{_nextShapeSeq++}")
            : action.Id.Trim();

        var item = new ShapeSceneItem(
            id,
            kind,
            pts,
            action.Radius,
            action.StartAngle,
            action.EndAngle,
            action.Color,
            action.Fill,
            action.StrokeWidth > 0 && double.IsFinite(action.StrokeWidth) ? action.StrokeWidth : 3.0,
            string.IsNullOrWhiteSpace(action.Group) ? null : action.Group.Trim(),
            canvasId,
            displayHandle: canvasId is null && _activeDisplayHandle != 0 ? _activeDisplayHandle : null,
            ownerPid: canvasId is null ? ownerPid : null,
            sourceInkStroke: sourceInkStroke,
            trackFace: action.TrackFace && canvasId is null);

        if (isPreview)
        {
            // Keep uncommitted ink previews isolated from `_shapes` and `_shapeUndoStack` until commit/seal.
            _previewShapesByKey[item.SemanticKey] = item;
            CommitSceneChangeOnUi();
            return item;
        }

        _previewShapesByKey.Remove(item.SemanticKey);

        var crossKindDiscarded = new List<LabelSceneItem>();
        if (!string.IsNullOrWhiteSpace(action.Id))
        {
            ReplaceCrossKindSameIdOnUi(
                action.Id.Trim(),
                item.CanvasId,
                item.DisplayHandle,
                item.OwnerPid,
                removeShapes: false,
                removeLabels: true,
                removePlatters: true,
                notifyStroke: sourceInkStroke is null,
                discarded: crossKindDiscarded);
        }

        int existingIndex = _shapes.FindIndex(s => s.SemanticKey == item.SemanticKey);
        if (existingIndex >= 0)
        {
            var existing = _shapes[existingIndex];
            if (item.Group is null && existing.Group is not null)
                item.Group = existing.Group;
            _shapes.RemoveAt(existingIndex);
        }
        _shapes.Add(item);
        TrimCanonicalListByActiveScope(_shapes,
            s => SameScope(s.CanvasId, s.DisplayHandle, item.CanvasId, item.DisplayHandle),
            OverlayCollectionReconciler.MaxDrawnShapes);

        CommitSceneChangeOnUi();
        if (crossKindDiscarded.Count > 0)
            NotifyRemovedInkOnUi(crossKindDiscarded);
        return item;
    }

    public string AddPlatter(PlatterAction action, int? ownerPid = null) => RunOnUi(() =>
    {
        double x1 = Math.Min(action.X1, action.X2);
        double y1 = Math.Min(action.Y1, action.Y2);
        double x2 = Math.Max(action.X1, action.X2);
        double y2 = Math.Max(action.Y1, action.Y2);
        string id = AllocateId(action.Id, "platter", ref _nextPlatterSeq,
            candidate => _platters.Any(p => string.Equals(p.Id, candidate, StringComparison.OrdinalIgnoreCase)));
        double corner = double.IsFinite(action.CornerRadius) && action.CornerRadius >= 0 ? action.CornerRadius : 16.0;

        string? platterCanvasId = string.IsNullOrWhiteSpace(action.CanvasId) ? null : action.CanvasId.Trim();
        var item = new PlatterSceneItem(
            id,
            x1,
            y1,
            x2,
            y2,
            action.Tint,
            corner,
            platterCanvasId,
            DisplayHandle: platterCanvasId is null && _activeDisplayHandle != 0 ? _activeDisplayHandle : null,
            OwnerPid: platterCanvasId is null ? ownerPid : null);

        bool InScope(PlatterSceneItem p) => SameScope(p.CanvasId, p.DisplayHandle, item.CanvasId, item.DisplayHandle);
        if (item.CanvasId is null && item.OwnerPid is null && !string.IsNullOrWhiteSpace(action.Id))
        {
            // Restyling a unique existing card at identical bounds while owner lookup is temporarily unavailable
            // preserves its original OwnerPid without touching any other app's cards.
            var sameIdMatches = _platters.FindAll(p => InScope(p) && string.Equals(p.Id, item.Id, StringComparison.OrdinalIgnoreCase));
            if (sameIdMatches.Count == 1 && sameIdMatches[0].ScreenBounds == item.ScreenBounds)
            {
                int restyleIdx = _platters.IndexOf(sameIdMatches[0]);
                _platters[restyleIdx] = item with { OwnerPid = sameIdMatches[0].OwnerPid };
                CommitSceneChangeOnUi();
                return id;
            }
        }

        int existingIndex = _platters.FindIndex(p => p.SemanticKey == item.SemanticKey);
        if (existingIndex >= 0 && !item.Replaces(_platters[existingIndex]))
        {
            _platters[existingIndex] = item with { OwnerPid = _platters[existingIndex].OwnerPid ?? item.OwnerPid };
            CommitSceneChangeOnUi();
            return id;
        }

        var removed = new List<LabelSceneItem>();
        if (!string.IsNullOrWhiteSpace(action.Id))
        {
            ReplaceCrossKindSameIdOnUi(
                action.Id.Trim(),
                item.CanvasId,
                item.DisplayHandle,
                item.OwnerPid,
                removeShapes: true,
                removeLabels: true,
                removePlatters: false,
                notifyStroke: true,
                discarded: removed);
        }

        var victims = _platters.FindAll(item.Replaces);
        if (item.CanvasId is null && victims.Count == 0 &&
            _platters.Count(InScope) >= OverlayCollectionReconciler.MaxGlassPlatters)
            victims.Add(_platters.First(InScope));

        if (victims.Count > 0)
            removed.AddRange(RemovePlattersOnUi(victims, replacing: true));
        _platters.Add(item);
        TrimCanonicalListByActiveScope(_platters, InScope, OverlayCollectionReconciler.MaxGlassPlatters);

        CommitSceneChangeOnUi();
        if (removed.Count > 0)
            NotifyRemovedInkOnUi(removed);
        return id;
    });

    /// <summary>
    /// Enforces a single unified ID namespace per scope on explicit named creation (macOS PR #141 P1 #2/#4):
    /// desktop scope is strictly <c>(DisplayHandle, OwnerPid)</c> (unknown <c>null</c> PID never wildcards an
    /// owned item); canvas scope is <c>CanvasId</c>. Runs inside the caller's single UI transaction.
    /// </summary>
    private void ReplaceCrossKindSameIdOnUi(
        string explicitId,
        string? canvasId,
        nint? displayHandle,
        int? ownerPid,
        bool removeShapes,
        bool removeLabels,
        bool removePlatters,
        bool notifyStroke,
        List<LabelSceneItem> discarded,
        FloatingLabelSource? preserveLabelSource = null)
    {
        string target = explicitId.Trim();
        if (target.Length == 0)
            return;

        bool InExactScope(string? itemCanvas, nint? itemDisplay, int? itemOwner) =>
            canvasId is not null
                ? string.Equals(itemCanvas, canvasId, StringComparison.OrdinalIgnoreCase)
                : itemCanvas is null && itemDisplay == displayHandle && itemOwner == ownerPid;

        bool MatchesName(string? id, string? persistentName = null) =>
            string.Equals(id, target, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(persistentName, target, StringComparison.OrdinalIgnoreCase);

        bool anyRemoved = false;

        if (removeShapes)
        {
            bool ShapeMatch(ShapeSceneItem s) => InExactScope(s.CanvasId, s.DisplayHandle, s.OwnerPid) && MatchesName(s.Id);
            bool removedLive = _shapes.RemoveAll(ShapeMatch) > 0;
            // Always prune history & stashed previews unconditionally so `rect id=x -> clear shapes -> label id=x -> undo_shape`
            // can NEVER resurrect a cross-kind replaced shape!
            bool prunedHistory = PruneShapeHistoryOnUi(ShapeMatch);
            if (removedLive || prunedHistory)
                anyRemoved = true;
        }

        if (removePlatters)
        {
            var oldPlatters = _platters.FindAll(p => InExactScope(p.CanvasId, p.DisplayHandle, p.OwnerPid) && MatchesName(p.Id));
            if (oldPlatters.Count > 0)
            {
                discarded.AddRange(RemovePlattersOnUi(oldPlatters, replacing: true, canRemoveOwner: pid => pid == ownerPid));
                anyRemoved = true;
            }
        }

        if (removeLabels)
        {
            for (int i = _labels.Count - 1; i >= 0; i--)
            {
                var label = _labels[i];
                if (preserveLabelSource is { } keepSource && label.Source == keepSource)
                    continue;
                if (!InExactScope(label.CanvasId, label.DisplayHandle, label.AttachedAppPid) ||
                    !MatchesName(label.Id, label.PersistentName))
                    continue;
                _labels.RemoveAt(i);
                _ephemeralInkDeadlines.Remove(label.SemanticKey);
                DiscardLabelOnUi(label, discarded);
                anyRemoved = true;
            }

            foreach (var key in _stashedFormalLabelsByStreamingId.Keys.ToArray())
            {
                var stash = _stashedFormalLabelsByStreamingId[key];
                for (int i = stash.Count - 1; i >= 0; i--)
                {
                    var stashed = stash[i];
                    if (preserveLabelSource is { } keepSource && stashed.Source == keepSource)
                        continue;
                    if (!InExactScope(stashed.CanvasId, stashed.DisplayHandle, stashed.AttachedAppPid) ||
                        !MatchesName(stashed.Id, stashed.PersistentName))
                        continue;
                    stash.RemoveAt(i);
                    _ephemeralInkDeadlines.Remove(stashed.SemanticKey);
                    DiscardLabelOnUi(stashed, discarded);
                    anyRemoved = true;
                }
                if (stash.Count == 0)
                    _stashedFormalLabelsByStreamingId.Remove(key);
            }
        }

        if (notifyStroke)
            StrictStrokeReplaced?.Invoke(displayHandle, canvasId, ownerPid, target);

        if (anyRemoved && canvasId is null)
            _inkCloseController.InvalidateTarget(displayHandle ?? 0, discarded.Select(l => l.Id).Append(target));
    }

    private static string AllocateId(string? requested, string prefix, ref int sequence, Func<string, bool> inUse)
    {
        if (!string.IsNullOrWhiteSpace(requested))
            return requested.Trim();
        string id;
        do { id = $"{prefix}-{sequence++}"; } while (inUse(id));
        return id;
    }

    private static bool SameScope(string? canvas, nint? display, string? otherCanvas, nint? otherDisplay) =>
        display == otherDisplay && string.Equals(canvas, otherCanvas, StringComparison.OrdinalIgnoreCase);

    private static void TrimCanonicalListByActiveScope<T>(
        List<T> items, Func<T, bool> inActiveScope, int maxCount, Action<T>? evicted = null)
    {
        int activeCount = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (inActiveScope(items[i]))
                activeCount++;
        }
        int overflow = activeCount - maxCount;
        if (overflow <= 0)
            return;

        for (int i = 0; i < items.Count && overflow > 0;)
        {
            if (inActiveScope(items[i]))
            {
                evicted?.Invoke(items[i]);
                items.RemoveAt(i);
                overflow--;
            }
            else
            {
                i++;
            }
        }
    }

    /// <summary>
    /// Clamps a canvas rectangle into <paramref name="bounds"/> while preserving its exact <c>(width, height)</c>
    /// whenever it fits inside <paramref name="bounds"/> (macOS PR #149).
    /// </summary>
    internal static (double X, double Y, double W, double H) ClampCanvasFrame(
        double x, double y, double w, double h, OverlayRect bounds)
    {
        if (!double.IsFinite(bounds.Left) || !double.IsFinite(bounds.Top) ||
            !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) ||
            bounds.Width <= 0 || bounds.Height <= 0 ||
            !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(w) || !double.IsFinite(h))
        {
            return (x, y, w, h);
        }

        double clampedW = Math.Min(Math.Max(1.0, w), bounds.Width);
        double clampedH = Math.Min(Math.Max(1.0, h), bounds.Height);
        double maxX = bounds.Right - clampedW;
        double maxY = bounds.Bottom - clampedH;
        double clampedX = Math.Min(Math.Max(x, bounds.Left), maxX);
        double clampedY = Math.Min(Math.Max(y, bounds.Top), maxY);
        return (clampedX, clampedY, clampedW, clampedH);
    }

    private static OverlayRect? IntersectRects(OverlayRect a, OverlayRect b)
    {
        double left = Math.Max(a.Left, b.Left);
        double top = Math.Max(a.Top, b.Top);
        double right = Math.Min(a.Right, b.Right);
        double bottom = Math.Min(a.Bottom, b.Bottom);
        return right > left + 1.0 && bottom > top + 1.0
            ? new OverlayRect(left, top, right - left, bottom - top)
            : null;
    }

    internal IReadOnlyList<OverlayRect> GetActiveDesktopPlatterRectsPhysicalOnUi(int? ownerPid) => RunOnUi(() =>
    {
        var result = new List<OverlayRect>();
        foreach (var p in _platters)
        {
            if (p.CanvasId is not null || !MatchesActiveDisplay(p.DisplayHandle, null))
                continue;
            if (!InkTextLayout.IsAttachmentVisible(p.OwnerPid, ownerPid))
                continue;
            var rect = p.ScreenBounds;
            if (rect.Width > 0 && rect.Height > 0)
                result.Add(rect);
        }
        return (IReadOnlyList<OverlayRect>)result;
    });

    internal IReadOnlyList<OverlayRect> GetActiveDisplayCanvasRectsPhysicalOnUi() => RunOnUi(() =>
    {
        var result = new List<OverlayRect>();
        foreach (var c in _canvases)
        {
            if (!MatchesActiveDisplay(c.DisplayHandle, null))
                continue;
            if (c.Width > 0 && c.Height > 0)
                result.Add(new OverlayRect(c.X, c.Y, c.Width, c.Height));
        }
        return (IReadOnlyList<OverlayRect>)result;
    });

    internal IReadOnlyList<OverlayRect> GetCommittedEphemeralDesktopInkTextRectsPhysicalOnUi(int? ownerPid, string? excludeId) => RunOnUi(() =>
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double m11 = 1.0 / Math.Max(0.25, dpi.DpiScaleX);
        double m22 = 1.0 / Math.Max(0.25, dpi.DpiScaleY);
        var result = new List<OverlayRect>();
        foreach (var l in _labels)
        {
            if (!l.IsInkText || l.IsStreaming || l.CanvasId is not null || l.PersistentName is not null)
                continue;
            if (!MatchesActiveDisplay(l.DisplayHandle, null))
                continue;
            if (!string.IsNullOrEmpty(excludeId) && string.Equals(l.Id, excludeId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!InkTextLayout.IsAttachmentVisible(l.AttachedAppPid, ownerPid))
                continue;
            var layout = ResolveLabelLayoutPhysicalOnUi(l, m11, m22);
            var rect = layout.EstimatedRect;
            if (rect.Width > 0 && rect.Height > 0)
                result.Add(rect);
        }
        return (IReadOnlyList<OverlayRect>)result;
    });

    internal OverlayRect EvaluateDesktopInkTextRectPhysicalOnUi(
        string text,
        double rawPhysX,
        double rawPhysY,
        double resolvedFontSize,
        bool backgroundEnabled,
        bool isStreaming = false) => RunOnUi(() =>
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double m11 = 1.0 / Math.Max(0.25, dpi.DpiScaleX);
        double m22 = 1.0 / Math.Max(0.25, dpi.DpiScaleY);
        return EvaluateDesktopLabelLayoutPhysicalOnUi(
            text, rawPhysX, rawPhysY, resolvedFontSize, backgroundEnabled, m11, m22, isStreaming: isStreaming).EstimatedRect;
    });

    internal (double RightReservePhys, double EdgeInsetPhys) GetDesktopInkTextInsetsPhysicalOnUi(OverlayRect safeBoundsPhysical) => RunOnUi(() =>
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double m11 = 1.0 / Math.Max(0.25, dpi.DpiScaleX);
        double m22 = 1.0 / Math.Max(0.25, dpi.DpiScaleY);
        double dpiScale = GetActiveMonitorDpiScaleOnUi(_activeDisplayHandle, m11, m22);
        double leftMargin = 12.0 * dpiScale;
        var displaySafe = GetActiveDisplayWorkAreaOverlayPhysicalOnUi() ?? GetActiveDisplayOverlayBoundsPhysicalOnUi();
        double refWidth = displaySafe.Width > 0 ? displaySafe.Width : safeBoundsPhysical.Width;
        double rightReserve = Math.Min(160.0 * dpiScale, Math.Max(48.0 * dpiScale, refWidth - leftMargin * 2.0));
        return (rightReserve, leftMargin);
    });

    internal OverlayRect ResolveSafeDesktopBoundsPhysicalOnUi(OverlayRect? frameDesktopBounds) =>
        RunOnUi(() => ResolveCanvasClampBoundsOnUi(_activeDisplayHandle != 0 ? _activeDisplayHandle : null, frameDesktopBounds));

    private OverlayRect ResolveCanvasClampBoundsOnUi(nint? targetDisplay, OverlayRect? frameDesktopBounds)
    {
        OverlayRect? workArea = null;
        if (_activeDisplayWorkAreaOverrideForTesting is { IsValid: true } testWork)
        {
            workArea = new OverlayRect(testWork.Left, testWork.Top, testWork.Width, testWork.Height);
        }
        else if (targetDisplay is > 0 && ScreenCaptureService.TryGetMonitorWorkArea(targetDisplay.Value, out var monWork))
        {
            workArea = new OverlayRect(monWork.Left, monWork.Top, monWork.Width, monWork.Height);
        }
        else if (frameDesktopBounds is null)
        {
            workArea = GetActiveDisplayWorkAreaOverlayPhysicalOnUi();
        }

        if (frameDesktopBounds is { Width: > 0, Height: > 0 } frameRect)
        {
            if (workArea is { Width: > 0, Height: > 0 } wa && IntersectRects(frameRect, wa) is { } clipped)
                return clipped;
            return frameRect;
        }

        if (workArea is { Width: > 0, Height: > 0 } fallbackWork)
            return fallbackWork;

        var primaryFallback = GetPrimaryWorkAreaPhysical();
        return new OverlayRect(primaryFallback.Left, primaryFallback.Top, primaryFallback.Width, primaryFallback.Height);
    }

    public CanvasOperationResult HandleCanvas(
        CanvasAction action,
        double? pictureX = null,
        double? pictureY = null,
        double? pictureWidth = null,
        double? pictureHeight = null,
        Func<double, double, double, double, (double X, double Y, double W, double H)>? physicalToPictureRect = null,
        OverlayRect? frameDesktopBounds = null,
        double? framePictureWidth = null,
        double? framePictureHeight = null) => RunOnUi(() =>
    {
        string op = string.IsNullOrWhiteSpace(action.Operation) ? "list" : action.Operation.Trim().ToLowerInvariant();
        nint? activeDisplay = _activeDisplayHandle != 0 ? _activeDisplayHandle : null;

        if (action.ExplicitId && string.IsNullOrWhiteSpace(action.Id))
            throw new AssistantException("Canvas ID cannot be blank.");

        CanvasDescriptor ToDescriptor(CanvasSceneItem c) => new(
            c.Id, c.Title, c.X, c.Y, c.Width, c.Height,
            c.IsFocused, c.DisplayHandle,
            c.PictureX, c.PictureY, c.PictureWidth, c.PictureHeight);

        (double PicX, double PicY, double PicW, double PicH) ResolveActualPictureBounds(
            double physX, double physY, double physW, double physH,
            double? reqPhysX, double? reqPhysY, double? reqPhysW, double? reqPhysH,
            double? reqPicX, double? reqPicY, double? reqPicW, double? reqPicH)
        {
            bool shifted = (reqPhysX.HasValue && Math.Abs(physX - reqPhysX.Value) > 0.5) ||
                           (reqPhysY.HasValue && Math.Abs(physY - reqPhysY.Value) > 0.5) ||
                           (reqPhysW.HasValue && Math.Abs(physW - reqPhysW.Value) > 0.5) ||
                           (reqPhysH.HasValue && Math.Abs(physH - reqPhysH.Value) > 0.5);
            if (!shifted && reqPicX.HasValue && reqPicY.HasValue && reqPicW.HasValue && reqPicH.HasValue)
                return (reqPicX.Value, reqPicY.Value, reqPicW.Value, reqPicH.Value);
            if (physicalToPictureRect is not null)
                return physicalToPictureRect(physX, physY, physW, physH);
            return (
                shifted ? physX : (reqPicX ?? physX),
                shifted ? physY : (reqPicY ?? physY),
                shifted ? physW : (reqPicW ?? physW),
                shifted ? physH : (reqPicH ?? physH));
        }

        void TransformCanvasContentsOnUi(
            CanvasSceneItem target,
            double newX, double newY, double newW, double newH,
            double newPicX, double newPicY, double newPicW, double newPicH,
            double? destPictureWidth)
        {
            double sx = target.Width > 0 ? newW / target.Width : 1.0;
            double sy = target.Height > 0 ? newH / target.Height : 1.0;
            double oldPicX = target.PictureX ?? target.X;
            double oldPicY = target.PictureY ?? target.Y;
            double oldPicW = target.PictureWidth ?? target.Width;
            double oldPicH = target.PictureHeight ?? target.Height;
            double psx = oldPicW > 0 ? newPicW / oldPicW : sx;
            double psy = oldPicH > 0 ? newPicH / oldPicH : sy;
            bool pictureWidthChanged = destPictureWidth is > 0 &&
                (!target.DisplayPictureWidth.HasValue || Math.Abs(destPictureWidth.Value - target.DisplayPictureWidth.Value) > 0.5);
            if (!pictureWidthChanged &&
                Math.Abs(newX - target.X) <= 1e-6 && Math.Abs(newY - target.Y) <= 1e-6 &&
                Math.Abs(sx - 1.0) <= 1e-6 && Math.Abs(sy - 1.0) <= 1e-6 &&
                Math.Abs(newPicX - oldPicX) <= 1e-6 && Math.Abs(newPicY - oldPicY) <= 1e-6 &&
                Math.Abs(psx - 1.0) <= 1e-6 && Math.Abs(psy - 1.0) <= 1e-6)
                return;

            LabelSceneItem TransformLabel(LabelSceneItem lbl) => lbl with
            {
                X = newX + (lbl.X - target.X) * sx,
                Y = newY + (lbl.Y - target.Y) * sy,
                PictureX = newPicX + (lbl.PictureX - oldPicX) * psx,
                PictureY = newPicY + (lbl.PictureY - oldPicY) * psy,
                PictureWidth = destPictureWidth is > 0 ? destPictureWidth.Value : lbl.PictureWidth
            };

            void TransformShape(ShapeSceneItem s)
            {
                for (int p = 0; p < s.Points.Count; p++)
                    s.Points[p] = (newX + (s.Points[p].X - target.X) * sx, newY + (s.Points[p].Y - target.Y) * sy);
                if (s.SourceInkStroke is { } srcStroke)
                {
                    var remappedPts = new (double X, double Y)[srcStroke.Points.Count];
                    for (int p = 0; p < srcStroke.Points.Count; p++)
                        remappedPts[p] = (newPicX + (srcStroke.Points[p].X - oldPicX) * psx, newPicY + (srcStroke.Points[p].Y - oldPicY) * psy);
                    s.SourceInkStroke = srcStroke with { Points = remappedPts };
                }
                s.MarkMutated();
            }

            foreach (var s in _shapes.Where(s => string.Equals(s.CanvasId, target.Id, StringComparison.OrdinalIgnoreCase)))
                TransformShape(s);
            foreach (var s in _previewShapesByKey.Values.Where(s => string.Equals(s.CanvasId, target.Id, StringComparison.OrdinalIgnoreCase)))
                TransformShape(s);
            foreach (var snapshot in _shapeUndoStack)
            {
                foreach (var s in snapshot.Where(s => string.Equals(s.CanvasId, target.Id, StringComparison.OrdinalIgnoreCase)))
                    TransformShape(s);
            }
            foreach (var s in _shapeClipboard.Where(s => string.Equals(s.CanvasId, target.Id, StringComparison.OrdinalIgnoreCase)))
                TransformShape(s);
            for (int l = 0; l < _labels.Count; l++)
            {
                if (string.Equals(_labels[l].CanvasId, target.Id, StringComparison.OrdinalIgnoreCase))
                    _labels[l] = TransformLabel(_labels[l]);
            }
            foreach (var stashedList in _stashedFormalLabelsByStreamingId.Values)
            {
                for (int l = 0; l < stashedList.Count; l++)
                {
                    if (string.Equals(stashedList[l].CanvasId, target.Id, StringComparison.OrdinalIgnoreCase))
                        stashedList[l] = TransformLabel(stashedList[l]);
                }
            }
            for (int pl = 0; pl < _platters.Count; pl++)
            {
                if (string.Equals(_platters[pl].CanvasId, target.Id, StringComparison.OrdinalIgnoreCase))
                    _platters[pl] = _platters[pl] with
                    {
                        X1 = newX + (_platters[pl].X1 - target.X) * sx,
                        Y1 = newY + (_platters[pl].Y1 - target.Y) * sy,
                        X2 = newX + (_platters[pl].X2 - target.X) * sx,
                        Y2 = newY + (_platters[pl].Y2 - target.Y) * sy
                    };
            }
        }

        CanvasSceneItem? ResolveTargetCanvas(string? requestedId)
        {
            if (!string.IsNullOrWhiteSpace(requestedId))
            {
                string id = requestedId.Trim();
                return _canvases.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
            }
            return _canvases.LastOrDefault(c => c.IsFocused && (activeDisplay is null || c.DisplayHandle is null || c.DisplayHandle == activeDisplay))
                ?? _canvases.LastOrDefault(c => activeDisplay is null || c.DisplayHandle is null || c.DisplayHandle == activeDisplay)
                ?? _canvases.LastOrDefault();
        }

        void FocusOnly(string focusedId)
        {
            for (int i = 0; i < _canvases.Count; i++)
            {
                bool isTarget = string.Equals(_canvases[i].Id, focusedId, StringComparison.OrdinalIgnoreCase);
                if (_canvases[i].IsFocused != isTarget)
                    _canvases[i] = _canvases[i] with { IsFocused = isTarget };
            }
        }

        switch (op)
        {
            case "open":
            case "create":
            case "show":
            {
                string id = string.IsNullOrWhiteSpace(action.Id) ? $"canvas-{_nextCanvasSeq++}" : action.Id.Trim();
                int existingIdx = _canvases.FindIndex(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
                CanvasSceneItem? existing = existingIdx >= 0 ? _canvases[existingIdx] : null;
                nint? destDisplay = activeDisplay ?? existing?.DisplayHandle;
                var clampBounds = ResolveCanvasClampBoundsOnUi(destDisplay, frameDesktopBounds);

                double defaultW = Math.Max(480, Math.Round(clampBounds.Width * 0.60));
                double defaultH = Math.Max(360, Math.Round(clampBounds.Height * 0.65));
                double reqW = action.Width is > 40 && double.IsFinite(action.Width.Value)
                    ? action.Width.Value
                    : (existing?.Width ?? defaultW);
                double reqH = action.Height is > 40 && double.IsFinite(action.Height.Value)
                    ? action.Height.Value
                    : (existing?.Height ?? defaultH);
                double reqX = action.X.HasValue && double.IsFinite(action.X.Value)
                    ? action.X.Value
                    : (existing?.X ?? (clampBounds.Left + Math.Round((clampBounds.Width - Math.Min(reqW, clampBounds.Width)) / 2.0)));
                double reqY = action.Y.HasValue && double.IsFinite(action.Y.Value)
                    ? action.Y.Value
                    : (existing?.Y ?? (clampBounds.Top + Math.Round((clampBounds.Height - Math.Min(reqH, clampBounds.Height)) / 2.0)));

                var (x, y, w, h) = ClampCanvasFrame(reqX, reqY, reqW, reqH, clampBounds);
                var (picX, picY, picW, picH) = ResolveActualPictureBounds(
                    x, y, w, h,
                    action.X, action.Y, action.Width, action.Height,
                    pictureX, pictureY, pictureWidth, pictureHeight);

                string title = !string.IsNullOrWhiteSpace(action.Title)
                    ? action.Title.Trim()
                    : (existing?.Title ?? "Whiteboard");
                var item = new CanvasSceneItem(
                    id, title, x, y, w, h,
                    IsFocused: true,
                    DisplayHandle: destDisplay,
                    PictureX: picX,
                    PictureY: picY,
                    PictureWidth: picW,
                    PictureHeight: picH,
                    DisplayDesktopBounds: frameDesktopBounds ?? existing?.DisplayDesktopBounds,
                    DisplayPictureWidth: framePictureWidth ?? existing?.DisplayPictureWidth,
                    DisplayPictureHeight: framePictureHeight ?? existing?.DisplayPictureHeight);

                if (existing is not null)
                {
                    _canvases[existingIdx] = item;
                    TransformCanvasContentsOnUi(existing, x, y, w, h, picX, picY, picW, picH, item.DisplayPictureWidth);
                }
                else
                {
                    _canvases.Add(item);
                }

                FocusOnly(id);
                CommitSceneChangeOnUi();
                return new CanvasOperationResult("open", id, GetCanvasDescriptorsOnUi(),
                    PreviousCanvas: existing is not null ? ToDescriptor(existing) : null,
                    UpdatedCanvas: ToDescriptor(item));
            }

            case "clear":
            {
                string? targetId = string.IsNullOrWhiteSpace(action.Id) ? null : action.Id.Trim();
                CanvasSceneItem? target = ResolveTargetCanvas(targetId);
                if (target != null)
                {
                    if (_shapes.Any(s => string.Equals(s.CanvasId, target.Id, StringComparison.OrdinalIgnoreCase)))
                        PushShapeUndoSnapshotOnUi();
                    _shapes.RemoveAll(s => string.Equals(s.CanvasId, target.Id, StringComparison.OrdinalIgnoreCase));
                    PrunePreviewShapesOnUi(s => string.Equals(s.CanvasId, target.Id, StringComparison.OrdinalIgnoreCase));
                    var removedLabels = _labels
                        .Where(l => string.Equals(l.CanvasId, target.Id, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (removedLabels.Count > 0)
                    {
                        _labels.RemoveAll(l => string.Equals(l.CanvasId, target.Id, StringComparison.OrdinalIgnoreCase));
                        foreach (var l in removedLabels)
                            _animatedLabelKeys.Remove(l.SemanticKey);
                    }
                    _platters.RemoveAll(p => string.Equals(p.CanvasId, target.Id, StringComparison.OrdinalIgnoreCase));
                    CommitSceneChangeOnUi();
                    return new CanvasOperationResult("clear", target.Id, GetCanvasDescriptorsOnUi(), UpdatedCanvas: ToDescriptor(target));
                }

                return new CanvasOperationResult("clear", targetId, GetCanvasDescriptorsOnUi());
            }

            case "focus":
            {
                string? targetId = string.IsNullOrWhiteSpace(action.Id) ? null : action.Id.Trim();
                CanvasSceneItem? target = ResolveTargetCanvas(targetId);
                if (target != null)
                {
                    var focused = target with { IsFocused = true };
                    _canvases.Remove(target);
                    _canvases.Add(focused);
                    FocusOnly(target.Id);
                    CommitSceneChangeOnUi();
                    return new CanvasOperationResult("focus", target.Id, GetCanvasDescriptorsOnUi(), UpdatedCanvas: ToDescriptor(focused));
                }
                return new CanvasOperationResult("focus", targetId, GetCanvasDescriptorsOnUi());
            }

            case "rename":
            {
                string? targetId = string.IsNullOrWhiteSpace(action.Id) ? null : action.Id.Trim();
                CanvasSceneItem? target = ResolveTargetCanvas(targetId);
                if (target != null && !string.IsNullOrWhiteSpace(action.Title))
                {
                    var updated = target with { Title = action.Title.Trim() };
                    int idx = _canvases.IndexOf(target);
                    if (idx >= 0)
                        _canvases[idx] = updated;
                    CommitSceneChangeOnUi();
                    return new CanvasOperationResult("rename", target.Id, GetCanvasDescriptorsOnUi(), ToDescriptor(target), ToDescriptor(updated));
                }
                return new CanvasOperationResult("rename", targetId, GetCanvasDescriptorsOnUi());
            }

            case "move":
            {
                string? targetId = string.IsNullOrWhiteSpace(action.Id) ? null : action.Id.Trim();
                CanvasSceneItem? target = ResolveTargetCanvas(targetId);
                if (target != null && action.X.HasValue && action.Y.HasValue &&
                    double.IsFinite(action.X.Value) && double.IsFinite(action.Y.Value))
                {
                    nint? destDisplay = activeDisplay ?? target.DisplayHandle;
                    var clampBounds = ResolveCanvasClampBoundsOnUi(destDisplay, frameDesktopBounds);
                    double reqW = action.Width is > 40 && double.IsFinite(action.Width.Value) ? action.Width.Value : target.Width;
                    double reqH = action.Height is > 40 && double.IsFinite(action.Height.Value) ? action.Height.Value : target.Height;
                    var (newX, newY, newW, newH) = ClampCanvasFrame(action.X.Value, action.Y.Value, reqW, reqH, clampBounds);
                    var (picX, picY, picW, picH) = ResolveActualPictureBounds(
                        newX, newY, newW, newH,
                        action.X, action.Y, action.Width, action.Height,
                        pictureX, pictureY, pictureWidth, pictureHeight);
                    string title = !string.IsNullOrWhiteSpace(action.Title) ? action.Title.Trim() : target.Title;
                    var updated = target with
                    {
                        Title = title,
                        X = newX,
                        Y = newY,
                        Width = newW,
                        Height = newH,
                        IsFocused = true,
                        DisplayHandle = destDisplay,
                        PictureX = picX,
                        PictureY = picY,
                        PictureWidth = picW,
                        PictureHeight = picH,
                        DisplayDesktopBounds = frameDesktopBounds ?? target.DisplayDesktopBounds,
                        DisplayPictureWidth = framePictureWidth ?? target.DisplayPictureWidth,
                        DisplayPictureHeight = framePictureHeight ?? target.DisplayPictureHeight
                    };
                    int idx = _canvases.IndexOf(target);
                    if (idx >= 0)
                        _canvases[idx] = updated;
                    FocusOnly(target.Id);
                    TransformCanvasContentsOnUi(target, newX, newY, newW, newH, picX, picY, picW, picH, updated.DisplayPictureWidth);
                    CommitSceneChangeOnUi();
                    return new CanvasOperationResult("move", target.Id, GetCanvasDescriptorsOnUi(), ToDescriptor(target), ToDescriptor(updated));
                }
                return new CanvasOperationResult("move", targetId, GetCanvasDescriptorsOnUi());
            }

            case "resize":
            {
                string? targetId = string.IsNullOrWhiteSpace(action.Id) ? null : action.Id.Trim();
                CanvasSceneItem? target = ResolveTargetCanvas(targetId);
                if (target != null)
                {
                    bool hasExplicitOrigin = action.X.HasValue && action.Y.HasValue &&
                                             double.IsFinite(action.X.Value) && double.IsFinite(action.Y.Value);
                    bool crossDisplayInPlace = !hasExplicitOrigin &&
                                               ((target.DisplayHandle is > 0 && activeDisplay is > 0 && target.DisplayHandle != activeDisplay) ||
                                                (frameDesktopBounds is { Width: > 0, Height: > 0 } fb &&
                                                 (target.X + target.Width <= fb.Left + 1.0 || target.X >= fb.Right - 1.0 ||
                                                  target.Y + target.Height <= fb.Top + 1.0 || target.Y >= fb.Bottom - 1.0)));
                    nint? destDisplay = hasExplicitOrigin
                        ? (activeDisplay ?? target.DisplayHandle)
                        : (target.DisplayHandle ?? activeDisplay);

                    // Validate 2-arg resize dimensions against the TARGET board's own display picture bounds
                    // (never rejecting a valid landscape Display A resize merely because Display B is narrower!).
                    double? limitPicW = crossDisplayInPlace ? target.DisplayPictureWidth : framePictureWidth;
                    double? limitPicH = crossDisplayInPlace ? target.DisplayPictureHeight : framePictureHeight;
                    if (!hasExplicitOrigin)
                    {
                        if (pictureWidth.HasValue && limitPicW is > 0 && (!double.IsFinite(pictureWidth.Value) || pictureWidth.Value <= 0 || pictureWidth.Value > limitPicW.Value))
                        {
                            return new CanvasOperationResult("resize", target.Id, GetCanvasDescriptorsOnUi(),
                                ErrorCode: "invalid_coordinates",
                                ErrorMessage: $"Canvas width ({pictureWidth.Value}) is outside target display picture width {limitPicW.Value}.");
                        }
                        if (pictureHeight.HasValue && limitPicH is > 0 && (!double.IsFinite(pictureHeight.Value) || pictureHeight.Value <= 0 || pictureHeight.Value > limitPicH.Value))
                        {
                            return new CanvasOperationResult("resize", target.Id, GetCanvasDescriptorsOnUi(),
                                ErrorCode: "invalid_coordinates",
                                ErrorMessage: $"Canvas height ({pictureHeight.Value}) is outside target display picture height {limitPicH.Value}.");
                        }
                    }

                    double newX, newY, newW, newH, picX, picY, picW, picH;
                    OverlayRect? nextDisplayDesktopBounds;
                    double? nextDisplayPicW, nextDisplayPicH;
                    if (crossDisplayInPlace)
                    {
                        // Keep an in-place cross-display resize strictly inside the target board's own display
                        // coordinate space, stored bounds & work area (never clamping against another display's frame).
                        double aScaleX = target.PictureWidth is > 0 ? target.Width / target.PictureWidth.Value : 1.0;
                        double aScaleY = target.PictureHeight is > 0 ? target.Height / target.PictureHeight.Value : 1.0;
                        double reqW = pictureWidth is > 0 ? pictureWidth.Value * aScaleX : (action.Width ?? 0.0);
                        double reqH = pictureHeight is > 0 ? pictureHeight.Value * aScaleY : (action.Height ?? 0.0);
                        if (!double.IsFinite(reqW) || !double.IsFinite(reqH) || reqW <= 40.0 || reqH <= 40.0)
                        {
                            return new CanvasOperationResult("resize", target.Id, GetCanvasDescriptorsOnUi(),
                                ErrorCode: "invalid_coordinates",
                                ErrorMessage: "Canvas resize dimensions must exceed 40 physical pixels on the target display.");
                        }
                        OverlayRect? ownerBounds = target.DisplayDesktopBounds;
                        if (target.DisplayHandle is > 0 && ScreenCaptureService.TryGetMonitorWorkArea(target.DisplayHandle.Value, out var targetWork))
                        {
                            var workRect = new OverlayRect(targetWork.Left, targetWork.Top, targetWork.Width, targetWork.Height);
                            ownerBounds = ownerBounds is { Width: > 0, Height: > 0 } ob && IntersectRects(ob, workRect) is { } clipped
                                ? clipped
                                : workRect;
                        }
                        (newX, newY, newW, newH) = ownerBounds is { Width: > 0, Height: > 0 } bounds
                            ? ClampCanvasFrame(target.X, target.Y, reqW, reqH, bounds)
                            : (target.X, target.Y, reqW, reqH);
                        double basePicX = target.PictureX ?? (target.X / aScaleX);
                        double basePicY = target.PictureY ?? (target.Y / aScaleY);
                        picX = basePicX + (newX - target.X) / aScaleX;
                        picY = basePicY + (newY - target.Y) / aScaleY;
                        picW = newW / aScaleX;
                        picH = newH / aScaleY;
                        nextDisplayDesktopBounds = target.DisplayDesktopBounds;
                        nextDisplayPicW = target.DisplayPictureWidth;
                        nextDisplayPicH = target.DisplayPictureHeight;
                    }
                    else
                    {
                        if (action.Width is not > 40 || action.Height is not > 40 ||
                            !double.IsFinite(action.Width.Value) || !double.IsFinite(action.Height.Value))
                        {
                            return new CanvasOperationResult("resize", target.Id, GetCanvasDescriptorsOnUi(),
                                ErrorCode: "invalid_coordinates",
                                ErrorMessage: "Canvas resize dimensions must exceed 40 physical pixels.");
                        }
                        var clampBounds = ResolveCanvasClampBoundsOnUi(destDisplay, frameDesktopBounds);
                        double reqX = hasExplicitOrigin ? action.X!.Value : target.X;
                        double reqY = hasExplicitOrigin ? action.Y!.Value : target.Y;
                        (newX, newY, newW, newH) = ClampCanvasFrame(reqX, reqY, action.Width.Value, action.Height.Value, clampBounds);
                        (picX, picY, picW, picH) = ResolveActualPictureBounds(
                            newX, newY, newW, newH,
                            action.X ?? target.X, action.Y ?? target.Y, action.Width, action.Height,
                            pictureX ?? target.PictureX, pictureY ?? target.PictureY, pictureWidth, pictureHeight);
                        nextDisplayDesktopBounds = frameDesktopBounds ?? target.DisplayDesktopBounds;
                        nextDisplayPicW = framePictureWidth ?? target.DisplayPictureWidth;
                        nextDisplayPicH = framePictureHeight ?? target.DisplayPictureHeight;
                    }

                    string title = !string.IsNullOrWhiteSpace(action.Title) ? action.Title.Trim() : target.Title;
                    var updated = target with
                    {
                        Title = title,
                        X = newX,
                        Y = newY,
                        Width = newW,
                        Height = newH,
                        IsFocused = true,
                        DisplayHandle = destDisplay,
                        PictureX = picX,
                        PictureY = picY,
                        PictureWidth = picW,
                        PictureHeight = picH,
                        DisplayDesktopBounds = nextDisplayDesktopBounds,
                        DisplayPictureWidth = nextDisplayPicW,
                        DisplayPictureHeight = nextDisplayPicH
                    };
                    int idx = _canvases.IndexOf(target);
                    if (idx >= 0)
                        _canvases[idx] = updated;
                    FocusOnly(target.Id);
                    TransformCanvasContentsOnUi(target, newX, newY, newW, newH, picX, picY, picW, picH, updated.DisplayPictureWidth);
                    CommitSceneChangeOnUi();
                    return new CanvasOperationResult("resize", target.Id, GetCanvasDescriptorsOnUi(), ToDescriptor(target), ToDescriptor(updated));
                }
                return new CanvasOperationResult("resize", targetId, GetCanvasDescriptorsOnUi());
            }

            case "close":
            case "remove":
            case "delete":
            {
                string? targetId = string.IsNullOrWhiteSpace(action.Id) ? null : action.Id.Trim();
                // PR #66 collision fix (Codex P1):
                // 1) If a canvas literally named `targetId` exists, close ONLY that single canvas.
                // 2) Only bare `canvas close all` (ExplicitId == false) triggers bulk close-all;
                //    explicit `canvas close id all` / `canvas close id=all` when no "all" canvas exists
                //    MUST NOT wipe sibling canvases on a repeated call!
                CanvasSceneItem? exactMatch = targetId != null
                    ? _canvases.FirstOrDefault(c => string.Equals(c.Id, targetId, StringComparison.OrdinalIgnoreCase))
                    : null;

                if (exactMatch is null && !action.ExplicitId && string.Equals(targetId, "all", StringComparison.OrdinalIgnoreCase))
                {
                    if (_shapes.Any(s => s.CanvasId != null))
                        PushShapeUndoSnapshotOnUi();
                    _canvases.Clear();
                    _shapes.RemoveAll(s => s.CanvasId != null);
                    PruneShapeHistoryOnUi(static s => s.CanvasId != null);
                    _labels.RemoveAll(l => l.CanvasId != null);
                    _platters.RemoveAll(p => p.CanvasId != null);
                    CommitSceneChangeOnUi();
                    return new CanvasOperationResult("close", "all", GetCanvasDescriptorsOnUi(), ClosedAll: true);
                }

                CanvasSceneItem? target = exactMatch ?? (targetId is null ? ResolveTargetCanvas(null) : null);

                if (target != null)
                {
                    if (_shapes.Any(s => string.Equals(s.CanvasId, target.Id, StringComparison.OrdinalIgnoreCase)))
                        PushShapeUndoSnapshotOnUi();
                    _canvases.Remove(target);
                    _shapes.RemoveAll(s => string.Equals(s.CanvasId, target.Id, StringComparison.OrdinalIgnoreCase));
                    PruneShapeHistoryOnUi(s => string.Equals(s.CanvasId, target.Id, StringComparison.OrdinalIgnoreCase));
                    _labels.RemoveAll(l => string.Equals(l.CanvasId, target.Id, StringComparison.OrdinalIgnoreCase));
                    _platters.RemoveAll(p => string.Equals(p.CanvasId, target.Id, StringComparison.OrdinalIgnoreCase));
                    if (_canvases.Count > 0 && !_canvases.Any(c => c.IsFocused))
                        _canvases[^1] = _canvases[^1] with { IsFocused = true };
                    CommitSceneChangeOnUi();
                    return new CanvasOperationResult("close", target.Id, GetCanvasDescriptorsOnUi(), PreviousCanvas: ToDescriptor(target));
                }

                return new CanvasOperationResult("close", targetId, GetCanvasDescriptorsOnUi());
            }

            default:
                return new CanvasOperationResult("list", null, GetCanvasDescriptorsOnUi());
        }
    });

    public int Erase(
        EraserAction action,
        int? ownerPid = null,
        bool hasExplicitOwner = false,
        IReadOnlySet<Guid>? skipManagedStrokeInstanceIds = null) => RunOnUi(() =>
    {
        int removed = 0;
        string? canvasFilter = string.IsNullOrWhiteSpace(action.CanvasId) ? null : action.CanvasId.Trim();
        int? effectiveOwner = hasExplicitOwner ? ownerPid : _activeExternalAppPid;

        bool InScope(string? itemCanvas, nint? itemDisplay, int? itemOwner) =>
            canvasFilter is not null
                ? string.Equals(itemCanvas, canvasFilter, StringComparison.OrdinalIgnoreCase)
                : itemCanvas is null && (itemDisplay ?? 0) == _activeDisplayHandle && itemOwner == effectiveOwner;

        bool IsManagedByEngine(ShapeSceneItem s) =>
            s.InkStrokeInstanceId is { } sid &&
            skipManagedStrokeInstanceIds is not null &&
            skipManagedStrokeInstanceIds.Contains(sid);

        if (!string.IsNullOrWhiteSpace(action.TargetIdOrGroup))
        {
            string target = action.TargetIdOrGroup.Trim();
            bool ShapeMatches(ShapeSceneItem s) =>
                InScope(s.CanvasId, s.DisplayHandle, s.OwnerPid) &&
                !IsManagedByEngine(s) &&
                MatchesTarget(s, target);
            bool hasMatchingShapes = _shapes.Any(ShapeMatches);
            if (hasMatchingShapes)
            {
                PushShapeUndoSnapshotOnUi();
                removed += _shapes.RemoveAll(ShapeMatches);
            }

            if (removed == 0)
            {
                List<LabelSceneItem>? removedLabels = null;
                for (int i = _labels.Count - 1; i >= 0; i--)
                {
                    var lbl = _labels[i];
                    if (InScope(lbl.CanvasId, lbl.DisplayHandle, lbl.AttachedAppPid) &&
                        (string.Equals(lbl.Id, target, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(lbl.PersistentName, target, StringComparison.OrdinalIgnoreCase)))
                    {
                        removedLabels ??= [];
                        DiscardLabelOnUi(lbl, removedLabels);
                        _animatedLabelKeys.Remove(lbl.SemanticKey);
                        _labels.RemoveAt(i);
                        removed++;
                    }
                }
                removed += _platters.RemoveAll(p => InScope(p.CanvasId, p.DisplayHandle, p.OwnerPid) &&
                    string.Equals(p.Id, target, StringComparison.OrdinalIgnoreCase));
                removed += _highlights.RemoveAll(h => InScope(null, h.DisplayHandle, h.OwnerPid) &&
                    string.Equals(h.Id, target, StringComparison.OrdinalIgnoreCase));
                if (removed > 0)
                    CommitSceneChangeOnUi();
                if (removedLabels is { Count: > 0 })
                    NotifyRemovedInkOnUi(removedLabels);
                return removed;
            }

            if (removed > 0)
                CommitSceneChangeOnUi();
            return removed;
        }

        if (action.Points is not { Count: > 0 })
            return 0;

        double radius = action.Width > 0 && double.IsFinite(action.Width) ? action.Width * 0.5 : 9.0;

        var toRemove = new List<ShapeSceneItem>();
        foreach (var shape in _shapes)
        {
            if (IsManagedByEngine(shape))
                continue;
            if (!InScope(shape.CanvasId, shape.DisplayHandle, shape.OwnerPid))
                continue;
            var (dx, dy) = GetFaceOffsetPhysicalOnUi(shape.FaceAnchorKey);
            IReadOnlyList<(double X, double Y)> effectiveEraserPts = dx == 0.0 && dy == 0.0
                ? action.Points
                : action.Points.Select(p => (p.X - dx, p.Y - dy)).ToArray();
            if (IntersectsEraserStroke(shape, effectiveEraserPts, radius))
                toRemove.Add(shape);
        }

        if (toRemove.Count > 0)
        {
            PushShapeUndoSnapshotOnUi();
            foreach (var item in toRemove)
                _shapes.Remove(item);
            removed = toRemove.Count;
            CommitSceneChangeOnUi();
        }

        return removed;
    });

    public int MoveShapes(double dx, double dy, string? group) => RunOnUi(() =>
    {
        if (!double.IsFinite(dx) || !double.IsFinite(dy))
            return 0;

        var selected = SelectShapesOnUi(group);
        if (selected.Count == 0)
            return 0;

        PushShapeUndoSnapshotOnUi();
        foreach (var shape in selected)
        {
            for (int i = 0; i < shape.Points.Count; i++)
            {
                var p = shape.Points[i];
                shape.Points[i] = (p.X + dx, p.Y + dy);
            }
            shape.MarkMutated();
        }

        CommitSceneChangeOnUi();
        return selected.Count;
    });

    public int ScaleShapes(double factor, double? dx, double? dy, string? group) => RunOnUi(() =>
    {
        if (!double.IsFinite(factor) || factor <= 0)
            return 0;

        double clampedFactor = Math.Clamp(factor, 0.05, 20.0);
        double offsetX = dx.HasValue && double.IsFinite(dx.Value) ? dx.Value : 0.0;
        double offsetY = dy.HasValue && double.IsFinite(dy.Value) ? dy.Value : 0.0;

        var selected = SelectShapesOnUi(group);
        if (selected.Count == 0)
            return 0;

        if (!TryComputeCentroid(selected, out double cx, out double cy))
            return 0;

        PushShapeUndoSnapshotOnUi();
        foreach (var shape in selected)
        {
            for (int i = 0; i < shape.Points.Count; i++)
            {
                var p = shape.Points[i];
                shape.Points[i] = (
                    cx + (p.X - cx) * clampedFactor + offsetX,
                    cy + (p.Y - cy) * clampedFactor + offsetY);
            }

            if (shape.Radius.HasValue)
                shape.Radius = shape.Radius.Value * clampedFactor;
            shape.MarkMutated();
        }

        CommitSceneChangeOnUi();
        return selected.Count;
    });

    public int CopyShapes(string? group) => RunOnUi(() =>
    {
        var selected = SelectShapesOnUi(group);
        _shapeClipboard = selected.Select(s => s.Clone()).ToList();
        return _shapeClipboard.Count;
    });

    public int PasteShapes(double? targetX, double? targetY) => RunOnUi(() =>
    {
        if (_shapeClipboard.Count == 0)
            return 0;

        double dx = 24.0;
        double dy = 24.0;
        if (targetX.HasValue && targetY.HasValue &&
            double.IsFinite(targetX.Value) && double.IsFinite(targetY.Value) &&
            TryComputeCentroid(_shapeClipboard, out double cx, out double cy))
        {
            dx = targetX.Value - cx;
            dy = targetY.Value - cy;
        }

        PushShapeUndoSnapshotOnUi();
        int pasted = 0;
        foreach (var template in _shapeClipboard)
        {
            var copy = template.CloneWithId($"shape-{_nextShapeSeq++}");
            for (int i = 0; i < copy.Points.Count; i++)
            {
                var p = copy.Points[i];
                copy.Points[i] = (p.X + dx, p.Y + dy);
            }
            _shapes.Add(copy);
            pasted++;
        }

        CommitSceneChangeOnUi();
        return pasted;
    });

    public bool UndoShape() => RunOnUi(() =>
    {
        if (_shapeUndoStack.Count == 0)
            return false;

        var openBoards = _canvases.Select(static c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var snapshot = _shapeUndoStack.Pop();
        _shapes.Clear();
        foreach (var s in snapshot)
        {
            if (s.CanvasId is null || openBoards.Contains(s.CanvasId))
                _shapes.Add(s);
        }
        CommitSceneChangeOnUi();
        return true;
    });

    internal List<(nint DisplayHandle, InkStrokeRecord Stroke)> GetCommittedInkStrokesSnapshot() => RunOnUi(() =>
    {
        var list = new List<(nint DisplayHandle, InkStrokeRecord Stroke)>();
        foreach (var s in _shapes)
        {
            if (s.SourceInkStroke is not { } stroke)
                continue;
            if (s.CanvasId is null)
            {
                list.Add((s.DisplayHandle ?? _activeDisplayHandle, stroke));
            }
            else if (_canvases.FirstOrDefault(c => string.Equals(c.Id, s.CanvasId, StringComparison.OrdinalIgnoreCase)) is { } board)
            {
                list.Add((board.DisplayHandle ?? _activeDisplayHandle, stroke));
            }
        }
        return list;
    });

    public int ClearOverlay(string? scope, int? ownerPid = null, bool hasExplicitOwner = false) => RunOnUi(() =>
    {
        if (string.IsNullOrWhiteSpace(scope))
            return 0;
        string normalized = scope.Trim().ToLowerInvariant();
        int removed = 0;
        var discarded = new List<LabelSceneItem>();

        switch (normalized)
        {
            case "all":
                removed = _highlights.Count + _cards.Count + _labels.Count + _shapes.Count + _platters.Count + _canvases.Count;
                if (_labels.Count > 0)
                    StartExitForLabelsOnUi(_labels.ToList());
                _highlights.Clear();
                _cards.Clear();
                _labels.Clear();
                _animatedLabelKeys.Clear();
                _labelAppearTimesSec.Clear();
                _stashedFormalLabelsByStreamingId.Clear();
                _previewShapesByKey.Clear();
                _shapes.Clear();
                _platters.Clear();
                _canvases.Clear();
                _shapeUndoStack.Clear();
                _shapeClipboard.Clear();
                _clickEffectLayer.Clear();
                break;

            case "shapes":
            case "drawings":
            case "draw":
                if (_shapes.Count > 0)
                    PushShapeUndoSnapshotOnUi();
                removed = _shapes.Count + _previewShapesByKey.Count;
                _shapes.Clear();
                _previewShapesByKey.Clear();
                break;

            case "labels":
            case "text":
                removed = _labels.Count;
                if (_labels.Count > 0)
                    StartExitForLabelsOnUi(_labels.ToList());
                _labels.Clear();
                _animatedLabelKeys.Clear();
                _labelAppearTimesSec.Clear();
                _stashedFormalLabelsByStreamingId.Clear();
                break;

            case "platters":
            case "panels":
                removed = _platters.Count;
                _platters.Clear();
                break;

            case "canvases":
            case "whiteboards":
            case "canvas":
                if (_shapes.Any(s => s.CanvasId != null))
                    PushShapeUndoSnapshotOnUi();
                removed = _canvases.Count;
                _canvases.Clear();
                removed += _shapes.RemoveAll(s => s.CanvasId != null);
                PruneShapeHistoryOnUi(static s => s.CanvasId != null);
                removed += _labels.RemoveAll(l => l.CanvasId != null);
                removed += _platters.RemoveAll(p => p.CanvasId != null);
                break;

            case "cards":
                removed = _cards.Count;
                _cards.Clear();
                break;

            case "highlights":
            case "boxes":
                removed = _highlights.Count;
                _highlights.Clear();
                break;

            default:
                string target = scope!.Trim();
                int? effectiveOwner = hasExplicitOwner ? ownerPid : _activeExternalAppPid;
                bool MatchesId(string? id) => string.Equals(id, target, StringComparison.OrdinalIgnoreCase);
                bool OnDesktop(nint? display, string? canvas = null) => canvas is null && (display ?? 0) == _activeDisplayHandle;
                bool MatchesOwner(int? pid) => pid == effectiveOwner;
                bool MatchesShape(ShapeSceneItem s) => OnDesktop(s.DisplayHandle, s.CanvasId) && MatchesTarget(s, target) && MatchesOwner(s.OwnerPid);
                bool MatchesLabel(LabelSceneItem l) => OnDesktop(l.DisplayHandle, l.CanvasId) &&
                    (MatchesId(l.Id) || MatchesId(l.PersistentName)) &&
                    MatchesOwner(l.AttachedAppPid);
                var committedShapeIds = _shapes.Where(MatchesShape).Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var previewShapeIds = _previewShapesByKey.Values.Where(MatchesShape).Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (committedShapeIds.Count > 0 || previewShapeIds.Count > 0)
                {
                    if (committedShapeIds.Count > 0)
                        PushShapeUndoSnapshotOnUi();
                    removed += _shapes.RemoveAll(MatchesShape);
                    removed += PrunePreviewShapesCountOnUi(MatchesShape);
                    DesktopStrokesDismissed?.Invoke(_activeDisplayHandle, effectiveOwner, committedShapeIds, previewShapeIds);
                }
                PruneShapeHistoryOnUi(MatchesShape);

                var platter = _platters.Find(p => OnDesktop(p.DisplayHandle, p.CanvasId) && MatchesId(p.Id) && MatchesOwner(p.OwnerPid));
                if (platter is not null)
                {
                    discarded.AddRange(RemovePlattersOnUi([platter], replacing: false, MatchesOwner));
                    removed += 1 + discarded.Count;
                }
                foreach (var label in _labels.FindAll(MatchesLabel))
                {
                    _labels.Remove(label);
                    DiscardLabelOnUi(label, discarded);
                    removed++;
                }
                removed += _highlights.RemoveAll(h => OnDesktop(h.DisplayHandle) && MatchesId(h.Id) && MatchesOwner(h.OwnerPid));
                removed += _cards.RemoveAll(c => OnDesktop(c.DisplayHandle) && MatchesId(c.Id) && MatchesOwner(c.OwnerPid));
                if (removed > 0)
                    _inkCloseController.InvalidateTarget(_activeDisplayHandle, discarded.Select(l => l.Id).Append(target));
                break;
        }

        if (removed > 0 || normalized == "all")
            CommitSceneChangeOnUi();
        if (discarded.Count > 0)
            NotifyRemovedInkOnUi(discarded);
        return removed;
    });

    internal int ClearByIdOnUi(string target, string? canvasId, int? ownerPid, bool removedStroke)
    {
        bool MatchesId(string? id) => string.Equals(id, target, StringComparison.OrdinalIgnoreCase);
        bool InScope(string? board, nint? display) => canvasId is null
            ? board is null && (display ?? 0) == _activeDisplayHandle
            : string.Equals(canvasId, board, StringComparison.OrdinalIgnoreCase);
        // PR #141 strict desktop PID isolation: canvas clears stay shared by CanvasId; desktop clears match exact OwnerPid.
        bool MatchesOwner(int? pid) => canvasId is not null || pid == ownerPid;
        bool MatchesShape(ShapeSceneItem s) => InScope(s.CanvasId, s.DisplayHandle) &&
            MatchesId(s.Id) && MatchesOwner(s.OwnerPid);
        int removed = _shapes.RemoveAll(MatchesShape) + PrunePreviewShapesCountOnUi(MatchesShape);
        PruneShapeHistoryOnUi(MatchesShape);

        var platter = _platters.Find(p => InScope(p.CanvasId, p.DisplayHandle) && MatchesId(p.Id) && MatchesOwner(p.OwnerPid));
        var discarded = platter is null ? [] : RemovePlattersOnUi([platter], replacing: false, MatchesOwner);
        discarded.AddRange(PruneLabelsOnUi(l => InScope(l.CanvasId, l.DisplayHandle) &&
            MatchesId(l.PersistentName ?? l.Id) && MatchesOwner(l.AttachedAppPid), animate: true));
        removed += discarded.Count + (platter is null ? 0 : 1);
        if (canvasId is null)
        {
            removed += _highlights.RemoveAll(h => h.DisplayHandle == _activeDisplayHandle && MatchesId(h.Id) && MatchesOwner(h.OwnerPid));
            removed += _cards.RemoveAll(c => c.DisplayHandle == _activeDisplayHandle && MatchesId(c.Id) && MatchesOwner(c.OwnerPid));
            if (removed > 0)
                _inkCloseController.InvalidateTarget(_activeDisplayHandle, discarded.Select(l => l.Id).Append(target));
        }

        if (removed > 0)
        {
            CommitSceneChangeOnUi();
            NotifyRemovedInkOnUi(discarded);
        }
        return removed;
    }

    public void ClearAll() => ClearOverlay("all");

    /// <summary>
    /// Thread-safe summary of currently visible overlay items for model system prompt context.
    /// </summary>
    public string DescribeVisibleOverlays() => _cachedVisibleSummary;
    public bool HasEphemeralDesktopInkTexts => _hasEphemeralDesktopInkTexts;

    public static Color ParseOverlayColor(string? colorToken, Color? fallback = null) =>
        OverlayColorParser.Parse(colorToken, fallback);

    private bool MatchesActiveDisplay(nint? displayHandle, string? canvasId) =>
        !string.IsNullOrWhiteSpace(canvasId) ||
        displayHandle is null ||
        displayHandle.Value == 0 ||
        _activeDisplayHandle == 0 ||
        displayHandle.Value == _activeDisplayHandle;

    private bool IsShapeVisibleForActiveDisplay(ShapeSceneItem shape) =>
        MatchesActiveDisplay(shape.DisplayHandle, shape.CanvasId);

    private bool IsLabelVisibleForActiveDisplay(LabelSceneItem label) =>
        MatchesActiveDisplay(label.DisplayHandle, label.CanvasId);

    private bool IsPlatterVisibleForActiveDisplay(PlatterSceneItem platter) =>
        MatchesActiveDisplay(platter.DisplayHandle, platter.CanvasId);

    private bool IsCardVisible(CardSceneItem card) => MatchesActiveDisplay(card.DisplayHandle, null);
    private bool IsHighlightVisible(HighlightSceneItem highlight) => MatchesActiveDisplay(highlight.DisplayHandle, null);

    private bool HasPersistentVisibleItems() =>
        _cards.Any(IsCardVisible) ||
        _labels.Any(l => IsLabelVisibleForActiveApp(l) && IsLabelVisibleForActiveDisplay(l)) ||
        _shapes.Any(IsShapeVisibleForActiveDisplay) ||
        _previewShapesByKey.Values.Any(IsShapeVisibleForActiveDisplay) ||
        _platters.Any(IsPlatterVisibleForActiveDisplay) ||
        _canvases.Count > 0;

    private bool HasAnyVisibleItems() =>
        HasPersistentVisibleItems() || _highlights.Any(IsHighlightVisible) || _clickEffectLayer.HasActiveRipples;

    private bool IsLabelVisibleForActiveApp(LabelSceneItem label) =>
        !label.IsInkText ||
        !string.IsNullOrWhiteSpace(label.CanvasId) ||
        InkTextLayout.IsAttachmentVisible(label.AttachedAppPid, _activeExternalAppPid);

    private void SyncHoverMonitorOnUi()
    {
        bool hasHoverCloseTargets =
            _shapes.Any(CanDismissShape) ||
            _previewShapesByKey.Values.Any(CanDismissShape) ||
            _labels.Any(l => string.IsNullOrWhiteSpace(l.CanvasId) && IsLabelVisibleForActiveApp(l) && IsLabelVisibleForActiveDisplay(l)) ||
            _platters.Any(p => string.IsNullOrWhiteSpace(p.CanvasId) && IsPlatterVisibleForActiveDisplay(p));
        _inkCloseController.SyncMonitor(hasHoverCloseTargets);
    }

    private void CommitSceneChangeOnUi(bool persistentChanged = true)
    {
        ReconcileEphemeralInkDeadlinesOnUi();
        RebuildSummaryCacheOnUi();
        UpdateLeftClickHookOnUi();
        SyncHoverMonitorOnUi();

        bool wasVisible = IsVisible;
        bool hasPersistent = HasPersistentVisibleItems();
        if (!hasPersistent)
        {
            ClearPersistentVisualLayersOnUi();
            if (IsVisible)
                Hide();
            if (persistentChanged && wasVisible)
                Interlocked.Increment(ref _persistentVisualRevision);
            ReconcileFaceAnchorsOnUi();
        }
        else
        {
            EnsureOverlayWindowReadyOnUi();
            SyncSurfaceBoundsOnUi();
            RenderPersistentSceneOnUi();
            if (persistentChanged)
                Interlocked.Increment(ref _persistentVisualRevision);
            ReconcileFaceAnchorsOnUi();
        }

        RenderTransientHighlightsOnUi();
        _transientEffects.SyncVisibilityOnUi();
        if (_transientEffects.IsVisible)
            _transientEffects.BringAbovePersistentOnUi();
    }

    private void UpdateLeftClickHookOnUi()
    {
        bool needHook = !_isDisposed &&
                        _labels.Any(l => l.IsInkText && l.CanvasId is null &&
                                         IsLabelVisibleForActiveDisplay(l) && IsLabelVisibleForActiveApp(l));
        if (needHook)
        {
            if (_mouseHookHandle == nint.Zero)
            {
                _mouseHookProc ??= MouseHookCallback;
                _mouseHookHandle = SetWindowsHookExW(WH_MOUSE_LL, _mouseHookProc, nint.Zero, 0);
            }
        }
        else
        {
            UninstallLeftClickHookOnUi();
        }
    }

    private void UninstallLeftClickHookOnUi()
    {
        if (_mouseHookHandle != nint.Zero)
        {
            UnhookWindowsHookEx(_mouseHookHandle);
            _mouseHookHandle = nint.Zero;
        }
    }

    private nint MouseHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && wParam == (nint)WM_LBUTTONDOWN && !_isDisposed)
        {
            var hookStruct = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            int clickX = hookStruct.Pt.X;
            int clickY = hookStruct.Pt.Y;
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (!_isDisposed)
                        DismissDesktopInkTextAtPhysical(clickX, clickY);
                });
            }
        }
        return CallNextHookEx(_mouseHookHandle, nCode, wParam, lParam);
    }

    private void EnsureOverlayWindowReadyOnUi()
    {
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        if (!_hwndConfigured)
        {
            if (HwndSource.FromHwnd(hwnd) is { } source)
                source.AddHook(WndProc);

            int style = GetWindowLongW(hwnd, GWL_EXSTYLE);
            SetWindowLongW(hwnd, GWL_EXSTYLE, style | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW);
            ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, _capturable);
            _hwndConfigured = true;
        }

        if (!IsVisible)
        {
            Show();
            ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, _capturable);
        }
    }

    private void SyncSurfaceBoundsOnUi()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero)
            return;

        int vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vWidth = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vHeight = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (vWidth <= 0 || vHeight <= 0)
        {
            vLeft = 0;
            vTop = 0;
            vWidth = 1920;
            vHeight = 1080;
        }

        SetWindowPos(
            hwnd,
            HWND_TOPMOST,
            vLeft,
            vTop,
            vWidth,
            vHeight,
            SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_NOOWNERZORDER);

        if (GetWindowRect(hwnd, out var rect))
        {
            _surfaceOriginPhysX = rect.Left;
            _surfaceOriginPhysY = rect.Top;
        }
        else
        {
            _surfaceOriginPhysX = vLeft;
            _surfaceOriginPhysY = vTop;
        }
    }

    private (double M11, double M22) GetDeviceToDipScaleOnUi()
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is { } target)
        {
            var m = target.TransformFromDevice;
            if (m.M11 > 0 && m.M22 > 0)
                return (m.M11, m.M22);
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        double m11 = dpi.DpiScaleX > 0 ? 1.0 / dpi.DpiScaleX : 1.0;
        double m22 = dpi.DpiScaleY > 0 ? 1.0 / dpi.DpiScaleY : 1.0;
        return (m11, m22);
    }

    private Point ToCanvasDip(double physX, double physY, double m11, double m22) =>
        new((physX - _surfaceOriginPhysX) * m11, (physY - _surfaceOriginPhysY) * m22);

    private static double SurfacePixelsPerDip(double m11, double m22) => 2.0 / (m11 + m22);

    private void ClearPersistentVisualLayersOnUi()
    {
        _canvasLayerCache.Clear(_canvasLayer);
        _platterLayerCache.Clear(_platterLayer);
        _shapeLayerCache.Clear(_shapeLayer);
        _labelLayerCache.Clear(_labelLayer);
        _cardLayer.Children.Clear();
    }

    private void RenderSceneOnUi()
    {
        RenderPersistentSceneOnUi();
        RenderTransientHighlightsOnUi();
    }

    private void RenderTransientHighlightsOnUi()
    {
        _highlightLayer.Children.Clear();
        if (!_highlights.Any(IsHighlightVisible))
            return;
        _transientEffects.EnsureReadyAndSyncBoundsOnUi();
        var (m11, m22) = _transientEffects.GetDeviceToDipScale();
        foreach (var hl in _highlights.Where(IsHighlightVisible))
            RenderHighlight(hl, m11, m22);
    }

    private string SurfaceFingerprint(double m11, double m22) =>
        FormattableString.Invariant($"{_surfaceOriginPhysX},{_surfaceOriginPhysY}|{m11:G9},{m22:G9}");

    private static string BuildShapeFingerprint(ShapeSceneItem item, string surfaceFp)
    {
        var sb = new StringBuilder(96);
        sb.Append(surfaceFp).Append('|').Append(item.Kind).Append('|').Append(item.Revision)
          .Append('|').Append(item.Color).Append('|').Append(item.Fill)
          .Append('|').Append(item.StrokeWidth.ToString("G9", CultureInfo.InvariantCulture))
          .Append('|').Append(item.Radius?.ToString("G9", CultureInfo.InvariantCulture))
          .Append('|').Append(item.StartAngle?.ToString("G9", CultureInfo.InvariantCulture))
          .Append('|').Append(item.EndAngle?.ToString("G9", CultureInfo.InvariantCulture))
          .Append('|').Append(item.Points.Count);
        foreach (var pt in item.Points)
        {
            sb.Append(';').Append(pt.X.ToString("G9", CultureInfo.InvariantCulture))
              .Append(',').Append(pt.Y.ToString("G9", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private void RenderPersistentSceneOnUi()
    {
        var (m11, m22) = GetDeviceToDipScaleOnUi();
        string surfaceFp = SurfaceFingerprint(m11, m22);

        // 1. Incrementally reconcile floating canvases in canonical z-order
        var canvasDesired = new List<(string, string, Func<bool, UIElement>)>(_canvases.Count);
        foreach (var canvas in _canvases)
        {
            var captured = canvas;
            string fp = FormattableString.Invariant(
                $"{surfaceFp}|{captured.Id}|{captured.Title}|{captured.X:G9},{captured.Y:G9},{captured.Width:G9},{captured.Height:G9}|{captured.IsFocused}");
            canvasDesired.Add((captured.Id.ToLowerInvariant(), fp, _ => BuildWhiteboardCanvasElement(captured, m11, m22)));
        }
        _canvasLayerCache.Reconcile(_canvasLayer, canvasDesired);

        // 2. Incrementally reconcile glass platters (16-item deterministic latest suffix cap, PR #109)
        var visiblePlatters = GetReconciledVisiblePlattersOnUi();
        var platterDesired = new List<(GlassPlatterSemanticKey, string, Func<bool, UIElement>)>(visiblePlatters.Count);
        foreach (var platter in visiblePlatters)
        {
            var captured = platter;
            string fp = FormattableString.Invariant(
                $"{surfaceFp}|{captured.X1:G9},{captured.Y1:G9},{captured.X2:G9},{captured.Y2:G9}|{captured.Tint}|{captured.CornerRadius:G9}");
            platterDesired.Add((captured.SemanticKey, fp, _ => BuildPlatterElement(captured, m11, m22)));
        }
        _platterLayerCache.Reconcile(_platterLayer, platterDesired);

        // 3. Incrementally reconcile shapes & ink strokes (512-item deterministic latest suffix cap, PR #109),
        //    overlaying active uncommitted previews without displacing committed shapes in `_shapes`.
        var visibleShapes = GetReconciledVisibleShapesOnUi();
        var shapeDesired = new List<(DrawnShapeSemanticKey, string, Func<bool, UIElement>)>(visibleShapes.Count + _previewShapesByKey.Count);
        var renderedShapeKeys = new HashSet<DrawnShapeSemanticKey>();
        foreach (var shape in visibleShapes)
        {
            var effective = _previewShapesByKey.TryGetValue(shape.SemanticKey, out var preview) ? preview : shape;
            renderedShapeKeys.Add(shape.SemanticKey);
            if (effective.Points.Count == 0)
                continue;
            var captured = effective;
            string fp = BuildShapeFingerprint(captured, surfaceFp);
            shapeDesired.Add((captured.SemanticKey, fp, _ => BuildShapeElement(captured, m11, m22)));
        }
        foreach (var kv in _previewShapesByKey)
        {
            if (renderedShapeKeys.Contains(kv.Key) || !IsShapeVisibleForActiveDisplay(kv.Value) || kv.Value.Points.Count == 0)
                continue;
            var captured = kv.Value;
            string fp = BuildShapeFingerprint(captured, surfaceFp);
            shapeDesired.Add((captured.SemanticKey, fp, _ => BuildShapeElement(captured, m11, m22)));
        }
        _shapeLayerCache.Reconcile(_shapeLayer, shapeDesired);

        // 4. Incrementally reconcile floating labels & ink text1 pills (48-item cap, keyed by (Source, Id, Canvas, Display))
        var visibleLabels = GetReconciledVisibleLabelsOnUi();
        var labelDesired = new List<(FloatingLabelSemanticKey, string, Func<bool, UIElement>)>(visibleLabels.Count);
        foreach (var label in visibleLabels)
        {
            var captured = label;
            var layout = ResolveLabelLayoutPhysicalOnUi(captured, m11, m22);
            string fp = FormattableString.Invariant(
                $"{surfaceFp}|{captured.Text}|{captured.Color}|{captured.Style}|{captured.Size:G9}|{captured.Emphasized}|{captured.Background}|{captured.IsStreaming}|{layout.AnchorX:G9},{layout.AnchorY:G9},{layout.MaxTextWidth:G9}");
            labelDesired.Add((captured.SemanticKey, fp, isNew => BuildPositionedLabelElement(captured, layout, m11, m22, isNew)));
        }
        _labelLayerCache.Reconcile(_labelLayer, labelDesired);

        // 5. Info cards stack
        _cardLayer.Children.Clear();
        if (_cards.Any(IsCardVisible))
            RenderCardStack(m11, m22);

        // 6. Apply live leaf face-tracking TranslateTransforms to retained shape & label elements.
        ApplyAllFaceTransformsOnUi(m11, m22);
    }

    private (double Dx, double Dy) GetFaceOffsetPhysicalOnUi(FaceAnchorKey? key) =>
        key is { } k && _faceOffsetsPhys.TryGetValue(k, out var offset)
            ? offset
            : (0.0, 0.0);

    private void ApplyLeafTranslateTransformOnUi(UIElement element, double dxDip, double dyDip)
    {
        if (_faceTransforms.TryGetValue(element, out var existing))
        {
            if (existing.X != dxDip) existing.X = dxDip;
            if (existing.Y != dyDip) existing.Y = dyDip;
            return;
        }

        if (dxDip == 0.0 && dyDip == 0.0)
            return;

        var tt = new TranslateTransform(dxDip, dyDip);
        _faceTransforms.Add(element, tt);
        _hasAnyAppliedFaceTransform = true;

        var current = element.RenderTransform;
        if (current is null || ReferenceEquals(current, Transform.Identity))
        {
            element.RenderTransform = tt;
        }
        else if (current is TransformGroup group && !group.IsFrozen)
        {
            group.Children.Add(tt);
        }
        else
        {
            var composed = new TransformGroup();
            composed.Children.Add(current);
            composed.Children.Add(tt);
            element.RenderTransform = composed;
        }
    }

    private void ApplyAllFaceTransformsOnUi(double m11, double m22)
    {
        if (_faceOffsetsPhys.Count == 0 && !_hasAnyAppliedFaceTransform)
            return;

        foreach (var shape in GetReconciledVisibleShapesOnUi())
        {
            var effective = _previewShapesByKey.TryGetValue(shape.SemanticKey, out var preview) ? preview : shape;
            if (_shapeLayerCache.TryGetElement(effective.SemanticKey, out var el))
            {
                var (dx, dy) = GetFaceOffsetPhysicalOnUi(effective.FaceAnchorKey);
                ApplyLeafTranslateTransformOnUi(el, dx * m11, dy * m22);
            }
        }

        foreach (var kv in _previewShapesByKey)
        {
            if (_shapeLayerCache.TryGetElement(kv.Key, out var el))
            {
                var (dx, dy) = GetFaceOffsetPhysicalOnUi(kv.Value.FaceAnchorKey);
                ApplyLeafTranslateTransformOnUi(el, dx * m11, dy * m22);
            }
        }

        foreach (var label in GetReconciledVisibleLabelsOnUi())
        {
            if (_labelLayerCache.TryGetElement(label.SemanticKey, out var el))
            {
                var (dx, dy) = GetFaceOffsetPhysicalOnUi(label.FaceAnchorKey);
                ApplyLeafTranslateTransformOnUi(el, dx * m11, dy * m22);
            }
        }
    }

    internal void ApplyFaceTrackingOffsetsOnUi(
        IReadOnlyDictionary<FaceAnchorKey, (double Dx, double Dy)> offsets,
        long epoch)
    {
        if (_isDisposed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        if (epoch < _appliedFaceOffsetEpoch)
            return;

        _appliedFaceOffsetEpoch = epoch;
        _faceOffsetsPhys.Clear();
        foreach (var kv in offsets)
        {
            if (double.IsFinite(kv.Value.Dx) && double.IsFinite(kv.Value.Dy))
                _faceOffsetsPhys[kv.Key] = kv.Value;
        }

        if (!IsVisible)
            return;

        var (m11, m22) = GetDeviceToDipScaleOnUi();
        ApplyAllFaceTransformsOnUi(m11, m22);
    }

    internal void ClearFaceTrackingOffsetsOnUi()
    {
        if (_isDisposed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        _faceOffsetsPhys.Clear();
        _lastReconciledFaceAnchorSignature = string.Empty;
        if (!IsVisible)
            return;
        var (m11, m22) = GetDeviceToDipScaleOnUi();
        ApplyAllFaceTransformsOnUi(m11, m22);
    }

    internal void ForceReconcileFaceAnchorsOnUi()
    {
        if (_isDisposed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        _lastReconciledFaceAnchorSignature = string.Empty;
        ReconcileFaceAnchorsOnUi();
    }

    private PixelRect ResolveActiveDisplayBoundsPhysicalForFaceTrackingOnUi()
    {
        if (_activeDisplayHandle == 0)
            return default;
        if (_activeDisplayBoundsPhys is { IsValid: true } explicitBounds)
            return explicitBounds;
        var monitorBounds = ScreenCaptureService.GetMonitorBounds(_activeDisplayHandle);
        return monitorBounds.IsValid ? monitorBounds : default;
    }

    private void ReconcileFaceAnchorsOnUi()
    {
        if (_isDisposed)
            return;

        bool anyTracked = _shapes.Any(static s => s.TrackFace) ||
                          _previewShapesByKey.Values.Any(static s => s.TrackFace) ||
                          _labels.Any(static l => l.TrackFace);
        if (!anyTracked)
        {
            if (_lastReconciledFaceAnchorSignature.Length == 0)
                return;
            _lastReconciledFaceAnchorSignature = string.Empty;
            _faceOffsetsPhys.Clear();
            FaceAnchorsChanged?.Invoke([], null);
            return;
        }

        var descriptors = new List<FaceTrackedAnchorDescriptor>();
        FaceDisplayGeometry? geometry = null;
        var monBounds = ResolveActiveDisplayBoundsPhysicalForFaceTrackingOnUi();

        if (IsVisible && _activeDisplayHandle != 0 && monBounds.IsValid)
        {
            var (m11, m22) = GetDeviceToDipScaleOnUi();
            double dpiScale = GetActiveMonitorDpiScaleOnUi(_activeDisplayHandle, m11, m22);
            geometry = new FaceDisplayGeometry(_activeDisplayHandle, monBounds.Width, monBounds.Height, dpiScale);

            double ToNormX(double physX) => (physX - monBounds.Left) / monBounds.Width;
            double ToNormY(double physY) => (physY - monBounds.Top) / monBounds.Height;
            OverlayRect ToNormRect(OverlayRect phys) => new(
                ToNormX(phys.Left),
                ToNormY(phys.Top),
                phys.Width / monBounds.Width,
                phys.Height / monBounds.Height);

            var visibleShapes = GetReconciledVisibleShapesOnUi();
            var seenShapeKeys = new HashSet<DrawnShapeSemanticKey>();
            void TryAddShapeAnchor(ShapeSceneItem shape)
            {
                if (!shape.TrackFace || !CanDismissShape(shape) || shape.Points.Count == 0 ||
                    shape.DisplayHandle is not { } dh || dh == 0 || dh != _activeDisplayHandle)
                {
                    return;
                }

                var bounds = shape.ComputeScreenBounds(dpiScale);
                var kind = shape.IsPenStroke ? FaceAnchorTargetKind.InkStroke : FaceAnchorTargetKind.DrawingShape;
                descriptors.Add(new FaceTrackedAnchorDescriptor(
                    anchorId: shape.Id,
                    displayHandle: dh,
                    ownerPid: shape.OwnerPid,
                    baseNormX: ToNormX(bounds.MidX),
                    baseNormY: ToNormY(bounds.MidY),
                    normBounds: bounds.IsFinite ? ToNormRect(bounds) : null,
                    kind: kind));
            }

            foreach (var shape in visibleShapes)
            {
                seenShapeKeys.Add(shape.SemanticKey);
                var effective = _previewShapesByKey.TryGetValue(shape.SemanticKey, out var preview) ? preview : shape;
                TryAddShapeAnchor(effective);
            }
            foreach (var kv in _previewShapesByKey)
            {
                if (!seenShapeKeys.Contains(kv.Key))
                    TryAddShapeAnchor(kv.Value);
            }

            foreach (var label in GetReconciledVisibleLabelsOnUi())
            {
                if (!label.TrackFace || !string.IsNullOrWhiteSpace(label.CanvasId) ||
                    label.DisplayHandle is not { } dh || dh == 0 || dh != _activeDisplayHandle ||
                    (label.AttachedAppPid is not null && label.AttachedAppPid != _activeExternalAppPid))
                {
                    continue;
                }

                var layout = ResolveLabelLayoutPhysicalOnUi(label, m11, m22);
                var est = layout.EstimatedRect;
                var kind = label.IsInkText ? FaceAnchorTargetKind.InkText : FaceAnchorTargetKind.DrawingLabel;
                descriptors.Add(new FaceTrackedAnchorDescriptor(
                    anchorId: label.Id,
                    displayHandle: dh,
                    ownerPid: label.AttachedAppPid,
                    baseNormX: ToNormX(est.IsFinite && est.Width > 0 ? est.MidX : label.X),
                    baseNormY: ToNormY(est.IsFinite && est.Height > 0 ? est.MidY : label.Y),
                    normBounds: est.IsFinite && est.Width > 0 && est.Height > 0 ? ToNormRect(est) : null,
                    kind: kind));
            }
        }

        var sig = new StringBuilder(descriptors.Count * 48);
        if (geometry is { } g)
            sig.Append(FormattableString.Invariant($"{g.DisplayHandle}:{g.WidthPx:F0}x{g.HeightPx:F0}@{g.EffectiveDpiScale:F3}|"));
        foreach (var d in descriptors)
        {
            string boundsPart = d.NormBounds is { } nb
                ? FormattableString.Invariant($"[{nb.Left:F4},{nb.Top:F4},{nb.Width:F4},{nb.Height:F4}]")
                : string.Empty;
            sig.Append(FormattableString.Invariant(
                $"{d.AnchorKey.DisplayHandle}:{d.AnchorKey.OwnerPid}:{d.AnchorKey.Kind}:{d.AnchorKey.AnchorId}@{d.BaseNormX:F4},{d.BaseNormY:F4}{boundsPart};"));
        }
        string signature = sig.ToString();
        if (string.Equals(signature, _lastReconciledFaceAnchorSignature, StringComparison.Ordinal))
            return;

        _lastReconciledFaceAnchorSignature = signature;
        if (descriptors.Count == 0)
        {
            _faceOffsetsPhys.Clear();
            if (IsVisible && _hasAnyAppliedFaceTransform)
            {
                var (m11Clear, m22Clear) = GetDeviceToDipScaleOnUi();
                ApplyAllFaceTransformsOnUi(m11Clear, m22Clear);
            }
        }
        else if (_faceOffsetsPhys.Count > 0)
        {
            var activeKeys = new HashSet<FaceAnchorKey>(descriptors.Select(static d => d.AnchorKey));
            bool pruned = false;
            foreach (var existingKey in _faceOffsetsPhys.Keys.ToArray())
            {
                if (!activeKeys.Contains(existingKey))
                {
                    _faceOffsetsPhys.Remove(existingKey);
                    pruned = true;
                }
            }
            if (pruned && IsVisible)
            {
                var (m11Prune, m22Prune) = GetDeviceToDipScaleOnUi();
                ApplyAllFaceTransformsOnUi(m11Prune, m22Prune);
            }
        }
        FaceAnchorsChanged?.Invoke(descriptors, geometry);
    }

    internal (double DxPhys, double DyPhys) GetDesktopStrokeFaceOffsetPhysicalOnUi(string strokeId, int? ownerPid)
    {
        if (_activeDisplayHandle == 0 || string.IsNullOrWhiteSpace(strokeId))
            return (0.0, 0.0);
        var key = FaceAnchorKey.Create(_activeDisplayHandle, ownerPid, FaceAnchorTargetKind.InkStroke, strokeId);
        return GetFaceOffsetPhysicalOnUi(key);
    }

    internal (double DxDip, double DyDip)? GetRenderedShapeFaceOffsetDipForTesting(string shapeId, string? canvasId = null) => RunOnUi(() =>
    {
        var match = _shapes.LastOrDefault(s =>
            IsShapeVisibleForActiveDisplay(s) &&
            string.Equals(s.Id, shapeId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(s.CanvasId, canvasId, StringComparison.OrdinalIgnoreCase));
        if (match is null || !_shapeLayerCache.TryGetElement(match.SemanticKey, out var el))
            return ((double DxDip, double DyDip)?)null;
        return _faceTransforms.TryGetValue(el, out var tt) ? (tt.X, tt.Y) : (0.0, 0.0);
    });

    internal (double DxDip, double DyDip)? GetRenderedLabelFaceOffsetDipForTesting(string labelId, string? canvasId = null) => RunOnUi(() =>
    {
        var match = _labels.LastOrDefault(l =>
            IsLabelVisibleForActiveDisplay(l) &&
            IsLabelVisibleForActiveApp(l) &&
            string.Equals(l.Id, labelId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(l.CanvasId, canvasId, StringComparison.OrdinalIgnoreCase));
        if (match is null || !_labelLayerCache.TryGetElement(match.SemanticKey, out var el))
            return ((double DxDip, double DyDip)?)null;
        return _faceTransforms.TryGetValue(el, out var tt) ? (tt.X, tt.Y) : (0.0, 0.0);
    });

    internal void InvokeHoverCloseShapeTargetForTesting(InkCloseTarget target) =>
        RunOnUi(() => { OnInkCloseShapeGroupDismissedOnUi(target); return true; });

    internal IReadOnlyList<(string Id, string Kind, string? CanvasId, IReadOnlyList<(double X, double Y)> Points)> GetShapeSnapshotsForTesting() => RunOnUi(() =>
        _shapes.Where(IsShapeVisibleForActiveDisplay)
            .Select(static s => (s.Id, s.Kind, s.CanvasId, (IReadOnlyList<(double X, double Y)>)s.Points.ToArray()))
            .ToArray());

    internal (double X, double Y)? GetRenderedPenStartPointPhysicalPxForTesting(string shapeId, string? canvasId = null) => RunOnUi(() =>
    {
        var match = _shapes.LastOrDefault(s =>
            IsShapeVisibleForActiveDisplay(s) &&
            string.Equals(s.Id, shapeId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(s.CanvasId, canvasId, StringComparison.OrdinalIgnoreCase));
        if (match is null || !_shapeLayerCache.TryGetElement(match.SemanticKey, out var el) ||
            el is not WpfPath { Data: PathGeometry { Figures: [{ } fig, ..] } })
            return ((double X, double Y)?)null;
        var (m11, m22) = GetDeviceToDipScaleOnUi();
        return (_surfaceOriginPhysX + fig.StartPoint.X / m11, _surfaceOriginPhysY + fig.StartPoint.Y / m22);
    });

    internal (double CornerRadius, double ClipRadiusX, double ClipRadiusY, bool HasShadow)? GetCanvasVisualMetricsForTesting(string canvasId) => RunOnUi(() =>
    {
        foreach (UIElement child in _canvasLayer.Children)
        {
            if (child is Grid host && string.Equals(host.Tag as string, canvasId, StringComparison.OrdinalIgnoreCase) &&
                host.Children.Count >= 2 && host.Children[0] is Border shadowBorder && host.Children[1] is Border clippedSurface)
            {
                var clipRect = clippedSurface.Clip as RectangleGeometry;
                return (clippedSurface.CornerRadius.TopLeft, clipRect?.RadiusX ?? 0, clipRect?.RadiusY ?? 0, shadowBorder.Effect is DropShadowEffect);
            }
        }
        return ((double, double, double, bool)?)null;
    });

    internal (double CornerRadius, double ClipRadiusX, double ClipRadiusY, bool HasShadow)? GetPlatterVisualMetricsForTesting(string platterId) => RunOnUi(() =>
    {
        foreach (UIElement child in _platterLayer.Children)
        {
            if (child is Grid host && string.Equals(host.Tag as string, platterId, StringComparison.OrdinalIgnoreCase) &&
                host.Children.Count >= 2 && host.Children[0] is Border shadowBorder && host.Children[1] is Border clippedSurface)
            {
                var clipRect = clippedSurface.Clip as RectangleGeometry;
                return (clippedSurface.CornerRadius.TopLeft, clipRect?.RadiusX ?? 0, clipRect?.RadiusY ?? 0, shadowBorder.Effect is DropShadowEffect);
            }
        }
        return ((double, double, double, bool)?)null;
    });

    private UIElement BuildWhiteboardCanvasElement(CanvasSceneItem item, double m11, double m22)
    {
        var origin = ToCanvasDip(item.X, item.Y, m11, m22);
        double w = Math.Max(120, item.Width * m11);
        double h = Math.Max(90, item.Height * m22);
        double radius = Math.Clamp(FloatingCanvasCornerRadius, 0, Math.Min(w, h) * 0.5);

        // PR #44: Separate rounded shadow silhouette from continuously rounded clipped surface
        // so inner header/content never produces rectangular corner spikes while preserving soft shadow.
        var host = new Grid
        {
            Width = w,
            Height = h,
            Background = Brushes.Transparent,
            Tag = item.Id
        };

        var shadowHost = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(radius),
            Background = new SolidColorBrush(Color.FromArgb(0xEC, 0xFA, 0xFC, 0xFF)),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                Opacity = 0.24,
                BlurRadius = 28,
                ShadowDepth = 8,
                Direction = 270
            }
        };

        var clipGeometry = new RectangleGeometry(new Rect(0, 0, w, h), radius, radius);
        clipGeometry.Freeze();

        var outer = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(radius),
            Background = new SolidColorBrush(Color.FromArgb(0xEC, 0xFA, 0xFC, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0xCB, 0xD5, 0xE1)),
            BorderThickness = new Thickness(1.2),
            ClipToBounds = true,
            Clip = clipGeometry
        };

        var layout = new DockPanel { LastChildFill = true };

        var header = new Border
        {
            Height = 38,
            CornerRadius = new CornerRadius(Math.Max(0, radius - 1), Math.Max(0, radius - 1), 0, 0),
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0xF1, 0xF5, 0xF9)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x88, 0xCB, 0xD5, 0xE1)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 0, 14, 0)
        };
        DockPanel.SetDock(header, Dock.Top);

        var headerRow = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        var idPill = new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.FromArgb(0x1F, 0x3B, 0x82, 0xF6)),
            Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = item.Id,
                FontFamily = UiFontFamily,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB))
            }
        };
        DockPanel.SetDock(idPill, Dock.Right);
        headerRow.Children.Add(idPill);

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new Ellipse
        {
            Width = 9,
            Height = 9,
            Fill = new SolidColorBrush(DefaultAccentColor),
            Margin = new Thickness(0, 0, 9, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = item.Title,
            FontFamily = UiFontFamily,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A)),
            VerticalAlignment = VerticalAlignment.Center
        });
        headerRow.Children.Add(titleStack);

        header.Child = headerRow;
        layout.Children.Add(header);
        outer.Child = layout;

        host.Children.Add(shadowHost);
        host.Children.Add(outer);

        Canvas.SetLeft(host, origin.X);
        Canvas.SetTop(host, origin.Y);
        return host;
    }

    private UIElement BuildPlatterElement(PlatterSceneItem item, double m11, double m22)
    {
        var topLeft = ToCanvasDip(item.X1, item.Y1, m11, m22);
        var bottomRight = ToCanvasDip(item.X2, item.Y2, m11, m22);
        double w = Math.Max(4, bottomRight.X - topLeft.X);
        double h = Math.Max(4, bottomRight.Y - topLeft.Y);

        Color fillColor;
        Color borderColor;
        string tint = item.Tint?.Trim().ToLowerInvariant() ?? string.Empty;
        if (string.IsNullOrEmpty(tint) || tint == "dark")
        {
            fillColor = Color.FromArgb(0xCC, 0x0F, 0x17, 0x2A);
            borderColor = Color.FromArgb(0x45, 0x94, 0xA3, 0xB8);
        }
        else if (tint == "glass")
        {
            fillColor = Color.FromArgb(0xB8, 0x1E, 0x29, 0x3B);
            borderColor = Color.FromArgb(0x55, 0xE2, 0xE8, 0xF0);
        }
        else if (tint is "light" or "white")
        {
            fillColor = Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF);
            borderColor = Color.FromArgb(0x99, 0xCB, 0xD5, 0xE1);
        }
        else
        {
            var baseColor = ParseOverlayColor(item.Tint);
            byte alpha = baseColor.A == 255 ? (byte)0x5C : baseColor.A;
            fillColor = Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B);
            borderColor = Color.FromArgb(0x99, baseColor.R, baseColor.G, baseColor.B);
        }

        double cornerDip = Math.Clamp(item.CornerRadius, 0, Math.Min(w, h) * 0.5);
        var host = new Grid
        {
            Width = w,
            Height = h,
            Background = Brushes.Transparent,
            Tag = item.Id
        };

        var shadowHost = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(cornerDip),
            Background = new SolidColorBrush(fillColor),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                Opacity = 0.25,
                BlurRadius = 18,
                ShadowDepth = 4,
                Direction = 270
            }
        };

        Geometry? clipGeometry = null;
        if (cornerDip > 0)
        {
            var rectClip = new RectangleGeometry(new Rect(0, 0, w, h), cornerDip, cornerDip);
            rectClip.Freeze();
            clipGeometry = rectClip;
        }

        var border = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(cornerDip),
            Background = new SolidColorBrush(fillColor),
            BorderBrush = new SolidColorBrush(borderColor),
            BorderThickness = new Thickness(1.2),
            ClipToBounds = cornerDip > 0,
            Clip = clipGeometry
        };

        host.Children.Add(shadowHost);
        host.Children.Add(border);

        Canvas.SetLeft(host, topLeft.X);
        Canvas.SetTop(host, topLeft.Y);
        return host;
    }

    private UIElement BuildShapeElement(ShapeSceneItem item, double m11, double m22)
    {
        if (item.Points.Count == 0)
            return new Canvas { IsHitTestVisible = false };

        Color strokeColor = ParseOverlayColor(item.Color);
        Brush strokeBrush = new SolidColorBrush(strokeColor);
        Brush? fillBrush = OverlayColorParser.ResolveFillColor(item.Kind, item.Fill, strokeColor) is { } fill
            ? new SolidColorBrush(fill) : null;
        double strokeDip = Math.Clamp(item.StrokeWidth, 1.0, 48.0);

        var pts = new List<Point>(item.Points.Count);
        foreach (var p in item.Points)
            pts.Add(ToCanvasDip(p.X, p.Y, m11, m22));

        switch (item.Kind)
        {
            case "rect":
            case "box":
            case "rectangle":
            case "fill":
            {
                if (item.Kind == "fill" && pts.Count >= 3)
                {
                    return new Polygon
                    {
                        Points = new PointCollection(pts),
                        Fill = fillBrush ?? new SolidColorBrush(Color.FromArgb(0x55, strokeColor.R, strokeColor.G, strokeColor.B)),
                        Stroke = string.IsNullOrWhiteSpace(item.Color) ? null : strokeBrush,
                        StrokeThickness = strokeDip,
                        StrokeLineJoin = PenLineJoin.Round
                    };
                }

                var rect = ComputeBoundingRect(pts);
                var shape = new Rectangle
                {
                    Width = Math.Max(2, rect.Width),
                    Height = Math.Max(2, rect.Height),
                    Stroke = item.Kind == "fill" && string.IsNullOrWhiteSpace(item.Color) ? null : strokeBrush,
                    StrokeThickness = item.Kind == "fill" && string.IsNullOrWhiteSpace(item.Color) ? 0 : strokeDip,
                    Fill = fillBrush,
                    RadiusX = item.Kind == "box" ? 6 : 2,
                    RadiusY = item.Kind == "box" ? 6 : 2
                };
                Canvas.SetLeft(shape, rect.Left);
                Canvas.SetTop(shape, rect.Top);
                return shape;
            }

            case "circle":
            case "ellipse":
            case "oval":
            {
                var bounds = item.ComputeScreenBounds(SurfacePixelsPerDip(m11, m22));
                var origin = ToCanvasDip(bounds.Left, bounds.Top, m11, m22);
                var ellipse = new Ellipse
                {
                    Width = bounds.Width * m11,
                    Height = bounds.Height * m22,
                    Stroke = strokeBrush,
                    StrokeThickness = strokeDip,
                    Fill = fillBrush
                };
                Canvas.SetLeft(ellipse, origin.X);
                Canvas.SetTop(ellipse, origin.Y);
                return ellipse;
            }

            case "arc":
            {
                Point center = pts[0];
                double scale = SurfacePixelsPerDip(m11, m22);
                double rDip = item.ComputeScreenBounds(scale).Width * 0.5 / scale;

                double startDeg = item.StartAngle ?? 0.0;
                double endDeg = item.EndAngle ?? 180.0;
                double sweep = endDeg - startDeg;

                if (Math.Abs(sweep) >= 359.99)
                {
                    var full = new Ellipse
                    {
                        Width = rDip * 2,
                        Height = rDip * 2,
                        Stroke = strokeBrush,
                        StrokeThickness = strokeDip,
                        Fill = fillBrush
                    };
                    Canvas.SetLeft(full, center.X - rDip);
                    Canvas.SetTop(full, center.Y - rDip);
                    return full;
                }

                double startRad = startDeg * Math.PI / 180.0;
                double endRad = endDeg * Math.PI / 180.0;
                var startPt = new Point(center.X + rDip * Math.Cos(startRad), center.Y + rDip * Math.Sin(startRad));
                var endPt = new Point(center.X + rDip * Math.Cos(endRad), center.Y + rDip * Math.Sin(endRad));

                var figure = new PathFigure { StartPoint = startPt, IsClosed = false };
                figure.Segments.Add(new ArcSegment(
                    endPt,
                    new Size(rDip, rDip),
                    rotationAngle: 0,
                    isLargeArc: Math.Abs(sweep) > 180.0,
                    sweepDirection: sweep >= 0 ? SweepDirection.Clockwise : SweepDirection.Counterclockwise,
                    isStroked: true));

                return new WpfPath
                {
                    Data = new PathGeometry { Figures = { figure } },
                    Stroke = strokeBrush,
                    StrokeThickness = strokeDip,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Fill = fillBrush
                };
            }

            case "arrow":
            {
                if (pts.Count < 2)
                    return BuildSingleDotElement(pts[0], strokeDip, strokeBrush);

                Point tip = pts[^1];
                Point prev = pts[^2];
                for (int i = pts.Count - 2; i >= 0; i--)
                {
                    if ((tip - pts[i]).Length > 0.5)
                    {
                        prev = pts[i];
                        break;
                    }
                }

                double dx = tip.X - prev.X;
                double dy = tip.Y - prev.Y;
                double segLen = Math.Sqrt(dx * dx + dy * dy);
                double headLen = Math.Clamp(strokeDip * 4.2, 12.0, 28.0);
                double angle = segLen > 1e-4 ? Math.Atan2(dy, dx) : 0.0;

                var shaftPts = new PointCollection(pts);
                if (segLen > headLen * 0.7)
                {
                    double ux = dx / segLen;
                    double uy = dy / segLen;
                    shaftPts[^1] = new Point(tip.X - ux * headLen * 0.65, tip.Y - uy * headLen * 0.65);
                }

                var container = new Canvas { IsHitTestVisible = false };
                var shaft = new Polyline
                {
                    Points = shaftPts,
                    Stroke = strokeBrush,
                    StrokeThickness = strokeDip,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Flat,
                    StrokeLineJoin = PenLineJoin.Round
                };
                container.Children.Add(shaft);

                const double headSpread = 26.0 * Math.PI / 180.0;
                var wingLeft = new Point(
                    tip.X - headLen * Math.Cos(angle - headSpread),
                    tip.Y - headLen * Math.Sin(angle - headSpread));
                var wingRight = new Point(
                    tip.X - headLen * Math.Cos(angle + headSpread),
                    tip.Y - headLen * Math.Sin(angle + headSpread));

                var head = new Polygon
                {
                    Points = new PointCollection { tip, wingLeft, wingRight },
                    Fill = strokeBrush
                };
                container.Children.Add(head);
                return container;
            }

            case "pen":
            case "pen2":
            case "pen3":
            case "pen4":
            case "pen5":
            case "pen6":
            case "pen7":
            case "freehand":
            case "stroke":
            {
                var dipPairs = new List<(double X, double Y)>(pts.Count);
                foreach (var p in pts)
                    dipPairs.Add((p.X, p.Y));

                var penGeom = InkPenGeometryResolver.Resolve(dipPairs, strokeDip, scaleFactor: 1.0);
                if (penGeom.Kind == InkPenGeometryKind.Empty)
                    return new Canvas { IsHitTestVisible = false };
                if (penGeom.Kind == InkPenGeometryKind.Dot)
                    return BuildSingleDotElement(new Point(penGeom.CenterX, penGeom.CenterY), penGeom.Diameter, strokeBrush);

                var figure = new PathFigure { StartPoint = pts[0], IsClosed = false };
                if (pts.Count == 2)
                {
                    figure.Segments.Add(new LineSegment(pts[1], isStroked: true));
                }
                else
                {
                    var firstMid = Midpoint(pts[0], pts[1]);
                    figure.Segments.Add(new LineSegment(firstMid, isStroked: true));
                    for (int i = 1; i < pts.Count - 1; i++)
                    {
                        var nextMid = Midpoint(pts[i], pts[i + 1]);
                        figure.Segments.Add(new QuadraticBezierSegment(pts[i], nextMid, isStroked: true));
                    }
                    figure.Segments.Add(new LineSegment(pts[^1], isStroked: true));
                }

                return new WpfPath
                {
                    Data = new PathGeometry { Figures = { figure } },
                    Stroke = strokeBrush,
                    StrokeThickness = strokeDip,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round
                };
            }

            case "polygon":
            {
                return new Polygon
                {
                    Points = new PointCollection(pts),
                    Stroke = strokeBrush,
                    StrokeThickness = strokeDip,
                    StrokeLineJoin = PenLineJoin.Round,
                    Fill = fillBrush
                };
            }

            case "line":
            case "polyline":
            default:
            {
                if (pts.Count == 1)
                    return BuildSingleDotElement(pts[0], strokeDip, strokeBrush);

                if (item.Kind == "polyline" && fillBrush is not null && pts.Count >= 3)
                {
                    bool hasStroke = !string.IsNullOrWhiteSpace(item.Color);
                    return new Polygon
                    {
                        Points = new PointCollection(pts),
                        Stroke = hasStroke ? strokeBrush : null,
                        StrokeThickness = hasStroke ? strokeDip : 0,
                        StrokeLineJoin = PenLineJoin.Round,
                        Fill = fillBrush
                    };
                }

                return new Polyline
                {
                    Points = new PointCollection(pts),
                    Stroke = strokeBrush,
                    StrokeThickness = strokeDip,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    Fill = fillBrush
                };
            }
        }
    }

    private static UIElement BuildSingleDotElement(Point center, double diameterDip, Brush brush)
    {
        double d = Math.Max(InkPenGeometryResolver.MinDotDiameter, diameterDip);
        var dot = new Ellipse { Width = d, Height = d, Fill = brush };
        Canvas.SetLeft(dot, center.X - d * 0.5);
        Canvas.SetTop(dot, center.Y - d * 0.5);
        return dot;
    }

    private void RenderHighlight(HighlightSceneItem item, double m11, double m22)
    {
        var topLeft = new Point(
            (item.X1 - _transientEffects.SurfaceOriginPhysX) * m11,
            (item.Y1 - _transientEffects.SurfaceOriginPhysY) * m22);
        var bottomRight = new Point(
            (item.X2 - _transientEffects.SurfaceOriginPhysX) * m11,
            (item.Y2 - _transientEffects.SurfaceOriginPhysY) * m22);
        double w = Math.Max(8, bottomRight.X - topLeft.X);
        double h = Math.Max(8, bottomRight.Y - topLeft.Y);

        Color accent = ParseOverlayColor(item.Color);
        var box = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(8),
            BorderBrush = new SolidColorBrush(accent),
            BorderThickness = new Thickness(2.5),
            Background = new SolidColorBrush(Color.FromArgb(0x1E, accent.R, accent.G, accent.B)),
            Effect = new DropShadowEffect
            {
                Color = accent,
                Opacity = 0.85,
                BlurRadius = 14,
                ShadowDepth = 0
            },
            Child = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(0.8)
            }
        };

        Canvas.SetLeft(box, topLeft.X);
        Canvas.SetTop(box, topLeft.Y);
        _highlightLayer.Children.Add(box);

        if (!string.IsNullOrWhiteSpace(item.Label))
        {
            var pill = new Border
            {
                CornerRadius = new CornerRadius(7),
                Background = new SolidColorBrush(Color.FromArgb(0xE0, 0x0F, 0x17, 0x2A)),
                BorderBrush = new SolidColorBrush(accent),
                BorderThickness = new Thickness(1.2),
                Padding = new Thickness(8, 3, 8, 3),
                Effect = new DropShadowEffect
                {
                    Color = Colors.Black,
                    Opacity = 0.35,
                    BlurRadius = 10,
                    ShadowDepth = 2
                },
                Child = new TextBlock
                {
                    Text = item.Label,
                    FontFamily = UiFontFamily,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White
                }
            };

            double pillTop = topLeft.Y >= 30 ? topLeft.Y - 28 : topLeft.Y + 6;
            Canvas.SetLeft(pill, topLeft.X);
            Canvas.SetTop(pill, pillTop);
            _highlightLayer.Children.Add(pill);
        }
    }

    internal const double CanvasTitleBarTopInset = 34.0;

    private Func<string, double, (double Width, double Height, bool IsMultiline)> BuildPhysicalTextMeasurerOnUi(
        double fontSize,
        FontWeight fontWeight,
        bool backgroundEnabled,
        bool reserveStreamingDot,
        double dpiScale,
        double m11,
        double m22,
        out double trailingInlinePhys)
    {
        double rawRenderScale = dpiScale * ((m11 + m22) * 0.5);
        double renderScale = double.IsFinite(rawRenderScale) && rawRenderScale > 0.0 ? rawRenderScale : 1.0;
        double renderedFontSize = fontSize * renderScale;
        double invScaleX = 1.0 / Math.Max(0.25, m11);
        double invScaleY = 1.0 / Math.Max(0.25, m22);

        if (reserveStreamingDot && backgroundEnabled)
        {
            var (singleLineTextHDip, _, _, _) = MeasureLabelTextMetricsOnUi(string.Empty, renderedFontSize, fontWeight, 1000.0);
            var singleLinePad = FloatingLabelLayoutResolver.PillPadding(backgroundEnabled: true, renderedFontSize, scale: renderScale, isMultiline: false);
            double singleLinePillHDip = Math.Max(28.0 * renderScale, singleLineTextHDip + singleLinePad.Vertical * 2.0);
            trailingInlinePhys = InkTextPillGeometry.ComputeStreamingDotMetrics(singleLinePillHDip).TotalBudget * invScaleX;
        }
        else
        {
            trailingInlinePhys = 0.0;
        }

        return (rawText, wrapWidthPhys) =>
        {
            string display = reserveStreamingDot && string.IsNullOrEmpty(rawText) ? " " : rawText;
            double wrapWidthDip = Math.Max(1.0, wrapWidthPhys * m11);
            var (_, wrappedWDip, wrappedHDip, isMulti) = MeasureLabelTextMetricsOnUi(display, renderedFontSize, fontWeight, wrapWidthDip);
            return (wrappedWDip * invScaleX, wrappedHDip * invScaleY, isMulti);
        };
    }

    private FloatingLabelResolvedLayout ResolveLabelLayoutPhysicalOnUi(LabelSceneItem item, double m11, double m22)
    {
        // PR #129 R2 P2 #3 + PR #167 R1 P1 #1: Share exact target-monitor effective DPI, WPF text metrics, and
        // streaming trailing-dot width reserve across WPF rendering, bottom clamping, hover/click hit-testing, and #151 avoidance!
        double dpiScale = GetActiveMonitorDpiScaleOnUi(_activeDisplayHandle, m11, m22);
        var (baseSize, baseWeight) = ResolveTypography(item.Style);
        double fontSize = item.Size is > 0 && double.IsFinite(item.Size.Value)
            ? Math.Clamp(item.Size.Value, 8.0, 120.0)
            : baseSize;
        FontWeight fontWeight = item.Emphasized ? FontWeights.Bold : baseWeight;
        bool reserveDot = item.IsInkText && item.IsStreaming;

        if (!string.IsNullOrWhiteSpace(item.CanvasId))
        {
            var canvas = _canvases.FirstOrDefault(c => c.Id.Equals(item.CanvasId, StringComparison.OrdinalIgnoreCase));
            if (canvas != null)
            {
                var canvasBounds = new OverlayRect(canvas.X, canvas.Y, Math.Max(120, canvas.Width), Math.Max(90, canvas.Height));
                var canvasPlatters = _platters
                    .Where(p => string.Equals(p.CanvasId, canvas.Id, StringComparison.OrdinalIgnoreCase))
                    .Select(static p => new OverlayRect(p.X1, p.Y1, Math.Max(0, p.X2 - p.X1), Math.Max(0, p.Y2 - p.Y1)))
                    .ToArray();
                var measurer = BuildPhysicalTextMeasurerOnUi(
                    fontSize, fontWeight, item.BackgroundEnabled, reserveDot, dpiScale, m11, m22, out double trailingPhys);
                return FloatingLabelLayoutResolver.ResolveLayout(
                    text: item.Text,
                    rawX: item.X,
                    rawY: item.Y,
                    fontSize: fontSize,
                    backgroundEnabled: item.BackgroundEnabled,
                    anchorTopLeft: true,
                    displayBounds: canvasBounds,
                    workAreaBounds: null,
                    clampToDesktopInsets: false,
                    topInset: CanvasTitleBarTopInset,
                    platterRects: canvasPlatters,
                    scaleFactor: dpiScale,
                    trailingInlineWidth: trailingPhys,
                    textMeasurer: measurer);
            }
        }

        return EvaluateDesktopLabelLayoutPhysicalOnUi(
            item.Text, item.X, item.Y, fontSize, item.BackgroundEnabled, m11, m22, isStreaming: reserveDot, fontWeight: fontWeight);
    }

    private FloatingLabelResolvedLayout EvaluateDesktopLabelLayoutPhysicalOnUi(
        string text,
        double rawX,
        double rawY,
        double fontSize,
        bool backgroundEnabled,
        double m11,
        double m22,
        bool isStreaming = false,
        FontWeight? fontWeight = null)
    {
        double dpiScale = GetActiveMonitorDpiScaleOnUi(_activeDisplayHandle, m11, m22);
        var displayBounds = GetActiveDisplayOverlayBoundsPhysicalOnUi();
        var workArea = GetActiveDisplayWorkAreaOverlayPhysicalOnUi();
        var desktopPlatters = GetVisibleDesktopPlatterRectsPhysicalOnUi();
        var measurer = BuildPhysicalTextMeasurerOnUi(
            fontSize, fontWeight ?? ResolveTypography(null).Weight, backgroundEnabled, isStreaming, dpiScale, m11, m22, out double trailingPhys);
        return FloatingLabelLayoutResolver.ResolveLayout(
            text: text,
            rawX: rawX,
            rawY: rawY,
            fontSize: fontSize,
            backgroundEnabled: backgroundEnabled,
            anchorTopLeft: true,
            displayBounds: displayBounds,
            workAreaBounds: workArea,
            clampToDesktopInsets: true,
            topInset: 0.0,
            platterRects: desktopPlatters,
            scaleFactor: dpiScale,
            trailingInlineWidth: trailingPhys,
            textMeasurer: measurer);
    }

    private UIElement BuildPositionedLabelElement(
        LabelSceneItem item,
        FloatingLabelResolvedLayout layout,
        double m11,
        double m22,
        bool isNew)
    {
        var (visual, pos) = BuildLabelVisual(item, layout, m11, m22);
        if (isNew && _animatedLabelKeys.Add(item.SemanticKey))
        {
            visual.Opacity = 0.0;
            visual.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(160))));
        }

        Canvas.SetLeft(visual, pos.X);
        Canvas.SetTop(visual, pos.Y);
        return visual;
    }

    private (FrameworkElement Visual, Point Position) BuildLabelVisual(
        LabelSceneItem item,
        FloatingLabelResolvedLayout? precomputedLayout,
        double m11,
        double m22)
    {
        var layout = precomputedLayout ?? ResolveLabelLayoutPhysicalOnUi(item, m11, m22);
        var pos = ToCanvasDip(layout.AnchorX, layout.AnchorY, m11, m22);
        var (baseSize, baseWeight) = ResolveTypography(item.Style);
        double fontSize = item.Size is > 0 && double.IsFinite(item.Size.Value)
            ? Math.Clamp(item.Size.Value, 8.0, 120.0)
            : baseSize;
        FontWeight fontWeight = item.Emphasized ? FontWeights.Bold : baseWeight;

        string rawBgMode = string.IsNullOrWhiteSpace(item.Background) ? "glass" : item.Background.Trim().ToLowerInvariant();
        string bgMode = rawBgMode is "glass" or "light" or "dark" or "off" or "none" or "transparent"
            ? rawBgMode
            : (SkydiveNamedColors.Resolve(rawBgMode)?.Canonical ?? rawBgMode);
        Color defaultTextColor = bgMode is "light" or "white"
            ? Color.FromRgb(0x0F, 0x17, 0x2A)
            : Color.FromRgb(0xF8, 0xFA, 0xFC);
        Color textColor = string.IsNullOrWhiteSpace(item.Color)
            ? defaultTextColor
            : ParseOverlayColor(item.Color, defaultTextColor);

        // PR #129 R3/R4 P2: Align rendered font size and pill padding in WPF HWND DIP space with the target monitor's
        // effective DPI scale used by ResolveLabelLayoutPhysicalOnUi & ApplyLabelOnUi (no artificial 0.5 lower clamp).
        double targetDpiScale = GetActiveMonitorDpiScaleOnUi(_activeDisplayHandle, m11, m22);
        double rawRenderScale = targetDpiScale * ((m11 + m22) * 0.5);
        double renderScale = double.IsFinite(rawRenderScale) && rawRenderScale > 0.0 ? rawRenderScale : 1.0;
        double renderedFontSize = fontSize * renderScale;

        // Unified taskbar- and platter-safe MaxWidth + trailing-dot visibility from FloatingLabelLayoutResolver (PR #109 + #167 R2/R3 P1).
        double maxTextWidth = Math.Max(1.0, layout.MaxTextWidth * m11);
        bool showStreamingDot = item.IsInkText && item.IsStreaming && layout.ShowTrailingInline;
        double effectiveTextWidth = layout.EffectiveTextWidth > 0.0
            ? Math.Max(1.0, layout.EffectiveTextWidth * m11)
            : maxTextWidth;
        string displayText = item.IsStreaming && string.IsNullOrEmpty(item.Text) ? " " : item.Text;
        var textBlock = new TextBlock
        {
            Text = displayText,
            FontFamily = UiFontFamily,
            FontSize = renderedFontSize,
            FontWeight = fontWeight,
            Foreground = new SolidColorBrush(textColor),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = showStreamingDot ? effectiveTextWidth : maxTextWidth
        };

        FrameworkElement visual;
        if (bgMode is "off" or "none" or "transparent")
        {
            textBlock.Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                Opacity = 0.78,
                BlurRadius = 6,
                ShadowDepth = 1
            };
            visual = textBlock;
        }
        else
        {
            Color bgFill;
            Color borderColor;
            if (bgMode == "white")
            {
                bgFill = Color.FromArgb(0xF6, 0xFF, 0xFF, 0xFF);
                borderColor = Color.FromArgb(0x28, 0x0F, 0x17, 0x2A);
            }
            else if (bgMode is "black" or "dark")
            {
                bgFill = Color.FromArgb(0xEB, 0x0B, 0x11, 0x20);
                borderColor = Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF);
            }
            else if (bgMode == "light")
            {
                bgFill = Color.FromArgb(0xEB, 0xFF, 0xFF, 0xFF);
                borderColor = Color.FromArgb(0x88, 0xCB, 0xD5, 0xE1);
            }
            else if (bgMode == "glass")
            {
                bgFill = Color.FromArgb(0xCC, 0x11, 0x18, 0x27);
                borderColor = Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF);
            }
            else
            {
                var custom = ParseOverlayColor(item.Background, Color.FromRgb(0x11, 0x18, 0x27));
                bgFill = Color.FromArgb(custom.A == 255 ? (byte)0xEB : custom.A, custom.R, custom.G, custom.B);
                borderColor = Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF);
            }

            // PR #109 + #131 + #167: Reuse layout's single-source-of-truth EffectiveTextWidth, ShowTrailingInline,
            // and TextBlock.Measure metrics so 1-line capsule (16/7pt) vs multiline card (16/11pt, 20pt corner cap,
            // last-line trailing dot) match layout clamping and #151 avoidance 1:1 across mixed-DPI monitors!
            var (singleLineTextH, _, wrappedTextH, wpfMultiline) = MeasureLabelTextMetricsOnUi(
                displayText, renderedFontSize, fontWeight, textBlock.MaxWidth);
            bool isMultiline = item.BackgroundEnabled && (layout.IsMultiline || wpfMultiline);
            var singleLinePad = FloatingLabelLayoutResolver.PillPadding(backgroundEnabled: true, renderedFontSize, scale: renderScale, isMultiline: false);
            var (padX, padY) = FloatingLabelLayoutResolver.PillPadding(backgroundEnabled: true, renderedFontSize, scale: renderScale, isMultiline: isMultiline);
            double corner;
            UIElement pillContent = textBlock;
            if (item.IsInkText)
            {
                double singleLinePillH = Math.Max(28.0 * renderScale, singleLineTextH + singleLinePad.Vertical * 2.0);
                double settledPillW = Math.Max(44.0, layout.EstimatedWidth * m11);
                double settledPillH = Math.Max(singleLinePillH, Math.Max(layout.EstimatedHeight * m22, wrappedTextH + padY * 2.0));
                int charCount = Math.Max(1, displayText.Length);
                var pillFrame = item.IsStreaming
                    ? InkTextPillTiming.Default.Evaluate(InkTextPillTiming.Default.MiniPillEnd + 0.05, charCount, isStreaming: true)
                    : InkTextPillFrameState.Settled(charCount);
                var pillGeom = InkTextPillGeometry.Compute(
                    pillFrame,
                    settledPillWidth: settledPillW,
                    settledPillHeight: settledPillH,
                    singleLinePillHeight: singleLinePillH,
                    interpolatedTextWidth: Math.Max(0.0, settledPillW - padX * 2.0),
                    interpolatedTextHeight: Math.Max(0.0, settledPillH - padY * 2.0),
                    horizontalPadding: padX,
                    verticalPadding: padY,
                    singleLineTextHeight: singleLineTextH);
                corner = pillGeom.PillCornerRadius;

                if (showStreamingDot)
                {
                    var (dotDiameter, dotGap, _) = InkTextPillGeometry.ComputeStreamingDotMetrics(singleLinePillH);
                    double dotBottomMargin = 0.0;
                    VerticalAlignment dotVAlign = VerticalAlignment.Center;
                    if (isMultiline)
                    {
                        double dotCenterFromContentBottom = Math.Max(dotDiameter * 0.5, (settledPillH - padY) - pillGeom.DotCenter.Y);
                        dotBottomMargin = Math.Max(0.0, dotCenterFromContentBottom - dotDiameter * 0.5);
                        dotVAlign = VerticalAlignment.Bottom;
                    }

                    var dot = new Ellipse
                    {
                        Width = dotDiameter,
                        Height = dotDiameter,
                        Fill = new SolidColorBrush(textColor),
                        Opacity = 0.92,
                        VerticalAlignment = dotVAlign,
                        Margin = new Thickness(dotGap, 0, 0, dotBottomMargin),
                        IsHitTestVisible = false
                    };
                    var row = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        VerticalAlignment = isMultiline ? VerticalAlignment.Stretch : VerticalAlignment.Center
                    };
                    row.Children.Add(textBlock);
                    row.Children.Add(dot);
                    pillContent = row;
                }
            }
            else
            {
                corner = Math.Clamp(fontSize * 0.55, 10.0, 28.0);
            }

            visual = new Border
            {
                CornerRadius = new CornerRadius(corner),
                Background = new SolidColorBrush(bgFill),
                BorderBrush = new SolidColorBrush(borderColor),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(padX, padY, padX, padY),
                Effect = new DropShadowEffect
                {
                    Color = Colors.Black,
                    Opacity = 0.30,
                    BlurRadius = 14,
                    ShadowDepth = 3
                },
                Child = pillContent
            };
        }

        return (visual, pos);
    }

    private (double SingleLineHeight, double WrappedWidth, double WrappedHeight, bool IsMultiline) MeasureLabelTextMetricsOnUi(
        string text,
        double renderedFontSize,
        FontWeight fontWeight,
        double maxTextWidth)
    {
        // PR #167 R2 P1 #2: Measure via an identically configured WPF TextBlock (TextWrapping = Wrap) rather than
        // FormattedText so long unbroken English tokens wrap identically during layout clamping and final rendering!
        var singleProbe = new TextBlock
        {
            Text = "Ag汉",
            FontFamily = UiFontFamily,
            FontSize = renderedFontSize,
            FontWeight = fontWeight,
            TextWrapping = TextWrapping.NoWrap
        };
        singleProbe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double singleH = Math.Max(renderedFontSize * 1.15, Math.Ceiling(singleProbe.DesiredSize.Height));

        if (string.IsNullOrEmpty(text))
            return (singleH, 0.0, singleH, false);

        double safeMaxW = Math.Max(1.0, maxTextWidth);
        var wrappedProbe = new TextBlock
        {
            Text = text,
            FontFamily = UiFontFamily,
            FontSize = renderedFontSize,
            FontWeight = fontWeight,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = safeMaxW
        };
        wrappedProbe.Measure(new Size(safeMaxW, double.PositiveInfinity));
        double wrappedW = Math.Ceiling(wrappedProbe.DesiredSize.Width);
        double wrappedH = Math.Max(singleH, Math.Ceiling(wrappedProbe.DesiredSize.Height));
        bool isMulti = text.Contains('\n') || wrappedH > singleH * 1.3;
        return (singleH, wrappedW, wrappedH, isMulti);
    }

    internal (double CornerRadius, double PadH, double PadV, double? StreamingDotDiameter, double EffectiveTextMaxWidth, double TotalMaxContentWidth, double PillHeight, double? StreamingDotCenterY) InspectInkText1VisualDetailedForTesting(
        string text,
        double fontSize,
        bool isStreaming) => RunOnUi(() =>
    {
        var item = new LabelSceneItem(
            "probe_ink",
            100, 100,
            text,
            Color: "white",
            Style: null,
            Size: fontSize,
            Emphasized: false,
            Background: "black",
            CanvasId: null,
            IsInkText: true,
            BackgroundEnabled: true,
            AttachedAppPid: null,
            PictureX: 100, PictureY: 100, PictureWidth: 1280, PictureHeight: 720, PictureFontSize: fontSize,
            DesktopLeft: 0, DesktopTop: 0, DesktopWidth: 1920, DesktopHeight: 1080,
            DisplayHandle: null,
            IsStreaming: isStreaming);
        var layout = ResolveLabelLayoutPhysicalOnUi(item, 1.0, 1.0);
        var (visual, _) = BuildLabelVisual(item, precomputedLayout: layout, m11: 1.0, m22: 1.0);
        visual.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        visual.Arrange(new Rect(new Point(0, 0), visual.DesiredSize));
        if (visual is Border b)
        {
            double? dotDiameter = null;
            double? dotCenterY = null;
            double effectiveTextMaxW = 0.0;
            double dotBudget = 0.0;
            if (b.Child is StackPanel sp)
            {
                foreach (var child in sp.Children)
                {
                    if (child is TextBlock tb)
                        effectiveTextMaxW = tb.MaxWidth;
                    else if (child is Ellipse ell)
                    {
                        dotDiameter = ell.Width;
                        dotBudget = ell.Width + ell.Margin.Left;
                        var pt = ell.TranslatePoint(new Point(ell.ActualWidth * 0.5, ell.ActualHeight * 0.5), b);
                        dotCenterY = pt.Y;
                    }
                }
            }
            else if (b.Child is TextBlock tbOnly)
            {
                effectiveTextMaxW = tbOnly.MaxWidth;
            }
            return (b.CornerRadius.TopLeft, b.Padding.Left, b.Padding.Top, dotDiameter, effectiveTextMaxW, effectiveTextMaxW + dotBudget, b.ActualHeight, dotCenterY);
        }
        return (0.0, 0.0, 0.0, (double?)null, 0.0, 0.0, 0.0, (double?)null);
    });

    internal (double CornerRadius, double PadH, double PadV, double? StreamingDotDiameter, double EffectiveTextMaxWidth, double TotalMaxContentWidth) InspectInkText1VisualForTesting(
        string text,
        double fontSize,
        bool isStreaming)
    {
        var d = InspectInkText1VisualDetailedForTesting(text, fontSize, isStreaming);
        return (d.CornerRadius, d.PadH, d.PadV, d.StreamingDotDiameter, d.EffectiveTextMaxWidth, d.TotalMaxContentWidth);
    }

    private static double MonotonicNowSeconds() =>
        System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    /// <summary>
    /// Plays macOS c3d93d0 crisp 67ms left-to-right clip-mask wipe sweep for settled labels,
    /// OR clean fade+shrink exit without snapping to settled full text when an early <c>&lt;265ms</c>
    /// or live streaming <c>ink text1</c> pill is cancelled before finalization (PR #50).
    /// </summary>
    private void StartExitForLabelsOnUi(List<LabelSceneItem> departing)
    {
        if (departing.Count == 0 || (!IsVisible && !_transientEffects.IsVisible))
            return;

        // Only animate wipe-exit for labels that were actually visible on the active display & active app
        // so cross-display clears never flash hidden pills onto the active monitor (Codex P2).
        var visibleDeparting = departing
            .Where(l => IsLabelVisibleForActiveApp(l) && IsLabelVisibleForActiveDisplay(l))
            .ToList();
        foreach (var hidden in departing)
        {
            if (!IsLabelVisibleForActiveApp(hidden) || !IsLabelVisibleForActiveDisplay(hidden))
                _labelAppearTimesSec.Remove(hidden.SemanticKey);
        }
        if (visibleDeparting.Count == 0)
            return;

        _transientEffects.EnsureReadyAndSyncBoundsOnUi();
        double now = MonotonicNowSeconds();
        var (m11, m22) = _transientEffects.GetDeviceToDipScale();
        foreach (var item in visibleDeparting)
        {
            double? appearTime = _labelAppearTimesSec.Remove(item.SemanticKey, out double firstSeen) ? firstSeen : null;
            double elapsedAtCancel = appearTime.HasValue ? Math.Max(0.0, now - appearTime.Value) : 0.0;
            bool useStreamingCancelFade = item.IsStreaming ||
                (item.IsInkText && appearTime.HasValue && elapsedAtCancel < InkTextPillTiming.Default.MiniPillEnd);

            var layout = ResolveLabelLayoutPhysicalOnUi(item, m11, m22);
            var (exitDx, exitDy) = GetFaceOffsetPhysicalOnUi(item.FaceAnchorKey);
            var (visual, _) = BuildLabelVisual(item, layout, m11, m22);
            var pos = new Point(
                (layout.AnchorX + exitDx - _transientEffects.SurfaceOriginPhysX) * m11,
                (layout.AnchorY + exitDy - _transientEffects.SurfaceOriginPhysY) * m22);
            visual.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double w = Math.Max(24.0, visual.DesiredSize.Width + 16.0);
            double h = Math.Max(16.0, visual.DesiredSize.Height + 16.0);

            Canvas.SetLeft(visual, pos.X);
            Canvas.SetTop(visual, pos.Y);
            _exitingLabelLayer.Children.Add(visual);

            if (useStreamingCancelFade)
            {
                var scale = new ScaleTransform(1.0, 1.0);
                visual.RenderTransformOrigin = new Point(0.0, 0.5);
                visual.RenderTransform = scale;
                var dur = new Duration(TimeSpan.FromMilliseconds(LeftToRightWipeExitDurationMs));
                var fade = new DoubleAnimation(1.0, 0.0, dur);
                var shrinkX = new DoubleAnimation(1.0, 0.88, dur);
                var shrinkY = new DoubleAnimation(1.0, 0.88, dur);
                fade.Completed += (_, _) =>
                {
                    _exitingLabelLayer.Children.Remove(visual);
                    if (!_isDisposed)
                        _transientEffects.SyncVisibilityOnUi();
                };
                visual.BeginAnimation(OpacityProperty, fade);
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, shrinkX);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, shrinkY);
            }
            else
            {
                var clip = new RectangleGeometry(new Rect(0, 0, w, h));
                visual.Clip = clip;
                var wipe = new RectAnimation(
                    new Rect(0, 0, w, h),
                    new Rect(w, 0, 0, h),
                    new Duration(TimeSpan.FromMilliseconds(LeftToRightWipeExitDurationMs)));
                wipe.Completed += (_, _) =>
                {
                    _exitingLabelLayer.Children.Remove(visual);
                    if (!_isDisposed)
                        _transientEffects.SyncVisibilityOnUi();
                };
                clip.BeginAnimation(RectangleGeometry.RectProperty, wipe);
            }
        }
    }

    private void RenderCardStack(double m11, double m22)
    {
        var work = GetPrimaryWorkAreaPhysical();
        var topRightDip = ToCanvasDip(work.Right, work.Top, m11, m22);

        const double cardWidth = 340.0;
        const double rightMargin = 24.0;
        const double topMargin = 24.0;

        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Width = cardWidth,
            IsHitTestVisible = false
        };

        foreach (var card in _cards.Where(IsCardVisible))
        {
            var container = new Border
            {
                CornerRadius = new CornerRadius(14),
                Background = new SolidColorBrush(Color.FromArgb(0xE8, 0x0F, 0x17, 0x2A)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0x94, 0xA3, 0xB8)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 10),
                Effect = new DropShadowEffect
                {
                    Color = Colors.Black,
                    Opacity = 0.42,
                    BlurRadius = 20,
                    ShadowDepth = 6,
                    Direction = 270
                }
            };

            var content = new StackPanel { Orientation = Orientation.Vertical };
            var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 6) };

            if (!string.IsNullOrWhiteSpace(card.Badge))
            {
                var badgePill = new Border
                {
                    CornerRadius = new CornerRadius(999),
                    Background = new SolidColorBrush(Color.FromArgb(0x2E, 0x38, 0xBD, 0xF8)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x38, 0xBD, 0xF8)),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(8, 2, 8, 2),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = card.Badge,
                        FontFamily = UiFontFamily,
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(Color.FromRgb(0x7D, 0xD3, 0xFC))
                    }
                };
                DockPanel.SetDock(badgePill, Dock.Right);
                header.Children.Add(badgePill);
            }

            header.Children.Add(new TextBlock
            {
                Text = card.Title,
                FontFamily = UiFontFamily,
                FontSize = 14.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            });
            content.Children.Add(header);

            if (!string.IsNullOrWhiteSpace(card.Body))
            {
                content.Children.Add(new TextBlock
                {
                    Text = card.Body,
                    FontFamily = UiFontFamily,
                    FontSize = 13,
                    LineHeight = 19,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)),
                    TextWrapping = TextWrapping.Wrap
                });
            }

            container.Child = content;
            stack.Children.Add(container);
        }

        double leftDip = Math.Max(12.0, topRightDip.X - cardWidth - rightMargin);
        double topDip = Math.Max(12.0, topRightDip.Y + topMargin);
        Canvas.SetLeft(stack, leftDip);
        Canvas.SetTop(stack, topDip);
        _cardLayer.Children.Add(stack);
    }

    private static (double Size, FontWeight Weight) ResolveTypography(string? style) =>
        (style?.Trim().ToLowerInvariant()) switch
        {
            "largetitle" => (34.0, FontWeights.Bold),
            "title1" => (28.0, FontWeights.Bold),
            "title2" => (22.0, FontWeights.SemiBold),
            "title3" => (20.0, FontWeights.SemiBold),
            "headline" => (17.0, FontWeights.SemiBold),
            "callout" => (16.0, FontWeights.Normal),
            "body" => (15.0, FontWeights.Normal),
            "subheadline" => (14.0, FontWeights.Normal),
            "footnote" => (13.0, FontWeights.Normal),
            "caption1" => (12.0, FontWeights.Medium),
            "caption2" => (11.0, FontWeights.Medium),
            _ => (17.0, FontWeights.Medium)
        };

    private List<ShapeSceneItem> SelectShapesOnUi(string? group)
    {
        if (string.IsNullOrWhiteSpace(group))
            return [.. _shapes];

        string target = group.Trim();
        return _shapes.Where(s => MatchesTarget(s, target)).ToList();
    }

    private static bool MatchesTarget(ShapeSceneItem shape, string target) =>
        string.Equals(shape.Id, target, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(shape.Group, target, StringComparison.OrdinalIgnoreCase);

    private void PushShapeUndoSnapshotOnUi()
    {
        var snapshot = _shapes.Select(s => s.Clone()).ToList();
        _shapeUndoStack.Push(snapshot);
        if (_shapeUndoStack.Count > MaxUndoSnapshots)
        {
            var kept = _shapeUndoStack.Take(MaxUndoSnapshots).Reverse().ToList();
            _shapeUndoStack.Clear();
            foreach (var item in kept)
                _shapeUndoStack.Push(item);
        }
    }

    private IReadOnlyList<CanvasDescriptor> GetCanvasDescriptorsOnUi() =>
        _canvases.Select(c => new CanvasDescriptor(
            c.Id, c.Title, c.X, c.Y, c.Width, c.Height,
            c.IsFocused, c.DisplayHandle,
            c.PictureX, c.PictureY, c.PictureWidth, c.PictureHeight)).ToArray();

    private void RebuildSummaryCacheOnUi()
    {
        _hasEphemeralDesktopInkTexts = _labels.Any(static l => l.IsInkText && l.PersistentName is null && l.CanvasId is null);
        if (!HasAnyVisibleItems())
        {
            _cachedVisibleSummary = string.Empty;
            return;
        }

        var parts = new List<string>(6);
        if (_canvases.Count > 0)
        {
            var descriptors = GetCanvasDescriptorsOnUi();
            parts.Add($"canvases=[{string.Join(", ", descriptors.Select(static c => c.FormatSummary()))}]");
        }

        var visiblePlatters = _platters.Where(IsPlatterVisibleForActiveDisplay).ToList();
        if (visiblePlatters.Count > 0)
            parts.Add($"platters=[{string.Join(", ", visiblePlatters.Select(p => p.Id))}]");

        var visibleShapes = _shapes.Where(IsShapeVisibleForActiveDisplay).ToList();
        if (visibleShapes.Count > 0)
        {
            var groups = visibleShapes.Select(s => s.Group).Where(g => !string.IsNullOrWhiteSpace(g)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var ids = visibleShapes.Select(s => s.Id).Take(12).ToList();
            string idSuffix = visibleShapes.Count > 12 ? $",+{visibleShapes.Count - 12}" : string.Empty;
            string groupInfo = groups.Count > 0 ? $" groups=[{string.Join(",", groups)}]" : string.Empty;
            parts.Add($"shapes={visibleShapes.Count}({string.Join(",", ids)}{idSuffix}){groupInfo}");
        }

        var visibleLabels = _labels.Where(l => IsLabelVisibleForActiveApp(l) && IsLabelVisibleForActiveDisplay(l)).ToList();
        if (visibleLabels.Count > 0)
            parts.Add($"labels=[{string.Join(", ", visibleLabels.Take(10).Select(l => l.PersistentName ?? l.Id))}{(visibleLabels.Count > 10 ? $",+{visibleLabels.Count - 10}" : string.Empty)}]");

        if (_highlights.Any(IsHighlightVisible))
            parts.Add($"highlights=[{string.Join(", ", _highlights.Where(IsHighlightVisible).Select(h => h.Id))}]");

        if (_cards.Any(IsCardVisible))
            parts.Add($"cards=[{string.Join(", ", _cards.Where(IsCardVisible).Select(c => c.Id))}]");

        _cachedVisibleSummary = parts.Count == 0
            ? string.Empty
            : $"[Visible overlays: {string.Join("; ", parts)}]";
    }

    private static bool TryComputeCentroid(IReadOnlyList<ShapeSceneItem> shapes, out double cx, out double cy)
    {
        double sumX = 0, sumY = 0;
        int count = 0;
        foreach (var s in shapes)
        {
            foreach (var p in s.Points)
            {
                sumX += p.X;
                sumY += p.Y;
                count++;
            }
        }

        if (count == 0)
        {
            cx = 0;
            cy = 0;
            return false;
        }

        cx = sumX / count;
        cy = sumY / count;
        return true;
    }

    private static bool IntersectsEraserStroke(
        ShapeSceneItem shape,
        IReadOnlyList<(double X, double Y)> eraserPts,
        double eraserRadius)
    {
        if (shape.Points.Count == 0 || eraserPts.Count == 0)
            return false;

        double threshold = Math.Max(6.0, eraserRadius) + shape.StrokeWidth * 0.5;
        var shapeSegments = ExtractShapeSegments(shape);

        if (shape.Kind is "rect" or "box" or "rectangle" or "fill" && shape.Points.Count >= 2)
        {
            double minX = shape.Points.Min(p => p.X);
            double maxX = shape.Points.Max(p => p.X);
            double minY = shape.Points.Min(p => p.Y);
            double maxY = shape.Points.Max(p => p.Y);
            if (!string.IsNullOrWhiteSpace(shape.Fill) || shape.Kind == "fill")
            {
                foreach (var ep in eraserPts)
                {
                    if (ep.X >= minX - threshold && ep.X <= maxX + threshold &&
                        ep.Y >= minY - threshold && ep.Y <= maxY + threshold)
                        return true;
                }
            }
        }

        if (shapeSegments.Count == 0)
        {
            var pt = new OverlayPoint(shape.Points[0].X, shape.Points[0].Y);
            var eraserPoly = eraserPts.Select(static ep => new OverlayPoint(ep.X, ep.Y)).ToArray();
            return InkCloseHitTester.PointToPolylineDistanceSquared(pt, eraserPoly) <= threshold * threshold;
        }

        if (eraserPts.Count == 1)
        {
            var ep = eraserPts[0];
            foreach (var (a, b) in shapeSegments)
            {
                if (DistancePointToSegment(ep.X, ep.Y, a.X, a.Y, b.X, b.Y) <= threshold)
                    return true;
            }
            return false;
        }

        for (int i = 0; i < eraserPts.Count - 1; i++)
        {
            var e1 = eraserPts[i];
            var e2 = eraserPts[i + 1];
            foreach (var (s1, s2) in shapeSegments)
            {
                if (DistanceSegmentToSegment(e1.X, e1.Y, e2.X, e2.Y, s1.X, s1.Y, s2.X, s2.Y) <= threshold)
                    return true;
            }
        }

        return false;
    }

    private static List<((double X, double Y) A, (double X, double Y) B)> ExtractShapeSegments(ShapeSceneItem shape)
    {
        var segs = new List<((double X, double Y), (double X, double Y))>();
        var pts = shape.Points;
        if (pts.Count == 0)
            return segs;

        switch (shape.Kind)
        {
            case "rect":
            case "box":
            case "rectangle":
            case "fill":
            {
                if (pts.Count >= 2)
                {
                    double minX = pts.Min(p => p.X);
                    double maxX = pts.Max(p => p.X);
                    double minY = pts.Min(p => p.Y);
                    double maxY = pts.Max(p => p.Y);
                    segs.Add(((minX, minY), (maxX, minY)));
                    segs.Add(((maxX, minY), (maxX, maxY)));
                    segs.Add(((maxX, maxY), (minX, maxY)));
                    segs.Add(((minX, maxY), (minX, minY)));
                }
                break;
            }

            case "circle":
            case "ellipse":
            case "oval":
            {
                double cx, cy, rx, ry;
                if (shape.Radius is > 0)
                {
                    cx = pts[0].X;
                    cy = pts[0].Y;
                    rx = shape.Radius.Value;
                    ry = shape.Radius.Value;
                }
                else if (pts.Count >= 2)
                {
                    double minX = pts.Min(p => p.X), maxX = pts.Max(p => p.X);
                    double minY = pts.Min(p => p.Y), maxY = pts.Max(p => p.Y);
                    cx = (minX + maxX) * 0.5;
                    cy = (minY + maxY) * 0.5;
                    rx = Math.Max(2, (maxX - minX) * 0.5);
                    ry = Math.Max(2, (maxY - minY) * 0.5);
                }
                else
                {
                    cx = pts[0].X;
                    cy = pts[0].Y;
                    rx = 24;
                    ry = 24;
                }

                const int steps = 24;
                for (int i = 0; i < steps; i++)
                {
                    double a0 = 2.0 * Math.PI * i / steps;
                    double a1 = 2.0 * Math.PI * (i + 1) / steps;
                    segs.Add(((cx + rx * Math.Cos(a0), cy + ry * Math.Sin(a0)),
                              (cx + rx * Math.Cos(a1), cy + ry * Math.Sin(a1))));
                }
                break;
            }

            case "arc":
            {
                double cx = pts[0].X;
                double cy = pts[0].Y;
                double r = shape.Radius is > 0
                    ? shape.Radius.Value
                    : (pts.Count >= 2 ? Hypot(pts[1].X - cx, pts[1].Y - cy) : 40.0);
                double start = (shape.StartAngle ?? 0.0) * Math.PI / 180.0;
                double end = (shape.EndAngle ?? 180.0) * Math.PI / 180.0;
                const int steps = 24;
                for (int i = 0; i < steps; i++)
                {
                    double a0 = start + (end - start) * i / steps;
                    double a1 = start + (end - start) * (i + 1) / steps;
                    segs.Add(((cx + r * Math.Cos(a0), cy + r * Math.Sin(a0)),
                              (cx + r * Math.Cos(a1), cy + r * Math.Sin(a1))));
                }
                break;
            }

            case "polygon":
            case "polyline" when pts.Count >= 3 && OverlayColorParser.ResolveFillColor(shape.Kind, shape.Fill, OverlayColorParser.Parse(shape.Color)) is { A: > 0 }:
            {
                for (int i = 0; i < pts.Count; i++)
                    segs.Add((pts[i], pts[(i + 1) % pts.Count]));
                break;
            }

            default:
            {
                for (int i = 0; i < pts.Count - 1; i++)
                    segs.Add((pts[i], pts[i + 1]));
                break;
            }
        }

        return segs;
    }

    private static double Hypot(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);

    private static double DistancePointToSegment(double px, double py, double ax, double ay, double bx, double by)
    {
        double vx = bx - ax;
        double vy = by - ay;
        double wx = px - ax;
        double wy = py - ay;
        double lenSq = vx * vx + vy * vy;
        if (lenSq <= 1e-9)
            return Hypot(px - ax, py - ay);

        double t = Math.Clamp((wx * vx + wy * vy) / lenSq, 0.0, 1.0);
        double projX = ax + t * vx;
        double projY = ay + t * vy;
        return Hypot(px - projX, py - projY);
    }

    private static double DistanceSegmentToSegment(
        double a1x, double a1y, double a2x, double a2y,
        double b1x, double b1y, double b2x, double b2y)
    {
        if (SegmentsIntersect(a1x, a1y, a2x, a2y, b1x, b1y, b2x, b2y))
            return 0.0;

        double d1 = DistancePointToSegment(a1x, a1y, b1x, b1y, b2x, b2y);
        double d2 = DistancePointToSegment(a2x, a2y, b1x, b1y, b2x, b2y);
        double d3 = DistancePointToSegment(b1x, b1y, a1x, a1y, a2x, a2y);
        double d4 = DistancePointToSegment(b2x, b2y, a1x, a1y, a2x, a2y);
        return Math.Min(Math.Min(d1, d2), Math.Min(d3, d4));
    }

    private static bool SegmentsIntersect(
        double ax, double ay, double bx, double by,
        double cx, double cy, double dx, double dy)
    {
        static int Orient(double px, double py, double qx, double qy, double rx, double ry)
        {
            double val = (qy - py) * (rx - qx) - (qx - px) * (ry - qy);
            if (Math.Abs(val) < 1e-9) return 0;
            return val > 0 ? 1 : 2;
        }

        static bool OnSegment(double px, double py, double qx, double qy, double rx, double ry) =>
            qx <= Math.Max(px, rx) + 1e-9 && qx >= Math.Min(px, rx) - 1e-9 &&
            qy <= Math.Max(py, ry) + 1e-9 && qy >= Math.Min(py, ry) - 1e-9;

        int o1 = Orient(ax, ay, bx, by, cx, cy);
        int o2 = Orient(ax, ay, bx, by, dx, dy);
        int o3 = Orient(cx, cy, dx, dy, ax, ay);
        int o4 = Orient(cx, cy, dx, dy, bx, by);

        if (o1 != o2 && o3 != o4) return true;
        if (o1 == 0 && OnSegment(ax, ay, cx, cy, bx, by)) return true;
        if (o2 == 0 && OnSegment(ax, ay, dx, dy, bx, by)) return true;
        if (o3 == 0 && OnSegment(cx, cy, ax, ay, dx, dy)) return true;
        if (o4 == 0 && OnSegment(cx, cy, bx, by, dx, dy)) return true;
        return false;
    }

    private static Rect ComputeBoundingRect(IReadOnlyList<Point> pts)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var p in pts)
        {
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
        return new Rect(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
    }

    private static Point Midpoint(Point a, Point b) =>
        new((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);

    private static PixelRect GetPrimaryWorkAreaPhysical()
    {
        if (SystemParametersInfoW(SPI_GETWORKAREA, 0, out NativeRect rc, 0) &&
            rc.Right > rc.Left && rc.Bottom > rc.Top)
        {
            return new PixelRect(rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top);
        }

        int w = GetSystemMetrics(SM_CXSCREEN);
        int h = GetSystemMetrics(SM_CYSCREEN);
        return new PixelRect(0, 0, w > 0 ? w : 1920, h > 0 ? h : 1080);
    }

    private static nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_MOUSEACTIVATE)
        {
            handled = true;
            return MA_NOACTIVATE;
        }

        if (msg == WM_NCHITTEST)
        {
            handled = true;
            return HTTRANSPARENT;
        }

        return nint.Zero;
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const uint SPI_GETWORKAREA = 0x0030;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_NCHITTEST = 0x0084;
    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private static readonly nint HWND_TOPMOST = new(-1);
    private static readonly nint MA_NOACTIVATE = new(3);
    private static readonly nint HTTRANSPARENT = new(-1);

    private delegate nint LowLevelMouseProc(int nCode, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public NativePoint Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nint DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetWindowLongW(nint hwnd, int index);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int SetWindowLongW(nint hwnd, int index, int value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, out NativeRect pvParam, uint fWinIni);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SetWindowsHookExW(int idHook, LowLevelMouseProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);
}
