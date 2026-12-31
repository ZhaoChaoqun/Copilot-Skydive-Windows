using System.Text.Json;

namespace Skydive.Core;

public sealed record CapturedFrame(
    long FrameId,
    DateTimeOffset CapturedAtUtc,
    byte[] Jpeg,
    int ImageWidth,
    int ImageHeight,
    PixelRect DesktopBounds,
    nint MonitorHandle,
    nint WindowHandle,
    string ActiveApp,
    string ActiveWindowTitle,
    bool IsZoomed = false,
    PixelRect? ZoomRegionInFullImage = null,
    int FullImageWidth = 0,
    int FullImageHeight = 0,
    byte[]? LumaThumbnail = null,
    byte[]? BackdropJpeg = null,
    PixelRect? WindowBounds = null,
    double? CapturedAtMonotonic = null,
    string? PixelHash = null,
    double DpiScale = 1.0)
{
    public int EffectiveFullWidth => FullImageWidth > 0 ? FullImageWidth : ImageWidth;
    public int EffectiveFullHeight => FullImageHeight > 0 ? FullImageHeight : ImageHeight;

    /// <summary>
    /// Returns the uncomposed primary display JPEG for dark/light backdrop contrast sampling
    /// (Issue #27 / PR #32: preserves the primary backdrop across multi-display composition).
    /// </summary>
    public byte[] EffectiveBackdropJpeg => BackdropJpeg is { Length: > 0 } ? BackdropJpeg : Jpeg;

    public ScreenshotMap ToScreenshotMap() =>
        new(ImageWidth, ImageHeight, DesktopBounds.Left, DesktopBounds.Top, DesktopBounds.Width, DesktopBounds.Height);
}

public sealed record FrameAttachment(byte[] Jpeg, int Width, int Height, string Caption);

/// <summary>A transient sample miss, distinct from capture denial or loss of authorization.</summary>
public sealed class HandoffCaptureUnavailableException(string message) : Exception(message);

public sealed record WindowDescriptor(
    nint Handle,
    int ProcessId,
    string App,
    string Title,
    PixelRect Bounds,
    bool IsMinimized,
    bool IsForeground);

public sealed record ArchivedFrameInfo(
    int Seq,
    DateTimeOffset Timestamp,
    string TimeString,
    int ElapsedSeconds,
    string App,
    string WindowTitle,
    string Action,
    string Hint,
    string FilePath)
{
    public string CatalogLine =>
        string.IsNullOrWhiteSpace(Hint)
            ? $"#{Seq} | {TimeString} | {App} | {(string.IsNullOrWhiteSpace(WindowTitle) ? "-" : WindowTitle)} | {Action}"
            : $"#{Seq} | {TimeString} | {App} | {(string.IsNullOrWhiteSpace(WindowTitle) ? "-" : WindowTitle)} | {Action} | {Hint}";
}

// Strongly typed Skydive-Wire v1 command payloads aligned with macOS HEAD (a09e158 + 1e46cd8 + cd380d0).
public abstract record WireAction;

internal static class WireId
{
    public static bool IsValid(string? value) =>
        value is { Length: > 0 and <= 64 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    public static string Normalize(string value) => IsValid(value)
        ? value.ToLowerInvariant()
        : throw new AssistantException("Expected an ID of 1..64 ASCII letters, digits, underscores or hyphens.");
}

public sealed record MoveAction(double X, double Y, bool RelativeX, bool RelativeY, bool Normalized, double? Speed = null) : WireAction;
public sealed record ClickAction(string Button = "left") : WireAction;
public sealed record HoldAction(string Target, double? X = null, double? Y = null, bool RelativeX = false, bool RelativeY = false) : WireAction;
public sealed record ReleaseAction() : WireAction;
public sealed record TextAction(string Literal) : WireAction
{
    public bool IsStructured { get; internal init; }
}
public sealed record PressKeysAction(string Key, int Repeat = 1) : WireAction;
public sealed record HotkeyAction(string Chord) : WireAction;
public sealed record ScrollAction(int Dy, int Dx = 0, double? AtX = null, double? AtY = null) : WireAction;
public sealed record OpenAppAction(string AppName) : WireAction;
public sealed record OpenUrlAction(string Url) : WireAction;
public sealed record ListWindowsAction() : WireAction;
public sealed record FocusWindowAction(string AppName, string? TitleFilter = null, int? Index = null) : WireAction;
public sealed record SeeScreenAction(bool HighDetail = false) : WireAction;
public sealed record ZoomAction(double X1, double Y1, double X2, double Y2) : WireAction;
public sealed record RecallScreenAction(
    string Mode,
    string? Filter = null,
    IReadOnlyList<int>? FrameNumbers = null,
    int? LastSeconds = null,
    string? StartTime = null,
    string? EndTime = null) : WireAction;
public sealed record SleepAction(int Milliseconds, bool Hard = false) : WireAction;
public sealed record ConfirmAction(int Milliseconds, double X, double Y) : WireAction;
public sealed record CancelReviewAction : WireAction;
public sealed record ReadClipboardAction() : WireAction;
public sealed record WriteClipboardAction(string Text) : WireAction;
public sealed record ReadMemoryAction(string? FileName = null) : WireAction;
public sealed record PatchMemoryAction(string FileName, string Content, string Mode = "append") : WireAction;
public sealed record ApplyPatchAction(string PatchText) : WireAction;

public sealed record SayAction(
    string Text,
    double? AtX = null,
    double? AtY = null,
    string? Color = null,
    double? Size = null,
    bool Bold = false,
    string? Background = null) : WireAction;
public sealed record DoneAction(bool IsHangup = false) : WireAction;

public sealed record ShowCardAction(string Title, string Body, string? Badge = null, string? Id = null) : WireAction;
public sealed record ClearCardsAction() : WireAction;
public sealed record HighlightAction(double X1, double Y1, double X2, double Y2, string? Label = null, string? Color = null, string? Id = null) : WireAction;
public sealed record ClearHighlightsAction() : WireAction;
public sealed record DisplayInfo(
    nint Handle,
    string Name,
    PixelRect Bounds,
    bool IsPrimary,
    double DpiScale = 1.0);

public sealed record LabelAction(
    double X,
    double Y,
    string Text,
    string? Color = null,
    string? Style = null,
    double? Size = null,
    bool Emphasized = false,
    string? Background = null,
    string? Id = null,
    string? CanvasId = null,
    bool HasExplicitPixelSize = false,
    bool IsInkText = false,
    bool BackgroundEnabled = true,
    bool ExplicitBackground = false,
    bool TrackFace = false) : WireAction;
public enum InkToolKind
{
    Pen,
    Pen2,
    Pen3,
    Pen4,
    Pen5,
    Pen6,
    Pen7,
    Eraser,
    Bg,
    Selection
}

public enum InkGestureKind
{
    Stroke,
    Down,
    Move,
    Up,
    On,
    Off
}

public readonly record struct InkPoint(double X, double Y, bool RelativeX = false, bool RelativeY = false)
{
    public bool IsAbsolute => !RelativeX && !RelativeY;
}

public sealed record InkBackgroundAction(
    bool Enabled,
    string? Color = null,
    InkGestureKind Gesture = InkGestureKind.On,
    IReadOnlyList<InkPoint>? InkPoints = null,
    double? Size = null,
    double? Speed = null) : WireAction;
public sealed record ClearLabelsAction() : WireAction;
public sealed record DrawShapeAction(
    string Kind,
    IReadOnlyList<(double X, double Y)> Points,
    double? Radius = null,
    double? StartAngle = null,
    double? EndAngle = null,
    string? Color = null,
    string? Fill = null,
    double StrokeWidth = 3.0,
    string? Id = null,
    string? Group = null,
    string? CanvasId = null,
    double? Speed = null,
    InkGestureKind Gesture = InkGestureKind.Stroke,
    IReadOnlyList<InkPoint>? InkPoints = null,
    bool TrackFace = false) : WireAction;
public sealed record EraserAction(
    IReadOnlyList<(double X, double Y)> Points,
    double Width = 18.0,
    string? TargetIdOrGroup = null,
    string? CanvasId = null,
    InkGestureKind Gesture = InkGestureKind.Stroke,
    IReadOnlyList<InkPoint>? InkPoints = null) : WireAction;
public sealed record InkSelectionAction(
    InkGestureKind Gesture,
    IReadOnlyList<InkPoint> Points) : WireAction;
public sealed record PlatterAction(
    double X1,
    double Y1,
    double X2,
    double Y2,
    string? Tint = null,
    double CornerRadius = 16.0,
    string? Id = null,
    string? CanvasId = null) : WireAction;
public sealed record CanvasAction(
    string Operation,
    string? Id = null,
    string? Title = null,
    double? X = null,
    double? Y = null,
    double? Width = null,
    double? Height = null,
    bool ExplicitId = false) : WireAction;
public sealed record MoveShapesAction(double Dx, double Dy, string? Group = null) : WireAction;
public sealed record ScaleShapesAction(double Factor, double? Dx = null, double? Dy = null, string? Group = null) : WireAction;
public sealed record CopyShapesAction(string? Group = null) : WireAction;
public sealed record PasteShapesAction(double? X = null, double? Y = null) : WireAction;
public sealed record UndoShapeAction() : WireAction;
public sealed record ClearOverlayAction(string Scope = "all", bool ActiveDesktopOnly = false) : WireAction
{
    public string? TargetId { get; private init; }
    public string? CanvasId { get; private init; }

