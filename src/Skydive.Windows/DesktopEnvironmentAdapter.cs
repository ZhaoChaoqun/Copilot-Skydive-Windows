using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;
using Skydive.Core;

namespace Skydive.Windows;

public sealed class DesktopEnvironmentAdapter : IDesktopEnvironment, IDisposable
{
    private readonly bool _ownsServices;
    private readonly VirtualCursorSessionController _cursorSession = new();
    private readonly PhysicalMouseHookMonitor _mouseHookMonitor;
    private int _disposed;

    public ExternalAppTracker AppTracker { get; }
    public ActionGate ActionGate { get; }
    public ScreenCaptureService CaptureService { get; }
    public DesktopActions Actions { get; }

    public DesktopEnvironmentAdapter(Dispatcher? uiDispatcher = null)
    {
        AppTracker = new ExternalAppTracker(uiDispatcher);
        ActionGate = new ActionGate();
        CaptureService = new ScreenCaptureService(ActionGate, AppTracker);
        Actions = new DesktopActions(ActionGate, AppTracker);
        _mouseHookMonitor = new PhysicalMouseHookMonitor(_cursorSession.TakeoverTracker);
        if (uiDispatcher is not null)
            ReviewHost = new WindowsActionReviewHost(uiDispatcher, _mouseHookMonitor, Actions);
        WireVirtualCursorCallbacks();
        _ownsServices = true;
    }

    public DesktopEnvironmentAdapter(
        ScreenCaptureService captureService,
        DesktopActions actions,
        ActionGate actionGate,
        ExternalAppTracker appTracker,
        bool ownsServices = false)
    {
        CaptureService = captureService ?? throw new ArgumentNullException(nameof(captureService));
        Actions = actions ?? throw new ArgumentNullException(nameof(actions));
        ActionGate = actionGate ?? throw new ArgumentNullException(nameof(actionGate));
        AppTracker = appTracker ?? throw new ArgumentNullException(nameof(appTracker));
        _mouseHookMonitor = new PhysicalMouseHookMonitor(_cursorSession.TakeoverTracker);
        WireVirtualCursorCallbacks();
        _ownsServices = ownsServices;
    }

    private void WireVirtualCursorCallbacks()
    {
        Actions.OnProgrammaticWarp = target => _cursorSession.RecordProgrammaticWarp(target);
        // Abort real OS input on physical takeover OR system environment dismissal (display unplug / power suspend-resume).
        Actions.IsInputAborted = () =>
            (ExecutionPermit.Current is not null && !_mouseHookMonitor.IsRunning) ||
            (_mouseHookMonitor.OwnInput.HasExternalInput && _cursorSession.IsTurnActive) ||
            _cursorSession.TakeoverTracker.IsTakenOver ||
            (_cursorSession.HasBorrowedOsCursor && !_cursorSession.IsTurnActive) ||
            (!_cursorSession.IsTurnActive && _cursorSession.CursorDismissEpoch > 0 && _cursorSession.ActiveTurnEpoch > 0);
    }

    public VirtualCursorSessionController CursorSession => _cursorSession;
    public IActionReviewHost? ReviewHost { get; }

    public bool TryGetLiveCursorPixel(out DesktopPixel pixel) => Actions.TryGetCurrentCursorPixel(out pixel);

    public void RestoreUserCursorPixel(DesktopPixel target) => Actions.SendSyntheticCursorWarp(target);

    public bool? TryStartInputObservation(long turnEpoch) => _mouseHookMonitor.StartObservation(turnEpoch);
    public PhysicalInputGate? PhysicalInput => _mouseHookMonitor.Input;
    public void ReconcilePhysicalHolds() => _mouseHookMonitor.ReconcilePhysicalHolds();
    public Task<CapturedFrame> CaptureAfterInputAsync(CancellationToken ct) => CaptureService.CaptureAfterInputAsync(ct);
    public bool HasExternalInput => _mouseHookMonitor.OwnInput.HasExternalInput;

    public bool TryStartPhysicalMouseMonitor(long turnEpoch, Action onTakeover) =>
        _mouseHookMonitor.Start(turnEpoch, onTakeover);

    public void StopPhysicalMouseMonitor() => _mouseHookMonitor.Stop();

    public async Task<ToolExecutionResult> ExecuteVirtualMoveAsync(
        WireCommand command,
        CapturedFrame activeFrame,
        DesktopPixel? anchoredPixel,
        (double X, double Y)? anchoredImagePoint,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(activeFrame);
        ct.ThrowIfCancellationRequested();

        if (command.Action is not MoveAction move)
            return await ExecuteDesktopActionAsync(command, activeFrame, anchoredPixel, anchoredImagePoint, ct).ConfigureAwait(false);

        (double X, double Y)? effectiveAnchor = anchoredImagePoint;
        if ((move.RelativeX || move.RelativeY) && effectiveAnchor is null && TryGetLiveCursorImagePoint(activeFrame, out var liveCursorImg))
            effectiveAnchor = liveCursorImg;

        if (!TryMapImagePointToDesktop(
                activeFrame,
                move.X,
                move.Y,
                move.RelativeX,
                move.RelativeY,
                move.Normalized,
                effectiveAnchor,
                out var pixel,
                out var imgPoint,
                out var errCode,
                out var errMsg))
        {
            return ToolExecutionResult.Failure(errCode, errMsg);
        }

        var res = await Actions.MoveMouseAsync(pixel, move.Speed, ct, virtualOnly: true).ConfigureAwait(false);
        return res.Ok ? res with { LandedPixel = pixel, LandedImagePoint = imgPoint } : res;
    }

    private readonly SemaphoreSlim _inspectGate = new(1, 1);

    public string ActiveAppName => AppTracker.GetCurrentForegroundInfo().App;

    internal string? TryGetDecisionApp()
    {
        if (!ActionGate.HasInteractiveDesktop() || !TryCaptureLiveFocus(out var focus) ||
            !ActionGate.IsWindowCaptureAllowed(focus.WindowHandle))
            return null;
        var app = ExternalAppTracker.ResolveEffectiveApp(focus.WindowHandle, focus.ProcessId).AppName;
        return GetForegroundWindow() == focus.WindowHandle ? app : null;
    }

    public string ActiveWindowTitle => AppTracker.GetCurrentForegroundInfo().Title;

    public int ActiveExternalProcessId => AppTracker.GetActiveExternalAppPid() ?? 0;

    public nint ActiveExternalWindowHandle => AppTracker.GetCurrentForegroundInfo().Hwnd;

    private long _displayTopologyRevision;

