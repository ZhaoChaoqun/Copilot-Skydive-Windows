using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Focused v1.21 Wave 2 regression suite for Windows native Virtual AgentCursor decoupling (PR #91 + 3/3 Playbook A consensus):
/// - PhysicalMouseTakeoverTracker: tagged Skydive SendInput ignored, 60ms/3px programmatic fallback ignored,
///   multi-frame 5×4px physical travel interleaved with programmatic warps still accumulates to >=20px takeover,
///   non-Skydive click/wheel triggers immediate takeover;
/// - VirtualCursorSessionController: action-semantic ShouldVirtualizeMove (virtual pre-click/scroll/hold vs
///   real hover/drag/speed), fail-closed live cursor read (never (0,0)), monotonic CursorDismissEpoch
///   anti-resurrection, clean TurnCompleted restore ONCE vs zero restore on PhysicalTakeover / Cancelled / drift;
/// - End-to-end AgentSession integration: virtual move skips OS warp &amp; preserves tick, real click pins user
///   anchor &amp; restores once on clean completion, physical takeover cancels turn with zero cursor snap-back!
/// </summary>
internal static class V121VirtualCursorDecouplingTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestPhysicalMouseTakeoverTracker(check);
        TestVirtualCursorSessionControllerAndMoveSemantics(check);
        await TestEndToEndAgentSessionVirtualCursorLifecycleAsync(check);
    }

    private static void TestPhysicalMouseTakeoverTracker(Action<bool, string> check)
    {
        var tracker = new PhysicalMouseTakeoverTracker(takeoverTravelPixels: 20.0);
        ulong tag = PhysicalMouseTakeoverTracker.SkydiveInjectedExtraInfoTag;

        // 0. v1.28.1 P0 regression guard: Windows win32k truncates MOUSEINPUT.dwExtraInfo to low 32 bits in WH_MOUSE_LL.
        bool tagFits32Bit = tag > 0 && tag <= 0x7FFF_FFFFUL && (ulong)(uint)tag == tag;

        // 1. Skydive-tagged injected moves never trigger physical movement or takeover
        var rTagged = tracker.ObserveMouseMove(new DesktopPixel(500, 300), isInjected: true, extraInfo: (uint)tag, nowMs: 100);
        bool taggedIgnored = tagFits32Bit && !rTagged.IsPhysical && !rTagged.TriggeredTakeover && !tracker.HasPhysicalMovement && !tracker.IsTakenOver;

        // 2. Untagged injected move within 60ms & 3px of recorded programmatic warp also ignored (driver tolerance)
        tracker.RecordProgrammaticWarp(new DesktopPixel(600, 400), nowMs: 120);
        var rFallback = tracker.ObserveMouseMove(new DesktopPixel(602, 401), isInjected: true, extraInfo: 0, nowMs: 150);
        bool fallbackIgnored = !rFallback.IsPhysical && !tracker.HasPhysicalMovement;

        // 3. PR #91 P0-2: 5 × 4px physical moves INTERLEAVED with programmatic warps MUST accumulate to 20px and trigger takeover!
        // First physical sample establishes baseline from last ref (602,401 -> 606,401 = +4px)
        var p1 = tracker.ObserveMouseMove(new DesktopPixel(606, 401), isInjected: false, extraInfo: 0, nowMs: 200);
        tracker.RecordProgrammaticWarp(new DesktopPixel(900, 500), nowMs: 205);
        var p2 = tracker.ObserveMouseMove(new DesktopPixel(904, 500), isInjected: false, extraInfo: 0, nowMs: 210);
        tracker.RecordProgrammaticWarp(new DesktopPixel(920, 500), nowMs: 215);
        var p3 = tracker.ObserveMouseMove(new DesktopPixel(924, 500), isInjected: false, extraInfo: 0, nowMs: 220);
        var p4 = tracker.ObserveMouseMove(new DesktopPixel(928, 500), isInjected: false, extraInfo: 0, nowMs: 225);
        bool preThresholdNotTakenOver = !p1.TriggeredTakeover && !p2.TriggeredTakeover && !p3.TriggeredTakeover && !p4.TriggeredTakeover && !tracker.IsTakenOver;
        var p5 = tracker.ObserveMouseMove(new DesktopPixel(932, 500), isInjected: false, extraInfo: 0, nowMs: 230);
        bool interleavedTakeover = p5.IsPhysical && p5.TriggeredTakeover && tracker.IsTakenOver && tracker.CumulativePhysicalTravelPixels >= 20.0;

        // 4. Physical click triggers immediate takeover while Skydive-tagged click (even after 32-bit win32k delivery) does not
        tracker.Reset();
        bool taggedClickIgnored = !tracker.ObserveMouseButtonOrWheel(isInjected: true, extraInfo: (uint)tag) && !tracker.IsTakenOver;
        bool physicalClickTakeover = tracker.ObserveMouseButtonOrWheel(isInjected: false, extraInfo: 0) && tracker.IsTakenOver && tracker.HasPhysicalMovement;

        check(
            taggedIgnored && fallbackIgnored && preThresholdNotTakenOver && interleavedTakeover &&
            taggedClickIgnored && physicalClickTakeover,
            "v1.21 PR91: PhysicalMouseTakeoverTracker ignores Skydive-tagged warps, accumulates interleaved 5x4px physical deltas to takeover, and detects physical clicks");
    }

    private static void TestVirtualCursorSessionControllerAndMoveSemantics(Action<bool, string> check)
    {
        var plainMove = new MoveAction(400, 300, false, false, false, Speed: null);
        var timedMove = new MoveAction(400, 300, false, false, false, Speed: 800);

        bool semanticsOk =
            VirtualCursorSessionController.ShouldVirtualizeMove(plainMove, new ClickAction("left"), isMouseButtonHeld: false) &&
            VirtualCursorSessionController.ShouldVirtualizeMove(plainMove, new ScrollAction(120, 0, null, null), isMouseButtonHeld: false) &&
            VirtualCursorSessionController.ShouldVirtualizeMove(plainMove, new HoldAction("left"), isMouseButtonHeld: false) &&
            !VirtualCursorSessionController.ShouldVirtualizeMove(plainMove, new HoldAction("shift"), isMouseButtonHeld: false) &&
            !VirtualCursorSessionController.ShouldVirtualizeMove(plainMove, new ScrollAction(120, 0, 100, 100), isMouseButtonHeld: false) &&
            !VirtualCursorSessionController.ShouldVirtualizeMove(plainMove, null, isMouseButtonHeld: false) &&
            !VirtualCursorSessionController.ShouldVirtualizeMove(plainMove, new SleepAction(500, false), isMouseButtonHeld: false) &&
            !VirtualCursorSessionController.ShouldVirtualizeMove(plainMove, new ClickAction("left"), isMouseButtonHeld: true) &&
            !VirtualCursorSessionController.ShouldVirtualizeMove(timedMove, new ClickAction("left"), isMouseButtonHeld: false);

        var ctrl = new VirtualCursorSessionController();
        long ep1 = ctrl.BeginPointerTurn(turnEpoch: 10);

        // Fail closed when live cursor read fails (never falls back to (0,0))
        bool failClosed = !ctrl.TryAcquireOsBorrow(10, ep1, () => null, out var failedAnchor) && failedAnchor is null && !ctrl.HasBorrowedOsCursor;

        // Clean borrow -> warp -> clean TurnCompleted restores saved pixel ONCE
        var userStart = new DesktopPixel(123, 456);
        var targetPx = new DesktopPixel(800, 600);
        bool borrowed = ctrl.TryAcquireOsBorrow(10, ep1, () => userStart, out var pinned) && pinned == userStart;
        ctrl.RecordProgrammaticWarp(targetPx, nowMs: 10);
        long epAfterClean = ctrl.Dismiss(CursorDismissReason.TurnCompleted, out var restoreClean, () => targetPx);
        bool cleanRestoredOnce = epAfterClean > ep1 && restoreClean == userStart && !ctrl.IsAuthorized(10, ep1);

        // Physical takeover -> NEVER restores user cursor (leaves cursor where user moved it)
        long ep2 = ctrl.BeginPointerTurn(turnEpoch: 11);
        _ = ctrl.TryAcquireOsBorrow(11, ep2, () => userStart, out _);
        ctrl.RecordProgrammaticWarp(targetPx, nowMs: 20);
        ctrl.TakeoverTracker.ObserveMouseButtonOrWheel(isInjected: false, extraInfo: 0);
        long epAfterTakeover = ctrl.Dismiss(CursorDismissReason.TurnCompleted, out var restoreAfterTakeover, () => targetPx);
        bool takeoverNoSnapback = epAfterTakeover > ep2 && restoreAfterTakeover is null;

        // Cursor drifted far from last programmatic pixel before Dismiss -> NEVER snaps back
        long ep3 = ctrl.BeginPointerTurn(turnEpoch: 12);
        _ = ctrl.TryAcquireOsBorrow(12, ep3, () => userStart, out _);
        ctrl.RecordProgrammaticWarp(targetPx, nowMs: 30);
        ctrl.Dismiss(CursorDismissReason.TurnCompleted, out var restoreAfterDrift, () => new DesktopPixel(200, 200));
        bool driftNoSnapback = restoreAfterDrift is null;

        check(
            semanticsOk && failClosed && borrowed && cleanRestoredOnce && takeoverNoSnapback && driftNoSnapback,
            "v1.21 PR91: VirtualCursorSessionController enforces move semantics, fail-closed cursor reads, monotonic dismiss epochs, clean once-restore, and zero snap-back on takeover/drift");

        long old = ctrl.BeginPointerTurn(13);
        ctrl.TryAcquireOsBorrow(13, old, () => userStart, out _);
        ctrl.RecordProgrammaticWarp(targetPx);
        var motion = ctrl.TakeoverTracker.ObserveMouseMove(new(830, 600), false, 0, 100, scoped: true);
        long? suspended = ctrl.SuspendForUserInput(13);
        bool staleRejected = !ctrl.TryShowCursor(13, old) && !ctrl.TryAcquireOsBorrow(13, old, () => targetPx, out _);
        bool resumed = suspended is { } current && ctrl.IsTurnActive && ctrl.TryShowCursor(13, current) &&
            ctrl.TryAcquireOsBorrow(13, current, () => targetPx, out var live) && live == targetPx;
        ctrl.Dismiss(CursorDismissReason.TurnCompleted, out var afterHandoff);
        check(motion is { DeltaPixels: 30, TriggeredTakeover: false } && staleRejected && resumed && afterHandoff is null,
            "A scoped takeover dismisses stale UI and re-borrows only at the live pointer without restoring either anchor");
    }

    private static async Task TestEndToEndAgentSessionVirtualCursorLifecycleAsync(Action<bool, string> check)
    {
        // 1. `move 400,300` + `click`: move is virtualized (0 OS warps), click borrows OS cursor, pins user anchor at (50,60),
        //    and clean turn completion restores user cursor to (50,60) ONCE and dismisses both overlays!
        var desktop1 = new CursorFakeDesktop(initialUserCursor: new DesktopPixel(50, 60));
        var overlay1 = new CursorFakeOverlay();
        var model1 = new CursorScriptedModel(
            (_, _) => Task.FromResult("move 400,300\nclick\n"),
            (_, _) => Task.FromResult("say \"Clicked\"\ndone\n"));
        using (var session = CreateSession(model1, desktop1, overlay1))
        {
            var r = await session.SubmitTurnAsync("Click the button", fromVoice: false);
            bool virtualizedPreClickMove = desktop1.VirtualMoveCount == 1 && desktop1.RealMoveCount == 0 && desktop1.ClickCount == 1;
            bool anchorPinnedAndRestored =
                overlay1.AnchorPins.SequenceEqual([new DesktopPixel(50, 60)]) &&
                desktop1.RestoredPixels.SequenceEqual([new DesktopPixel(50, 60)]) &&
                overlay1.DismissCount >= 1 &&
                !desktop1.MonitorRunning;
            check(r.Completed && virtualizedPreClickMove && anchorPinnedAndRestored,
                "v1.21 PR91: end-to-end move+click virtualizes move, pins UserCursorAnchor, restores user cursor once on clean completion, and stops hook monitor");
        }

        // 2. Physical takeover mid-turn cancels turn immediately with ZERO cursor restore snap-back!
        var desktop2 = new CursorFakeDesktop(initialUserCursor: new DesktopPixel(88, 99));
        var overlay2 = new CursorFakeOverlay();
        desktop2.SimulateTakeoverDuringClick = true;
        var model2 = new CursorScriptedModel(
            (_, _) => Task.FromResult("move 400,300\nclick\nmove 500,500\nclick\n"),
            (_, _) => Task.FromResult("say \"Should not reach\"\ndone\n"));
        using (var session = CreateSession(model2, desktop2, overlay2))
        {
            var r = await session.SubmitTurnAsync("Multi click", fromVoice: false);
            bool abortedWithoutSnapback =
                r.Interrupted &&
                desktop2.RestoredPixels.Count == 0 &&
                !desktop2.MonitorRunning &&
                overlay2.DismissCount >= 1;
            check(abortedWithoutSnapback,
                "v1.21 PR91: physical mouse takeover aborts active turn immediately, dismisses overlays, stops hook, and never snaps user cursor back");
        }

        // 3. Hook install failure fails closed (refuses to borrow OS mouse), and window change after virtual move
        //    blocks coordinate-less hold/scroll from falling back to user's real OS cursor!
        var failHookDesktop = new CursorFakeDesktop(initialUserCursor: new DesktopPixel(77, 88)) { MonitorStartSucceeds = false };
        var failHookOverlay = new CursorFakeOverlay();
        var failHookModel = new CursorScriptedModel(
            (_, _) => Task.FromResult("move 400,300\nclick\n"),
            (_, _) => Task.FromResult("say \"Aborted\"\ndone\n"));
        using (var session = CreateSession(failHookModel, failHookDesktop, failHookOverlay))
        {
            var r = await session.SubmitTurnAsync("Click when hook fails", fromVoice: false);
            check(r.Completed && failHookDesktop.ClickCount == 0 && failHookOverlay.AnchorPins.Count == 0 && failHookDesktop.RestoredPixels.Count == 0,
                "v1.21 PR91 P1: TryStartPhysicalMouseMonitor failure fails closed without borrowing OS cursor or dispatching clicks");
        }

        var driftTitleDesktop = new CursorFakeDesktop(initialUserCursor: new DesktopPixel(44, 55)) { MutateTitleAfterVirtualMove = true };
        var driftTitleOverlay = new CursorFakeOverlay();
        var driftTitleModel = new CursorScriptedModel(
            (_, _) => Task.FromResult("move 400,300\nhold left\n"),
            (_, _) => Task.FromResult("say \"Anchor invalidated\"\ndone\n"));
        using (var session = CreateSession(driftTitleModel, driftTitleDesktop, driftTitleOverlay))
        {
            var r = await session.SubmitTurnAsync("Drag after window title change", fromVoice: false);
            check(r.Completed && driftTitleDesktop.VirtualMoveCount == 1 && driftTitleDesktop.HoldCount == 0,
                "v1.21 PR91 P1: window change after virtual move blocks anchorless mouse hold instead of pressing at user OS cursor");
        }
    }

    private static AgentSession CreateSession(IAgentModelClient model, IDesktopEnvironment desktop, IOverlayPresenter overlay) =>
        new(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            overlay,
            NullTelemetrySink.Instance,
            new CursorNoopArchive(),
            new CursorNoopMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false });

    private sealed class CursorFakeDesktop(DesktopPixel initialUserCursor) : IDesktopEnvironment
    {
        private DesktopPixel _liveCursor = initialUserCursor;
        private Action? _takeoverCallback;

        public VirtualCursorSessionController CursorSession { get; } = new();
        public bool SimulateTakeoverDuringClick { get; set; }
        public bool MonitorStartSucceeds { get; set; } = true;
        public bool MutateTitleAfterVirtualMove { get; set; }
        public int VirtualMoveCount { get; private set; }
        public int RealMoveCount { get; private set; }
        public int ClickCount { get; private set; }
        public int HoldCount { get; private set; }
        public bool MonitorRunning { get; private set; }
        public List<DesktopPixel> RestoredPixels { get; } = [];

        private string _windowTitle = "TestWindow";
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => _windowTitle;
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public bool TryGetLiveCursorPixel(out DesktopPixel pixel) { pixel = _liveCursor; return true; }
        public void RestoreUserCursorPixel(DesktopPixel target) { RestoredPixels.Add(target); _liveCursor = target; }
        public bool TryStartPhysicalMouseMonitor(long turnEpoch, Action onTakeover)
        {
            _ = turnEpoch;
            if (!MonitorStartSucceeds) return false;
            MonitorRunning = true;
            _takeoverCallback = onTakeover;
            return true;
        }
        public void StopPhysicalMouseMonitor() { MonitorRunning = false; _takeoverCallback = null; }

        public Task<ToolExecutionResult> ExecuteVirtualMoveAsync(
            WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel,
            (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            VirtualMoveCount++;
            if (MutateTitleAfterVirtualMove)
                _windowTitle = "ChangedTitle";
            var move = (MoveAction)command.Action;
            var px = new DesktopPixel((int)move.X, (int)move.Y);
            return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", landedPixel: px, landedImagePoint: (move.X, move.Y)));
        }

        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1056, 704, new PixelRect(0, 0, 1920, 1080), 101, 1, ActiveAppName, ActiveWindowTitle));

        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));

        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(
            WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel,
            (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            if (command.Action is MoveAction move)
            {
                RealMoveCount++;
                var px = new DesktopPixel((int)move.X, (int)move.Y);
                _liveCursor = px;
                CursorSession.RecordProgrammaticWarp(px);
                return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", landedPixel: px, landedImagePoint: (move.X, move.Y)));
            }
            if (command.Action is ClickAction)
            {
                ClickCount++;
                var px = anchoredPixel ?? new DesktopPixel(400, 300);
                _liveCursor = px;
                CursorSession.RecordProgrammaticWarp(px);
                if (SimulateTakeoverDuringClick)
                {
                    CursorSession.TakeoverTracker.ObserveMouseButtonOrWheel(isInjected: false, extraInfo: 0);
                    _takeoverCallback?.Invoke();
                }
                return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true, landedPixel: px, landedImagePoint: anchoredImagePoint));
            }
            if (command.Action is HoldAction)
            {
                HoldCount++;
                return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
            }
            return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        }

        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class CursorFakeOverlay : IOverlayPresenter
    {
        public List<DesktopPixel> AnchorPins { get; } = [];
        public int DismissCount { get; private set; }
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public Task ShowUserCursorAnchorAsync(DesktopPixel pixel, long dismissEpoch, CancellationToken ct)
        {
            AnchorPins.Add(pixel);
            return Task.CompletedTask;
        }
        public void DismissCursorsForEpoch(long newEpoch) => DismissCount++;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class CursorScriptedModel(params Func<ModelTurnRequest, CancellationToken, Task<string>>[] turns) : IAgentModelClient
    {
        private int _idx;
        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            int i = Math.Min(_idx++, turns.Length - 1);
            string text = await turns[i](request, ct);
            onTextDelta(text);
            return new ModelTurnOutcome(text, $"resp-cur-{i}", "completed", true);
        }
        public void ResetConversation() => _idx = 0;
    }

    private sealed class CursorNoopArchive : IScreenArchive
    {
        public int RecordFrame(byte[] jpeg, int w, int h, string app, string title, string trigger, string summary) => 1;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class CursorNoopMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => "ok";
    }
}
