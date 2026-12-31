namespace Skydive.Core;

public sealed record InkTextRecord(
    Guid Id,
    double AnchorX,
    double AnchorY,
    string Text,
    string? Color = null,
    double? FontSize = null,
    bool BackgroundEnabled = true,
    string? BackgroundColor = null,
    bool ExplicitBackground = false,
    string? CanvasId = null,
    bool IsStreaming = false,
    int? OwnerPid = null,
    string? PersistentName = null,
    OverlayRect? PhysicalBounds = null,
    string? FrameSpaceKey = null,
    bool TrackFace = false)
{
    public string SyncId => FormatSyncId(Id);

    public static string FormatSyncId(Guid id) => $"ink_text_{id.ToString("N")[..8]}";

    public InkBoundsRect EstimatedPictureBounds(double pictureWidth) =>
        InkTextLayout.EstimatePictureBounds(AnchorX, AnchorY, Text, FontSize, BackgroundEnabled, pictureWidth);

    internal bool OverlapsInScope(InkTextRecord other, double pictureWidth)
    {
        if (CanvasId is null && other.CanvasId is null &&
            PhysicalBounds is { Width: > 0, Height: > 0 } a &&
            other.PhysicalBounds is { Width: > 0, Height: > 0 } b)
        {
            return a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;
        }
        return EstimatedPictureBounds(pictureWidth).Intersects(other.EstimatedPictureBounds(pictureWidth));
    }
}