    public static ClearOverlayAction ById(string id, string? canvasId = null) => new("id")
    {
        TargetId = WireId.Normalize(id),
        CanvasId = canvasId is null ? null : WireId.Normalize(canvasId)
    };
}
public sealed record StyleAnswerAction(string? Color = null, double? Size = null, double? Scale = null, bool? Bold = null, bool Reset = false) : WireAction;

public enum CursorSpeedPreset
{
    Fast,
    Balanced,
    Deliberate
}

public sealed record InspectAction() : WireAction;
public sealed record TaskActivateAction(string TaskId) : WireAction;
public sealed record TaskDismissAction(string TaskId) : WireAction;
public sealed record TaskFinishAction(string? TaskId = null) : WireAction;
public sealed record ProseNarrationAction(string Text) : WireAction;
public sealed record InvalidCommandAction(string ErrorMessage, string UsageHint, bool RejectsText = false) : WireAction;

public sealed record ProseNarrationEvent(
    string Text,
    bool IsStreaming,
    bool HasFormalVisualAnswer,
    bool IsTurnContinuing,
    CapturedFrame? BackdropFrame);

public sealed record ModelTokenUsage(
    int InputTokens,
    int CachedTokens,
    int OutputTokens,
    int ReasoningTokens);

public sealed record WireCommand(int LineIndex, string RawLine, string ToolName, WireAction Action);

public sealed record WireLineResult(string RawLine, string ToolName, bool Ok, string SummaryJson);

public sealed record ToolExecutionResult(
    bool Ok,
    string Code,
    string SummaryJson,
    bool VisualChange = false,
    bool MutatesDesktop = false,
    DesktopPixel? LandedPixel = null,
    (double X, double Y)? LandedImagePoint = null,
    CapturedFrame? ExplicitFrame = null,
    IReadOnlyList<FrameAttachment>? RecalledFrames = null)
{
    /// <summary>Verified destination of an explicit click or window activation, not a later foreground sample.</summary>
    public LiveFocusIdentity? KeyboardTarget { get; init; }
    /// <summary>Exact Win32 input events accepted by the OS during this command (macOS PR #189).</summary>
    public int PostedEvents { get; init; }
    /// <summary>Exact UTF-16 code units delivered by this command (macOS PR #189).</summary>
    public int DeliveredUtf16Units { get; init; }

    public static ToolExecutionResult Success(
        string summaryObjectOrJson,
        bool visualChange = false,
        bool mutatesDesktop = false,
        DesktopPixel? landedPixel = null,
        (double X, double Y)? landedImagePoint = null,
        CapturedFrame? explicitFrame = null,
        IReadOnlyList<FrameAttachment>? recalledFrames = null) =>
        new(true, "ok", summaryObjectOrJson, visualChange, mutatesDesktop, landedPixel, landedImagePoint, explicitFrame, recalledFrames);

    public static ToolExecutionResult Failure(string code, string message) =>
        new(false, code, JsonSerializer.Serialize(new { ok = false, code, error = message }));
}

public sealed record ModelTurnRequest(
    string Instructions,
    string UserText,
    IReadOnlyList<FrameAttachment> Images,
    bool IsContinuation = false,
    string? ReasoningEffort = null,
    Func<string?>? EphemeralUserContextProvider = null);

public sealed record ModelTurnOutcome(
    string FullText,
    string? ResponseId,
    string Status,
    bool CompletedCleanly,
    ModelTokenUsage? Usage = null,
    ulong? ResponseGeneration = null,
    ResponseTerminalMetadata? TerminalMetadata = null)
{
    public bool IsIncomplete => string.Equals(Status, "incomplete", StringComparison.OrdinalIgnoreCase);
    public bool IsHardSafetyOrZeroUsageStop => TerminalMetadata?.IsHardSafetyOrZeroUsageStop == true;
}

/// <summary>
/// Validated partial `ink text1` (or direct `text1`) preview available as soon as the header colon `:` arrives,
/// allowing the ~265ms pill entrance animation and glyphs to stream before `\n` (aligned with macOS PR #50).
/// </summary>
public sealed record PartialInkText1Preview(
    string? Color,
    double? Size,
    double X,
    double Y,
    string Text,
    bool Emphasized = false,
    string? Background = null,
    string? Id = null,
    string? CanvasId = null,
    bool TrackFace = false);

public enum PartialLinePreviewKind
{
    None,
    InkText1,
    Prose
}

public readonly record struct PartialLinePreview(
    PartialLinePreviewKind Kind,
    PartialInkText1Preview? InkText1 = null,
    string? ProseText = null)
{
    public static PartialLinePreview None => new(PartialLinePreviewKind.None);
    public static PartialLinePreview FromInkText1(PartialInkText1Preview preview) =>
        new(PartialLinePreviewKind.InkText1, InkText1: preview);
    public static PartialLinePreview FromProse(string prose) =>
        new(PartialLinePreviewKind.Prose, ProseText: prose);
}

/// <summary>
/// Buffered SSE snapshot handed off atomically when an isolated speculative response passes the Final
/// Verification Gate and promotes into the active formal turn (aligned 1:1 with macOS PR #53).
/// </summary>
public sealed record SpeculativePromotionSnapshot(
    Guid Id,
    bool ReceivedResponseCreated,
    IReadOnlyList<string> BufferedDeltas,
    string? FullAssistantTextIfNoDeltas,
    bool IsCompleted,
    bool IsIncomplete = false,
    string? ResponseId = null,
    ModelTokenUsage? Usage = null,
    ulong? ResponseGeneration = null,
    ResponseTerminalMetadata? TerminalMetadata = null)
{
    public int BufferedCharCount
    {
        get
        {
            int deltaChars = 0;
            foreach (string d in BufferedDeltas)
                deltaChars += d.Length;
            if (deltaChars > 0)
                return deltaChars;
            return FullAssistantTextIfNoDeltas?.Length ?? 0;
        }
    }
}

/// <summary>Result of attempting to promote an isolated speculative response into the formal turn (PR #53).</summary>
/// <summary>
/// Cross-thread atomic lifecycle state shared between <see cref="AgentSession"/> and <see cref="IAgentModelClient"/>
/// for a single speculative attempt (<c>Pending -> Dispatched | Cancelled</c>, macOS PR #111).
/// Guarantees that cancellations racing with HTTP dispatch accurately report <c>request_dispatched</c> without
/// maintaining a separate dispatch-tracking dictionary.
/// </summary>
public sealed class SpeculativeAttemptState
{
    private const int StatePending = 0;
    private const int StateDispatched = 1;
    private const int StateCancelled = 2;
    private const int StateCancelledAfterDispatch = 3;