    public long DisplayTopologyRevision => Volatile.Read(ref _displayTopologyRevision);

    public void NotifyDisplayTopologyChanged() => Interlocked.Increment(ref _displayTopologyRevision);

    public nint ActiveDisplayHandle =>
        ScreenCaptureService.GetActiveMonitorHandle(CaptureService.TargetMonitorHandle, AppTracker.GetCurrentForegroundInfo().Hwnd);

    public long FocusGeneration => AppTracker.FocusGeneration;

    public bool IsForegroundSelf => AppTracker.IsSelfForeground();

    /// <summary>
    /// Atomically captures live Win32 foreground <c>(pid, hwnd, monitor)</c> from ONE <c>GetForegroundWindow()</c>
    /// snapshot without falling back to cached external-window history (PR #120 Playbook A).
    /// </summary>
    public bool TryCaptureLiveFocus(out LiveFocusIdentity focus)
    {
        nint fgHwnd = GetForegroundWindow();
        if (fgHwnd == nint.Zero)
        {
            focus = default;
            return false;
        }

        _ = GetWindowThreadProcessId(fgHwnd, out int pid);
        bool isSelf = pid == Environment.ProcessId;
        nint monitor = ScreenCaptureService.GetActiveMonitorHandle(CaptureService.TargetMonitorHandle, fgHwnd);
        focus = new LiveFocusIdentity(pid, fgHwnd, monitor, isSelf);
        return !isSelf && pid > 0 && fgHwnd != nint.Zero;
    }

    public bool TryCaptureKeyboardFocus(out LiveFocusIdentity focus)
    {
        focus = Actions.ReadKeyboardFocus() ?? default;
        return focus.IsValid && focus.DisplayHandle ==
            ScreenCaptureService.GetActiveMonitorHandle(CaptureService.TargetMonitorHandle, focus.WindowHandle);
    }

    /// <summary>
    /// Pure-Win32 (zero-UIA) atomic foreground focus observation with 3-state <see cref="FocusDisposition"/>
    /// classification (macOS PR #142): rejects non-interactive desktops, distinguishes raw HWND PID from
    /// UWP inner process sensitivity, checks <c>WS_EX_NOACTIVATE</c> / <c>IsWindowEnabled</c> strictly for
    /// whitelisted passive candidates, and positively verifies original window continuity.
    /// </summary>
    public ForegroundFocusObservation? ObserveLiveForegroundFocus(int? expectedPid = null, nint? expectedWindowHandle = null)
    {
        if (!ActionGate.HasInteractiveDesktop())
        {
            return new ForegroundFocusObservation(
                new FocusAppIdentity(0, string.Empty, string.Empty, 0),
                FocusDisposition.Unknown,
                new FocusOverlayEvidence(EvidenceAvailable: false),
                ExpectedAppWindowHandle: 0);
        }

        nint fgHwnd = GetForegroundWindow();
        if (fgHwnd == 0 || !IsWindow(fgHwnd))
        {
            return new ForegroundFocusObservation(
                new FocusAppIdentity(0, string.Empty, string.Empty, 0),
                FocusDisposition.Unknown,
                new FocusOverlayEvidence(EvidenceAvailable: false),
                ExpectedAppWindowHandle: 0);
        }

        if (GetWindowThreadProcessId(fgHwnd, out int rawPid) == 0 || rawPid <= 0)
        {
            return new ForegroundFocusObservation(
                new FocusAppIdentity(0, string.Empty, string.Empty, fgHwnd),
                FocusDisposition.Unknown,
                new FocusOverlayEvidence(EvidenceAvailable: false),
                ExpectedAppWindowHandle: 0);
        }

        if (rawPid == Environment.ProcessId)
        {
            return new ForegroundFocusObservation(
                new FocusAppIdentity(rawPid, "Skydive.Windows", string.Empty, fgHwnd),
                FocusDisposition.InteractiveOrSensitive,
                new FocusOverlayEvidence(EvidenceAvailable: true, CandidateIsInteractive: true, OriginalWindowUnchanged: false),
                ExpectedAppWindowHandle: 0);
        }

        string rawProc = ExternalAppTracker.ResolveProcessName(rawPid);
        var (_, effectiveProc) = ExternalAppTracker.ResolveEffectiveApp(fgHwnd, rawPid);
        string chosenProc = FocusDispositionClassifier.IsInteractiveOrSensitiveSystemProcess(rawProc)
            ? rawProc
            : FocusDispositionClassifier.IsInteractiveOrSensitiveSystemProcess(effectiveProc)
                ? effectiveProc
                : (!string.IsNullOrWhiteSpace(effectiveProc) ? effectiveProc : rawProc);

        var classBuf = new System.Text.StringBuilder(128);
        int classLen = GetClassNameW(fgHwnd, classBuf, classBuf.Capacity);
        string className = classLen > 0 ? classBuf.ToString(0, classLen) : string.Empty;

        Marshal.SetLastPInvokeError(0);
        nint exStyle = GetWindowLongPtrCompat(fgHwnd, GWL_EXSTYLE);
        int lastErr = Marshal.GetLastWin32Error();
        bool evidenceAvailable = !(exStyle == 0 && lastErr != 0) && IsWindow(fgHwnd);

        bool? candidateIsInteractive = null;
        if (evidenceAvailable)
        {
            bool isNoActivate = ((long)exStyle & WS_EX_NOACTIVATE) != 0;
            bool isEnabled = IsWindowEnabled(fgHwnd);
            candidateIsInteractive = FocusDispositionClassifier.IsPassiveOverlayCandidate(chosenProc, className)
                ? (!isNoActivate && isEnabled)
                : true;
        }

        nint verifiedExpectedHwnd = expectedWindowHandle is { } explicitHwnd && explicitHwnd != 0
            ? explicitHwnd
            : (expectedPid is { } epLookup && epLookup > 0
                ? AppTracker.LastRememberedExternalWindowHandleForPid(epLookup)
                : 0);

        bool? originalWindowUnchanged = null;
        if (verifiedExpectedHwnd != 0)
        {
            if (expectedPid is { } epSame && epSame > 0 && rawPid == epSame && fgHwnd != verifiedExpectedHwnd)
            {
                // Same process switched foreground to a DIFFERENT window!
                originalWindowUnchanged = false;
            }
            else if (IsWindow(verifiedExpectedHwnd) &&
                     IsWindowVisible(verifiedExpectedHwnd) &&
                     !IsIconic(verifiedExpectedHwnd) &&
                     GetWindowThreadProcessId(verifiedExpectedHwnd, out int expWinPid) != 0 &&
                     expWinPid > 0 &&
                     (expectedPid is null or <= 0 || expWinPid == expectedPid.Value))
            {
                originalWindowUnchanged = true;
            }
            else
            {
                originalWindowUnchanged = false;
            }
        }
        else if (expectedPid is { } epOnly && epOnly > 0 && rawPid == epOnly)
        {
            originalWindowUnchanged = true;
        }

        bool contradictory = GetForegroundWindow() != fgHwnd;
        var identity = new FocusAppIdentity(rawPid, chosenProc, className, fgHwnd);
        var evidence = new FocusOverlayEvidence(evidenceAvailable, candidateIsInteractive, originalWindowUnchanged, ContradictoryEvidence: contradictory);
        FocusDisposition disposition = FocusDispositionClassifier.Classify(identity, evidence);

        nint expectedAppWindowHandle = 0;
        if (expectedPid is { } expPidFinal && expPidFinal > 0)
        {
            if (rawPid == expPidFinal)
                expectedAppWindowHandle = fgHwnd;
            else if (disposition == FocusDisposition.PassiveOverlay && verifiedExpectedHwnd != 0)
                expectedAppWindowHandle = verifiedExpectedHwnd;
        }
        else
        {
            expectedAppWindowHandle = fgHwnd;
        }

        return new ForegroundFocusObservation(identity, disposition, evidence, expectedAppWindowHandle);
    }

