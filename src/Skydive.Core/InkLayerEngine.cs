namespace Skydive.Core;

public sealed record InkStrokeRecord(
    string Id,
    InkToolKind Tool,
    IReadOnlyList<(double X, double Y)> Points,
    string? Color,
    double LineWidth,
    string? Group = null,
    string? CanvasId = null,
    double? Speed = null)
{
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
    string? CanvasId = null);

public sealed record InkExecutionOutcome(
    string Summary,
    InkStrokeRecord? CommittedStroke = null,
    InkStrokeRecord? ActiveStroke = null,
    IReadOnlyList<string>? ErasedStrokeIds = null,
    bool BackgroundStateChanged = false,
    bool BackgroundEnabled = false,
    bool BackgroundExplicitlyOff = false,
    string? BackgroundColor = null);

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
        public (double X, double Y)? BgPositionedPoint;
        public (double X, double Y)? SelectionStartPoint;
        public OverlayRect? SelectionRect;
        public HashSet<string> SelectedStrokeIds = new(StringComparer.OrdinalIgnoreCase);
        public InkPlatterCursorState Cursor = new(0, 0, null);
        public bool BgOn;
        public bool BgExplicitlyOff;
        public string? BgColor;
        public List<InkStrokeRecord> Strokes = [];
    }

    private readonly object _gate = new();
    private readonly Dictionary<nint, DisplayInkState> _statesByDisplay = [];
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
            _statesByDisplay.Remove(displayHandle ?? _activeDisplayHandle);
        }
    }

    public void ResetAll()
    {
        lock (_gate)
            _statesByDisplay.Clear();
    }

    public bool RemoveStrokesById(IReadOnlySet<string> ids)
    {
        if (ids is null || ids.Count == 0)
            return false;
        lock (_gate)
        {
            bool any = false;
            foreach (var st in _statesByDisplay.Values)
            {
                if (st.Strokes.RemoveAll(s => ids.Contains(s.Id)) > 0)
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
                state.ActiveStroke = new InkStrokeRecord(id, InkToolKind.Bg, points.ToArray(), cmd.Color, width, cmd.Group, cmd.CanvasId, cmd.Speed);
                state.BgPositionedPoint = last;
                state.Cursor = new InkPlatterCursorState(last.X, last.Y, InkToolKind.Bg);
                return new InkExecutionOutcome(
                    Summary: $"Ink bg down at ({(int)first.X},{(int)first.Y}).",
                    ActiveStroke: state.ActiveStroke);
            }

            case InkGestureKind.Up:
            {
                if (cmd.Points.Count > 0)
                    throw new AssistantException("ink bg up takes no arguments.");
                InkStrokeRecord? committed = null;
                if (state.ActiveTool == InkToolKind.Bg && state.ActiveStroke is not null)
                {
                    committed = state.ActiveStroke with { Points = state.ActiveStrokePoints.ToArray() };
                    state.Strokes.Add(committed);
                    state.ActiveStroke = null;
                    state.ActiveStrokePoints = [];
                    state.ActiveTool = null;
                }
                state.Cursor = state.Cursor with { ActiveTool = null };
                return new InkExecutionOutcome("Ink bg lifted.", CommittedStroke: committed);
            }

            default:
                throw new AssistantException($"Unsupported ink bg gesture '{cmd.Gesture}'.");
        }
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
                var stroke = new InkStrokeRecord(id, cmd.Tool, resolved, cmd.Color, width, cmd.Group, cmd.CanvasId, cmd.Speed);
                state.Strokes.Add(stroke);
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
                state.ActiveStroke = new InkStrokeRecord(id, cmd.Tool, resolved.ToArray(), cmd.Color, width, cmd.Group, cmd.CanvasId, cmd.Speed);
                state.Cursor = new InkPlatterCursorState(last.X, last.Y, cmd.Tool);
                string countSuffix = resolved.Count > 1 ? $" ({resolved.Count} pts)" : string.Empty;
                return new InkExecutionOutcome(
                    Summary: $"Ink {ToolName(cmd.Tool)} down at ({(int)first.X},{(int)first.Y}){countSuffix}.",
                    ActiveStroke: state.ActiveStroke);
            }

            case InkGestureKind.Move:
            {
                if (state.ActiveTool != cmd.Tool || state.ActiveStroke is null)
                    throw new AssistantException("Supply at least one drawing point while pen is down.");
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
                    throw new AssistantException("Invalid ink up syntax: pen is not down.");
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
                state.Strokes.Add(committed);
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
                var erasedIds = EraseNearPoints(resolved, radius, state.Strokes);
                var last = resolved[^1];
                state.Cursor = new InkPlatterCursorState(last.X, last.Y, null);
                return new InkExecutionOutcome($"Eraser removed {erasedIds.Count} stroke(s).", ErasedStrokeIds: erasedIds);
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
                var erasedIds = EraseNearPoints(resolved, radius, state.Strokes);
                state.ActiveTool = InkToolKind.Eraser;
                state.Cursor = new InkPlatterCursorState(last.X, last.Y, InkToolKind.Eraser);
                return new InkExecutionOutcome(
                    $"Eraser down at ({(int)first.X},{(int)first.Y}), removed {erasedIds.Count} stroke(s).",
                    ErasedStrokeIds: erasedIds);
            }

            case InkGestureKind.Move:
            {
                if (state.ActiveTool != InkToolKind.Eraser)
                    throw new AssistantException("Eraser is not down.");
                if (cmd.Points.Count == 0)
                    throw new AssistantException("Supply at least one eraser point.");
                var resolved = ResolvePointsLocked(cmd.Points, startingFrom: (state.Cursor.X, state.Cursor.Y));
                var last = resolved[^1];
                var erasedIds = EraseNearPoints(resolved, radius, state.Strokes);
                state.Cursor = new InkPlatterCursorState(last.X, last.Y, InkToolKind.Eraser);
                return new InkExecutionOutcome(
                    $"Eraser moved to ({(int)last.X},{(int)last.Y}), removed {erasedIds.Count} stroke(s).",
                    ErasedStrokeIds: erasedIds);
            }

            case InkGestureKind.Up:
            {
                if (state.ActiveTool != InkToolKind.Eraser)
                    throw new AssistantException("Invalid ink up syntax: eraser is not down.");
                List<string> erasedIds = [];
                if (cmd.Points.Count > 0)
                {
                    var resolved = ResolvePointsLocked(cmd.Points, startingFrom: (state.Cursor.X, state.Cursor.Y));
                    erasedIds = EraseNearPoints(resolved, radius, state.Strokes);
                    var last = resolved[^1];
                    state.Cursor = new InkPlatterCursorState(last.X, last.Y, null);
                }
                else
                {
                    state.Cursor = state.Cursor with { ActiveTool = null };
                }
                state.ActiveTool = null;
                return new InkExecutionOutcome($"Eraser lifted, removed {erasedIds.Count} stroke(s).", ErasedStrokeIds: erasedIds);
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
                    throw new AssistantException("Selection is not active.");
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
                    throw new AssistantException("Invalid ink up syntax: selection is not active.");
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

    private static List<string> EraseNearPoints(
        IReadOnlyList<(double X, double Y)> eraserPoints,
        double radius,
        List<InkStrokeRecord> strokes)
    {
        var removedIds = new List<string>();
        double radiusSq = radius * radius;
        for (int i = strokes.Count - 1; i >= 0; i--)
        {
            var stroke = strokes[i];
            bool hit = false;
            foreach (var ep in eraserPoints)
            {
                if (IsPointNearStroke(ep, stroke.Points, radiusSq))
                {
                    hit = true;
                    break;
                }
            }
            if (hit)
            {
                removedIds.Add(stroke.Id);
                strokes.RemoveAt(i);
            }
        }
        return removedIds;
    }

    private static bool IsPointNearStroke((double X, double Y) pt, IReadOnlyList<(double X, double Y)> strokePoints, double radiusSq)
    {
        if (strokePoints.Count == 0)
            return false;
        if (strokePoints.Count == 1)
        {
            double dx = pt.X - strokePoints[0].X;
            double dy = pt.Y - strokePoints[0].Y;
            return dx * dx + dy * dy <= radiusSq;
        }
        for (int i = 0; i < strokePoints.Count - 1; i++)
        {
            if (DistanceSquaredToSegment(pt, strokePoints[i], strokePoints[i + 1]) <= radiusSq)
                return true;
        }
        return false;
    }

    private static double DistanceSquaredToSegment((double X, double Y) p, (double X, double Y) a, (double X, double Y) b)
    {
        double vx = b.X - a.X;
        double vy = b.Y - a.Y;
        double lenSq = vx * vx + vy * vy;
        if (lenSq <= 1e-9)
        {
            double dx = p.X - a.X;
            double dy = p.Y - a.Y;
            return dx * dx + dy * dy;
        }
        double t = Math.Clamp(((p.X - a.X) * vx + (p.Y - a.Y) * vy) / lenSq, 0.0, 1.0);
        double projX = a.X + t * vx;
        double projY = a.Y + t * vy;
        double rx = p.X - projX;
        double ry = p.Y - projY;
        return rx * rx + ry * ry;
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