    private int _state = StatePending;

    // Live speech can change while the transport awaits authentication.
    internal Func<bool>? DispatchGuard { get; init; }
    internal string TriggerSource => DispatchGuard is null ? "speech_stopped" : "cloud_decision";

    public bool IsCancelled
    {
        get
        {
            int s = Volatile.Read(ref _state);
            return s is StateCancelled or StateCancelledAfterDispatch;
        }
    }

    public bool WasDispatched
    {
        get
        {
            int s = Volatile.Read(ref _state);
            return s is StateDispatched or StateCancelledAfterDispatch;
        }
    }

    /// <summary>
    /// Atomically transitions <c>Pending -> Dispatched</c> right before network dispatch.
    /// Returns <c>false</c> if already cancelled so the transport aborts without sending a request.
    /// </summary>
    public bool TryMarkDispatched()
    {
        if (Volatile.Read(ref _state) != StatePending)
            return false;
        if (DispatchGuard?.Invoke() == false)
        {
            CancelAndQueryDispatched();
            return false;
        }
        return Interlocked.CompareExchange(ref _state, StateDispatched, StatePending) == StatePending;
    }

    /// <summary>
    /// Atomically cancels the attempt and returns <c>true</c> iff the underlying HTTP request was already dispatched.
    /// </summary>
    public bool CancelAndQueryDispatched()
    {
        while (true)
        {
            int current = Volatile.Read(ref _state);
            if (current == StateCancelled)
                return false;
            if (current == StateCancelledAfterDispatch)
                return true;
            if (current == StatePending)
            {
                if (Interlocked.CompareExchange(ref _state, StateCancelled, StatePending) == StatePending)
                    return false;
                continue;
            }
            if (current == StateDispatched)
            {
                if (Interlocked.CompareExchange(ref _state, StateCancelledAfterDispatch, StateDispatched) == StateDispatched)
                    return true;
            }
        }
    }
}

public sealed record SpeculativePromotionResult(
    bool Promoted,
    SpeculativePromotionSnapshot? Snapshot,
    string? FailureReason,
    ResponseTerminalMetadata? TerminalMetadata = null)
{
    public static SpeculativePromotionResult Success(SpeculativePromotionSnapshot snapshot) =>
        new(true, snapshot, null, snapshot.TerminalMetadata);

    public static SpeculativePromotionResult Failed(string reason, ResponseTerminalMetadata? terminalMetadata = null) =>
        new(false, null, reason, terminalMetadata);
}

public enum ModelStreamEventKind
{
    ResponseCreated,
    AssistantTextDelta,
    AssistantTextDone,
    ResponseDone,
    ResponseIncomplete,
    Error
}

public sealed record ModelStreamEvent(
    ModelStreamEventKind Kind,
    string? Text = null,
    ulong? ResponseGeneration = null,
    string? ErrorMessage = null);

public enum AgentSessionState
{
    Idle,
    Listening,
    Thinking,
    Executing,
    Observing,
    Interrupted,
    Error
}

public sealed record AgentHudSnapshot(
    AgentSessionState State,
    string StatusText,
    string LiveSayText,
    string LiveTranscript,
    int TurnId,
    int StepCount,
    IReadOnlyList<string> HeldInputs,
    bool VoiceActive,
    bool DesktopControlEnabled,
    bool ScreenAccessEnabled,
    long SnapshotSequence = 0);

public readonly record struct KeyboardControlIdentity(nint Handle, int ProcessId, uint ThreadId);

public readonly record struct LiveFocusIdentity(
    int ProcessId,
    nint WindowHandle,
    nint DisplayHandle,
    bool IsSelf = false)
{
    public KeyboardControlIdentity? KeyboardControl { get; init; }
    public bool IsValid => !IsSelf && ProcessId > 0 && WindowHandle != nint.Zero;

    public bool Matches(LiveFocusIdentity other) =>
        ProcessId == other.ProcessId &&
        WindowHandle == other.WindowHandle &&
        DisplayHandle == other.DisplayHandle;

    public bool MatchesKeyboard(LiveFocusIdentity other) =>
        Matches(other) && KeyboardControl == other.KeyboardControl;

    public bool AllowsFieldNavigationTo(LiveFocusIdentity other) =>
        IsValid && other.IsValid && Matches(other) && KeyboardControl?.ProcessId == other.KeyboardControl?.ProcessId;
}

public interface IDesktopEnvironment
{
    IActionReviewHost? ReviewHost => null;
    string ActiveAppName { get; }
    string ActiveWindowTitle { get; }
    int ActiveExternalProcessId => 0;
    /// <summary>Live frontmost external window handle (HWND) for same-app window-switch detection (PR #53).</summary>
    nint ActiveExternalWindowHandle => 0;
    /// <summary>Live active display monitor handle (HMONITOR) for display-switch verification (PR #53).</summary>
    nint ActiveDisplayHandle => TargetMonitorHandle ?? 0;
    /// <summary>Monotonic OS foreground-focus change generation for A->B->A drift detection (macOS PR #173).</summary>
    long FocusGeneration => 0;
    /// <summary>True when a multi-display transition/peek is currently in progress so speculative launches skip safely (PR #53).</summary>
    bool IsInUnstableDisplayTransition => false;
    /// <summary>Monotonic OS display settings/topology change revision so same-handle resolution changes invalidate speculative promotion.</summary>
    long DisplayTopologyRevision => 0;
    bool IsForegroundSelf => false;
    /// <summary>
    /// Atomically captures the live frontmost <c>(pid, hwnd, displayHandle)</c> focus snapshot for commit-barrier
    /// focus-drift revalidation (PR #120). Implementations on Windows query ONE live <c>GetForegroundWindow()</c>
    /// instead of falling back to cached external-window history.
    /// </summary>
    bool TryCaptureLiveFocus(out LiveFocusIdentity focus)
    {
        focus = new LiveFocusIdentity(ActiveExternalProcessId, ActiveExternalWindowHandle, ActiveDisplayHandle, IsForegroundSelf);
        return !focus.IsSelf && (focus.ProcessId > 0 || focus.WindowHandle != nint.Zero || focus.DisplayHandle != nint.Zero);
    }
    /// <summary>Capture the keyboard destination, including the native child where available.</summary>
    bool TryCaptureKeyboardFocus(out LiveFocusIdentity focus) => TryCaptureLiveFocus(out focus);
    IReadOnlyList<string> HeldInputs { get; }
    CursorSpeedPreset CursorSpeed { get => CursorSpeedPreset.Balanced; set { } }
    nint? TargetMonitorHandle { get => null; set { } }
    PixelRect? GetComposerExclusionRect() => null;
    string? DescribeMultiDisplayTopology() => null;
    /// <summary>
    /// Optional deterministic probe for whether the OS search launcher overlay (Windows Search `Win+S` / Start Search)
    /// is visibly open on screen. Returns <c>null</c> when verification is not active (e.g. minimal headless mocks).
    /// </summary>
    bool? CheckSearchLauncherVisible() => null;
    /// <summary>
    /// Optional pre/post-hotkey search launcher window snapshot for hardened Guard 2 verification (PR #47 + PR #80).
    /// Returns <c>(Active: false, Snapshot: null)</c> when snapshot verification is not configured,
    /// <c>(Active: true, Snapshot: null)</c> when Win32 enumeration transiently failed (fails closed for overlays),
    /// or <c>(Active: true, Snapshot: snapshot)</c> when a valid window snapshot was captured.
    /// </summary>
    (bool Active, SearchLauncherWindowSnapshot? Snapshot) CaptureSearchLauncherSnapshot() => (false, null);
    /// <summary>
    /// Optional safety/policy pre-check for a hotkey chord before substituting idempotent reuse keys
    /// (preserving <c>ActionGate</c> / QA sandbox / password-field guards when reusing an already-focused
    /// Windows Search box instead of toggling <c>Win+S</c>, aligned with macOS PR #80).
    /// Returns <c>null</c> when allowed, or a failed <see cref="ToolExecutionResult"/> when blocked.
    /// </summary>
    ToolExecutionResult? CheckHotkeyPolicy(string chord) => null;
    /// <summary>
    /// Optional authoritative virtual cursor decoupling controller (PR #91).
    /// Returns <c>null</c> for minimal headless test environments that do not emulate OS cursor anchoring.
    /// </summary>
    VirtualCursorSessionController? CursorSession => null;
    bool TryGetLiveCursorPixel(out DesktopPixel pixel) { pixel = default; return false; }
    void RestoreUserCursorPixel(DesktopPixel target) { }
    /// <summary>Null for environments without native input. False means the required observer failed.</summary>
    bool? TryStartInputObservation(long turnEpoch) => null;
    PhysicalInputGate? PhysicalInput => null;
    void ReconcilePhysicalHolds() { }
    Task<CapturedFrame> CaptureAfterInputAsync(CancellationToken ct) =>
        CaptureScreenAsync(highDetail: false, roiOnFullImage: null, ct);
    bool HasExternalInput => false;
    bool TryStartPhysicalMouseMonitor(long turnEpoch, Action onTakeover) => true;
    void StopPhysicalMouseMonitor() { }
    Task<ToolExecutionResult> ExecuteVirtualMoveAsync(
        WireCommand command,
        CapturedFrame activeFrame,
        DesktopPixel? anchoredPixel,
        (double X, double Y)? anchoredImagePoint,
        CancellationToken ct) =>
        ExecuteDesktopActionAsync(command, activeFrame, anchoredPixel, anchoredImagePoint, ct);
    /// <summary>
    /// Executes a synthetic keyboard command while re-verifying right before <c>SendInput</c> that
    /// <paramref name="expectedTargetHwnd"/> still owns Win32 foreground focus (eliminating focus-switch races
    /// during UIA policy checks when clearing a reused Windows Search box, PR #80).
    /// </summary>
    Task<ToolExecutionResult> ExecuteFocusedTargetKeyAsync(
        WireCommand command,
        nint expectedTargetHwnd,
        CapturedFrame activeFrame,
        DesktopPixel? anchoredPixel,
        (double X, double Y)? anchoredImagePoint,
        CancellationToken ct) =>
        ExecuteDesktopActionAsync(command, activeFrame, anchoredPixel, anchoredImagePoint, ct);
    /// <summary>True when this environment provides a live stream thumbnail sequence (production Windows WGC).</summary>
    bool SupportsLiveStreamThumbnails => false;
    /// <summary>
    /// Returns the latest fresh 32x20 luma thumbnail sample from the live capture stream without forcing JPEG encoding,
    /// or <c>null</c> when stream thumbnails are unavailable.
    /// </summary>
    StreamThumbnailSample? GetLatestStreamThumbnail() => null;
    /// <summary>Returns recent 32x20 luma thumbnail samples for desktop stasis checks (macOS PR #168 + #173).</summary>
    IReadOnlyList<StreamThumbnailSample> GetRecentStreamThumbnails(nint? targetDisplayHandle = null, double maxAgeSeconds = 0.6) =>
        Array.Empty<StreamThumbnailSample>();
    /// <summary>Sample pending frame damage on demand without starting a new capture session or encoding a JPEG.</summary>
    ValueTask<StreamThumbnailSample?> SampleMotionThumbnailAsync(CancellationToken ct) =>
        ValueTask.FromResult(GetLatestStreamThumbnail());
    /// <summary>True when a native overlay change has not yet been composed/observed by capture.</summary>
    bool HasPendingOverlayPublish => false;
    /// <summary>Monotonic native capture desktop-session revision for fail-closed direct frame reuse.</summary>
    long CaptureDesktopRevision => 0;
    /// <summary>Captures a guaranteed fresh frame bypassing cached WGC bitmaps for exact pixel verification (macOS PR #168).</summary>
    Task<CapturedFrame> CaptureFreshVerificationFrameAsync(CancellationToken ct) =>
        CaptureScreenAsync(highDetail: false, roiOnFullImage: null, ct);
    uint GetLastInputTick();
    bool TryConsumeOwnUiInputTick(uint tick) => false;
    /// <summary>
    /// Optional pure-Win32 (zero-UIA) atomic live foreground focus observation with 3-state
    /// <see cref="FocusDisposition"/> classification (macOS PR #142). Returns <c>null</c> when
    /// unsupported by a test double.
    /// </summary>
    ForegroundFocusObservation? ObserveLiveForegroundFocus(int? expectedPid = null, nint? expectedWindowHandle = null) => null;
    Task<bool> RestoreExternalFocusAsync(CancellationToken ct);
    Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct);
    Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct);
    Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForEarlyExitAsync(CapturedFrame baseline, int waitMs, CancellationToken ct) =>
        WaitForSettleAsync(baseline, waitMs, ct);
    Task<string> InspectFocusedUiAsync(CancellationToken ct) => Task.FromResult(string.Empty);
    Task<ToolExecutionResult> ExecuteDesktopActionAsync(
        WireCommand command,
        CapturedFrame activeFrame,
        DesktopPixel? anchoredPixel,
        (double X, double Y)? anchoredImagePoint,
        CancellationToken ct);
    Task<int> ReleaseAllHeldInputsAsync();
    Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct);
}