    public IReadOnlyList<string> HeldInputs => Actions.HeldInputs;

    /// <summary>Optional deterministic override for Windows Search launcher visibility tests (PR #32 Issue #29).</summary>
    public Func<bool>? SearchLauncherVisibleOverride { get; set; }

    /// <summary>Optional deterministic override for hardened pre/post-hotkey search launcher window snapshot tests (PR #47).</summary>
    public Func<SearchLauncherWindowSnapshot?>? SearchLauncherSnapshotOverride { get; set; }

    public CursorSpeedPreset CursorSpeed
    {
        get => Actions.SpeedPreset;
        set => Actions.SpeedPreset = value;
    }

    public nint? TargetMonitorHandle
    {
        get => CaptureService.TargetMonitorHandle;
        set => CaptureService.TargetMonitorHandle = value;
    }

    public Func<PixelRect?>? ComposerBoundsProvider { get; set; }

    public PixelRect? GetComposerExclusionRect() => ComposerBoundsProvider?.Invoke();

    public string? DescribeMultiDisplayTopology() =>
        ScreenCaptureService.DescribeMultiDisplayTopology(CaptureService.TargetMonitorHandle);

    public bool? CheckSearchLauncherVisible() =>
        SearchLauncherVisibleOverride is not null
            ? SearchLauncherVisibleOverride()
            : IsWindowsSearchOverlayVisibleLive();

    public (bool Active, SearchLauncherWindowSnapshot? Snapshot) CaptureSearchLauncherSnapshot()
    {
        if (SearchLauncherSnapshotOverride is not null)
            return (true, SearchLauncherSnapshotOverride());
        if (SearchLauncherVisibleOverride is not null)
            return (false, null);
        return (true, CaptureWindowsSearchLauncherSnapshotLive());
    }

    public ToolExecutionResult? CheckHotkeyPolicy(string chord)
    {
        var gate = ActionGate.VerifyHotkeyAllowed(chord);
        return gate.Allowed
            ? null
            : ToolExecutionResult.Failure(
                string.IsNullOrWhiteSpace(gate.Code) ? "policy.denied" : gate.Code,
                string.IsNullOrWhiteSpace(gate.Message) ? "Hotkey blocked by safety policy." : gate.Message);
    }

    public Task<ToolExecutionResult> ExecuteFocusedTargetKeyAsync(
        WireCommand command,
        nint expectedTargetHwnd,
        CapturedFrame activeFrame,
        DesktopPixel? anchoredPixel,
        (double X, double Y)? anchoredImagePoint,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        ct.ThrowIfCancellationRequested();
        return command.Action switch
        {
            HotkeyAction hk => Actions.HotkeyAsync(hk.Chord, ct, expectedTargetHwnd),
            PressKeysAction press => Actions.PressKeyAsync(press.Key, press.Repeat, ct, expectedTargetHwnd),
            HoldAction hold when !VirtualCursorSessionController.IsMouseHoldTarget(hold.Target) =>
                Actions.HoldAsync(hold.Target, null, ct, expectedTargetHwnd),
            TextAction text => ExecuteFocusedTextAsync(text, expectedTargetHwnd, ct),
            _ => ExecuteDesktopActionAsync(command, activeFrame, anchoredPixel, anchoredImagePoint, ct)
        };
    }

    private Task<ToolExecutionResult> ExecuteFocusedTextAsync(TextAction text, nint expectedTargetHwnd, CancellationToken ct)
    {
        var sandboxCheck = ActionGate.VerifyTextContentAllowed(text.Literal);
        if (!sandboxCheck.Allowed)
            return Task.FromResult(ToolExecutionResult.Failure(sandboxCheck.Code ?? "qa.sandbox_blocked", sandboxCheck.Message ?? "Blocked by QA sandbox."));
        return Actions.TypeTextAsync(text, ct, expectedTargetHwnd);
    }

    public bool SupportsLiveStreamThumbnails => true;

    public StreamThumbnailSample? GetLatestStreamThumbnail() =>
        CaptureService.GetLatestStreamThumbnailSample(CaptureService.TargetMonitorHandle);

    public IReadOnlyList<StreamThumbnailSample> GetRecentStreamThumbnails(nint? targetDisplayHandle = null, double maxAgeSeconds = 0.6) =>
        CaptureService.GetRecentStreamThumbnailSamples(targetDisplayHandle ?? CaptureService.TargetMonitorHandle, maxAgeSeconds);

    public ValueTask<StreamThumbnailSample?> SampleMotionThumbnailAsync(CancellationToken ct) =>
        CaptureService.SampleMotionThumbnailAsync(ct);

    public bool HasPendingOverlayPublish => CaptureService.HasPendingOverlayPublish?.Invoke() == true;
    public long CaptureDesktopRevision => CaptureService.DesktopRevision;
    public Task<CapturedFrame> CaptureFreshVerificationFrameAsync(CancellationToken ct) =>
        CaptureService.CaptureAfterInputAsync(ct);

    public uint GetLastInputTick() => Actions.GetLastInputTick();
    internal OwnWindowInput OwnInput => _mouseHookMonitor.OwnInput;
    public bool TryConsumeOwnUiInputTick(uint tick) => _mouseHookMonitor.IsRunning && OwnInput.TryConsume(tick);

