using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Focused tests for v1.17 Wave 2A (macOS PR #66 + PR #65 parity):
/// - Pure 8-level <see cref="AgentSession.ShouldContinueAfterResponse"/> continuation contract;
/// - In-flight SSE <c>terminationQueued</c> lockout after <c>done</c>/<c>stop</c>/<c>hangup</c>;
/// - Full <c>canvas</c> Wire syntax (<c>clear</c>, <c>focus</c>, <c>move</c>, <c>resize</c>, <c>rename</c>);
/// - <see cref="InkLayerEngine"/> <c>ClearCanvasInk</c>, <c>CancelActiveTools</c>, and cross-display <c>MigrateCanvasInk</c>;
/// - PR #65 <c>SpeechStopped</c> anti-flicker, 5.0s generation-keyed watchdog (named + anonymous), and uniform mute guard.
/// </summary>
public static class CanvasContinuationAndVoiceWatchdogTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestContinuation8LevelRules(check);
        TestCanvasWireSyntaxAndCoordinateValidation(check);
        TestSelectiveClear(check);
        TestInkLayerCanvasClearCancelAndMigrate(check);
        await TestTerminationQueuedBlocksTrailingCommandsAndProseAsync(check);
        await TestSpeechStoppedWatchdogAndMuteGuardAsync(check);
    }

    private static void TestContinuation8LevelRules(Action<bool, string> check)
    {
        var wire = SkydiveWireProtocol.Default;
        static WireCommand Parse(string line) => SkydiveWireProtocol.ParseLine(line);
        static WireCommand Prose(string text) => new(0, text, "prose", new ProseNarrationAction(text));

        // 1. Canvas open + prose WITHOUT done MUST continue (PR #66 Issue #64 fix!)
        bool canvasOpenWithProseContinues = AgentSession.ShouldContinueAfterResponse(
            [Prose("好的，先打开画板。"), Parse("canvas open cv1 \"Math\" 100 80 800 500")],
            wire, anyFailed: false, batchTruncated: false);

        // 2. Canvas clear + prose WITHOUT done MUST continue
        bool canvasClearWithProseContinues = AgentSession.ShouldContinueAfterResponse(
            [Prose("我先清空画板再重新画。"), Parse("canvas clear id cv1")],
            wire, anyFailed: false, batchTruncated: false);

        // 3. Explicit done/stop/hangup on canvas open terminates cleanly
        bool canvasOpenWithStopTerminates = !AgentSession.ShouldContinueAfterResponse(
            [Parse("canvas open cv1"), Parse("stop")],
            wire, anyFailed: false, batchTruncated: false);
        bool canvasOpenWithHangupTerminates = !AgentSession.ShouldContinueAfterResponse(
            [Parse("canvas open cv1"), Parse("hangup")],
            wire, anyFailed: false, batchTruncated: false);

        // 4. Anti-premature-stop preserved: external OS action + done STILL continues
        bool clickWithDoneStillContinues = AgentSession.ShouldContinueAfterResponse(
            [Parse("move 100,100"), Parse("click"), Parse("done")],
            wire, anyFailed: false, batchTruncated: false);

        // 5. Pure prose (and prose + apply_patch) terminates
        bool pureProseTerminates = !AgentSession.ShouldContinueAfterResponse(
            [Prose("已完成讲解。")],
            wire, anyFailed: false, batchTruncated: false);
        bool prosePlusPatchTerminates = !AgentSession.ShouldContinueAfterResponse(
            [Prose("已记住偏好。"), new WireCommand(1, "*** Begin Patch", "apply_patch", new ApplyPatchAction("*** Begin Patch\n*** End Patch"))],
            wire, anyFailed: false, batchTruncated: false);

        // 6. Canvas close-only cleanup terminates
        bool canvasCloseOnlyTerminates = !AgentSession.ShouldContinueAfterResponse(
            [Parse("canvas close id cv1")],
            wire, anyFailed: false, batchTruncated: false);

        // 7. Terminal visual answer (`ink text1`) alone terminates, while trailing prep or drawing stroke continues
        bool inkTextAloneTerminates = !AgentSession.ShouldContinueAfterResponse(
            [Parse("ink text1 white 20 200,100:答案是 42")],
            wire, anyFailed: false, batchTruncated: false);
        bool inkTextThenCanvasOpenContinues = AgentSession.ShouldContinueAfterResponse(
            [Parse("ink text1 white 20 200,100:准备画图"), Parse("canvas open cv2")],
            wire, anyFailed: false, batchTruncated: false);
        bool inkTextThenPenStrokeContinues = AgentSession.ShouldContinueAfterResponse(
            [Parse("ink text1 white 20 200,100:步骤一"), Parse("pen 100,100 200,200")],
            wire, anyFailed: false, batchTruncated: false);

        // 8. Unclosed ink gesture (`pen down` without `up`, or active ink tool flag) continues
        bool unclosedPenDownContinues = AgentSession.ShouldContinueAfterResponse(
            [Parse("ink pen down 100,100")],
            wire, anyFailed: false, batchTruncated: false);
        bool activeInkToolContinues = AgentSession.ShouldContinueAfterResponse(
            [Parse("ink text1 white 20 200,100:Mid-stroke")],
            wire, anyFailed: false, batchTruncated: false, hasActiveInkTool: true);

        // 9. task.finish continues iff another queued task is now active
        bool taskFinishNextActiveContinues = AgentSession.ShouldContinueAfterResponse(
            [Parse("task.finish")],
            wire, anyFailed: false, batchTruncated: false, hasActiveTask: true);
        bool taskFinishQueueEmptyTerminates = !AgentSession.ShouldContinueAfterResponse(
            [Parse("task.finish")],
            wire, anyFailed: false, batchTruncated: false, hasActiveTask: false);

        check(canvasOpenWithProseContinues && canvasClearWithProseContinues &&
              canvasOpenWithStopTerminates && canvasOpenWithHangupTerminates &&
              clickWithDoneStillContinues && pureProseTerminates && prosePlusPatchTerminates &&
              canvasCloseOnlyTerminates && inkTextAloneTerminates && inkTextThenCanvasOpenContinues &&
              inkTextThenPenStrokeContinues &&
              unclosedPenDownContinues && activeInkToolContinues &&
              taskFinishNextActiveContinues && taskFinishQueueEmptyTerminates,
            "PR66: ShouldContinueAfterResponse enforces all 8 continuation priority rules");
    }

    private static void TestCanvasWireSyntaxAndCoordinateValidation(Action<bool, string> check)
    {
        var clearDefault = SkydiveWireProtocol.ParseLine("canvas clear");
        var clearById = SkydiveWireProtocol.ParseLine("canvas clear id cv1");
        var clearByEq = SkydiveWireProtocol.ParseLine("canvas clear id=cv2");
        var focusById = SkydiveWireProtocol.ParseLine("canvas focus cv1");
        var moveByPair = SkydiveWireProtocol.ParseLine("canvas move cv1 120,240");
        var resizeByNums = SkydiveWireProtocol.ParseLine("canvas resize cv1 900 600");
        var renameQuoted = SkydiveWireProtocol.ParseLine("canvas rename cv1 \"Architecture Board\"");
        var hangup = SkydiveWireProtocol.ParseLine("hangup");

        bool rejectedNegativeResize = !SkydiveWireProtocol.TryParseLine("canvas resize cv1 -100 400", out _, out _);
        bool rejectedBadMove = !SkydiveWireProtocol.TryParseLine("canvas move cv1 NaN 100", out _, out _);

        check(clearDefault.Action is CanvasAction { Operation: "clear", Id: null } &&
              clearById.Action is CanvasAction { Operation: "clear", Id: "cv1" } &&
              clearByEq.Action is CanvasAction { Operation: "clear", Id: "cv2" } &&
              focusById.Action is CanvasAction { Operation: "focus", Id: "cv1" } &&
              moveByPair.Action is CanvasAction { Operation: "move", Id: "cv1", X: 120, Y: 240 } &&
              resizeByNums.Action is CanvasAction { Operation: "resize", Id: "cv1", Width: 900, Height: 600 } &&
              renameQuoted.Action is CanvasAction { Operation: "rename", Id: "cv1", Title: "Architecture Board" } &&
              hangup.Action is DoneAction &&
              rejectedNegativeResize && rejectedBadMove,
            "PR66: Wire parses canvas clear/focus/move/resize/rename & hangup while rejecting invalid geometry");
    }

    private static void TestSelectiveClear(Action<bool, string> check)
    {
        static WireCommand? Parse(string line) =>
            SkydiveWireProtocol.TryParseLine(line, out var cmd, out _) ? cmd : null;
        static WireCommand? Json(string payload)
        {
            try { return SkydiveWireProtocol.ParseAppActionJson(payload); }
            catch (AssistantException) { return null; }
        }

        var desktop = Parse("clear id ALL");
        var item = Parse("clear id All canvas Board_1");
        check(desktop is { ToolName: "clear", Action: ClearOverlayAction } &&
              desktop.Action != Parse("clear all")?.Action &&
              desktop.Action == Parse("annotations.clear id all")?.Action &&
              desktop.Action == Json("""{"command":"clear","id":" all "}""")?.Action &&
              Parse("clear team")?.Action is ClearOverlayAction { Scope: "team" } &&
              Parse("clear id " + new string('x', 64)) is not null,
            "Literal names are case-insensitive, distinct from all/group scopes and accept the 64-character boundary");
        check(item is { ToolName: "clear", Action: ClearOverlayAction } && item.Action != desktop?.Action &&
              item.Action == Parse("canvas board_1 clear id all")?.Action &&
              item.Action == Parse("annotations.clear canvas board_1 id all")?.Action &&
              item.Action == Json("""{"command":"annotations.clear","canvas_id":"board_1","id":"ALL"}""")?.Action &&
              Json("""{"command":"clear","canvasID":"Board_1"}""")?.Action is CanvasAction { Operation: "clear", Id: "board_1" },
            "Both canvas item forms and structured selectors agree without turning whole-board clear into an item operation");

        string[] invalid =
        [
            "clear id", "clear canvas", "clear canvas board", "clear id x canvas", "annotations.clear all",
            "clear id x id y", "clear id x canvas a canvas b", "clear id x trailing", "clear id bad.name",
            "clear id x canvas /", "clear id " + new string('x', 65), "clear id \u212A",
            "canvas board clear id", "canvas board clear id x extra", "canvas a:b clear id x",
            "canvas board clear id x!", "canvas clear id", "canvas clear clear id x"
        ];
        check(invalid.All(line => Parse(line) is null),
            "Invalid or unfinished item selectors never become a desktop, board or group clear");
        check(Parse("canvas rename clear id ring") is null && Parse("canvas open clear id ring") is null &&
              Parse("canvas rename clear id") is null && Parse("canvas open clear id ring extra") is null &&
              Parse("clear id ring canvas open")?.Action is ClearOverlayAction { TargetId: "ring", CanvasId: "open" } &&
              Parse("canvas rename ring \"clear\"")?.Action is CanvasAction { Operation: "rename", Id: "ring", Title: "clear" },
            "A board named after an operation must use the unambiguous selector; never rename or open the item ID");
        string[] badJson =
        [
            """{"command":"clear","id":null}""", """{"command":"annotations.clear","id":12}""",
            """{"command":"clear","id":" "}""", """{"command":"clear","id":"x","canvas":""}""",
            """{"command":"clear","id":"x","canvas":"a","canvasID":"b"}""",
            """{"command":"clear","id":"x","id":"y"}""", """{"command":"clear","ID":"x"}""",
            """{"command":"clear","canvas":"a","item":"x"}""", """{"command":"clear","canvas":"a b"}"""
        ];
        check(badJson.All(payload => Json(payload) is null),
            "Null, conflicting, duplicate and misspelled JSON selectors cannot widen a clear");

        var parser = new SkydiveWireStreamParser(resilient: true);
        var commands = parser.Feed("text <<END_TEXT\nclear id all\nEND_TEXT\ncanvas board_1 clear id all\n" +
            "{\"command\":\"clear\",\"id\":\"all\"}\n");
        check(commands is [{ Action: TextAction { Literal: "clear id all" } }, { ToolName: "clear" }, { ToolName: "clear" }] &&
              commands[1].Action == item?.Action && commands[2].Action == desktop?.Action &&
              Parse("""{"command":"clear"}""") is null && Parse("""{"command":"clear","canvas":"board"}""") is null,
            "Streaming wire preserves literal block contents and allows only targeted JSON clears, never a blanket clear");

        var malformed = parser.Feed("canvas board：clear id ring\nclear id bad!：clear all\nannotations.clear id x。clear\n");
        check(malformed is [{ Action: InvalidCommandAction }, { Action: InvalidCommandAction }, { Action: InvalidCommandAction }] &&
              !SkydiveWireProtocol.TrySplitInlineProseAndCommand("说明。canvas board：clear id ring", out _, out _) &&
              parser.Feed("移除圆圈。clear id ring\n") is [{ Action: ProseNarrationAction }, { Action: ClearOverlayAction { TargetId: "ring" } }],
            "Resilient recovery does not salvage a destructive suffix of a malformed selector as a fresh command");

        bool Continues(string clear) => AgentSession.ShouldContinueAfterResponse(
            [SkydiveWireProtocol.ParseLine("ink pen down 10,20 id=All canvas=board_1"),
             SkydiveWireProtocol.ParseLine("ink pen move 30,40"), SkydiveWireProtocol.ParseLine(clear),
             SkydiveWireProtocol.ParseLine("ink text1 100,120:Ready")],
            SkydiveWireProtocol.Default, anyFailed: false, batchTruncated: false);
        check(Continues("clear id all") && Continues("canvas board_1 clear id other") &&
              !Continues("canvas board_1 clear id all"),
            "A targeted clear closes only its own open gesture for response continuation");
    }

    private static void TestInkLayerCanvasClearCancelAndMigrate(Action<bool, string> check)
    {
        var ink = new InkLayerEngine(1280, 720) { ActiveDisplayHandle = 101 };
        // Commit strokes and text on cv1, cv2, and desktop
        ink.Execute(new InkCommandRequest(InkToolKind.Pen, InkGestureKind.Stroke, [new(120, 120), new(220, 180)], CanvasId: "cv1"));
        ink.Execute(new InkCommandRequest(InkToolKind.Pen, InkGestureKind.Stroke, [new(600, 120), new(700, 180)], CanvasId: "cv2"));
        ink.Execute(new InkCommandRequest(InkToolKind.Pen, InkGestureKind.Stroke, [new(50, 50), new(80, 80)], CanvasId: null));
        ink.CommitFormalText1(150, 150, "CV1 note", explicitCanvasId: "cv1");
        ink.CommitFormalText1(650, 150, "CV2 note", explicitCanvasId: "cv2");
        ink.CommitFormalText1(40, 40, "Desktop note", explicitCanvasId: null);

        // Leave an active unclosed pen gesture open
        ink.Execute(new InkCommandRequest(InkToolKind.Pen, InkGestureKind.Down, [new(300, 300)], CanvasId: "cv1"));
        bool hadActive = ink.ActiveTool == InkToolKind.Pen;
        ink.CancelActiveTools();
        bool clearedActivePreservingStrokes = ink.ActiveTool is null && ink.Strokes.Count == 3;

        // Clear ONLY cv1 -> cv2 and desktop remain untouched
        var (strokesRemoved, textsRemoved) = ink.ClearCanvasInk("cv1");
        bool cv1ClearedOnly = strokesRemoved == 1 && textsRemoved == 1 &&
                              ink.Strokes.Count == 2 &&
                              ink.Texts.Count == 2 &&
                              ink.Strokes.Any(s => s.CanvasId == "cv2") &&
                              ink.Strokes.Any(s => s.CanvasId is null) &&
                              ink.Texts.Any(t => t.CanvasId == "cv2") &&
                              ink.Texts.Any(t => t.CanvasId is null);

        // Cross-display drag migration of cv2 from display 101 -> display 202 with shifted & scaled frame
        var fromFrame = new OverlayRect(500, 100, 400, 300);
        var toFrame = new OverlayRect(100, 50, 800, 600);
        var (migratedStrokes, migratedTexts) = ink.MigrateCanvasInk("cv2", fromFrame, toFrame, toDisplayHandle: 202);
        ink.ActiveDisplayHandle = 202;
        bool movedToDest = migratedStrokes == 1 && migratedTexts == 1 &&
                           ink.Strokes.Count == 1 &&
                           Math.Abs(ink.Strokes[0].Points[0].X - 300.0) < 0.01 &&
                           Math.Abs(ink.Strokes[0].Points[0].Y - 90.0) < 0.01 &&
                           ink.Texts.Count == 1 &&
                           Math.Abs(ink.Texts[0].AnchorX - 400.0) < 0.01 &&
                           Math.Abs(ink.Texts[0].AnchorY - 150.0) < 0.01;
        ink.ActiveDisplayHandle = 101;
        bool desktopStayedOnSource = ink.Strokes.Count == 1 && ink.Strokes[0].CanvasId is null &&
                                     ink.Texts.Count == 1 && ink.Texts[0].CanvasId is null;

        check(hadActive && clearedActivePreservingStrokes && cv1ClearedOnly && movedToDest && desktopStayedOnSource,
            "PR66: InkLayerEngine CancelActiveTools, ClearCanvasInk isolation, and cross-display MigrateCanvasInk");
    }

    private static async Task TestTerminationQueuedBlocksTrailingCommandsAndProseAsync(Action<bool, string> check)
    {
        var model = new ScriptedStreamModel(
            "canvas open cv1 \"Board\" 100 100 500 400\nstop\nmove 300,300\nclick\nTrailing ignored prose\n");
        var overlay = new RecordingOverlay();
        var env = new MinimalEnv();
        using var session = new AgentSession(
            model,
            SkydiveWireProtocol.Default,
            env,
            overlay,
            NullTelemetrySink.Instance,
            new MinimalArchive(),
            new MinimalMemory());

        var report = await session.SubmitTurnAsync("打开画板然后停止", fromVoice: false);
        bool canvasRan = overlay.AppliedTools.SequenceEqual(["canvas"]);
        bool noDesktopRan = env.ExecutedTools.Count == 0;
        bool singleStepCompleted = report.Completed && report.StepsExecuted == 1 && !overlay.HasActiveInkTool && overlay.CancelActiveCalls >= 1;

        check(canvasRan && noDesktopRan && singleStepCompleted,
            "PR66 P1-1: terminationQueued blocks trailing commands/prose after stop and cleans up active ink tools");
    }

    private static async Task TestSpeechStoppedWatchdogAndMuteGuardAsync(Action<bool, string> check)
    {
        var model = new ScriptedStreamModel("say \"Ghost\"\ndone\n");
        var telemetry = new CapturingTelemetry();
        using var session = new AgentSession(
            model,
            SkydiveWireProtocol.Default,
            new MinimalEnv(),
            new RecordingOverlay(),
            telemetry,
            new MinimalArchive(),
            new MinimalMemory());

        session.SpeechStoppedFinalTimeoutSeconds = 0.035;
        session.OnVoiceSessionStarted();

        // 1. Muted guard: SpeechStarted / SpeechStopped / Partial are ignored while muted
        session.OnVoiceMutedChanged(true);
        session.OnVoiceSpeechStarted("muted-utt");
        session.OnVoicePartialTranscript("被静音的话", "muted-item");
        session.OnVoiceSpeechStopped(itemId: "muted-item");
        bool ignoredWhileMuted = !session.IsSpeechStoppedWatchdogArmedForTesting &&
                                 string.IsNullOrEmpty(session.TranscriptFeedback.Snapshot.Text);

        // 2. Unmute -> anonymous SpeechStopped -> watchdog fires -> late anonymous final is dropped (no ghost turn!)
        session.OnVoiceMutedChanged(false);
        session.OnVoiceSpeechStarted();
        session.OnVoicePartialTranscript("嗯");
        session.OnVoiceSpeechStopped();
        bool armedBeforeTimeout = session.IsSpeechStoppedWatchdogArmedForTesting &&
                                  session.Snapshot.State == AgentSessionState.Listening;

        await Task.Delay(120);
        bool watchdogFired = !session.IsSpeechStoppedWatchdogArmedForTesting &&
                             telemetry.EventTypes.Contains("voice.speech_stopped_timeout") &&
                             session.PendingCancelledFinalCountForTesting >= 1;

        var ghostReport = await session.HandleVoiceFinalTranscriptAsync("迟到的匿名转写");
        bool blockedGhostTurn = ghostReport is null && model.CallCount == 0;

        check(ignoredWhileMuted && armedBeforeTimeout && watchdogFired && blockedGhostTurn,
            "PR65: SpeechStopped watchdog times out orphaned anonymous finals cleanly and mute guard blocks stray ASR events");
    }

    private sealed class ScriptedStreamModel(string reply) : IAgentModelClient
    {
        public int CallCount { get; private set; }
        public void ResetConversation() { }
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            CallCount++;
            onTextDelta(reply);
            return Task.FromResult(new ModelTurnOutcome(reply, $"resp-{CallCount}", "completed", true, null));
        }
    }

    private sealed class RecordingOverlay : IOverlayPresenter
    {
        public List<string> AppliedTools { get; } = [];
        public bool HasActiveInkTool { get; set; }
        public int CancelActiveCalls { get; private set; }
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct)
        {
            AppliedTools.Add(command.ToolName);
            return Task.FromResult(ToolExecutionResult.Success("{}"));
        }
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
        public void CancelActiveInkTools()
        {
            CancelActiveCalls++;
            HasActiveInkTool = false;
        }
    }

    private sealed class CapturingTelemetry : ITelemetrySink
    {
        public string? TelemetryDirectory => null;
        public List<string> EventTypes { get; } = [];
        public void RecordEvent(string eventType, int turn, IReadOnlyDictionary<string, object?>? fields = null)
        {
            lock (EventTypes) EventTypes.Add(eventType);
        }
        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class MinimalEnv : IDesktopEnvironment
    {
        private static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xD9];
        public List<string> ExecutedTools { get; } = [];
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWindow";
        public int ActiveExternalProcessId => 100;
        public nint ActiveExternalWindowHandle => 2001;
        public nint ActiveDisplayHandle => 101;
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, FakeJpeg, 1280, 720, new PixelRect(0, 0, 1920, 1080), ActiveDisplayHandle, ActiveExternalWindowHandle, ActiveAppName, ActiveWindowTitle));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, false, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            ExecutedTools.Add(command.ToolName);
            return Task.FromResult(ToolExecutionResult.Success("{}"));
        }
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class MinimalArchive : IScreenArchive
    {
        private int _seq;
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => Interlocked.Increment(ref _seq);
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class MinimalMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => "ok";
    }
}