public sealed record DesktopAnnotationsClearResult(
    bool Changed,
    IReadOnlyList<string> RemovedStreamingIds);

public interface IOverlayPresenter
{
    nint ActiveDisplayHandle => 0;
    Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct);
    Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct);
    Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CapturedFrame? activeFrame, CancellationToken ct) =>
        ShowAgentCursorAsync(pixel, clickPulse, ct);
    Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CapturedFrame? activeFrame, long dismissEpoch, CancellationToken ct) =>
        ShowAgentCursorAsync(pixel, clickPulse, activeFrame, ct);
    Task HideAgentCursorAsync(CancellationToken ct);
    /// <summary>Pins the stationary click-through user cursor anchor at <paramref name="pixel"/> (PR #91).</summary>
    Task ShowUserCursorAnchorAsync(DesktopPixel pixel, long dismissEpoch, CancellationToken ct) => Task.CompletedTask;
    /// <summary>Hides the stationary user cursor anchor window (PR #91).</summary>
    Task HideUserCursorAnchorAsync(CancellationToken ct) => Task.CompletedTask;
    /// <summary>Synchronously invalidates any pending cursor UI work for prior epochs and hides both cursor overlays (PR #91).</summary>
    void DismissCursorsForEpoch(long newEpoch) { }
    string DescribeVisibleOverlays();
    /// <summary>True when any unnamed desktop ephemeral ink text1 pill is currently visible and will be cleared on next turn start.</summary>
    bool HasEphemeralDesktopInkTexts => false;
    void ResetInkBackground() { }
    /// <summary>
    /// Updates the overlay presenter's active coordinate space from the finalized frame (Issue #35 step 2).
    /// </summary>
    void UpdateCoordinateSpace(CapturedFrame frame) { }
    /// <summary>
    /// Switches the active captured display handle for per-display overlay scoping (Issue #35 step 3).
    /// </summary>
    void SetActiveDisplay(nint displayHandle) { }
    /// <summary>
    /// Re-projects canonical overlay state onto the active display surface after a display switch or dismissal (Issue #35 step 3).
    /// </summary>
    void SyncOverlayState() { }
    /// <summary>
    /// Removes a dismissed group of shape/pen IDs from the canonical overlay store (PR #40 / #41 seam).
    /// </summary>
    bool RemoveShapeGroup(IReadOnlySet<string> shapeIds) => false;
    /// <summary>
    /// Removes a dismissed floating label / ink text1 pill by ID from the canonical overlay store (PR #40).
    /// </summary>
    bool RemoveLabel(string labelId) => false;
    /// <summary>
    /// Removes a dismissed glass platter by ID from the canonical overlay store (PR #40 / #42 Contract 2).
    /// </summary>
    bool RemovePlatter(string platterId) => false;
    /// <summary>
    /// Atomically removes a dismissed desktop glass platter and any desktop labels / ink texts contained inside it
    /// (excluding those also inside another surviving platter on the same display, macOS PR #129).
    /// </summary>
    bool RemovePlatterAndContainedLabels(string platterId, nint? displayHandle = null) => RemovePlatter(platterId);
    /// <summary>
    /// True when any desktop annotation (highlights, shapes, labels, platters, cards, desktop ink strokes/texts,
    /// active ink tools, selection, or background tint) is currently present outside preserved floating Canvases (macOS PR #129).
    /// </summary>
    bool HasDesktopAnnotations => HasActiveInkTool || HasCommittedInkStrokes;
    /// <summary>
    /// Clears all desktop annotations and resets active ink tools + background tint while preserving open floating
    /// Canvas windows and their contents (macOS PR #129).
    /// </summary>
    DesktopAnnotationsClearResult ClearDesktopAnnotationsPreservingCanvases()
    {
        bool hadTools = HasActiveInkTool || HasCommittedInkStrokes;
        int removedTexts = ClearDesktopInkTexts();
        CancelActiveInkTools();
        ResetInkBackground();
        return new DesktopAnnotationsClearResult(hadTools || removedTexts > 0, Array.Empty<string>());
    }
    /// <summary>
    /// Clears transient desktop replies across displays, preserving named ink, strokes and canvas contents.
    /// </summary>
    int ClearDesktopInkTexts() => 0;
    /// <summary>
    /// Plain left-click hit test: dismisses the topmost visible desktop `ink text1` pill covering
    /// the projected picture-space coordinate without touching canvas-scoped pills (PR #25).
    /// </summary>
    bool TryDismissDesktopInkTextAt(double imageX, double imageY, CapturedFrame? activeFrame, double tolerance = 8.0) => false;
    /// <summary>
    /// Raised when a live streaming `ink text1` pill is dismissed by user interaction (hover-close or click)
    /// so <see cref="AgentSession"/> marks the line dismissed and never resurrects it on same-line deltas or newline (PR #50).
    /// </summary>
    event Action<string>? StreamingInkTextDismissed { add { } remove { } }
    /// <summary>
    /// Starts or incrementally updates a live-streaming `ink text1` overlay in place with a stable canonical ID
    /// (`ink_text_{streamingId:N}[..8]`), stashing any overlapping formal labels until finalized (PR #50).
    /// </summary>
    bool ProjectStreamingInkText1(Guid streamingId, PartialInkText1Preview preview, CapturedFrame? activeFrame) => false;
    /// <summary>
    /// Finalizes a previously started streaming `ink text1` pill in place on newline/completion without allocating
    /// a duplicate overlay, discarding stashed formal labels on success or restoring them on failure (PR #50).
    /// </summary>
    Task<ToolExecutionResult> FinalizeStreamingInkText1Async(
        Guid streamingId,
        WireCommand command,
        CapturedFrame? activeFrame,
        CancellationToken ct) =>
        ApplyOverlayAsync(command, activeFrame, ct);
    /// <summary>Cancels a specific unfinalized streaming `ink text1` preview and restores any stashed formal labels (PR #50).</summary>
    bool CancelStreamingInkText1(Guid streamingId) => false;
    /// <summary>Cancels all unfinalized streaming `ink text1` previews across all displays and restores stashed formal labels (PR #50).</summary>
    int CancelAllStreamingInkTexts() => 0;
    /// <summary>True when an unclosed interactive ink tool gesture (e.g. pen down without pen up) is still active (PR #66).</summary>
    bool HasActiveInkTool => false;
    /// <summary>True when any display holds at least one committed ink stroke (PR #108).</summary>
    bool HasCommittedInkStrokes => false;
    /// <summary>Cancels any dangling unclosed ink tool gestures on turn interrupt/completion/failure without disturbing committed strokes (PR #66).</summary>
    void CancelActiveInkTools() { }
    /// <summary>Raised immediately on first persistent visual write during animated stroke playback so mid-animation barge-in never replays drawing voice turns (PR #108).</summary>
    event Action<WireCommand>? PersistentVisualMutated { add { } remove { } }
    /// <summary>Removes a label scoped by optional <see cref="FloatingLabelSource"/> so same-ID Drawing and Ink labels never cross-delete (PR #109).</summary>
    bool RemoveLabel(string labelId, FloatingLabelSource? source) => RemoveLabel(labelId);
    /// <summary>Seals drawn paths and discards lone pen-downs across all displays, returning whether an active gesture was interrupted and whether committed strokes remain (PR #108).</summary>
    CancelActiveInkOutcome CancelActiveInkToolsWithOutcome()
    {
        bool had = HasActiveInkTool;
        CancelActiveInkTools();
        return new CancelActiveInkOutcome(had, HasCommittedInkStrokes);
    }
}