    public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) =>
        AppTracker.RestoreExternalFocusAsync(ct);

    public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
        CaptureService.CaptureScreenAsync(highDetail, roiOnFullImage, ct);

    public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(
        CapturedFrame baseline,
        int maxWaitMs,
        CancellationToken ct) =>
        CaptureService.WaitForSettleAsync(baseline, maxWaitMs, ct);

    public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForEarlyExitAsync(
        CapturedFrame baseline,
        int waitMs,
        CancellationToken ct) =>
        CaptureService.WaitForEarlyExitAsync(baseline, waitMs, ct);

    public async Task<string> InspectFocusedUiAsync(CancellationToken ct)
    {
        if (!_inspectGate.Wait(0))
            return string.Empty;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(120));
            return await Task.Run(() => ReadFocusedUiSummary(timeoutCts.Token), timeoutCts.Token)
                .WaitAsync(timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            _inspectGate.Release();
        }
    }

    private string ReadFocusedUiSummary(CancellationToken ct)
    {
        var fg = AppTracker.GetCurrentForegroundInfo();
        if (fg.Hwnd == 0 || fg.Pid == Environment.ProcessId || ActionGate.IsProcessForbidden(fg.App))
            return string.Empty;

        var sb = new System.Text.StringBuilder(512);
        sb.Append($"App: {fg.App} | Window: {fg.Title}");

        try
        {
            var focused = System.Windows.Automation.AutomationElement.FocusedElement;
            if (focused != null)
            {
                var cur = focused.Current;
                if (!cur.IsPassword && cur.ProcessId != Environment.ProcessId)
                {
                    string role = cur.ControlType?.ProgrammaticName?.Replace("ControlType.", "", StringComparison.Ordinal) ?? "Control";
                    string name = cur.Name ?? string.Empty;
                    if (name.Length > 60) name = name[..60];
                    var rect = cur.BoundingRectangle;
                    sb.AppendLine();
                    sb.Append($"Focused: {role} \"{name}\"");
                    if (!rect.IsEmpty && double.IsFinite(rect.X) && double.IsFinite(rect.Y))
                        sb.Append($" @({(int)rect.X},{(int)rect.Y},{(int)rect.Width}x{(int)rect.Height})");
                }
            }

            var root = System.Windows.Automation.AutomationElement.FromHandle(fg.Hwnd);
            if (root != null)
            {
                var walker = System.Windows.Automation.TreeWalker.ControlViewWalker;
                var items = new List<string>(24);
                int visited = 0;
                WalkControls(root, walker, items, ref visited, 0, ct);
                if (items.Count > 0)
                {
                    sb.AppendLine();
                    sb.Append("Controls: ").Append(string.Join(", ", items));
                }
            }
        }
        catch
        {
            // Return app/window header gracefully if UIA provider times out.
        }

        return sb.ToString();
    }

    private static void WalkControls(
        System.Windows.Automation.AutomationElement node,
        System.Windows.Automation.TreeWalker walker,
        List<string> items,
        ref int visited,
        int depth,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested || visited >= 120 || items.Count >= 24 || depth > 8)
            return;

        visited++;
        try
        {
            var cur = node.Current;
            if (cur.IsPassword || cur.IsOffscreen || !cur.IsEnabled)
                return;

            var type = cur.ControlType;
            bool interesting =
                type == System.Windows.Automation.ControlType.Button ||
                type == System.Windows.Automation.ControlType.Edit ||
                type == System.Windows.Automation.ControlType.TabItem ||
                type == System.Windows.Automation.ControlType.MenuItem ||
                type == System.Windows.Automation.ControlType.CheckBox ||
                type == System.Windows.Automation.ControlType.ComboBox ||
                type == System.Windows.Automation.ControlType.Hyperlink ||
                type == System.Windows.Automation.ControlType.ListItem;

            if (interesting && !string.IsNullOrWhiteSpace(cur.Name))
            {
                string role = type.ProgrammaticName.Replace("ControlType.", "", StringComparison.Ordinal);
                string name = cur.Name.Length > 32 ? cur.Name[..32] : cur.Name;
                var r = cur.BoundingRectangle;
                if (!r.IsEmpty && double.IsFinite(r.X) && double.IsFinite(r.Y) && r.Width > 0 && r.Height > 0)
                    items.Add($"{role} \"{name}\" @({(int)(r.X + r.Width / 2)},{(int)(r.Y + r.Height / 2)})");
            }

            var child = walker.GetFirstChild(node);
            while (child != null && visited < 120 && items.Count < 24 && !ct.IsCancellationRequested)
            {
                WalkControls(child, walker, items, ref visited, depth + 1, ct);
                child = walker.GetNextSibling(child);
            }
        }
        catch { }
    }

    public Task<int> ReleaseAllHeldInputsAsync() => Actions.ReleaseAllHeldInputsAsync();

    public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Actions.ListWindows());
    }

    public async Task<ToolExecutionResult> ExecuteDesktopActionAsync(
        WireCommand command,
        CapturedFrame activeFrame,
        DesktopPixel? anchoredPixel,
        (double X, double Y)? anchoredImagePoint,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(activeFrame);
        ct.ThrowIfCancellationRequested();

        var (counter, scope) = CommandDispatchCounter.EnterOrReuseScope();
        using (scope)
        {
            try
            {
                ToolExecutionResult raw = await ExecuteDesktopActionCoreAsync(command, activeFrame, anchoredPixel, anchoredImagePoint, ct)
                    .ConfigureAwait(false);
                return raw with
                {
                    PostedEvents = Math.Max(raw.PostedEvents, counter.PostedEvents),
                    DeliveredUtf16Units = Math.Max(raw.DeliveredUtf16Units, counter.DeliveredUtf16Units)
                };
            }
            catch (PartiallyDispatchedOutcomeUnknownException ex)
                when ((ex.PostedEvents < counter.PostedEvents || ex.DeliveredUtf16Units < counter.DeliveredUtf16Units) &&
                      counter.HasDispatchedOutput)
            {
                throw new PartiallyDispatchedOutcomeUnknownException(
                    ex.Message,
                    Math.Max(ex.PostedEvents, counter.PostedEvents),
                    Math.Max(ex.DeliveredUtf16Units, counter.DeliveredUtf16Units));
            }
        }
    }

    private async Task<ToolExecutionResult> ExecuteDesktopActionCoreAsync(
        WireCommand command,
        CapturedFrame activeFrame,
        DesktopPixel? anchoredPixel,
        (double X, double Y)? anchoredImagePoint,
        CancellationToken ct)
    {
        try
        {
            switch (command.Action)
            {
                case MoveAction move:
                {
                    // PR #91 (3/3 Playbook A consensus): Prefer valid logical anchor ahead of live OS cursor so
                    // relative moves after virtual moves or cursor restoration never drift back to the user's anchor.
                    (double X, double Y)? effectiveAnchor = anchoredImagePoint;
                    if ((move.RelativeX || move.RelativeY) && effectiveAnchor is null && TryGetLiveCursorImagePoint(activeFrame, out var liveCursorImg))
                        effectiveAnchor = liveCursorImg;

                    if (!TryMapImagePointToDesktop(
                            activeFrame,
                            move.X,
                            move.Y,
                            move.RelativeX,
                            move.RelativeY,
                            move.Normalized,
                            effectiveAnchor,
                            out var pixel,
                            out var imgPoint,
                            out var errCode,
                            out var errMsg))
                    {
                        return ToolExecutionResult.Failure(errCode, errMsg);
                    }

                    var res = await Actions.MoveMouseAsync(pixel, move.Speed, ct).ConfigureAwait(false);
                    return res.Ok
                        ? res with { LandedPixel = pixel, LandedImagePoint = imgPoint }
                        : res;
                }

                case ClickAction click:
                {
                    DesktopPixel targetPixel;
                    (double X, double Y)? targetImgPoint = anchoredImagePoint;

                    if (anchoredPixel is { } existingPixel)
                    {
                        targetPixel = existingPixel;
                    }
                    else if (anchoredImagePoint is { } anchorImg)
                    {
                        if (!TryMapImagePointToDesktop(
                                activeFrame,
                                anchorImg.X,
                                anchorImg.Y,
                                relativeX: false,
                                relativeY: false,
                                normalized: false,
                                anchoredImagePoint: null,
                                out targetPixel,
                                out var resolvedImg,
                                out var errCode,
                                out var errMsg))
                        {
                            return ToolExecutionResult.Failure(errCode, errMsg);
                        }
                        targetImgPoint = resolvedImg;
                    }
                    else
                    {
                        return ToolExecutionResult.Failure(
                            "click.missing_anchor",
                            "Must move to a coordinate on the active frame before clicking.");
                    }

                    var res = await Actions.ClickAsync(targetPixel, click.Button, ct).ConfigureAwait(false);
                    return res.Ok
                        ? res with { LandedPixel = targetPixel, LandedImagePoint = targetImgPoint }
                        : res;
                }

                case HoldAction hold:
                {
                    DesktopPixel? targetPixel = null;
                    (double X, double Y)? targetImgPoint = anchoredImagePoint;

                    if (hold.X.HasValue && hold.Y.HasValue)
                    {
                        bool inferredNormalized =
                            !hold.RelativeX && !hold.RelativeY &&
                            IsImplicitNormalized(hold.X.Value, hold.Y.Value);

                        if (!TryMapImagePointToDesktop(
                                activeFrame,
                                hold.X.Value,
                                hold.Y.Value,
                                hold.RelativeX,
                                hold.RelativeY,
                                inferredNormalized,
                                anchoredImagePoint,
                                out var resolvedPixel,
                                out var resolvedImg,
                                out var errCode,
                                out var errMsg))
                        {
                            return ToolExecutionResult.Failure(errCode, errMsg);
                        }

                        targetPixel = resolvedPixel;
                        targetImgPoint = resolvedImg;
                    }
                    else if (IsMouseHoldTarget(hold.Target))
                    {
                        targetPixel = anchoredPixel;
                    }

                    var res = await Actions.HoldAsync(hold.Target, targetPixel, ct).ConfigureAwait(false);
                    if (!res.Ok)
                        return res;

                    return targetPixel.HasValue || IsMouseHoldTarget(hold.Target)
                        ? res with { LandedPixel = res.LandedPixel ?? targetPixel, LandedImagePoint = targetImgPoint }
                        : res;
                }

                case ReleaseAction:
                    return await Actions.ReleaseAsync(ct).ConfigureAwait(false);

                case TextAction text:
                    return await ExecuteFocusedTextAsync(text, 0, ct).ConfigureAwait(false);

                case PressKeysAction press:
                    return await Actions.PressKeyAsync(press.Key, press.Repeat, ct).ConfigureAwait(false);

                case HotkeyAction hotkey:
                    return await Actions.HotkeyAsync(hotkey.Chord, ct).ConfigureAwait(false);

                case ScrollAction scroll:
                {
                    DesktopPixel? atPixel = anchoredPixel;
                    (double X, double Y)? atImgPoint = anchoredImagePoint;

                    if (scroll.AtX.HasValue && scroll.AtY.HasValue)
                    {
                        bool inferredNormalized = IsImplicitNormalized(scroll.AtX.Value, scroll.AtY.Value);
                        if (!TryMapImagePointToDesktop(
                                activeFrame,
                                scroll.AtX.Value,
                                scroll.AtY.Value,
                                relativeX: false,
                                relativeY: false,
                                normalized: inferredNormalized,
                                anchoredImagePoint,
                                out var resolvedPixel,
                                out var resolvedImg,
                                out var errCode,
                                out var errMsg))
                        {
                            return ToolExecutionResult.Failure(errCode, errMsg);
                        }

                        atPixel = resolvedPixel;
                        atImgPoint = resolvedImg;
                    }

                    var res = await Actions.ScrollAsync(scroll.Dy, scroll.Dx, atPixel, ct).ConfigureAwait(false);
                    return res.Ok && (scroll.AtX.HasValue || atPixel.HasValue)
                        ? res with { LandedPixel = res.LandedPixel ?? atPixel, LandedImagePoint = atImgPoint }
                        : res;
                }

                case OpenAppAction openApp:
                    return await Actions.OpenAppAsync(openApp.AppName, ct).ConfigureAwait(false);

                case OpenUrlAction openUrl:
                    return await Actions.OpenUrlAsync(openUrl.Url, ct).ConfigureAwait(false);

                case ListWindowsAction:
                {
                    var windows = Actions.ListWindows();
                    var summary = windows.Select((w, i) => new
                    {
                        index = i,
                        app = w.App,
                        title = w.Title,
                        minimized = w.IsMinimized,
                        foreground = w.IsForeground,
                        bounds = new { left = w.Bounds.Left, top = w.Bounds.Top, width = w.Bounds.Width, height = w.Bounds.Height }
                    });
                    return ToolExecutionResult.Success(
                        JsonSerializer.Serialize(new { ok = true, count = windows.Count, windows = summary }),
                        visualChange: false,
                        mutatesDesktop: false);
                }

                case FocusWindowAction focus:
                    return await Actions.FocusWindowAsync(focus.AppName, focus.TitleFilter, focus.Index, ct)
                        .ConfigureAwait(false);

                case ReadClipboardAction:
                    return await Actions.ReadClipboardAsync(ct).ConfigureAwait(false);

                case WriteClipboardAction writeClip:
                    return await Actions.WriteClipboardAsync(writeClip.Text, ct).ConfigureAwait(false);

                default:
                    return ToolExecutionResult.Failure(
                        "action.unsupported",
                        $"DesktopEnvironmentAdapter does not handle command '{command.ToolName}'.");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (WithheldBeforeDispatchException)
        {
            throw;
        }
        catch (PartiallyDispatchedOutcomeUnknownException)
        {
            throw;
        }
        catch (VoiceSupersededInputException)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return ToolExecutionResult.Failure("desktop.action_failed", ex.Message);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _mouseHookMonitor.Dispose();
        _cursorSession.Dismiss(CursorDismissReason.Disposed, out _);

        try
        {
            _ = Actions.ReleaseAllHeldInputsAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // Best-effort cleanup of held inputs on shutdown.
        }

        if (_ownsServices)
        {
            CaptureService.Dispose();
            AppTracker.Dispose();
        }
    }

    internal static bool TryMapImagePointToDesktop(
        CapturedFrame frame,
        double x,
        double y,
        bool relativeX,
        bool relativeY,
        bool normalized,
        (double X, double Y)? anchoredImagePoint,
        out DesktopPixel desktopPixel,
        out (double X, double Y) resolvedImagePoint,
        out string errorCode,
        out string errorMessage)
    {
        desktopPixel = default;
        resolvedImagePoint = default;
        errorCode = string.Empty;
        errorMessage = string.Empty;

        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            errorCode = "coordinate.invalid";
            errorMessage = "Coordinates must be finite numbers.";
            return false;
        }

        if (frame.ImageWidth <= 0 || frame.ImageHeight <= 0 || !frame.DesktopBounds.IsValid)
        {
            errorCode = "frame.invalid";
            errorMessage = "Active frame has invalid dimensions or desktop bounds.";
            return false;
        }

        double imgX;
        double imgY;

        if (relativeX || relativeY)
        {
            if (anchoredImagePoint is not { } anchor)
            {
                errorCode = "coordinate.missing_anchor";
                errorMessage = "Relative coordinates require a previous move anchor on the active frame.";
                return false;
            }

            imgX = relativeX ? anchor.X + x : (normalized ? x * frame.ImageWidth : x);
            imgY = relativeY ? anchor.Y + y : (normalized ? y * frame.ImageHeight : y);
        }
        else if (normalized)
        {
            if (x < 0 || x > 1 || y < 0 || y > 1)
            {
                errorCode = "coordinate.out_of_bounds";
                errorMessage = $"Normalized coordinate ({x}, {y}) must be within [0, 1].";
                return false;
            }

            imgX = x * frame.ImageWidth;
            imgY = y * frame.ImageHeight;
        }
        else
        {
            imgX = x;
            imgY = y;
        }

        if (!double.IsFinite(imgX) || !double.IsFinite(imgY) ||
            imgX < 0 || imgX > frame.ImageWidth ||
            imgY < 0 || imgY > frame.ImageHeight)
        {
            errorCode = "coordinate.out_of_bounds";
            errorMessage = $"Image coordinate ({imgX:F1}, {imgY:F1}) is outside frame bounds ({frame.ImageWidth}x{frame.ImageHeight}).";
            return false;
        }

        double clampedX = imgX >= frame.ImageWidth ? Math.BitDecrement(frame.ImageWidth) : imgX;
        double clampedY = imgY >= frame.ImageHeight ? Math.BitDecrement(frame.ImageHeight) : imgY;

        if (frame.IsZoomed && frame.ZoomRegionInFullImage is { } roi && roi.IsValid)
        {
            int fullW = frame.EffectiveFullWidth;
            int fullH = frame.EffectiveFullHeight;
            double fullX = roi.Left + (clampedX / frame.ImageWidth) * roi.Width;
            double fullY = roi.Top + (clampedY / frame.ImageHeight) * roi.Height;

            if (fullX >= fullW && fullX <= fullW + 1e-6)
                fullX = Math.BitDecrement(fullW);
            if (fullY >= fullH && fullY <= fullH + 1e-6)
                fullY = Math.BitDecrement(fullH);

            var fullMap = new ScreenshotMap(
                fullW,
                fullH,
                frame.DesktopBounds.Left,
                frame.DesktopBounds.Top,
                frame.DesktopBounds.Width,
                frame.DesktopBounds.Height);

            if (!fullMap.TryMap(fullX, fullY, out desktopPixel))
            {
                errorCode = "coordinate.mapping_failed";
                errorMessage = $"Could not map zoomed coordinate ({clampedX:F1}, {clampedY:F1}) onto desktop.";
                return false;
            }
        }
        else
        {
            var map = frame.ToScreenshotMap();
            if (!map.TryMap(clampedX, clampedY, out desktopPixel))
            {
                errorCode = "coordinate.mapping_failed";
                errorMessage = $"Could not map image coordinate ({clampedX:F1}, {clampedY:F1}) onto desktop.";
                return false;
            }
        }

        resolvedImagePoint = (clampedX, clampedY);
        return true;
    }

    internal static bool IsImplicitNormalized(double x, double y) =>
        x is >= 0 and <= 1 && y is >= 0 and <= 1 && ((x > 0 && x < 1) || (y > 0 && y < 1));

    private static bool IsMouseHoldTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
            return false;

        return target.Trim().ToLowerInvariant() is "left" or "right" or "middle" or "primary" or "secondary" or "lmb" or "rmb" or "mmb";
    }

    internal static bool TryGetLiveCursorImagePoint(CapturedFrame frame, out (double X, double Y) imagePoint)
    {
        imagePoint = default;
        if (frame.ImageWidth <= 0 || frame.ImageHeight <= 0 || !frame.DesktopBounds.IsValid)
            return false;
        if (!GetCursorPos(out var pt))
            return false;
        return TryProjectDesktopPixelToImagePoint(frame, pt.X, pt.Y, out imagePoint);
    }

    internal static bool TryProjectDesktopPixelToImagePoint(
        CapturedFrame frame,
        int desktopX,
        int desktopY,
        out (double X, double Y) imagePoint)
    {
        imagePoint = default;
        var b = frame.DesktopBounds;
        if (frame.ImageWidth <= 0 || frame.ImageHeight <= 0 || !b.IsValid)
            return false;
        if (desktopX < b.Left || desktopX >= b.Right || desktopY < b.Top || desktopY >= b.Bottom)
            return false;

        double ix = (desktopX - b.Left) * (double)frame.ImageWidth / b.Width;
        double iy = (desktopY - b.Top) * (double)frame.ImageHeight / b.Height;
        imagePoint = (ix, iy);
        return true;
    }

    private static readonly HashSet<string> ClassicWindowsSearchProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SearchApp",
        "SearchUI"
    };

    private static readonly HashSet<string> ModernWindowsSearchOverlayProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SearchHost",
        "StartMenuExperienceHost"
    };

    private static readonly HashSet<string> WindowsSearchLauncherProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SearchHost",
        "SearchApp",
        "SearchUI",
        "StartMenuExperienceHost"
    };

    // Dedicated Search query hosts eligible for idempotent QueryFocus reuse (`Ctrl+A` + `Backspace`).
    // Strictly excludes `StartMenuExperienceHost` so an open Start Menu focused on an app tile or power button
    // never skips `Win+S` or receives blind query-clearing keystrokes (PR #80 safety parity).
    private static readonly HashSet<string> DedicatedSearchQueryProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SearchHost",
        "SearchApp",
        "SearchUI"
    };

    public static bool IsDedicatedSearchQueryProcess(string? processName) =>
        !string.IsNullOrWhiteSpace(processName) && DedicatedSearchQueryProcessNames.Contains(processName.Trim());

    public static bool IsKnownSearchQueryInputControlClass(string? className)
    {
        if (string.IsNullOrWhiteSpace(className))
            return false;
        string cls = className.Trim();
        return cls.Equals("Edit", StringComparison.OrdinalIgnoreCase) ||
               cls.Contains("RichEdit", StringComparison.OrdinalIgnoreCase) ||
               cls.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) ||
               cls.Equals("Chrome_RenderWidgetHostHWND", StringComparison.OrdinalIgnoreCase) ||
               cls.Equals("Microsoft.UI.Content.DesktopChildSiteBridge", StringComparison.OrdinalIgnoreCase) ||
               cls.Equals("InputSiteWindowClass", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsKnownSearchResultListControlClass(string? className)
    {
        if (string.IsNullOrWhiteSpace(className))
            return false;
        string cls = className.Trim();
        return cls.Equals("SysListView32", StringComparison.OrdinalIgnoreCase) ||
               cls.Equals("ListBox", StringComparison.OrdinalIgnoreCase) ||
               cls.Contains("ListView", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Pure classifier for whether a top-level Windows window represents an actively open Windows Search /
    /// Start launcher overlay (equivalent to macOS PR #32 + PR #47 `spotlightWindowMatch`).
    /// Fails closed on cloaked, invisible, invalid, tiny helper windows (&lt; 200x40), or multi-display bounds mismatch.
    /// </summary>
    public static bool IsSearchLauncherWindowEntry(
        string? processName,
        bool isVisible,
        bool isCloaked,
        PixelRect bounds,
        IReadOnlyList<PixelRect>? displayBounds = null) =>
        ClassifySearchLauncherWindow(0, processName, isVisible, isCloaked, bounds, displayBounds) is not null;

    public static SearchLauncherWindowMatch? ClassifySearchLauncherWindow(
        nint hwnd,
        string? processName,
        bool isVisible,
        bool isCloaked,
        PixelRect bounds,
        IReadOnlyList<PixelRect>? displayBounds = null)
    {
        if (string.IsNullOrWhiteSpace(processName) || !isVisible || isCloaked)
            return null;

        string trimmed = processName.Trim();
        SearchLauncherWindowSource source;
        if (ClassicWindowsSearchProcessNames.Contains(trimmed))
            source = SearchLauncherWindowSource.ClassicSearch;
        else if (ModernWindowsSearchOverlayProcessNames.Contains(trimmed))
            source = SearchLauncherWindowSource.ModernOverlay;
        else
            return null;

        if (!bounds.IsValid || bounds.Width < 200 || bounds.Height < 40)
            return null;

        if (displayBounds is { Count: > 0 })
        {
            int centerX = bounds.Left + bounds.Width / 2;
            int centerY = bounds.Top + bounds.Height / 2;
            bool insideAnyDisplay = false;
            foreach (var display in displayBounds)
            {
                if (display.IsValid &&
                    centerX >= display.Left && centerX < display.Right &&
                    centerY >= display.Top && centerY < display.Bottom)
                {
                    insideAnyDisplay = true;
                    break;
                }
            }
            if (!insideAnyDisplay)
                return null;
        }

        return new SearchLauncherWindowMatch(hwnd, source);
    }

    /// <summary>
    /// Pure helper determining whether a matched Windows Search / Start launcher window currently holds
    /// Win32 foreground keyboard focus (either directly or via its owned root ancestor).
    /// </summary>
    public static bool IsForegroundMatchForSearchLauncher(
        nint candidateHwnd,
        nint foregroundHwnd,
        nint foregroundRootHwnd = 0) =>
        candidateHwnd != 0 &&
        foregroundHwnd != 0 &&
        (candidateHwnd == foregroundHwnd || (foregroundRootHwnd != 0 && candidateHwnd == foregroundRootHwnd));

    /// <summary>
    /// Captures a live Win32 snapshot of visible Windows Search / Start launcher window handles and
    /// active foreground focus ownership (PR #47 + PR #80 + Windows 11 reused SearchHost HWND fix),
    /// returning <c>null</c> if Win32 window enumeration fails transiently (fail-closed guard).
    /// </summary>
    public static SearchLauncherWindowSnapshot? CaptureWindowsSearchLauncherSnapshotLive(
        IReadOnlyList<PixelRect>? displayBounds = null)
    {
        var resolvedDisplays = displayBounds ?? ScreenCaptureService.EnumerateDisplays().Select(static d => d.Bounds).ToArray();
        var classic = new HashSet<nint>();
        var overlay = new HashSet<nint>();
        var fullSizePanels = new HashSet<nint>();
        nint fgHwnd = GetForegroundWindow();
        nint fgRoot = fgHwnd != 0 ? GetAncestor(fgHwnd, GA_ROOT) : 0;
        SearchLauncherQueryFocus? queryFocus = null;
        nint? resultReadyWindowHandle = null;

        // PR #173 External Editable Focus Red Line: whenever live Win32 foreground belongs to a DIFFERENT
        // (non-Search, non-Skydive) external application, set ExternalEditableFocusDetected = true so stale
        // or background Search panels NEVER classify as QueryReady or ResultReady (0% WeChat/app leakage).
        bool externalEditableFocusDetected = false;
        uint fgThreadId = 0;
        if (fgHwnd != 0)
        {
            fgThreadId = GetWindowThreadProcessId(fgHwnd, out int fgPid);
            if (fgThreadId != 0 && fgPid > 0 && fgPid != Environment.ProcessId)
            {
                string fgProc = ExternalAppTracker.ResolveProcessName(fgPid);
                if (!WindowsSearchLauncherProcessNames.Contains(fgProc))
                    externalEditableFocusDetected = true;
            }
        }

        // PR #173 R1/R2 P1 #4: Require positive Win32 keyboard route via ActionGate.TryCaptureKeyboardControl
        // AND positive Win32 control-class identification (known query-input host classes -> QueryFocus,
        // known list-control classes on full-size panels -> ResultReadyWindowHandle; unknown/button/toolbar
        // classes such as Button or ToolbarWindow32 strictly downgrade to ActionOnly!).
        bool focusedControlIsQueryInput = false;
        bool focusedControlIsResultList = false;
        bool nonResultControlFocusDetected = false;
        KeyboardControlIdentity? verifiedSearchControl = null;
        if (!externalEditableFocusDetected && fgHwnd != 0 && fgThreadId != 0)
        {
            if (ActionGate.TryCaptureKeyboardControl(fgHwnd, fgThreadId, out KeyboardControlIdentity kbdCtrl))
            {
                var clsBuf = new System.Text.StringBuilder(64);
                if (GetClassNameW(kbdCtrl.Handle, clsBuf, clsBuf.Capacity) > 0)
                {
                    string ctrlClass = clsBuf.ToString();
                    if (IsKnownSearchResultListControlClass(ctrlClass))
                    {
                        focusedControlIsResultList = true;
                        verifiedSearchControl = kbdCtrl;
                    }
                    else if (IsKnownSearchQueryInputControlClass(ctrlClass))
                    {
                        focusedControlIsQueryInput = true;
                        verifiedSearchControl = kbdCtrl;
                    }
                    else
                    {
                        nonResultControlFocusDetected = true;
                    }
                }
                else
                {
                    nonResultControlFocusDetected = true;
                }
            }
            else
            {
                // PR #173 R5 P1: Missing/untrusted Win32 keyboard route (transient null focus, menu mode,
                // moving/disabled/password) MUST block same-turn continuity promotion until a valid control is verified!
                nonResultControlFocusDetected = true;
            }
        }
        else if (!externalEditableFocusDetected)
        {
            nonResultControlFocusDetected = true;
        }

        bool ok = EnumWindows((hwnd, _) =>
        {
            var (match, procName, bounds) = InspectHwndForSearchLauncherWithProcess(hwnd, resolvedDisplays);
            if (match is not null)
            {
                if (match.Source == SearchLauncherWindowSource.ClassicSearch)
                    classic.Add(match.Handle);
                else
                    overlay.Add(match.Handle);

                bool isFullSize = bounds.Width >= SearchLauncherWindowSnapshot.MinFullSizePanelWidth &&
                                  bounds.Height >= SearchLauncherWindowSnapshot.MinFullSizePanelHeight;
                if (isFullSize)
                    fullSizePanels.Add(match.Handle);

                if (!externalEditableFocusDetected &&
                    IsDedicatedSearchQueryProcess(procName) &&
                    IsForegroundMatchForSearchLauncher(match.Handle, fgHwnd, fgRoot))
                {
                    if (focusedControlIsResultList && isFullSize)
                    {
                        resultReadyWindowHandle ??= match.Handle;
                    }
                    else if (focusedControlIsQueryInput && queryFocus is null)
                    {
                        queryFocus = new SearchLauncherQueryFocus(match.Handle);
                    }
                }
            }
            return true;
        }, 0);

        if (!ok)
            return null;

        return new SearchLauncherWindowSnapshot(
            classic,
            overlay,
            queryFocus,
            ResultReadyWindowHandle: resultReadyWindowHandle,
            FullSizeSearchPanelWindowHandles: fullSizePanels,
            ExternalEditableFocusDetected: externalEditableFocusDetected,
            NonResultControlFocusDetected: nonResultControlFocusDetected,
            VerifiedControl: (queryFocus is not null || resultReadyWindowHandle is not null) ? verifiedSearchControl : null);
    }

    /// <summary>
    /// Queries live Win32 window state for an on-screen Windows Search / Start Menu overlay window.
    /// </summary>
    public static bool IsWindowsSearchOverlayVisibleLive() =>
        CaptureWindowsSearchLauncherSnapshotLive()?.IsVisible ?? false;

    private static (SearchLauncherWindowMatch? Match, string? ProcessName, PixelRect Bounds) InspectHwndForSearchLauncherWithProcess(
        nint hwnd,
        IReadOnlyList<PixelRect>? displayBounds)
    {
        if (hwnd == 0 || !IsWindowVisible(hwnd))
            return (null, null, default);
        if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return (null, null, default);
        if (GetWindowThreadProcessId(hwnd, out int pid) == 0 || pid <= 0 || pid == Environment.ProcessId)
            return (null, null, default);

        string procName = ExternalAppTracker.ResolveProcessName(pid);
        if (!WindowsSearchLauncherProcessNames.Contains(procName))
            return (null, null, default);

        PixelRect bounds = ExternalAppTracker.GetWindowBounds(hwnd);
        return (ClassifySearchLauncherWindow(hwnd, procName, isVisible: true, isCloaked: false, bounds, displayBounds), procName, bounds);
    }

    private const int DWMWA_CLOAKED = 14;
    private const uint GA_ROOT = 2;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_NOACTIVATE = 0x08000000L;
    private delegate bool EnumWindowsCallback(nint hwnd, nint lParam);

    private static nint GetWindowLongPtrCompat(nint hwnd, int index) =>
        IntPtr.Size == 8 ? GetWindowLongPtrW(hwnd, index) : (nint)GetWindowLongW(hwnd, index);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetAncestor(nint hwnd, uint gaFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hwnd, System.Text.StringBuilder className, int maxCount);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowEnabled(nint hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsIconic(nint hwnd);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint GetWindowLongPtrW(nint hwnd, int nIndex);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetWindowLongW(nint hwnd, int nIndex);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool EnumWindows(EnumWindowsCallback lpEnumFunc, nint lParam);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
}