public sealed record InkStrokeRecord(
    string Id,
    InkToolKind Tool,
    IReadOnlyList<(double X, double Y)> Points,
    string? Color,
    double LineWidth,
    string? Group = null,
    string? CanvasId = null,
    double? Speed = null,
    int? OwnerPid = null,
    bool TrackFace = false)
{
    /// <summary>Stable per-stroke instance identity preserved across Down/Move/Up/Seal and distinct across same-ID replacements.</summary>
    public Guid InstanceId { get; init; } = Guid.NewGuid();
    /// <summary>
    /// Returns <c>true</c> only when the stroke moved away from its starting point (preserving drawn paths
    /// on gesture interruption while discarding lone unmoved pen-downs, macOS PR #108).
    /// </summary>
    public bool HasDrawnPath
    {
        get
        {
            if (Points.Count < 2)
                return false;
            var first = Points[0];
            for (int i = 1; i < Points.Count; i++)
            {
                if (Points[i].X != first.X || Points[i].Y != first.Y)
                    return true;
            }
            return false;
        }
    }

    public OverlayRect BoundingRect
    {
        get
        {
            if (Points.Count == 0)
                return new OverlayRect(0, 0, 0, 0);
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            foreach (var p in Points)
            {
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
            return new OverlayRect(minX, minY, maxX - minX, maxY - minY);
        }
    }
}

public sealed record InkPlatterCursorState(
    double X,
    double Y,
    InkToolKind? ActiveTool);

public sealed record InkSelectionState(
    OverlayRect? SelectionRect,
    IReadOnlySet<string> SelectedStrokeIds);

public sealed record InkCommandRequest(
    InkToolKind Tool,
    InkGestureKind Gesture,
    IReadOnlyList<InkPoint> Points,
    string? Color = null,
    double? Size = null,
    double? Speed = null,
    string? Id = null,
    string? Group = null,
    string? CanvasId = null,
    int? OwnerPid = null,
    bool TrackFace = false,
    Func<InkStrokeRecord, (double DxPic, double DyPic)>? StrokeOffsetProvider = null);

public sealed record InkExecutionOutcome(
    string Summary,
    InkStrokeRecord? CommittedStroke = null,
    InkStrokeRecord? ActiveStroke = null,
    IReadOnlyList<string>? ErasedStrokeIds = null,
    bool BackgroundStateChanged = false,
    bool BackgroundEnabled = false,
    bool BackgroundExplicitlyOff = false,
    string? BackgroundColor = null,
    IReadOnlyList<DrawnShapeSemanticKey>? ErasedStrokeKeys = null,
    string? ResolvedEraserCanvasId = null,
    int? ResolvedEraserOwnerPid = null,
    IReadOnlyList<(double X, double Y)>? ResolvedEraserPoints = null,
    IReadOnlyList<Guid>? ErasedStrokeInstanceIds = null);

public sealed record InkCancelToolsOutcome(
    bool HadActiveGesture,
    bool HasCommittedStrokes,
    IReadOnlyList<InkStrokeRecord> SealedStrokes,
    IReadOnlyList<string> DiscardedStrokeIds,
    IReadOnlyList<DrawnShapeSemanticKey>? DiscardedStrokeKeys = null,
    IReadOnlyList<DrawnShapeSemanticKey>? SealedStrokeKeys = null);

public sealed record InkCanvasMigrationOutcome(
    int StrokesMigrated,
    int TextsMigrated,
    IReadOnlyList<DrawnShapeSemanticKey> DiscardedStrokeKeys,
    IReadOnlyList<DrawnShapeSemanticKey>? SealedStrokeKeys = null);

public sealed record InkDesktopClearResult(
    bool Changed,
    IReadOnlyList<string> RemovedStreamingIds,
    IReadOnlyList<string> RemovedTextSyncIds,
    IReadOnlyList<string> RemovedStrokeIds,
    IReadOnlyList<DrawnShapeSemanticKey>? SealedCanvasStrokeKeys = null,
    IReadOnlyList<DrawnShapeSemanticKey>? DiscardedStrokeKeys = null);

/// <summary>
/// Pure, thread-safe ink gesture state machine aligned 1:1 with macOS PR #44 + PR #47 `InkLayer`:
/// - Preserves ALL points and resolves relative offsets atomically across multi-point `pen`, `pen2..7`,
///   `eraser`, `bg`, and `selection` `stroke` / `down` / `move` / `up` gestures.
/// - Atomic validation: an out-of-bounds or relative-start failure throws without mutating `ActiveTool`,
///   `ActiveStroke`, cursor position, or committed strokes.
/// - Scopes ink gesture state per active display handle.
/// </summary>
public sealed class InkLayerEngine
{
    public const double DefaultEraserRadius = 22.0;

    private sealed class DisplayInkState
    {
        public InkToolKind? ActiveTool;
        public InkStrokeRecord? ActiveStroke;
        public List<(double X, double Y)> ActiveStrokePoints = [];
        public string? ActiveEraserCanvasId;
        public int? ActiveEraserOwnerPid;
        public (double X, double Y)? BgPositionedPoint;
        public (double X, double Y)? SelectionStartPoint;
        public OverlayRect? SelectionRect;
        public HashSet<string> SelectedStrokeIds = new(StringComparer.OrdinalIgnoreCase);
        public InkPlatterCursorState Cursor = new(0, 0, null);
        public bool BgOn;
        public bool BgExplicitlyOff;
        public string? BgColor;
        public List<InkStrokeRecord> Strokes = [];
        public List<InkTextRecord> Texts = [];

        public void DiscardActiveStroke()
        {
            ActiveTool = null;
            ActiveStroke = null;
            ActiveStrokePoints.Clear();
            Cursor = Cursor with { ActiveTool = null };
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<nint, DisplayInkState> _statesByDisplay = [];
    /// <summary>
    /// Formal committed <c>ink text1</c> entries temporarily displaced by an overlapping in-flight streaming preview
    /// on the same display, keyed by <c>displayHandle -&gt; streamingPreviewId</c>. Restored cleanly if the preview is
    /// cancelled, aborted, or fails before finalization; discarded once finalized cleanly (PR #50).
    /// </summary>
    private readonly Dictionary<nint, Dictionary<Guid, List<InkTextRecord>>> _stashedTextsByStreamingId = [];
    private nint _activeDisplayHandle;
    private double _pictureWidth;
    private double _pictureHeight;

    public InkLayerEngine(double pictureWidth = 1280.0, double pictureHeight = 720.0)
    {
        _pictureWidth = Math.Max(1.0, pictureWidth);
        _pictureHeight = Math.Max(1.0, pictureHeight);
    }

    public (double Width, double Height) PictureSize
    {
        get { lock (_gate) return (_pictureWidth, _pictureHeight); }
        set
        {
            lock (_gate)
            {
                _pictureWidth = Math.Max(1.0, value.Width);
                _pictureHeight = Math.Max(1.0, value.Height);
            }
        }
    }

    public nint ActiveDisplayHandle
    {
        get { lock (_gate) return _activeDisplayHandle; }
        set { lock (_gate) _activeDisplayHandle = value; }
    }

    public InkToolKind? ActiveTool
    {
        get { lock (_gate) return GetStateLocked().ActiveTool; }
    }

    public InkPlatterCursorState Cursor
    {
        get { lock (_gate) return GetStateLocked().Cursor; }
    }

    public IReadOnlyList<InkStrokeRecord> Strokes
    {
        get { lock (_gate) return GetStateLocked().Strokes.ToArray(); }
    }

    public IReadOnlyList<InkTextRecord> Texts
    {
        get { lock (_gate) return GetStateLocked().Texts.ToArray(); }
    }

    public IReadOnlyList<InkTextRecord> GetTexts(nint? displayHandle = null)
    {
        lock (_gate)
        {
            nint key = displayHandle ?? _activeDisplayHandle;
            return _statesByDisplay.TryGetValue(key, out var st) ? st.Texts.ToArray() : [];
        }
    }

    public InkSelectionState Selection
    {
        get
        {
            lock (_gate)
            {
                var st = GetStateLocked();
                return new InkSelectionState(st.SelectionRect, new HashSet<string>(st.SelectedStrokeIds, StringComparer.OrdinalIgnoreCase));
            }
        }
    }

    public void ResetDisplay(nint? displayHandle = null)
    {
        lock (_gate)
        {
            nint key = displayHandle ?? _activeDisplayHandle;
            _statesByDisplay.Remove(key);
            _stashedTextsByStreamingId.Remove(key);
        }
    }

    public void ResetAll()
    {
        lock (_gate)
        {
            _statesByDisplay.Clear();
            _stashedTextsByStreamingId.Clear();
        }
    }

    public bool RemoveTextBySyncId(string syncId)
    {
        if (string.IsNullOrWhiteSpace(syncId))
            return false;
        string normalized = syncId.Trim().ToLowerInvariant();
        lock (_gate)
        {
            bool RemoveFromDisplay(nint displayHandle)
            {
                if (!_statesByDisplay.TryGetValue(displayHandle, out var st))
                    return false;
                int before = st.Texts.Count;
                for (int i = st.Texts.Count - 1; i >= 0; i--)
                {
                    var entry = st.Texts[i];
                    if (string.Equals(entry.SyncId, normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        st.Texts.RemoveAt(i);
                        if (_stashedTextsByStreamingId.TryGetValue(displayHandle, out var stashMap))
                        {
                            stashMap.Remove(entry.Id);
                            if (stashMap.Count == 0)
                                _stashedTextsByStreamingId.Remove(displayHandle);
                        }
                    }
                }
                return st.Texts.Count != before;
            }

            if (RemoveFromDisplay(_activeDisplayHandle))
                return true;
            foreach (nint display in _statesByDisplay.Keys.ToArray())
            {
                if (display != _activeDisplayHandle && RemoveFromDisplay(display))
                    return true;
            }
            return false;
        }
    }

    public IReadOnlyList<InkTextRecord> ClearTexts(
        Func<InkTextRecord, bool>? shouldKeep = null,
        nint? displayHandle = null,
        bool allDisplays = false)
    {
        lock (_gate)
        {
            nint[] targets = allDisplays
                ? _statesByDisplay.Keys.Union(_stashedTextsByStreamingId.Keys).ToArray()
                : [displayHandle ?? _activeDisplayHandle];

            var removed = new List<InkTextRecord>();
            foreach (nint target in targets)
            {
                if (_stashedTextsByStreamingId.TryGetValue(target, out var stashMap))
                {
                    if (shouldKeep is not null)
                    {
                        foreach (Guid streamId in stashMap.Keys.ToArray())
                        {
                            var keptStashed = stashMap[streamId].Where(shouldKeep).ToList();
                            if (keptStashed.Count == 0)
                                stashMap.Remove(streamId);
                            else
                                stashMap[streamId] = keptStashed;
                        }
                        if (stashMap.Count == 0)
                            _stashedTextsByStreamingId.Remove(target);
                    }
                    else
                    {
                        _stashedTextsByStreamingId.Remove(target);
                    }
                }

                if (!_statesByDisplay.TryGetValue(target, out var st) || st.Texts.Count == 0)
                    continue;

                var kept = new List<InkTextRecord>(st.Texts.Count);
                foreach (var entry in st.Texts)
                {
                    if (shouldKeep is not null && shouldKeep(entry))
                    {
                        kept.Add(entry);
                    }
                    else
                    {
                        removed.Add(entry);
                        if (_stashedTextsByStreamingId.TryGetValue(target, out var map))
                        {
                            map.Remove(entry.Id);
                            if (map.Count == 0)
                                _stashedTextsByStreamingId.Remove(target);
                        }
                    }
                }
                st.Texts = kept;
            }
            return removed;
        }
    }

    /// <summary>
    /// Starts or incrementally updates a live-streaming <c>ink text1</c> entry in place while preserving its canonical
    /// <see cref="Guid"/>. Any overlapping formal committed label on the same display &amp; canvas scope is stashed
    /// rather than deleted so aborting or failing before finalization restores the prior formal label cleanly (PR #50).
    /// </summary>
    public InkTextRecord BeginOrUpdateStreamingText1(
        Guid id,
        double x,
        double y,
        string text,
        string? color = null,
        double? size = null,
        IReadOnlyList<OverlayRect>? canvasFrames = null,
        string? explicitCanvasId = null,
        string? explicitBackground = null,
        int? ownerPid = null,
        string? persistentName = null,
        OverlayRect? physicalBounds = null,
        string? frameSpaceKey = null,
        bool trackFace = false)
    {
        lock (_gate)
        {
            nint display = _activeDisplayHandle;
            var state = GetStateLocked();
            var anchor = ValidatePointLocked(x, y);
            var bg = ResolveText1BackgroundLocked(color, explicitBackground, state);
            string? resolvedCanvasId = string.IsNullOrWhiteSpace(explicitCanvasId) ? null : explicitCanvasId.Trim();
            var entry = new InkTextRecord(
                Id: id,
                AnchorX: anchor.X,
                AnchorY: anchor.Y,
                Text: text ?? string.Empty,
                Color: color,
                FontSize: size,
                BackgroundEnabled: bg.Enabled,
                BackgroundColor: bg.Color,
                ExplicitBackground: bg.Explicit,
                CanvasId: resolvedCanvasId,
                IsStreaming: true,
                OwnerPid: ownerPid,
                PersistentName: persistentName,
                PhysicalBounds: physicalBounds,
                FrameSpaceKey: frameSpaceKey,
                TrackFace: trackFace && resolvedCanvasId is null);

            int newCanvasIndex = FindCanvasIndex(canvasFrames, anchor.X, anchor.Y);
            if (!_stashedTextsByStreamingId.TryGetValue(display, out var displayStash))
                displayStash = null;
            List<InkTextRecord>? stashed = displayStash is not null && displayStash.TryGetValue(id, out var existingStash)
                ? existingStash
                : null;

            for (int i = state.Texts.Count - 1; i >= 0; i--)
            {
                var existing = state.Texts[i];
                if (existing.Id == id || existing.PersistentName is not null)
                    continue;
                if (!SameCanvasScope(existing, entry, canvasFrames, newCanvasIndex))
                    continue;
                if (!InkTextLayout.IsAttachmentVisible(existing.OwnerPid, ownerPid))
                    continue;
                if (!existing.OverlapsInScope(entry, _pictureWidth))
                    continue;

                if (!existing.IsStreaming)
                {
                    stashed ??= [];
                    if (!stashed.Any(s => s.Id == existing.Id))
                        stashed.Add(existing);
                }
                state.Texts.RemoveAt(i);
            }

            if (stashed is { Count: > 0 })
            {
                if (displayStash is null)
                {
                    displayStash = [];
                    _stashedTextsByStreamingId[display] = displayStash;
                }
                displayStash[id] = stashed;
            }

            int idx = state.Texts.FindIndex(t => t.Id == id);
            if (idx >= 0)
                state.Texts[idx] = entry;
            else
                state.Texts.Add(entry);

            return entry;
        }
    }

    /// <summary>
    /// Finalizes a previously started streaming <c>ink text1</c> entry in place on newline/completion without
    /// duplicating its overlay identity. If finalization throws (e.g. empty text or out-of-bounds), the streaming
    /// preview is removed and all stashed overlapping formal labels are restored (PR #50).
    /// </summary>
    public InkTextRecord FinalizeStreamingText1(
        Guid id,
        double x,
        double y,
        string text,
        string? color = null,
        double? size = null,
        IReadOnlyList<OverlayRect>? canvasFrames = null,
        string? explicitCanvasId = null,
        string? explicitBackground = null,
        OverlayRect? physicalBounds = null,
        string? frameSpaceKey = null,
        bool? trackFace = null)
    {
        lock (_gate)
        {
            nint display = _activeDisplayHandle;
            var state = GetStateLocked();
            try
            {
                var preview = state.Texts.FirstOrDefault(t => t.Id == id && t.IsStreaming);
                var committed = CommitFormalText1Locked(
                    existingId: id,
                    x: x,
                    y: y,
                    text: text,
                    color: color,
                    size: size,
                    canvasFrames: canvasFrames,
                    explicitCanvasId: explicitCanvasId,
                    explicitBackground: explicitBackground,
                    state: state,
                    ownerPid: preview?.OwnerPid,
                    persistentName: preview?.PersistentName,
                    physicalBounds: physicalBounds,
                    frameSpaceKey: frameSpaceKey,
                    trackFace: trackFace ?? preview?.TrackFace ?? false);
                if (_stashedTextsByStreamingId.TryGetValue(display, out var stashMap))
                {
                    if (stashMap.Remove(id, out var stashedList) && stashedList is { Count: > 0 })
                    {
                        // PR #127 Round-1 P1 #1: Restore any stashed formal label that no longer intersects the
                        // finalized ink text1's committed bounds (e.g. preview had trailing \n before final Trim!).
                        foreach (var stashed in stashedList)
                        {
                            if (state.Texts.Any(t => t.Id == stashed.Id))
                                continue;
                            if (!stashed.OverlapsInScope(committed, _pictureWidth))
                                state.Texts.Add(stashed);
                        }
                    }
                    if (stashMap.Count == 0)
                        _stashedTextsByStreamingId.Remove(display);
                }
                return committed;
            }
            catch
            {
                state.Texts.RemoveAll(t => t.Id == id && t.IsStreaming);
                RestoreStashedFormalTextsLocked(id, display, state);
                throw;
            }
        }
    }

    /// <summary>
    /// Commits a formal (non-streaming) <c>ink text1</c> entry onto the active display, displacing overlapping
    /// entries in the same display &amp; canvas scope.
    /// </summary>
    public InkTextRecord CommitFormalText1(
        double x,
        double y,
        string text,
        string? color = null,
        double? size = null,
        Guid? existingId = null,
        IReadOnlyList<OverlayRect>? canvasFrames = null,
        string? explicitCanvasId = null,
        string? explicitBackground = null,
        int? ownerPid = null,
        string? persistentName = null,
        OverlayRect? physicalBounds = null,
        string? frameSpaceKey = null,
        bool trackFace = false)
    {
        lock (_gate)
        {
            var state = GetStateLocked();
            return CommitFormalText1Locked(
                existingId: existingId,
                x: x,
                y: y,
                text: text,
                color: color,
                size: size,
                canvasFrames: canvasFrames,
                explicitCanvasId: explicitCanvasId,
                explicitBackground: explicitBackground,
                state: state,
                ownerPid: ownerPid,
                persistentName: persistentName,
                physicalBounds: physicalBounds,
                frameSpaceKey: frameSpaceKey,
                trackFace: trackFace);
        }
    }

    /// <summary>
    /// Removes a specific unfinalized streaming <c>ink text1</c> preview (<c>IsStreaming == true</c>) and
    /// restores any overlapping formal labels stashed when that preview began (PR #50).
    /// </summary>
    public bool CancelStreamingText1(Guid id)
    {
        lock (_gate)
        {
            bool RemoveFromDisplay(nint display)
            {
                if (!_statesByDisplay.TryGetValue(display, out var st))
                    return false;
                int before = st.Texts.Count;
                st.Texts.RemoveAll(t => t.Id == id && t.IsStreaming);
                bool hadStash = _stashedTextsByStreamingId.TryGetValue(display, out var stashMap) && stashMap.ContainsKey(id);
                if (st.Texts.Count == before && !hadStash)
                    return false;
                RestoreStashedFormalTextsLocked(id, display, st);
                return true;
            }

            if (RemoveFromDisplay(_activeDisplayHandle))
                return true;
            bool removedAny = false;
            foreach (nint display in _statesByDisplay.Keys.ToArray())
            {
                if (display != _activeDisplayHandle && RemoveFromDisplay(display))
                    removedAny = true;
            }
            return removedAny;
        }
    }

    /// <summary>
    /// Removes all unfinalized streaming <c>ink text1</c> previews across all displays, restoring any stashed
    /// formal labels displaced by those previews, and returns the removed streaming entries (PR #50).
    /// </summary>
    public IReadOnlyList<InkTextRecord> CancelAllStreamingTexts()
    {
        lock (_gate)
        {
            var removed = new List<InkTextRecord>();
            foreach (nint display in _statesByDisplay.Keys.ToArray())
            {
                var st = _statesByDisplay[display];
                if (st.Texts.Count == 0)
                    continue;
                var streaming = st.Texts.Where(static t => t.IsStreaming).ToList();
                if (streaming.Count == 0)
                    continue;
                removed.AddRange(streaming);
                st.Texts.RemoveAll(static t => t.IsStreaming);
                foreach (var entry in streaming)
                    RestoreStashedFormalTextsLocked(entry.Id, display, st);
            }
            return removed;
        }
    }

    /// <summary>Returns <c>true</c> if any display holds at least one committed ink stroke (macOS PR #108).</summary>
    public bool HasCommittedStrokes
    {
        get
        {
            lock (_gate)
                return _statesByDisplay.Values.Any(static st => st.Strokes.Count > 0);
        }
    }

    /// <summary>
    /// Seals or discards any dangling unclosed interactive ink tool gesture across all displays (macOS PR #108):
    /// preserves strokes that already drew a path (<see cref="InkStrokeRecord.HasDrawnPath"/>), discards lone
    /// pen-downs without disturbing committed strokes or texts, and clears transient background/selection state.
    /// Returns <see cref="InkCancelToolsOutcome"/> reporting whether an active gesture was interrupted.
    /// </summary>
    public InkCancelToolsOutcome CancelActiveTools()
    {
        lock (_gate)
        {
            bool hadAnyGesture = false;
            var sealedStrokes = new List<InkStrokeRecord>();
            var sealedKeys = new List<DrawnShapeSemanticKey>();
            var discardedIds = new List<string>();
            var discardedKeys = new List<DrawnShapeSemanticKey>();

            foreach (var (displayHandle, st) in _statesByDisplay)
            {
                bool hadGesture = st.ActiveTool is not null || st.ActiveStroke is not null || st.SelectionStartPoint is not null;
                if (!hadGesture && st.BgPositionedPoint is null && st.SelectionRect is null)
                    continue;

                // Position-only bg moves and settled selections leave transient state,
                // but clearing them alone must NOT produce a drawing interruption notice.
                hadAnyGesture |= hadGesture;

                if (st.ActiveStroke is { } active)
                {
                    var finalized = st.ActiveStrokePoints.Count > 0
                        ? active with { Points = st.ActiveStrokePoints.ToArray() }
                        : active;
                    nint? disp = string.IsNullOrWhiteSpace(finalized.CanvasId) && displayHandle != 0 ? displayHandle : null;
                    var semanticKey = DrawnShapeSemanticKey.Create(finalized.Id, finalized.CanvasId, disp, finalized.OwnerPid);
                    if (finalized.HasDrawnPath)
                    {
                        UpsertStrokeLocked(st, finalized);
                        sealedStrokes.Add(finalized);
                        sealedKeys.Add(semanticKey);
                    }
                    else
                    {
                        discardedIds.Add(finalized.Id);
                        discardedKeys.Add(semanticKey);
                    }
                }

                st.ActiveTool = null;
                st.ActiveStroke = null;
                st.ActiveStrokePoints.Clear();
                st.ActiveEraserCanvasId = null;
                st.ActiveEraserOwnerPid = null;
                st.BgPositionedPoint = null;
                st.SelectionStartPoint = null;
                st.SelectionRect = null;
                st.Cursor = st.Cursor with { ActiveTool = null };
            }

            bool hasCommitted = _statesByDisplay.Values.Any(static st => st.Strokes.Count > 0);
            return new InkCancelToolsOutcome(hadAnyGesture, hasCommitted, sealedStrokes, discardedIds, discardedKeys, sealedKeys);
        }
    }

    /// <summary>
    /// Clears strokes and <c>ink text1</c> entries strictly owned by <paramref name="canvasId"/> without
    /// disturbing other floating canvases or desktop-scoped annotations (PR #66).
    /// </summary>
    public (int StrokesRemoved, int TextsRemoved) ClearCanvasInk(
        string canvasId,
        nint? displayHandle = null,
        bool allDisplays = true)
    {
        if (string.IsNullOrWhiteSpace(canvasId))
            return (0, 0);
        string targetId = canvasId.Trim();
        lock (_gate)
        {
            nint[] targets = allDisplays
                ? _statesByDisplay.Keys.Union(_stashedTextsByStreamingId.Keys).ToArray()
                : [displayHandle ?? _activeDisplayHandle];

            int strokesRemoved = 0;
            int textsRemoved = 0;
            foreach (nint display in targets)
            {
                if (_stashedTextsByStreamingId.TryGetValue(display, out var stashMap))
                {
                    foreach (Guid streamId in stashMap.Keys.ToArray())
                    {
                        var kept = stashMap[streamId]
                            .Where(t => !string.Equals(t.CanvasId, targetId, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        if (kept.Count == 0)
                            stashMap.Remove(streamId);
                        else
                            stashMap[streamId] = kept;
                    }
                    if (stashMap.Count == 0)
                        _stashedTextsByStreamingId.Remove(display);
                }

                if (!_statesByDisplay.TryGetValue(display, out var st))
                    continue;

                var removedStrokeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = st.Strokes.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(st.Strokes[i].CanvasId, targetId, StringComparison.OrdinalIgnoreCase))
                    {
                        removedStrokeIds.Add(st.Strokes[i].Id);
                        st.Strokes.RemoveAt(i);
                        strokesRemoved++;
                    }
                }
                if (removedStrokeIds.Count > 0)
                    st.SelectedStrokeIds.ExceptWith(removedStrokeIds);

                // PR #66 P1 (Codex): also cancel any active in-progress stroke owned by targetId so a trailing
                // `up` gesture can never commit a stroke onto a cleared/closed canvas.
                if (st.ActiveStroke is not null &&
                    string.Equals(st.ActiveStroke.CanvasId, targetId, StringComparison.OrdinalIgnoreCase))
                    st.DiscardActiveStroke();
                if (st.ActiveTool == InkToolKind.Eraser &&
                    string.Equals(st.ActiveEraserCanvasId, targetId, StringComparison.OrdinalIgnoreCase))
                {
                    st.ActiveTool = null;
                    st.ActiveEraserCanvasId = null;
                    st.ActiveEraserOwnerPid = null;
                    st.Cursor = st.Cursor with { ActiveTool = null };
                }

                for (int i = st.Texts.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(st.Texts[i].CanvasId, targetId, StringComparison.OrdinalIgnoreCase))
                    {
                        Guid removedId = st.Texts[i].Id;
                        st.Texts.RemoveAt(i);
                        textsRemoved++;
                        if (_stashedTextsByStreamingId.TryGetValue(display, out var map))
                        {
                            map.Remove(removedId);
                            if (map.Count == 0)
                                _stashedTextsByStreamingId.Remove(display);
                        }
                    }
                }
            }
            return (strokesRemoved, textsRemoved);
        }
    }

    /// <summary>
    /// Clears ALL canvas-scoped strokes, active canvas strokes, and canvas-scoped <c>ink text1</c> entries
    /// across EVERY display without disturbing desktop-scoped annotations (<c>CanvasId == null</c>) (PR #66 multi-display fix).
    /// </summary>
    public (int StrokesRemoved, int TextsRemoved) ClearAllCanvasInk()
    {
        lock (_gate)
        {
            int strokesRemoved = 0;
            int textsRemoved = 0;
            foreach (nint display in _statesByDisplay.Keys.Union(_stashedTextsByStreamingId.Keys).ToArray())
            {
                if (_stashedTextsByStreamingId.TryGetValue(display, out var stashMap))
                {
                    foreach (Guid streamId in stashMap.Keys.ToArray())
                    {
                        var kept = stashMap[streamId].Where(static t => string.IsNullOrWhiteSpace(t.CanvasId)).ToList();
                        if (kept.Count == 0)
                            stashMap.Remove(streamId);
                        else
                            stashMap[streamId] = kept;
                    }
                    if (stashMap.Count == 0)
                        _stashedTextsByStreamingId.Remove(display);
                }

                if (!_statesByDisplay.TryGetValue(display, out var st))
                    continue;

                var removedStrokeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = st.Strokes.Count - 1; i >= 0; i--)
                {
                    if (!string.IsNullOrWhiteSpace(st.Strokes[i].CanvasId))
                    {
                        removedStrokeIds.Add(st.Strokes[i].Id);
                        st.Strokes.RemoveAt(i);
                        strokesRemoved++;
                    }
                }
                if (removedStrokeIds.Count > 0)
                    st.SelectedStrokeIds.ExceptWith(removedStrokeIds);

                if (st.ActiveStroke is not null && !string.IsNullOrWhiteSpace(st.ActiveStroke.CanvasId))
                    st.DiscardActiveStroke();
                if (st.ActiveTool == InkToolKind.Eraser && !string.IsNullOrWhiteSpace(st.ActiveEraserCanvasId))
                {
                    st.ActiveTool = null;
                    st.ActiveEraserCanvasId = null;
                    st.ActiveEraserOwnerPid = null;
                    st.Cursor = st.Cursor with { ActiveTool = null };
                }

                for (int i = st.Texts.Count - 1; i >= 0; i--)
                {
                    if (!string.IsNullOrWhiteSpace(st.Texts[i].CanvasId))
                    {
                        Guid removedId = st.Texts[i].Id;
                        st.Texts.RemoveAt(i);
                        textsRemoved++;
                        if (_stashedTextsByStreamingId.TryGetValue(display, out var map))
                        {
                            map.Remove(removedId);
                            if (map.Count == 0)
                                _stashedTextsByStreamingId.Remove(display);
                        }
                    }
                }
            }
            return (strokesRemoved, textsRemoved);
        }
    }

    /// <summary>
    /// Remaps and migrates strokes and <c>ink text1</c> entries bound to <paramref name="canvasId"/> when a
    /// floating canvas is moved/resized or dragged across displays (PR #66 cross-display drag sync).
    /// </summary>
    public (int StrokesMigrated, int TextsMigrated) MigrateCanvasInk(
        string canvasId,
        OverlayRect fromFrame,
        OverlayRect toFrame,
        nint toDisplayHandle)
    {
        var detailed = MigrateCanvasInkDetailed(canvasId, fromFrame, toFrame, toDisplayHandle);
        return (detailed.StrokesMigrated, detailed.TextsMigrated);
    }

    public InkCanvasMigrationOutcome MigrateCanvasInkDetailed(
        string canvasId,
        OverlayRect fromFrame,
        OverlayRect toFrame,
        nint toDisplayHandle)
    {
        if (string.IsNullOrWhiteSpace(canvasId) || !fromFrame.IsValid || !toFrame.IsValid)
            return new InkCanvasMigrationOutcome(0, 0, Array.Empty<DrawnShapeSemanticKey>());

        string targetId = canvasId.Trim();
        double scaleX = toFrame.Width / fromFrame.Width;
        double scaleY = toFrame.Height / fromFrame.Height;

        (double X, double Y) Remap(double x, double y) =>
            (toFrame.Left + (x - fromFrame.Left) * scaleX,
             toFrame.Top + (y - fromFrame.Top) * scaleY);

        lock (_gate)
        {
            nint[] existingDisplays = _statesByDisplay.Keys.ToArray();
            var crossDisplayStrokes = new List<InkStrokeRecord>();
            var crossDisplayTexts = new List<InkTextRecord>();
            var crossDisplayGestures = new List<(InkStrokeRecord Stroke, List<(double X, double Y)> Points, InkPlatterCursorState Cursor)>();
            var discardedKeys = new List<DrawnShapeSemanticKey>();
            var sealedKeys = new List<DrawnShapeSemanticKey>();

            int strokesMigrated = 0;
            int textsMigrated = 0;

            foreach (nint display in existingDisplays)
            {
                var src = _statesByDisplay[display];
                bool movingAcrossDisplays = toDisplayHandle != 0 && display != toDisplayHandle;

                // PR #108: Migrate any unfinished open gesture owned by targetId along with its canvas,
                // installing cross-display gestures AFTER scanning so destination points are never transformed twice!
                if (src.ActiveStroke is { } activeStroke &&
                    string.Equals(activeStroke.CanvasId, targetId, StringComparison.OrdinalIgnoreCase))
                {
                    var sourcePts = src.ActiveStrokePoints.Count > 0 ? src.ActiveStrokePoints : activeStroke.Points;
                    var remappedPts = new List<(double X, double Y)>(sourcePts.Count);
                    foreach (var p in sourcePts)
                        remappedPts.Add(Remap(p.X, p.Y));
                    var remappedStroke = activeStroke with { Points = remappedPts.ToArray() };
                    var (cx, cy) = Remap(src.Cursor.X, src.Cursor.Y);
                    var remappedCursor = new InkPlatterCursorState(cx, cy, activeStroke.Tool);

                    if (movingAcrossDisplays)
                    {
                        crossDisplayGestures.Add((remappedStroke, remappedPts, remappedCursor));
                        src.ActiveStroke = null;
                        src.ActiveStrokePoints.Clear();
                        src.ActiveTool = null;
                        src.Cursor = new InkPlatterCursorState(0, 0, null);
                        if (activeStroke.Tool == InkToolKind.Bg)
                            src.BgPositionedPoint = null;
                    }
                    else
                    {
                        src.ActiveStrokePoints = remappedPts;
                        src.ActiveStroke = remappedStroke;
                        src.Cursor = remappedCursor;
                        if (activeStroke.Tool == InkToolKind.Bg)
                            src.BgPositionedPoint = (cx, cy);
                    }
                    strokesMigrated++;
                }

                for (int i = src.Strokes.Count - 1; i >= 0; i--)
                {
                    var s = src.Strokes[i];
                    if (!string.Equals(s.CanvasId, targetId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var remappedPts = new List<(double X, double Y)>(s.Points.Count);
                    foreach (var p in s.Points)
                        remappedPts.Add(Remap(p.X, p.Y));
                    var updated = s with { Points = remappedPts };

                    if (!movingAcrossDisplays)
                    {
                        src.Strokes[i] = updated;
                    }
                    else
                    {
                        src.Strokes.RemoveAt(i);
                        src.SelectedStrokeIds.Remove(s.Id);
                        crossDisplayStrokes.Add(updated);
                    }
                    strokesMigrated++;
                }

                for (int i = src.Texts.Count - 1; i >= 0; i--)
                {
                    var t = src.Texts[i];
                    if (!string.Equals(t.CanvasId, targetId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var (nx, ny) = Remap(t.AnchorX, t.AnchorY);
                    var updated = t with { AnchorX = nx, AnchorY = ny };

                    if (!movingAcrossDisplays)
                    {
                        src.Texts[i] = updated;
                    }
                    else
                    {
                        src.Texts.RemoveAt(i);
                        crossDisplayTexts.Add(updated);
                    }
                    textsMigrated++;
                }
            }

            if (crossDisplayStrokes.Count > 0 || crossDisplayTexts.Count > 0 || crossDisplayGestures.Count > 0)
            {
                if (!_statesByDisplay.TryGetValue(toDisplayHandle, out var dest))
                {
                    dest = new DisplayInkState();
                    _statesByDisplay[toDisplayHandle] = dest;
                }
                dest.Strokes.AddRange(crossDisplayStrokes);
                dest.Texts.AddRange(crossDisplayTexts);
                foreach (var (stroke, pts, cursor) in crossDisplayGestures)
                {
                    // A display owns at most one active tool; never splice into or overwrite an existing local gesture.
                    if (dest.ActiveTool is not null)
                    {
                        var migKey = DrawnShapeSemanticKey.Create(stroke.Id, stroke.CanvasId, null, stroke.OwnerPid);
                        if (stroke.HasDrawnPath)
                        {
                            UpsertStrokeLocked(dest, stroke);
                            sealedKeys.Add(migKey);
                        }
                        else
                        {
                            discardedKeys.Add(migKey);
                        }
                        continue;
                    }
                    dest.ActiveStrokePoints = pts;
                    dest.ActiveStroke = stroke;
                    dest.ActiveTool = stroke.Tool;
                    dest.Cursor = cursor;
                    if (stroke.Tool == InkToolKind.Bg)
                        dest.BgPositionedPoint = (cursor.X, cursor.Y);
                }
            }

            return new InkCanvasMigrationOutcome(strokesMigrated, textsMigrated, discardedKeys, sealedKeys);
        }
    }

    private InkTextRecord CommitFormalText1Locked(
        Guid? existingId,
        double x,
        double y,
        string text,
        string? color,
        double? size,
        IReadOnlyList<OverlayRect>? canvasFrames,
        string? explicitCanvasId,
        string? explicitBackground,
        DisplayInkState state,
        int? ownerPid = null,
        string? persistentName = null,
        OverlayRect? physicalBounds = null,
        string? frameSpaceKey = null,
        bool trackFace = false)
    {
        string trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            throw new AssistantException("ink text1 text cannot be empty.");

        var anchor = ValidatePointLocked(x, y);
        var bg = ResolveText1BackgroundLocked(color, explicitBackground, state);
        Guid resolvedId = existingId ?? Guid.NewGuid();
        string? resolvedCanvasId = string.IsNullOrWhiteSpace(explicitCanvasId) ? null : explicitCanvasId.Trim();
        var entry = new InkTextRecord(
            Id: resolvedId,
            AnchorX: anchor.X,
            AnchorY: anchor.Y,
            Text: trimmed,
            Color: color,
            FontSize: size,
            BackgroundEnabled: bg.Enabled,
            BackgroundColor: bg.Color,
            ExplicitBackground: bg.Explicit,
            CanvasId: resolvedCanvasId,
            IsStreaming: false,
            OwnerPid: ownerPid,
            PersistentName: persistentName,
            PhysicalBounds: physicalBounds,
            FrameSpaceKey: frameSpaceKey,
            TrackFace: trackFace && resolvedCanvasId is null);

        int newCanvasIndex = FindCanvasIndex(canvasFrames, anchor.X, anchor.Y);
        state.Texts.RemoveAll(existing =>
            existing.Id != resolvedId &&
            SameCanvasScope(existing, entry, canvasFrames, newCanvasIndex) &&
            InkTextLayout.IsAttachmentVisible(existing.OwnerPid, ownerPid) &&
            (existing.PersistentName is { } name
                ? string.Equals(name, persistentName, StringComparison.OrdinalIgnoreCase)
                : existing.OverlapsInScope(entry, _pictureWidth)));

        int idx = state.Texts.FindIndex(t => t.Id == resolvedId);
        if (idx >= 0)
            state.Texts[idx] = entry;
        else
            state.Texts.Add(entry);
        return entry;
    }

    private void RestoreStashedFormalTextsLocked(Guid streamingId, nint display, DisplayInkState state)
    {
        if (!_stashedTextsByStreamingId.TryGetValue(display, out var stashMap) ||
            !stashMap.Remove(streamingId, out var stashed) ||
            stashed.Count == 0)
        {
            return;
        }
        if (stashMap.Count == 0)
            _stashedTextsByStreamingId.Remove(display);

        foreach (var prior in stashed)
        {
            if (!state.Texts.Any(t => t.Id == prior.Id))
                state.Texts.Add(prior);
        }
    }

    public (bool Enabled, string? Color, bool Explicit) ResolveText1Background(string? color, string? explicitBackground)
    {
        lock (_gate)
            return ResolveText1BackgroundLocked(color, explicitBackground, GetStateLocked());
    }

    private static (bool Enabled, string? Color, bool Explicit) ResolveText1BackgroundLocked(
        string? textColor,
        string? explicitBackground,
        DisplayInkState state)
    {
        if (!string.IsNullOrWhiteSpace(explicitBackground))
        {
            string trimmedBg = explicitBackground.Trim();
            if (trimmedBg.Equals("off", StringComparison.OrdinalIgnoreCase))
                return (false, null, false);
            return (true, trimmedBg, true);
        }

        string defaultPillColor = string.Equals(textColor?.Trim(), "black", StringComparison.OrdinalIgnoreCase)
            ? "white"
            : "black";
        if (state.BgOn)
            return (true, state.BgColor ?? defaultPillColor, state.BgColor is not null);
        if (state.BgExplicitlyOff)
            return (false, null, false);
        return (true, defaultPillColor, false);
    }

    private static int FindCanvasIndex(IReadOnlyList<OverlayRect>? canvasFrames, double x, double y)
    {
        if (canvasFrames is null || canvasFrames.Count == 0)
            return -1;
        var pt = new OverlayPoint(x, y);
        for (int i = canvasFrames.Count - 1; i >= 0; i--)
        {
            if (canvasFrames[i].Contains(pt))
                return i;
        }
        return -1;
    }

    private static bool SameCanvasScope(
        InkTextRecord existing,
        InkTextRecord incoming,
        IReadOnlyList<OverlayRect>? canvasFrames,
        int incomingCanvasIndex)
    {
        if (!string.Equals(existing.CanvasId, incoming.CanvasId, StringComparison.OrdinalIgnoreCase) ||
            !InkTextLayout.IsAttachmentVisible(existing.OwnerPid, incoming.OwnerPid))
            return false;
        if (canvasFrames is { Count: > 0 })
            return FindCanvasIndex(canvasFrames, existing.AnchorX, existing.AnchorY) == incomingCanvasIndex;
        return true;
    }

    private static bool IsPreservedCanvas(string? canvasId, IReadOnlySet<string>? preservingCanvasIds) =>
        !string.IsNullOrWhiteSpace(canvasId) &&
        preservingCanvasIds is { Count: > 0 } &&
        preservingCanvasIds.Contains(canvasId.Trim());

    /// <summary>
    /// Returns <c>true</c> if any display currently holds desktop ink strokes, desktop ink texts, stashed desktop
    /// ink texts, an active ink tool/gesture/selection, or active background-tint state (macOS PR #129).
    /// </summary>
    public bool HasDesktopInkOrActiveTools(IReadOnlySet<string>? preservingCanvasIds = null)
    {
        lock (_gate)
        {
            foreach (var (display, st) in _statesByDisplay)
            {
                if (st.ActiveTool is not null ||
                    st.ActiveStroke is not null ||
                    st.SelectionStartPoint is not null ||
                    st.SelectionRect is not null ||
                    st.SelectedStrokeIds.Count > 0 ||
                    st.BgPositionedPoint is not null ||
                    st.BgOn ||
                    st.BgExplicitlyOff ||
                    !string.IsNullOrWhiteSpace(st.BgColor))
                {
                    return true;
                }

                if (st.Strokes.Any(s => !IsPreservedCanvas(s.CanvasId, preservingCanvasIds)))
                    return true;
                if (st.Texts.Any(t => !IsPreservedCanvas(t.CanvasId, preservingCanvasIds)))
                    return true;

                if (_stashedTextsByStreamingId.TryGetValue(display, out var stashMap))
                {
                    foreach (var list in stashMap.Values)
                    {
                        if (list.Any(t => !IsPreservedCanvas(t.CanvasId, preservingCanvasIds)))
                            return true;
                    }
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Clears all desktop ink strokes, desktop ink texts, stashed desktop previews, selections, background tint,
    /// and active ink tools on one display (or every display for user clear) while preserving open Canvas strokes and texts
    /// whose <c>CanvasId</c> is in <paramref name="preservingCanvasIds"/> (macOS PR #129).
    /// </summary>
    public InkDesktopClearResult ClearDesktopInkAndResetTools(
        IReadOnlySet<string>? preservingCanvasIds = null, nint? displayHandle = null)
    {
        lock (_gate)
        {
            bool changed = false;
            var removedStreamingIds = new List<string>();
            var removedTextSyncIds = new List<string>();
            var removedStrokeIds = new List<string>();
            var sealedCanvasStrokeKeys = new List<DrawnShapeSemanticKey>();
            var discardedStrokeKeys = new List<DrawnShapeSemanticKey>();

            foreach (var (display, st) in _statesByDisplay)
            {
                if (displayHandle.HasValue && display != displayHandle.Value)
                    continue;

                if (st.ActiveTool is not null ||
                    st.ActiveStroke is not null ||
                    st.SelectionStartPoint is not null ||
                    st.SelectionRect is not null ||
                    st.SelectedStrokeIds.Count > 0 ||
                    st.BgPositionedPoint is not null ||
                    st.BgOn ||
                    st.BgExplicitlyOff ||
                    !string.IsNullOrWhiteSpace(st.BgColor))
                {
                    changed = true;
                }

                // Preserve an already-drawn active stroke if it belongs to a preserved floating Canvas;
                // otherwise discard desktop/unmoved active strokes using the unified upsert & semantic-key contract.
                if (st.ActiveStroke is { } active)
                {
                    var finalized = st.ActiveStrokePoints.Count > 0
                        ? active with { Points = st.ActiveStrokePoints.ToArray() }
                        : active;
                    nint? disp = string.IsNullOrWhiteSpace(finalized.CanvasId) && display != 0 ? display : null;
                    var key = DrawnShapeSemanticKey.Create(finalized.Id, finalized.CanvasId, disp, finalized.OwnerPid);
                    if (IsPreservedCanvas(finalized.CanvasId, preservingCanvasIds) && finalized.HasDrawnPath)
                    {
                        UpsertStrokeLocked(st, finalized);
                        sealedCanvasStrokeKeys.Add(key);
                    }
                    else
                    {
                        removedStrokeIds.Add(finalized.Id);
                        discardedStrokeKeys.Add(key);
                    }
                }

                st.ActiveTool = null;
                st.ActiveStroke = null;
                st.ActiveStrokePoints.Clear();
                st.ActiveEraserCanvasId = null;
                st.ActiveEraserOwnerPid = null;
                st.BgPositionedPoint = null;
                st.SelectionStartPoint = null;
                st.SelectionRect = null;
                st.SelectedStrokeIds.Clear();
                st.BgOn = false;
                st.BgExplicitlyOff = false;
                st.BgColor = null;
                st.Cursor = st.Cursor with { ActiveTool = null };

                for (int i = st.Strokes.Count - 1; i >= 0; i--)
                {
                    var stroke = st.Strokes[i];
                    if (!IsPreservedCanvas(stroke.CanvasId, preservingCanvasIds))
                    {
                        removedStrokeIds.Add(stroke.Id);
                        st.Strokes.RemoveAt(i);
                        changed = true;
                    }
                }

                for (int i = st.Texts.Count - 1; i >= 0; i--)
                {
                    var text = st.Texts[i];
                    if (!IsPreservedCanvas(text.CanvasId, preservingCanvasIds))
                    {
                        removedTextSyncIds.Add(text.SyncId);
                        if (text.IsStreaming)
                            removedStreamingIds.Add(text.SyncId);
                        st.Texts.RemoveAt(i);
                        changed = true;
                    }
                }

                if (_stashedTextsByStreamingId.TryGetValue(display, out var stashMap))
                {
                    var emptyKeys = new List<Guid>();
                    foreach (var (streamKey, stashedList) in stashMap)
                    {
                        int before = stashedList.Count;
                        stashedList.RemoveAll(t => !IsPreservedCanvas(t.CanvasId, preservingCanvasIds));
                        if (stashedList.Count != before)
                            changed = true;
                        if (stashedList.Count == 0)
                            emptyKeys.Add(streamKey);
                    }
                    foreach (var k in emptyKeys)
                        stashMap.Remove(k);
                    if (stashMap.Count == 0)
                        _stashedTextsByStreamingId.Remove(display);
                }
            }

            return new InkDesktopClearResult(
                changed,
                removedStreamingIds,
                removedTextSyncIds,
                removedStrokeIds,
                sealedCanvasStrokeKeys,
                discardedStrokeKeys);
        }
    }

    public void ClearAllStrokesAndActiveTools()
    {
        lock (_gate)
        {
            foreach (var st in _statesByDisplay.Values)
            {
                st.Strokes.Clear();
                st.SelectedStrokeIds.Clear();
                st.DiscardActiveStroke();
                st.ActiveTool = null;
                st.ActiveEraserCanvasId = null;
                st.ActiveEraserOwnerPid = null;
                st.SelectionStartPoint = null;
                st.SelectionRect = null;
                st.BgPositionedPoint = null;
                st.Cursor = st.Cursor with { ActiveTool = null };
            }
        }
    }

    public HashSet<Guid> GetCommittedStrokeInstanceIdsSnapshot()
    {
        lock (_gate)
        {
            var ids = new HashSet<Guid>();
            foreach (var st in _statesByDisplay.Values)
            {
                foreach (var stroke in st.Strokes)
                    ids.Add(stroke.InstanceId);
            }
            return ids;
        }
    }

    public void SyncCommittedStrokesWithScene(IReadOnlyList<(nint DisplayHandle, InkStrokeRecord Stroke)> liveCommittedStrokes)
    {
        lock (_gate)
        {
            var liveIds = new HashSet<Guid>(liveCommittedStrokes.Count);
            foreach (var (_, stroke) in liveCommittedStrokes)
                liveIds.Add(stroke.InstanceId);

            var existingIds = new HashSet<Guid>();
            foreach (var st in _statesByDisplay.Values)
            {
                bool removed = st.Strokes.RemoveAll(s => !liveIds.Contains(s.InstanceId)) > 0;
                foreach (var s in st.Strokes)
                    existingIds.Add(s.InstanceId);
                if (removed && st.SelectedStrokeIds.Count > 0)
                    st.SelectedStrokeIds.IntersectWith(st.Strokes.Select(static s => s.Id));
            }

            foreach (var (display, stroke) in liveCommittedStrokes)
            {
                if (!existingIds.Add(stroke.InstanceId))
                    continue;
                nint targetDisplay = display != 0 ? display : _activeDisplayHandle;
                if (!_statesByDisplay.TryGetValue(targetDisplay, out var st))
                {
                    st = new DisplayInkState();
                    _statesByDisplay[targetDisplay] = st;
                }
                UpsertStrokeLocked(st, stroke);
            }
        }
    }

    public bool RemoveTextsBySyncIds(
        IReadOnlySet<string> syncIds, nint? displayHandle = null, bool exactDisplayMatch = false, string? canvasId = null) =>
        syncIds is { Count: > 0 } && RemoveTexts(t => syncIds.Contains(t.SyncId), displayHandle, exactDisplayMatch, canvasId);

    public bool RemoveTextsById(IReadOnlySet<Guid> ids, nint? displayHandle, string? canvasId) =>
        ids.Count > 0 && RemoveTexts(t => ids.Contains(t.Id), displayHandle, canvasId is null, canvasId);

    private bool RemoveTexts(Predicate<InkTextRecord> matchesId, nint? displayHandle, bool exactDisplayMatch, string? canvasId)
    {
        lock (_gate)
        {
            bool any = false;
            nint targetDisplay = displayHandle ?? 0;
            bool filterDisplay = exactDisplayMatch || targetDisplay != 0;
            foreach (var (disp, st) in _statesByDisplay)
            {
                if (exactDisplayMatch)
                {
                    if (disp != targetDisplay)
                        continue;
                }
                else if (filterDisplay && disp != targetDisplay && disp != 0)
                {
                    continue;
                }
                bool Matches(InkTextRecord t) =>
                    string.Equals(t.CanvasId, canvasId, StringComparison.OrdinalIgnoreCase) && matchesId(t);
                var removedStreams = st.Texts.Where(t => t.IsStreaming && Matches(t)).Select(t => t.Id).ToArray();
                if (st.Texts.RemoveAll(Matches) > 0)
                    any = true;
                if (_stashedTextsByStreamingId.TryGetValue(disp, out var stashMap))
                {
                    var emptyKeys = new List<Guid>();
                    foreach (var (k, list) in stashMap)
                    {
                        if (list.RemoveAll(Matches) > 0)
                            any = true;
                        if (list.Count == 0)
                            emptyKeys.Add(k);
                    }
                    foreach (var k in emptyKeys)
                        stashMap.Remove(k);
                    if (stashMap.Count == 0)
                        _stashedTextsByStreamingId.Remove(disp);
                }
                // A removed preview may also cover a surviving card's label. Restore it only after pruning.
                foreach (var id in removedStreams)
                    RestoreStashedFormalTextsLocked(id, disp, st);
            }
            return any;
        }
    }

    public bool RemoveStrokeById(string id, string? canvasId, int? ownerPid, bool strictOwner = false, nint? displayHandle = null)
    {
        bool Matches(InkStrokeRecord stroke) =>
            string.Equals(stroke.Id, id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(stroke.CanvasId, canvasId, StringComparison.OrdinalIgnoreCase) &&
            (canvasId is not null || (strictOwner ? stroke.OwnerPid == ownerPid : (stroke.OwnerPid is null || stroke.OwnerPid == ownerPid)));

        lock (_gate)
        {
            nint targetDisplay = displayHandle ?? _activeDisplayHandle;
            bool removed = false;
            foreach (var (display, state) in _statesByDisplay)
            {
                if (canvasId is null && display != targetDisplay)
                    continue;
                removed |= RemoveMatchingStrokes(state, Matches);
            }
            return removed;
        }
    }

    public void DismissDesktopStrokes(
        nint display,
        int? ownerPid,
        IReadOnlySet<string> committedIds,
        IReadOnlySet<string>? activePreviewIds = null)
    {
        IReadOnlySet<string> previewSet = activePreviewIds ?? committedIds;
        lock (_gate)
        {
            if (_statesByDisplay.TryGetValue(display, out var state))
            {
                RemoveMatchingStrokes(
                    state,
                    committedMatches: stroke => stroke.CanvasId is null && stroke.OwnerPid == ownerPid && committedIds.Contains(stroke.Id),
                    activeMatches: stroke => stroke.CanvasId is null && stroke.OwnerPid == ownerPid && previewSet.Contains(stroke.Id));
            }
        }
    }

    private static bool RemoveMatchingStrokes(
        DisplayInkState state,
        Predicate<InkStrokeRecord> committedMatches,
        Predicate<InkStrokeRecord>? activeMatches = null)
    {
        bool removed = state.Strokes.RemoveAll(committedMatches) > 0;
        if (removed && state.SelectedStrokeIds.Count > 0)
        {
            // During a drag SelectionRect is a preview, not the selection these IDs came from.
            var selection = state.SelectionStartPoint is null ? state.SelectionRect : null;
            state.SelectedStrokeIds.IntersectWith(state.Strokes
                .Where(s => selection is not { } rect || RectsIntersect(s.BoundingRect, rect)).Select(s => s.Id));
        }
        Predicate<InkStrokeRecord> matchActive = activeMatches ?? committedMatches;
        if (state.ActiveStroke is not { } active || !matchActive(active))
            return removed;
        state.DiscardActiveStroke();
        return true;
    }

    public bool RemoveStrokesById(IReadOnlySet<string> ids, nint? displayHandle = null, bool desktopOnly = false, bool exactDisplayMatch = false)
    {
        if (ids is null || ids.Count == 0)
            return false;
        lock (_gate)
        {
            bool any = false;
            nint targetDisplay = displayHandle ?? 0;
            bool filterDisplay = exactDisplayMatch || targetDisplay != 0;
            foreach (var (disp, st) in _statesByDisplay)
            {
                if (exactDisplayMatch)
                {
                    if (disp != targetDisplay)
                        continue;
                }
                else if (filterDisplay && disp != targetDisplay && disp != 0)
                {
                    continue;
                }
                if (st.Strokes.RemoveAll(s => ids.Contains(s.Id) && (!desktopOnly || string.IsNullOrWhiteSpace(s.CanvasId))) > 0)
                    any = true;
            }
            return any;
        }
    }

    public InkExecutionOutcome Execute(InkCommandRequest cmd)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        if (cmd.Speed is { } speed && (!double.IsFinite(speed) || speed < 1.0 || speed > 10_000.0))
            throw new AssistantException($"Ink speed '{speed}' out of range; expected 1..10000.");

        lock (_gate)
        {
            var state = GetStateLocked();
            return cmd.Tool switch
            {
                InkToolKind.Bg => HandleBackgroundLocked(cmd, state),
                InkToolKind.Eraser => HandleEraserLocked(cmd, state),
                InkToolKind.Selection => HandleSelectionLocked(cmd, state),
                _ => HandlePenLocked(cmd, state)
            };
        }
    }

    private static AssistantException CreateInactiveInkToolError(InkToolKind requested, InkToolKind? active)
    {
        if (active is { } activeTool && activeTool != requested)
            return new AssistantException($"{ToolName(requested)} was not down; {ToolName(activeTool)} was active when the command was rejected.");
        return new AssistantException("No active ink stroke to lift. Do not retry move or up. Start a new gesture with absolute coordinates.");
    }

    private InkExecutionOutcome HandleBackgroundLocked(InkCommandRequest cmd, DisplayInkState state)
    {
        switch (cmd.Gesture)
        {
            case InkGestureKind.On:
                state.BgOn = true;
                state.BgExplicitlyOff = false;
                state.BgColor = string.IsNullOrWhiteSpace(cmd.Color) ? null : cmd.Color.Trim();
                return new InkExecutionOutcome(
                    Summary: state.BgColor is null ? "Ink background turned on." : $"Ink background turned on ({state.BgColor}).",
                    BackgroundStateChanged: true,
                    BackgroundEnabled: true,
                    BackgroundExplicitlyOff: false,
                    BackgroundColor: state.BgColor);

            case InkGestureKind.Off:
                if (!string.IsNullOrWhiteSpace(cmd.Color) || cmd.Points.Count > 0)
                    throw new AssistantException("ink bg off takes no arguments.");
                state.BgOn = false;
                state.BgExplicitlyOff = true;
                state.BgColor = null;
                return new InkExecutionOutcome(
                    Summary: "Ink background turned off.",
                    BackgroundStateChanged: true,
                    BackgroundEnabled: false,
                    BackgroundExplicitlyOff: true,
                    BackgroundColor: null);

            case InkGestureKind.Move:
            {
                if (!string.IsNullOrWhiteSpace(cmd.Color) || cmd.Size.HasValue || cmd.Points.Count == 0)
                    throw new AssistantException("Invalid ink bg move syntax.");
                (double X, double Y) basePt = state.ActiveStrokePoints.Count > 0
                    ? state.ActiveStrokePoints[^1]
                    : (state.BgPositionedPoint ?? (state.Cursor.X, state.Cursor.Y));
                var resolved = ResolvePointsLocked(cmd.Points, startingFrom: basePt);
                var last = resolved[^1];
                if (state.ActiveTool == InkToolKind.Bg && state.ActiveStroke is not null)
                {
                    state.ActiveStrokePoints.AddRange(resolved);
                    state.ActiveStroke = state.ActiveStroke with { Points = state.ActiveStrokePoints.ToArray() };
                }
                state.BgPositionedPoint = last;
                state.Cursor = new InkPlatterCursorState(last.X, last.Y, InkToolKind.Bg);
                return new InkExecutionOutcome(
                    Summary: $"Ink bg moved to ({(int)last.X},{(int)last.Y}).",
                    ActiveStroke: state.ActiveStroke);
            }

            case InkGestureKind.Down:
            {
                List<(double X, double Y)> points;
                if (cmd.Points.Count == 0)
                {
                    if (state.BgPositionedPoint is not { } start)
                        throw new AssistantException("Position ink bg before down.");
                    points = [start];
                }
                else if (cmd.Points[0].IsAbsolute)
                {
                    points = ResolvePointsLocked(cmd.Points, startingFrom: null);
                }
                else
                {
                    if (state.BgPositionedPoint is not { } basePt)
                        throw new AssistantException("Position ink bg before down.");
                    var relResolved = ResolvePointsLocked(cmd.Points, startingFrom: basePt);
                    points = new List<(double X, double Y)>(1 + relResolved.Count) { basePt };
                    points.AddRange(relResolved);
                }

                var first = points[0];
                var last = points[^1];
                string id = ResolveStrokeId(cmd.Id);
                double width = cmd.Size is > 0 && double.IsFinite(cmd.Size.Value) ? cmd.Size.Value : 18.0;
                state.ActiveTool = InkToolKind.Bg;
                state.ActiveStrokePoints = points;
                state.ActiveStroke = new InkStrokeRecord(id, InkToolKind.Bg, points.ToArray(), cmd.Color, width, cmd.Group, cmd.CanvasId, cmd.Speed, cmd.OwnerPid);
                state.BgPositionedPoint = last;
                state.Cursor = new InkPlatterCursorState(last.X, last.Y, InkToolKind.Bg);
                return new InkExecutionOutcome(
                    Summary: $"Ink bg down at ({(int)first.X},{(int)first.Y}).",
                    ActiveStroke: state.ActiveStroke);
            }

            case InkGestureKind.Up:
            {
                if (cmd.Points.Count > 0)
                    throw new AssistantException("Use bg up without arguments.");
                if (state.ActiveTool != InkToolKind.Bg || state.ActiveStroke is null)
                    throw CreateInactiveInkToolError(cmd.Tool, state.ActiveTool);
                var committed = state.ActiveStroke with { Points = state.ActiveStrokePoints.ToArray() };
                UpsertStrokeLocked(state, committed);
                state.ActiveStroke = null;
                state.ActiveStrokePoints = [];
                state.ActiveTool = null;
                state.Cursor = state.Cursor with { ActiveTool = null };
                return new InkExecutionOutcome("Ink bg lifted.", CommittedStroke: committed);
            }

            default:
                throw new AssistantException($"Unsupported ink bg gesture '{cmd.Gesture}'.");
        }
    }

    private static void UpsertStrokeLocked(DisplayInkState state, InkStrokeRecord committed)
    {
        state.Strokes.RemoveAll(s =>
            string.Equals(s.Id, committed.Id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(s.CanvasId, committed.CanvasId, StringComparison.OrdinalIgnoreCase) &&
            (committed.CanvasId is not null || s.OwnerPid == committed.OwnerPid));
        state.Strokes.Add(committed);
    }

    private InkExecutionOutcome HandlePenLocked(InkCommandRequest cmd, DisplayInkState state)
    {
        switch (cmd.Gesture)
        {
            case InkGestureKind.Stroke:
            {
                if (cmd.Points.Count == 0)
                    throw new AssistantException("Supply at least one drawing point.");
                if (!cmd.Points[0].IsAbsolute)
                    throw new AssistantException("Drawing stroke must start with an absolute point.");
                var resolved = ResolvePointsLocked(cmd.Points, startingFrom: null);
                double width = cmd.Size is > 0 && double.IsFinite(cmd.Size.Value) ? cmd.Size.Value : DefaultPenWidth(cmd.Tool);
                string id = ResolveStrokeId(cmd.Id);
                var stroke = new InkStrokeRecord(id, cmd.Tool, resolved, cmd.Color, width, cmd.Group, cmd.CanvasId, cmd.Speed, cmd.OwnerPid);
                UpsertStrokeLocked(state, stroke);
                var last = resolved[^1];
                state.Cursor = new InkPlatterCursorState(last.X, last.Y, null);
                return new InkExecutionOutcome(
                    Summary: $"Ink {ToolName(cmd.Tool)} stroke committed ({resolved.Count} pts).",
                    CommittedStroke: stroke);
            }

            case InkGestureKind.Down:
            {
                if (state.ActiveTool is not null)
                    throw new AssistantException("Another ink tool is already down.");
                if (cmd.Points.Count == 0)
                    throw new AssistantException("Supply at least one drawing point.");
                if (!cmd.Points[0].IsAbsolute)
                    throw new AssistantException("Drawing stroke must start with an absolute point.");
                // Validate and resolve ALL points BEFORE mutating state (atomic validation!)
                var resolved = ResolvePointsLocked(cmd.Points, startingFrom: null);
                var first = resolved[0];
                var last = resolved[^1];
                double width = cmd.Size is > 0 && double.IsFinite(cmd.Size.Value) ? cmd.Size.Value : DefaultPenWidth(cmd.Tool);
                string id = ResolveStrokeId(cmd.Id);
                state.ActiveTool = cmd.Tool;
                state.ActiveStrokePoints = resolved;
                bool trackFace = cmd.TrackFace && string.IsNullOrWhiteSpace(cmd.CanvasId);
                state.ActiveStroke = new InkStrokeRecord(id, cmd.Tool, resolved.ToArray(), cmd.Color, width, cmd.Group, cmd.CanvasId, cmd.Speed, cmd.OwnerPid, trackFace);
                state.Cursor = new InkPlatterCursorState(last.X, last.Y, cmd.Tool);
                string countSuffix = resolved.Count > 1 ? $" ({resolved.Count} pts)" : string.Empty;
                return new InkExecutionOutcome(
                    Summary: $"Ink {ToolName(cmd.Tool)} down at ({(int)first.X},{(int)first.Y}){countSuffix}.",
                    ActiveStroke: state.ActiveStroke);
            }

            case InkGestureKind.Move:
            {
                if (state.ActiveTool != cmd.Tool || state.ActiveStroke is null)
                    throw CreateInactiveInkToolError(cmd.Tool, state.ActiveTool);
                if (cmd.Points.Count == 0)
                    throw new AssistantException("Supply at least one drawing point.");
                (double X, double Y) basePt = state.ActiveStrokePoints.Count > 0
                    ? state.ActiveStrokePoints[^1]
                    : (state.Cursor.X, state.Cursor.Y);
                var resolved = ResolvePointsLocked(cmd.Points, startingFrom: basePt);
                state.ActiveStrokePoints.AddRange(resolved);
                state.ActiveStroke = state.ActiveStroke with { Points = state.ActiveStrokePoints.ToArray() };
                var last = resolved[^1];
                state.Cursor = new InkPlatterCursorState(last.X, last.Y, cmd.Tool);
                return new InkExecutionOutcome(
                    Summary: $"Ink {ToolName(cmd.Tool)} moved ({state.ActiveStrokePoints.Count} pts).",
                    ActiveStroke: state.ActiveStroke);
            }

            case InkGestureKind.Up:
            {
                if (state.ActiveTool != cmd.Tool || state.ActiveStroke is null)
                    throw CreateInactiveInkToolError(cmd.Tool, state.ActiveTool);
                List<(double X, double Y)>? trailing = null;
                if (cmd.Points.Count > 0)
                {
                    (double X, double Y) basePt = state.ActiveStrokePoints.Count > 0
                        ? state.ActiveStrokePoints[^1]
                        : (state.Cursor.X, state.Cursor.Y);
                    // Resolve atomically BEFORE modifying state or committing stroke!
                    trailing = ResolvePointsLocked(cmd.Points, startingFrom: basePt);
                }

                if (trailing is { Count: > 0 })
                {
                    state.ActiveStrokePoints.AddRange(trailing);
                    var last = trailing[^1];
                    state.Cursor = new InkPlatterCursorState(last.X, last.Y, null);
                }
                else
                {
                    state.Cursor = state.Cursor with { ActiveTool = null };
                }

                var committed = state.ActiveStroke with { Points = state.ActiveStrokePoints.ToArray() };
                UpsertStrokeLocked(state, committed);
                state.ActiveStroke = null;
                state.ActiveStrokePoints = [];
                state.ActiveTool = null;
                return new InkExecutionOutcome(
                    Summary: $"Ink {ToolName(cmd.Tool)} stroke committed ({committed.Points.Count} pts).",
                    CommittedStroke: committed);
            }

            default:
                throw new AssistantException($"Unsupported ink gesture '{cmd.Gesture}' for {ToolName(cmd.Tool)}.");
        }
    }

    private InkExecutionOutcome HandleEraserLocked(InkCommandRequest cmd, DisplayInkState state)
    {
        double radius = cmd.Size is > 0 && double.IsFinite(cmd.Size.Value) ? cmd.Size.Value * 0.5 : DefaultEraserRadius;
        switch (cmd.Gesture)
        {
            case InkGestureKind.Stroke:
            {
                if (cmd.Points.Count == 0)
                    throw new AssistantException("Supply at least one eraser point.");
                if (!cmd.Points[0].IsAbsolute)
                    throw new AssistantException("Eraser stroke must start with an absolute point.");
                var resolved = ResolvePointsLocked(cmd.Points, startingFrom: null);
                var (erasedIds, erasedKeys, erasedInstanceIds) = EraseNearPoints(resolved, radius, state.Strokes, _activeDisplayHandle, cmd.CanvasId, cmd.OwnerPid, cmd.StrokeOffsetProvider);
                var last = resolved[^1];
                state.Cursor = new InkPlatterCursorState(last.X, last.Y, null);
                return new InkExecutionOutcome($"Eraser removed {erasedIds.Count} stroke(s).", ErasedStrokeIds: erasedIds, ErasedStrokeKeys: erasedKeys,
                    ResolvedEraserCanvasId: cmd.CanvasId, ResolvedEraserOwnerPid: cmd.OwnerPid, ResolvedEraserPoints: resolved, ErasedStrokeInstanceIds: erasedInstanceIds);
            }

            case InkGestureKind.Down:
            {
                if (state.ActiveTool is not null)
                    throw new AssistantException("Another ink tool is already down.");
                if (cmd.Points.Count == 0)
                    throw new AssistantException("Supply at least one eraser point.");
                if (!cmd.Points[0].IsAbsolute)
                    throw new AssistantException("Eraser down must start with an absolute point.");
                var resolved = ResolvePointsLocked(cmd.Points, startingFrom: null);
                var first = resolved[0];
                var last = resolved[^1];
                var (erasedIds, erasedKeys, erasedInstanceIds) = EraseNearPoints(resolved, radius, state.Strokes, _activeDisplayHandle, cmd.CanvasId, cmd.OwnerPid, cmd.StrokeOffsetProvider);
                state.ActiveTool = InkToolKind.Eraser;
                state.ActiveEraserCanvasId = cmd.CanvasId;
                state.ActiveEraserOwnerPid = cmd.OwnerPid;
                state.Cursor = new InkPlatterCursorState(last.X, last.Y, InkToolKind.Eraser);
                return new InkExecutionOutcome(
                    $"Eraser down at ({(int)first.X},{(int)first.Y}), removed {erasedIds.Count} stroke(s).",
                    ErasedStrokeIds: erasedIds,
                    ErasedStrokeKeys: erasedKeys,
                    ResolvedEraserCanvasId: state.ActiveEraserCanvasId,
                    ResolvedEraserOwnerPid: state.ActiveEraserOwnerPid,
                    ResolvedEraserPoints: resolved,
                    ErasedStrokeInstanceIds: erasedInstanceIds);
            }

            case InkGestureKind.Move:
            {
                if (state.ActiveTool != InkToolKind.Eraser)
                    throw CreateInactiveInkToolError(cmd.Tool, state.ActiveTool);
                if (cmd.Points.Count == 0)
                    throw new AssistantException("Supply at least one eraser point.");
                var startPt = (state.Cursor.X, state.Cursor.Y);
                var resolved = ResolvePointsLocked(cmd.Points, startingFrom: startPt);
                var sweepPath = new List<(double X, double Y)>(resolved.Count + 1) { startPt };
                sweepPath.AddRange(resolved);
                var last = resolved[^1];
                string? pinnedCanvas = state.ActiveEraserCanvasId;
                int? pinnedOwner = state.ActiveEraserOwnerPid;
                var (erasedIds, erasedKeys, erasedInstanceIds) = EraseNearPoints(sweepPath, radius, state.Strokes, _activeDisplayHandle, pinnedCanvas, pinnedOwner, cmd.StrokeOffsetProvider);
                state.Cursor = new InkPlatterCursorState(last.X, last.Y, InkToolKind.Eraser);
                return new InkExecutionOutcome(
                    $"Eraser moved to ({(int)last.X},{(int)last.Y}), removed {erasedIds.Count} stroke(s).",
                    ErasedStrokeIds: erasedIds,
                    ErasedStrokeKeys: erasedKeys,
                    ResolvedEraserCanvasId: pinnedCanvas,
                    ResolvedEraserOwnerPid: pinnedOwner,
                    ResolvedEraserPoints: sweepPath,
                    ErasedStrokeInstanceIds: erasedInstanceIds);
            }

            case InkGestureKind.Up:
            {
                if (state.ActiveTool != InkToolKind.Eraser)
                    throw CreateInactiveInkToolError(cmd.Tool, state.ActiveTool);
                string? pinnedCanvas = state.ActiveEraserCanvasId;
                int? pinnedOwner = state.ActiveEraserOwnerPid;
                List<string> erasedIds = [];
                List<DrawnShapeSemanticKey> erasedKeys = [];
                List<Guid> erasedInstanceIds = [];
                List<(double X, double Y)>? sweepPath = null;
                if (cmd.Points.Count > 0)
                {
                    var startPt = (state.Cursor.X, state.Cursor.Y);
                    var resolved = ResolvePointsLocked(cmd.Points, startingFrom: startPt);
                    sweepPath = new List<(double X, double Y)>(resolved.Count + 1) { startPt };
                    sweepPath.AddRange(resolved);
                    (erasedIds, erasedKeys, erasedInstanceIds) = EraseNearPoints(sweepPath, radius, state.Strokes, _activeDisplayHandle, pinnedCanvas, pinnedOwner, cmd.StrokeOffsetProvider);
                    var last = resolved[^1];
                    state.Cursor = new InkPlatterCursorState(last.X, last.Y, null);
                }
                else
                {
                    state.Cursor = state.Cursor with { ActiveTool = null };
                }
                state.ActiveTool = null;
                state.ActiveEraserCanvasId = null;
                state.ActiveEraserOwnerPid = null;
                return new InkExecutionOutcome($"Eraser lifted, removed {erasedIds.Count} stroke(s).", ErasedStrokeIds: erasedIds, ErasedStrokeKeys: erasedKeys,
                    ResolvedEraserCanvasId: pinnedCanvas, ResolvedEraserOwnerPid: pinnedOwner, ResolvedEraserPoints: sweepPath, ErasedStrokeInstanceIds: erasedInstanceIds);
            }

            default:
                throw new AssistantException($"Unsupported eraser gesture '{cmd.Gesture}'.");
        }
    }

    private InkExecutionOutcome HandleSelectionLocked(InkCommandRequest cmd, DisplayInkState state)
    {
        switch (cmd.Gesture)
        {
            case InkGestureKind.Down:
            {
                if (state.ActiveTool is not null)
                    throw new AssistantException("Lift active selection/tool first.");
                if (cmd.Points.Count == 0)
                    throw new AssistantException("Supply at least one selection point.");
                if (!cmd.Points[0].IsAbsolute)
                    throw new AssistantException("Selection must start with an absolute point.");
                var resolved = ResolvePointsLocked(cmd.Points, startingFrom: null);
                var first = resolved[0];
                var last = resolved[^1];
                state.ActiveTool = InkToolKind.Selection;
                state.SelectionStartPoint = first;
                state.SelectionRect = RectFrom(first, last);
                state.Cursor = new InkPlatterCursorState(last.X, last.Y, InkToolKind.Selection);
                return new InkExecutionOutcome($"Selection started at ({(int)first.X},{(int)first.Y}).");
            }

            case InkGestureKind.Move:
            {
                if (state.ActiveTool != InkToolKind.Selection || state.SelectionStartPoint is not { } start)
                    throw CreateInactiveInkToolError(cmd.Tool, state.ActiveTool);
                if (cmd.Points.Count == 0)
                    throw new AssistantException("Supply at least one selection point.");
                var resolved = ResolvePointsLocked(cmd.Points, startingFrom: (state.Cursor.X, state.Cursor.Y));
                var last = resolved[^1];
                state.SelectionRect = RectFrom(start, last);
                state.Cursor = new InkPlatterCursorState(last.X, last.Y, InkToolKind.Selection);
                return new InkExecutionOutcome("Selection resized.");
            }

            case InkGestureKind.Up:
            {
                if (state.ActiveTool != InkToolKind.Selection || state.SelectionStartPoint is not { } start)
                    throw CreateInactiveInkToolError(cmd.Tool, state.ActiveTool);
                (double X, double Y) end;
                if (cmd.Points.Count > 0)
                {
                    var resolved = ResolvePointsLocked(cmd.Points, startingFrom: (state.Cursor.X, state.Cursor.Y));
                    end = resolved[^1];
                }
                else
                {
                    end = (state.Cursor.X, state.Cursor.Y);
                }

                var rect = RectFrom(start, end);
                state.SelectionRect = rect;
                state.SelectedStrokeIds = new HashSet<string>(
                    state.Strokes.Where(s => RectsIntersect(s.BoundingRect, rect)).Select(static s => s.Id),
                    StringComparer.OrdinalIgnoreCase);
                state.ActiveTool = null;
                state.SelectionStartPoint = null;
                state.Cursor = new InkPlatterCursorState(end.X, end.Y, null);
                return new InkExecutionOutcome($"Selected {state.SelectedStrokeIds.Count} stroke(s).");
            }

            default:
                throw new AssistantException($"Unsupported selection gesture '{cmd.Gesture}'.");
        }
    }

    private List<(double X, double Y)> ResolvePointsLocked(
        IReadOnlyList<InkPoint> points,
        (double X, double Y)? startingFrom)
    {
        var resolved = new List<(double X, double Y)>(points.Count);
        (double X, double Y)? currentBase = startingFrom;
        foreach (var pt in points)
        {
            var resolvedPt = ResolvePointLocked(pt, currentBase);
            resolved.Add(resolvedPt);
            currentBase = resolvedPt;
        }
        return resolved;
    }

    private (double X, double Y) ResolvePointLocked(InkPoint pt, (double X, double Y)? basePt)
    {
        if (pt.IsAbsolute)
            return ValidatePointLocked(pt.X, pt.Y);

        if (basePt is not { } anchor)
            throw new AssistantException("Relative ink coordinate requires an absolute starting point.");

        if (!double.IsFinite(pt.X) || !double.IsFinite(pt.Y))
            throw new AssistantException("Absolute coordinates are out of picture bounds.");

        double rx = pt.RelativeX ? anchor.X + pt.X : pt.X;
        double ry = pt.RelativeY ? anchor.Y + pt.Y : pt.Y;
        return ValidatePointLocked(rx, ry);
    }

    private (double X, double Y) ValidatePointLocked(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) ||
            x < 0.0 || y < 0.0 || x > _pictureWidth || y > _pictureHeight)
        {
            throw new AssistantException($"Absolute coordinates ({x:0.#},{y:0.#}) are out of picture bounds ({_pictureWidth:0.#}x{_pictureHeight:0.#}).");
        }
        return (x, y);
    }

    private static (List<string> Ids, List<DrawnShapeSemanticKey> Keys, List<Guid> InstanceIds) EraseNearPoints(
        IReadOnlyList<(double X, double Y)> eraserPoints,
        double radius,
        List<InkStrokeRecord> strokes,
        nint displayHandle,
        string? canvasId,
        int? ownerPid,
        Func<InkStrokeRecord, (double DxPic, double DyPic)>? strokeOffsetProvider = null)
    {
        var removedIds = new List<string>();
        var removedKeys = new List<DrawnShapeSemanticKey>();
        var removedInstanceIds = new List<Guid>();
        if (eraserPoints.Count == 0)
            return (removedIds, removedKeys, removedInstanceIds);
        var eraserPoly = eraserPoints.Select(static p => new OverlayPoint(p.X, p.Y)).ToArray();
        double radiusSq = radius * radius;
        for (int i = strokes.Count - 1; i >= 0; i--)
        {
            var stroke = strokes[i];
            if (!string.Equals(stroke.CanvasId, canvasId, StringComparison.OrdinalIgnoreCase))
                continue;
            // Strict nullable PID isolation on desktop: App A/B and unowned (null) strokes never erase each other.
            if (string.IsNullOrWhiteSpace(stroke.CanvasId) && stroke.OwnerPid != ownerPid)
                continue;
            if (stroke.Points.Count == 0)
                continue;
            var (dxPic, dyPic) = stroke.TrackFace && string.IsNullOrWhiteSpace(stroke.CanvasId) && strokeOffsetProvider is not null
                ? strokeOffsetProvider(stroke)
                : (0.0, 0.0);
            if (!double.IsFinite(dxPic)) dxPic = 0.0;
            if (!double.IsFinite(dyPic)) dyPic = 0.0;
            var strokePoly = dxPic == 0.0 && dyPic == 0.0
                ? stroke.Points.Select(static p => new OverlayPoint(p.X, p.Y)).ToArray()
                : stroke.Points.Select(p => new OverlayPoint(p.X + dxPic, p.Y + dyPic)).ToArray();
            if (InkCloseHitTester.PolylineDistanceSquared(eraserPoly, strokePoly) <= radiusSq)
            {
                removedIds.Add(stroke.Id);
                removedInstanceIds.Add(stroke.InstanceId);
                nint? disp = string.IsNullOrWhiteSpace(stroke.CanvasId) && displayHandle != 0 ? displayHandle : null;
                removedKeys.Add(DrawnShapeSemanticKey.Create(stroke.Id, stroke.CanvasId, disp, stroke.OwnerPid));
                strokes.RemoveAt(i);
            }
        }
        return (removedIds, removedKeys, removedInstanceIds);
    }

    private static OverlayRect RectFrom((double X, double Y) a, (double X, double Y) b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));

    private static bool RectsIntersect(OverlayRect a, OverlayRect b)
    {
        var sa = a.Standardized();
        var sb = b.Standardized();
        return sa.Left <= sb.Right && sa.Right >= sb.Left &&
               sa.Top <= sb.Bottom && sa.Bottom >= sb.Top;
    }

    private static string ResolveStrokeId(string? explicitId) =>
        string.IsNullOrWhiteSpace(explicitId) ? $"ink_{Guid.NewGuid().ToString("N")[..8]}" : explicitId.Trim();

    private static double DefaultPenWidth(InkToolKind tool) => tool switch
    {
        InkToolKind.Pen2 => 5.0,
        InkToolKind.Pen3 => 7.0,
        InkToolKind.Pen4 => 10.0,
        InkToolKind.Pen5 => 14.0,
        InkToolKind.Pen6 => 18.0,
        InkToolKind.Pen7 => 22.0,
        _ => 4.0
    };

    public static bool TryParsePenTool(string? kind, out InkToolKind tool)
    {
        tool = InkToolKind.Pen;
        if (string.IsNullOrWhiteSpace(kind))
            return false;
        switch (kind.Trim().ToLowerInvariant())
        {
            case "pen": tool = InkToolKind.Pen; return true;
            case "pen2": tool = InkToolKind.Pen2; return true;
            case "pen3": tool = InkToolKind.Pen3; return true;
            case "pen4": tool = InkToolKind.Pen4; return true;
            case "pen5": tool = InkToolKind.Pen5; return true;
            case "pen6": tool = InkToolKind.Pen6; return true;
            case "pen7": tool = InkToolKind.Pen7; return true;
            default: return false;
        }
    }

    public static string ToolName(InkToolKind tool) => tool switch
    {
        InkToolKind.Pen => "pen",
        InkToolKind.Pen2 => "pen2",
        InkToolKind.Pen3 => "pen3",
        InkToolKind.Pen4 => "pen4",
        InkToolKind.Pen5 => "pen5",
        InkToolKind.Pen6 => "pen6",
        InkToolKind.Pen7 => "pen7",
        InkToolKind.Eraser => "eraser",
        InkToolKind.Bg => "bg",
        InkToolKind.Selection => "selection",
        _ => "pen"
    };

    private DisplayInkState GetStateLocked()
    {
        if (!_statesByDisplay.TryGetValue(_activeDisplayHandle, out var st))
        {
            st = new DisplayInkState();
            _statesByDisplay[_activeDisplayHandle] = st;
        }
        return st;
    }
}