public readonly record struct CancelActiveInkOutcome(bool HadActiveGesture, bool HasCommittedStrokes);

public interface ITelemetrySink
{
    string? TelemetryDirectory { get; }
    bool KeepText => false;
    void RecordEvent(string eventType, int turn, IReadOnlyDictionary<string, object?>? fields = null);
    string? SaveFrame(int turn, int step, string tag, byte[] jpeg);
    string? GenerateHtmlReport();
    string AllocateUtteranceId() => TelemetryLogger.AllocateFallbackUtteranceId();
}

public interface IScreenArchive
{
    int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint);
    IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null);
    IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query);
}

public interface IMemoryStore
{
    string ReadMemory(string? fileName = null);
    string PatchMemory(string fileName, string content, string mode);
}

/// <summary>
/// Explicit outcome of <see cref="IAgentModelClient.PrewarmKvCacheAsync"/> so callers can decide
/// whether falling through to TCP/TLS <c>HEAD</c> connection prewarm is appropriate (aligned 1:1 with macOS PR #49).
/// </summary>
public enum TerraKvWarmupOutcome
{
    Warmed,
    SkippedDisabled,
    SkippedTestHarness,
    SkippedCooldown,
    SkippedFlickerCooldown,
    RateLimited,
    SkippedRealTurnCompleted,
    SkippedActiveTurn,
    CoalescedInFlight,
    Cancelled,
    Disconnected,
    Failed
}

public static class TerraKvWarmupOutcomeExtensions
{
    public static string ToWireReason(this TerraKvWarmupOutcome outcome) => outcome switch
    {
        TerraKvWarmupOutcome.Warmed => "warmed",
        TerraKvWarmupOutcome.SkippedDisabled => "disabled",
        TerraKvWarmupOutcome.SkippedTestHarness => "xctest_disabled",
        TerraKvWarmupOutcome.SkippedCooldown => "already_warm",
        TerraKvWarmupOutcome.SkippedFlickerCooldown => "flicker_cooldown",
        TerraKvWarmupOutcome.RateLimited => "rate_limit_cooldown",
        TerraKvWarmupOutcome.SkippedRealTurnCompleted => "real_turn_completed",
        TerraKvWarmupOutcome.SkippedActiveTurn => "active_turn",
        TerraKvWarmupOutcome.CoalescedInFlight => "in_flight",
        TerraKvWarmupOutcome.Cancelled => "cancelled",
        TerraKvWarmupOutcome.Disconnected => "disconnected",
        TerraKvWarmupOutcome.Failed => "failed",
        _ => "failed"
    };

    /// <summary>
    /// Returns <c>false</c> when KV warmup already warmed the shared pooled HttpClient (<c>Warmed</c>) or aborted
    /// because a real turn is active/preparing, the warmup was cancelled, rate-limited, or the client was explicitly disconnected —
    /// in which case callers must NOT fall through to a <c>HEAD</c> connection prewarm.
    /// </summary>
    public static bool ShouldAllowConnectionPrewarmFallback(this TerraKvWarmupOutcome outcome) => outcome switch
    {
        TerraKvWarmupOutcome.Warmed or
        TerraKvWarmupOutcome.SkippedActiveTurn or
        TerraKvWarmupOutcome.Cancelled or
        TerraKvWarmupOutcome.Disconnected or
        TerraKvWarmupOutcome.RateLimited => false,
        _ => true
    };
}

public interface IAgentModelClient
{
    Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct);
    /// <summary>
    /// Generation-tagged turn streaming overload (PR #53 Round-2 P0 fix): carries a deterministic monotonic
    /// <paramref name="responseGeneration"/> so <see cref="AgentSession"/> filters superseded stream events cleanly.
    /// </summary>
    Task<ModelTurnOutcome> StreamTurnAsync(
        ModelTurnRequest request,
        Action<string> onTextDelta,
        ulong? responseGeneration,
        CancellationToken ct) =>
        StreamTurnAsync(request, onTextDelta, ct);
    void ResetConversation();
    void ResetConversation(bool rotateCacheKey) => ResetConversation();
    /// <summary>
    /// Explicitly configured immutable reply/action ordering on the model client (macOS PR #175), or
    /// <c>null</c> when not explicitly configured.
    /// </summary>
    ReplyActionOrder? DefaultReplyActionOrder => null;
    /// <summary>
    /// Synchronizes the session's effective system-prompt ordering and static Active speaker admission flag
    /// into the model client so Tier-1 / Reset / Geometry-sync warmups match formal turns byte-for-byte
    /// without downgrading environment-configured policies.
    /// </summary>
    void SyncSystemPromptOptions(ReplyActionOrder replyActionOrder, bool includeVoiceAdmissionRules) { }

    /// <summary>
    /// Atomically reads the latest terminal metadata for a promoted speculative response (if already settled
    /// during <c>AwaitingAdoption</c> or prior to delta replay), returning <c>null</c> while still streaming (PR #179).
    /// </summary>
    ResponseTerminalMetadata? TryGetPromotedSpeculativeTerminalMetadata(Guid id, ulong? expectedGeneration = null) => null;

    /// <summary>
    /// Atomically aborts an unadopted speculative promotion AND returns any terminal metadata already settled
    /// for that matching <paramref name="id"/>/<paramref name="responseGeneration"/> inside the same lock (PR #179 R3).
    /// </summary>
    async Task<ResponseTerminalMetadata?> AbortSpeculativePromotionWithMetadataAsync(Guid id, ulong? responseGeneration = null)
    {
        ResponseTerminalMetadata? meta = TryGetPromotedSpeculativeTerminalMetadata(id, responseGeneration);
        await AbortSpeculativePromotionAsync(id, responseGeneration).ConfigureAwait(false);
        return meta;
    }

    /// <summary>
    /// Rolls back a non-hard incomplete generation confirmed to have executed zero effective actions so
    /// uncommitted <c>[user, assistant]</c> items never poison subsequent turns (macOS PR #179 Round-2 P1).
    /// Returns <see langword="true"/> when the exact matching generation was rolled back.
    /// </summary>
    bool RollbackUncommittedZeroActionGeneration(ulong? expectedGeneration) => false;
    /// <summary>
    /// Synchronizes transport geometry metadata without concrete Terra* downcasts (PR #41).
    /// Returns updated prompt character count, or <c>null</c> when unsupported.
    /// </summary>
    int? SyncPictureGeometry(int pictureWidth, int pictureHeight, double displayPointsPerPixel, CursorSpeedPreset cursorSpeedPreset) => null;
    /// <summary>
    /// Synchronizes transport geometry metadata and reports whether Tier-1 instructions actually changed (PR #49).
    /// </summary>
    bool SyncPictureGeometryCheckingChange(
        int pictureWidth,
        int pictureHeight,
        double displayPointsPerPixel,
        CursorSpeedPreset cursorSpeedPreset,
        out int? promptChars)
    {
        promptChars = SyncPictureGeometry(pictureWidth, pictureHeight, displayPointsPerPixel, cursorSpeedPreset);
        return false;
    }
    /// <summary>
    /// Pure read-only check whether the client's currently synced Tier-1 picture geometry already matches the
    /// candidate frame so speculative launches NEVER mutate live instructions or reset the server chain (PR #53).
    /// </summary>
    bool MatchesSyncedPictureGeometry(
        int pictureWidth,
        int pictureHeight,
        double displayPointsPerPixel,
        CursorSpeedPreset cursorSpeedPreset) => true;
    /// <summary>Synchronously allocates a fresh monotonic response generation token, or returns <c>null</c> on stateless mocks (PR #53).</summary>
    ulong? ReserveResponseGeneration() => null;
    /// <summary>Whether this client supports isolated speculative Partial ASR inference (PR #53).</summary>
    bool SupportsSpeculativeResponses => false;
    /// <summary>Shared TPM/429 rate-limit cooldown gate backing this transport, if any (PR #62).</summary>
    TerraRateLimitGate? RateLimitGate => null;
    /// <summary>Raised when a formal or promoted turn schedules a bounded TPM/429 retry backoff (attempt, maxRetries, delaySeconds).</summary>
    event Action<int, int, double>? RateLimitRetryScheduled { add { } remove { } }
    /// <summary>Non-null skip reason when transport-level circuit breakers block speculation (PR #62).</summary>
    string? SpeculativeSkipReason => null;
    /// <summary>Compacts completed-turn screenshots (&gt;=6 -&gt; 2 terminal frames) at idle turn boundaries (PR #62).</summary>
    Task CompactAfterCompletedTurnAsync(CancellationToken ct = default) => Task.CompletedTask;
    /// <summary>
    /// Launches an isolated speculative response built from an immutable snapshot of conversation state over the
    /// shared HTTP/2 socket without mutating formal history or emitting formal events (PR #53).
    /// </summary>
    Task<Guid?> StartSpeculativeResponseAsync(ModelTurnRequest request, CancellationToken ct = default) =>
        Task.FromResult<Guid?>(null);
    /// <summary>
    /// Launches an isolated speculative response carrying <paramref name="utteranceId"/> telemetry lineage and a
    /// shared atomic <paramref name="attempt"/> state (PR #111). Defaults to the 2-argument overload for test stubs.
    /// </summary>
    async Task<Guid?> StartSpeculativeResponseAsync(
        ModelTurnRequest request,
        string? utteranceId,
        SpeculativeAttemptState? attempt,
        CancellationToken ct = default)
    {
        if (attempt is { IsCancelled: true })
            return null;
        Guid? id = await StartSpeculativeResponseAsync(request, ct).ConfigureAwait(false);
        if (id is not null)
            _ = attempt?.TryMarkDispatched();
        return id;
    }
    /// <summary>
    /// Atomically commits an unpromoted speculative response into formal conversation state and adopts its
    /// buffered/live stream, returning a generation-tagged <see cref="SpeculativePromotionSnapshot"/> (PR #53).
    /// </summary>
    Task<SpeculativePromotionResult> PromoteSpeculativeResponseAsync(Guid id, CancellationToken ct = default) =>
        Task.FromResult(SpeculativePromotionResult.Failed("unsupported"));
    /// <summary>
    /// Atomically confirms formal turn adoption of a promoted speculative response, immediately releasing its
    /// pre-promote rollback snapshot so late cancels/aborts can never roll back adopted formal history.
    /// Returns <c>false</c> if the promotion was already aborted/rolled back by a concurrent interrupt so the caller
    /// MUST NOT replay commands from the rolled-back snapshot (PR #111 Round-1 P1).
    /// </summary>
    bool TryConfirmPromotedSpeculativeAdoption(ulong responseGeneration) => true;
    /// <summary>
    /// Aborts a prepared speculative promotion strictly BEFORE <see cref="ConfirmPromotedSpeculativeAdoption"/>,
    /// cancelling any active stream and atomically restoring pre-promote conversation &amp; chain state (PR #111).
    /// </summary>
    Task AbortSpeculativePromotionAsync(Guid id, ulong? responseGeneration = null) =>
        CancelPromotedSpeculativeResponseAsync(id);
    /// <summary>
    /// Awaits the remaining live SSE chunks of an already-promoted in-flight speculative response in strict FIFO order
    /// after buffered snapshot deltas have been replayed (PR #53).
    /// </summary>
    Task<ModelTurnOutcome> AwaitPromotedSpeculativeResponseAsync(
        Guid id,
        Action<string> onTextDelta,
        ulong? expectedGeneration,
        CancellationToken ct = default) =>
        throw new NotSupportedException("Speculative response awaiting is not supported by this model client.");
    /// <summary>Cancels and discards an unpromoted speculative response, leaving formal state 100% untouched (PR #53).</summary>
    Task DiscardSpeculativeResponseAsync(Guid id) => Task.CompletedTask;
    /// <summary>
    /// Cancels a previously promoted speculative response ONLY if <paramref name="id"/> is still the active stream,
    /// guaranteeing late cleanup from Turn A can never cancel Turn B (PR #53 Round-1 P0 fix).
    /// </summary>
    Task CancelPromotedSpeculativeResponseAsync(Guid id) => Task.CompletedTask;
    void CancelInFlightTurn() { }
    /// <summary>
    /// Generation-scoped variant of <see cref="CancelInFlightTurn()"/> (PR #120 Round-3 P1):
    /// cancels/rolls back only when the client's active stream generation is still &lt;= <paramref name="maxGenerationToCancel"/>,
    /// preventing an old turn's async teardown from aborting a newer replacement turn's live stream.
    /// </summary>
    void CancelInFlightTurn(ulong? maxGenerationToCancel)
    {
        if (maxGenerationToCancel is null)
            CancelInFlightTurn();
    }
    /// <summary>
    /// Runs an isolated, non-mutating 1-token Tier-1 KV Prompt Cache warmup when supported (PR #49).
    /// </summary>
    Task<TerraKvWarmupOutcome> PrewarmKvCacheAsync(double maxIdleSeconds = 240.0, CancellationToken ct = default) =>
        Task.FromResult(TerraKvWarmupOutcome.SkippedDisabled);
    /// <summary>
    /// Runs an isolated, non-mutating visual KV Prompt Cache warmup for a static speech-start screenshot
    /// (<c>store: false</c>, exact prefix alignment through <c>input_image</c>, macOS PR #168).
    /// </summary>
    Task<TerraKvWarmupOutcome> PrewarmVisualKvCacheAsync(
        byte[] jpegData,
        string? frameHash = null,
        string? instructions = null,
        CancellationToken ct = default,
        CancellationToken hardRevocationToken = default) =>
        Task.FromResult(TerraKvWarmupOutcome.SkippedDisabled);
    /// <summary>Cancels any in-flight visual KV Prompt Cache warmup without mutating conversation state.</summary>
    void CancelVisualKvWarmup() { }
    /// <summary>True while an out-of-band visual KV Prompt Cache warmup request is currently in flight.</summary>
    bool IsVisualKvWarmupInFlight => false;
    /// <summary>
    /// Prewarms auth headers and the pooled HTTP/2 + TLS connection when supported (PR #49).
    /// </summary>
    Task<bool> PreWarmConnectionAsync(double maxIdleSeconds = 45.0, CancellationToken ct = default) =>
        Task.FromResult(false);
    void CancelPrewarmTasks() { }
    /// <summary>Cancels text-only KV warmup and HEAD connection prewarm while preserving any in-flight visual KV warmup.</summary>
    void CancelTextAndConnectionPrewarms() => CancelPrewarmTasks();
    void Disconnect() { }
    bool ShouldAutoRewarmAfterInstructionChange() => false;
}

public interface IWireStreamParser
{
    IReadOnlyList<WireCommand> Feed(string delta);
    IReadOnlyList<WireCommand> Finish();
    /// <summary>Exposes the current unfinalized pre-newline line buffer (PR #50).</summary>
    string PartialLine => string.Empty;
    bool InsidePatch => false;
    bool InsideCodeFence => false;
    bool HasPendingText => false;
    /// <summary>Classifies the current incomplete pre-newline line for safe visual streaming (PR #50).</summary>
    PartialLinePreview GetCurrentPartialPreview((double Width, double Height)? pictureBounds = null) =>
        PartialLinePreview.None;
    /// <summary>
    /// Discards any unfinalized partial line or unterminated patch block when a response terminates with
    /// <c>response.incomplete</c> so truncated half-line commands are never executed (PR #53 Hygiene Fix #3).
    /// </summary>
    string? DiscardIncompleteTrailingBuffer() => null;
}

public interface IWireProtocol
{
    IReadOnlySet<string> SupportedToolNames { get; }
    IWireStreamParser CreateStreamParser();
    IWireStreamParser CreateResilientStreamParser() => CreateStreamParser();
    string BuildSystemPrompt(IReadOnlyCollection<string> enabledTools, int imageWidth, int imageHeight, string? visibleOverlaysSummary = null);
    string BuildSystemPrompt(
        IReadOnlyCollection<string> enabledTools,
        int imageWidth,
        int imageHeight,
        string? visibleOverlaysSummary,
        string? memorySnapshot,
        string? userCustomInstructions = null,
        bool includeVoiceAdmissionRules = false,
        ReplyActionOrder replyActionOrder = ReplyActionOrder.ActionBeforeReply) =>
        BuildSystemPrompt(enabledTools, imageWidth, imageHeight, visibleOverlaysSummary);
    string BuildTurnHeader(
        DateTimeOffset nowUtc,
        double monotonicSeconds,
        double? lastRoundTripSeconds,
        int imageWidth,
        int imageHeight,
        IReadOnlyList<string>? heldInputs = null,
        string? focusedUiSummary = null,
        string? activeTaskSummary = null,
        string? inputSource = null,
        PixelRect? composerPictureRect = null,
        string? multiDisplaySummary = null,
        string? interruptedActionsSummary = null,
        IReadOnlyList<string>? memoryUpdateNotices = null,
        string? interruptedDrawingSummary = null,
        string? userClearedAnnotationsNotice = null,
        string? reviewSummary = null,
        string? voiceAdmissionHeader = null,
        double? displayPointsPerPixel = null,
        CursorSpeedPreset? cursorSpeedPreset = null,
        string? visibleOverlaysSummary = null,
        string? effectLedgerBlock = null) => string.Empty;
    string FormatWireResults(
        IReadOnlyList<WireLineResult> results,
        bool hasScreenshot,
        string? screenshotCaption = null,
        int screenshotCount = 1,
        bool recalledOnly = false,
        IReadOnlyList<string>? heldInputs = null,
        string? lastPointerHint = null);
    bool RequiresPostActionObservation(string toolName);
    bool IsOverlayTool(string toolName);
    bool IsTerminalDoneAllowedInBatch(IReadOnlyList<WireCommand> executedCommands, bool anyFailed, bool batchTruncated);
}

public readonly record struct SpeechActivityEvaluation(float Probability, bool IsSpeech);

/// <summary>
/// Acoustic energy and duration summary computed across the speech frames of a single local-VAD utterance
/// (excluding pre-roll and trailing silence), aligned with macOS PR #39 `SpeechUtteranceMetrics`.
/// </summary>
public sealed record SpeechUtteranceMetrics(
    double PeakRms,
    double MeanRms,
    double SpeechDurationMs,
    int FrameCount)
{
    internal bool TranscriptRepaired { get; init; }
}

/// <summary>
/// Optional neural/stateful speech activity detector (e.g. Silero VAD) pluggable into <see cref="AcousticTurnDetector"/>
/// and <see cref="HybridVoiceActivityDetector"/> behind the cheap linear RMS pre-gate (`0.004`, PR #26/#39).
/// </summary>
public interface ISpeechActivityDetector
{
    string Name => "silero_vad";
    SpeechActivityEvaluation? Evaluate(ReadOnlySpan<byte> pcm24kMono, float startThreshold, float stopThreshold, bool isCurrentlySpeaking);
    void Reset();
}

public readonly record struct TurnPredictionResult(double Probability, double InferenceMs);

/// <summary>
/// Optional acoustic end-of-turn predictor (e.g. Smart-Turn v3.2) pluggable into <see cref="HybridVoiceActivityDetector"/>.
/// </summary>
public interface IAcousticTurnPredictor
{
    TurnPredictionResult? PredictEndOfTurn(ReadOnlySpan<byte> pcm24kMono);
}

public interface IAcousticTurnDetector
{
    string VadModeTag => "client_energy";
    void Reset();
    /// <summary>Feed a 20ms mono PCM16 frame (960 bytes @ 24kHz). Returns transition event.</summary>
    AcousticFrameDecision ProcessFrame(ReadOnlySpan<byte> pcm16Frame);
}

public enum AcousticState
{
    Silence,
    SpeechStarted,
    Speaking,
    TurnEnded
}

public readonly record struct AcousticFrameDecision(
    AcousticState State,
    double Rms,
    bool IsVoiced,
    int DiscardedSpeechMs = 0,
    int MinSpeechThresholdMs = 0,
    SpeechUtteranceMetrics? UtteranceMetrics = null,
    bool RejectedAsFarField = false,
    SmartTurnProbeResult? SmartTurnProbe = null,
    double? EndpointLatencyMs = null,
    double TrailingSilenceMs = 0.0);

