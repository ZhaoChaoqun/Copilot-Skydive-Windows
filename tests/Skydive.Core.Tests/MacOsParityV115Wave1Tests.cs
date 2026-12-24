using System.Diagnostics;
using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Comprehensive offline unit tests for Wave 1 macOS Parity:
/// - PR #44: Multi-point InkLayerEngine down/move/up strokes, relative offset atomicity, eraser/bg/selection gestures.
/// - PR #47: Unexecuted voice coalescing, unified ActiveTurnBargeInGuard cancel checks, `sleep &lt;ms&gt; [hard]`
///   &amp; clean `wait` removal (`skydive_31`), `sleep.executed` telemetry, `FailActiveTurnAsync` mid-hard-sleep abort,
///   hardened search launcher pre-hotkey snapshot Guard 2, and `ink pen up` tolerance.
/// </summary>
public static class MacOsParityV115Wave1Tests
{
    private static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xFF, 0xD9];

    public static async Task RunAsync(Action<bool, string> check)
    {
        TestPr44MultiPointInkPenEraserBgSelectionAndAtomicity(check);
        TestPr47InkPenUpToleranceAndStrictRejection(check);
        await TestPr47OutOfBoundsInkPenUpAbortsBatchAtomicallyAsync(check);
        await TestPr47UnexecutedVoiceCoalescingCancelGuardAndMemoryLeakPreventionAsync(check);
        TestPr47SleepHardSyntaxJsonAndWaitCleanRemoval(check);
        await TestPr47SleepHardBypassSoftEarlyExitTelemetryAndFailActiveTurnAsync(check);
        await TestPr47SearchLauncherPreHotkeySnapshotGuard2AndCrossTurnPersistenceAsync(check);
    }

    // MARK: - PR #44: Multi-Point Ink Gestures & Atomic Relative Offset Resolution

    private static void TestPr44MultiPointInkPenEraserBgSelectionAndAtomicity(Action<bool, string> check)
    {
        var ink = new InkLayerEngine(1280, 720);

        // 1. Multi-point pen down (with relative offset!) + multi-point move + multi-point up
        _ = ink.Execute(new InkCommandRequest(
            InkToolKind.Pen,
            InkGestureKind.Down,
            [
                new InkPoint(100, 100),
                new InkPoint(50, 20, RelativeX: true, RelativeY: true), // -> (150, 120)
                new InkPoint(200, 140)
            ],
            Color: "pink",
            Size: 5));
        bool downOk = ink.ActiveTool == InkToolKind.Pen &&
                      ink.Cursor == new InkPlatterCursorState(200, 140, InkToolKind.Pen);

        _ = ink.Execute(new InkCommandRequest(
            InkToolKind.Pen,
            InkGestureKind.Up,
            [
                new InkPoint(40, 20, RelativeX: true, RelativeY: true), // -> (240, 160)
                new InkPoint(280, 180)
            ]));
        bool upOk = ink.ActiveTool is null &&
                    ink.Cursor == new InkPlatterCursorState(280, 180, null) &&
                    ink.Strokes.Count == 1 &&
                    ink.Strokes[0].Points.Count == 5 &&
                    ink.Strokes[0].Points[1] == (150, 120) &&
                    ink.Strokes[0].Points[3] == (240, 160) &&
                    ink.Strokes[0].Points[4] == (280, 180);

        // 2. Out-of-bounds in points[1..] throws atomically without leaving pen stuck down
        bool oobThrew = false;
        try
        {
            _ = ink.Execute(new InkCommandRequest(
                InkToolKind.Pen,
                InkGestureKind.Down,
                [new InkPoint(100, 100), new InkPoint(9999, 100)],
                Color: "cyan",
                Size: 4));
        }
        catch (AssistantException)
        {
            oobThrew = true;
        }
        bool atomicOobOk = oobThrew && ink.ActiveTool is null;

        // 3. Relative starting point throws atomically
        bool relStartThrew = false;
        try
        {
            _ = ink.Execute(new InkCommandRequest(
                InkToolKind.Pen,
                InkGestureKind.Down,
                [new InkPoint(10, 10, RelativeX: true, RelativeY: true)]));
        }
        catch (AssistantException)
        {
            relStartThrew = true;
        }

        check(downOk && upOk && atomicOobOk && relStartThrew && ink.ActiveTool is null,
            "PR44: InkLayerEngine preserves all points, resolves relative offsets atomically, and rolls back on out-of-bounds without stuck ActiveTool");

        // 4. Multi-point eraser down & up erases strokes at ALL points (not just first)
        var ink2 = new InkLayerEngine(1280, 720);
        foreach (double x in new[] { 100.0, 350.0, 600.0 })
        {
            _ = ink2.Execute(new InkCommandRequest(
                InkToolKind.Pen, InkGestureKind.Stroke,
                [new InkPoint(x, 200), new InkPoint(x + 20, 200)],
                Color: "red", Size: 4));
        }
        _ = ink2.Execute(new InkCommandRequest(
            InkToolKind.Eraser, InkGestureKind.Down,
            [new InkPoint(100, 200), new InkPoint(350, 200)]));
        bool eraserDownOk = ink2.Strokes.Count == 1 && ink2.Cursor == new InkPlatterCursorState(350, 200, InkToolKind.Eraser);

        _ = ink2.Execute(new InkCommandRequest(
            InkToolKind.Eraser, InkGestureKind.Up,
            [new InkPoint(450, 200), new InkPoint(600, 200)]));
        bool eraserUpOk = ink2.Strokes.Count == 0 && ink2.ActiveTool is null && ink2.Cursor.ActiveTool is null;

        // 5. Multi-point bg down + move + up commits all 4 points
        _ = ink2.Execute(new InkCommandRequest(
            InkToolKind.Bg, InkGestureKind.Down,
            [new InkPoint(120, 120), new InkPoint(220, 140)],
            Color: "white", Size: 16));
        _ = ink2.Execute(new InkCommandRequest(
            InkToolKind.Bg, InkGestureKind.Move,
            [new InkPoint(320, 160), new InkPoint(420, 180)]));
        _ = ink2.Execute(new InkCommandRequest(InkToolKind.Bg, InkGestureKind.Up, []));
        bool bgOk = ink2.Strokes.Count == 1 && ink2.Strokes[0].Tool == InkToolKind.Bg &&
                    ink2.Strokes[0].Points.Count == 4 && ink2.Strokes[0].Points[^1] == (420, 180);

        // 6. Multi-point selection down + move + up selects intersecting strokes
        _ = ink2.Execute(new InkCommandRequest(
            InkToolKind.Selection, InkGestureKind.Down,
            [new InkPoint(100, 100), new InkPoint(200, 200)]));
        _ = ink2.Execute(new InkCommandRequest(
            InkToolKind.Selection, InkGestureKind.Move,
            [new InkPoint(250, 200)]));
        _ = ink2.Execute(new InkCommandRequest(
            InkToolKind.Selection, InkGestureKind.Up,
            [new InkPoint(450, 220)]));
        bool selectionOk = ink2.ActiveTool is null && ink2.Selection.SelectedStrokeIds.Count == 1;

        check(eraserDownOk && eraserUpOk && bgOk && selectionOk,
            "PR44: Multi-point ink eraser, bg, and selection down/move/up preserve and evaluate all points");
    }

    // MARK: - PR #47: `ink pen up` Tolerance & Strict Rejection

    private static void TestPr47InkPenUpToleranceAndStrictRejection(Action<bool, string> check)
    {
        var withColorSize = (DrawShapeAction)SkydiveWireProtocol.ParseLine("ink pen up blue 5 800,250").Action;
        var withColorOnly = (DrawShapeAction)SkydiveWireProtocol.ParseLine("ink pen up red 800,250").Action;
        var withSizeOnly = (DrawShapeAction)SkydiveWireProtocol.ParseLine("ink pen up 5 800,250").Action;
        var withAttrsNoPoint = (DrawShapeAction)SkydiveWireProtocol.ParseLine("ink pen up blue 5").Action;
        var bareUp = (DrawShapeAction)SkydiveWireProtocol.ParseLine("ink pen up").Action;
        var pointOnlyUp = (DrawShapeAction)SkydiveWireProtocol.ParseLine("ink pen up 800,250").Action;
        var pen2Up = (DrawShapeAction)SkydiveWireProtocol.ParseLine("ink pen2 up #ff0000 3.5 800,250").Action;
        var oobUp = (DrawShapeAction)SkydiveWireProtocol.ParseLine("ink pen up 2000,20").Action;

        bool validOk =
            withColorSize is { Kind: "pen", Gesture: InkGestureKind.Up } && withColorSize.Points.SequenceEqual([(800, 250)]) &&
            withColorOnly is { Kind: "pen", Gesture: InkGestureKind.Up } && withColorOnly.Points.SequenceEqual([(800, 250)]) &&
            withSizeOnly is { Kind: "pen", Gesture: InkGestureKind.Up } && withSizeOnly.Points.SequenceEqual([(800, 250)]) &&
            withAttrsNoPoint is { Kind: "pen", Gesture: InkGestureKind.Up } && withAttrsNoPoint.Points.Count == 0 &&
            bareUp is { Kind: "pen", Gesture: InkGestureKind.Up } && bareUp.Points.Count == 0 &&
            pointOnlyUp is { Kind: "pen", Gesture: InkGestureKind.Up } && pointOnlyUp.Points.SequenceEqual([(800, 250)]) &&
            pen2Up is { Kind: "pen2", Gesture: InkGestureKind.Up } && pen2Up.Points.SequenceEqual([(800, 250)]) &&
            oobUp is { Kind: "pen", Gesture: InkGestureKind.Up } && oobUp.Points.SequenceEqual([(2000, 20)]);

        string[] invalidLines =
        [
            "ink pen up 300,200 400,200",
            "ink pen up blue 5 300,200 400,200",
            "ink pen up notacolor 800,250",
            "ink pen up blue -5 800,250",
            "ink pen up blue 0 800,250",
            "ink pen up 800,250 blue",
            "ink pen up blue red 800,250",
            "ink pen up 5 6 800,250",
            "ink eraser up red 800,250",
            "ink bg up 800,250"
        ];
        bool allRejected = invalidLines.All(line => !SkydiveWireProtocol.TryParseLine(line, out _, out _));

        // End-to-end 2-stroke lifecycle via InkLayerEngine
        var ink = new InkLayerEngine(1280, 720);
        string[] strokeLines =
        [
            "ink pen down blue 5 500,250",
            "ink pen up blue 5 800,250",
            "ink pen down red 4 100,100",
            "ink pen up 200,200"
        ];
        foreach (string line in strokeLines)
        {
            var shape = (DrawShapeAction)SkydiveWireProtocol.ParseLine(line).Action;
            InkLayerEngine.TryParsePenTool(shape.Kind, out var tool);
            _ = ink.Execute(new InkCommandRequest(tool, shape.Gesture, shape.InkPoints ?? [], shape.Color, shape.StrokeWidth));
        }
        bool lifecycleOk = ink.Strokes.Count == 2 &&
                           ink.Strokes[0].Points.SequenceEqual([(500, 250), (800, 250)]) &&
                           ink.Strokes[1].Points.SequenceEqual([(100, 100), (200, 200)]) &&
                           ink.ActiveTool is null;

        check(validOk && allRejected && lifecycleOk,
            "PR47: ink pen up tolerates redundant color/size before single point, defers OOB check, strictly rejects invalid/eraser/bg forms, and lifts pen cleanly");
    }

    private static async Task TestPr47OutOfBoundsInkPenUpAbortsBatchAtomicallyAsync(Action<bool, string> check)
    {
        var pressedKeys = new List<string>();
        var inkOverlay = new InkValidatingOverlay();
        var desktop = new Wave1Desktop
        {
            OnExecute = cmd =>
            {
                if (cmd.Action is PressKeysAction p) pressedKeys.Add(p.Key);
            }
        };
        var model = new Wave1Model(
            (_, _) => Task.FromResult("ink pen down blue 5 500,250\nink pen up 2000,20\npress return\n"),
            (_, _) => Task.FromResult("say \"recovered\"\ndone\n"));

        using var session = new AgentSession(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            inkOverlay,
            NullTelemetrySink.Instance,
            new Wave1Archive(),
            new Wave1Memory(),
            new AgentSessionOptions { EnableInterCommandPacing = false });

        var r = await session.SubmitTurnAsync("draw line", fromVoice: false);
        check(r.Completed && pressedKeys.Count == 0,
            "PR47: Out-of-bounds ink pen up aborts command batch atomically so trailing press return never fires");
    }

    // MARK: - PR #47: Unexecuted Voice Coalescing, Unified Cancel Guard & Memory Leak Prevention

    private static async Task TestPr47UnexecutedVoiceCoalescingCancelGuardAndMemoryLeakPreventionAsync(Action<bool, string> check)
    {
        // 1. Unified explicit cancel/stop classifier + soft-voice RMS ActiveTurnBargeInGuard unification
        string[] cancelPhrases =
        [
            "停", "停止", "算了", "取消", "别发了", "不要", "不要了", "不要执行",
            "stop", "cancel", "never mind", "abort", "oh, please stop", "先停一下",
            "forget it", "oh, forget it", "don't send", "do not run", "don't click that"
        ];
        string[] nonCancelPhrases =
        [
            "慢一点", "慢点", "快点", "不要太快", "上右", "下", "up", "slower", "faster",
            "click the stop button", "don't go so fast", "do not go too fast", "don't rush"
        ];
        bool cancelClassifierOk =
            cancelPhrases.All(ActiveTurnBargeInGuard.IsExplicitCancelOrStopUtterance) &&
            nonCancelPhrases.All(p => !ActiveTurnBargeInGuard.IsExplicitCancelOrStopUtterance(p));

        var guard = new ActiveTurnBargeInGuard(0.015, 0.024);
        var softVoice = new SpeechUtteranceMetrics(PeakRms: 0.020, MeanRms: 0.016, SpeechDurationMs: 220, FrameCount: 6);
        bool softCancelPassesGuard = new[] { "不要执行", "forget it", "oh, forget it", "don't send", "do not run", "don't click that" }
            .All(p => guard.Evaluate(p, softVoice) == ActiveTurnBargeInDecision.Allow("explicit_control_command"));

        check(cancelClassifierOk && softCancelPassesGuard,
            "PR47: Unified ActiveTurnBargeInGuard cancel classifier excludes coaching ('don't go so fast') and allows soft-voice explicit cancels");

        // 2. End-to-end AgentSession coalescing with virtual clock
        var clock = new DateTimeOffset(2026, 12, 24, 16, 0, 0, TimeSpan.Zero);
        var telemetry = new RecordingTelemetry();
        var modelGates = new Queue<TaskCompletionSource<string>>();
        var receivedUserTexts = new List<string>();
        var modelEntered = new Queue<TaskCompletionSource>();

        var model = new Wave1Model(async (req, ct) =>
        {
            receivedUserTexts.Add(req.UserText);
            if (modelEntered.Count > 0)
                modelEntered.Dequeue().TrySetResult();
            if (modelGates.Count > 0)
            {
                var gate = modelGates.Dequeue();
                return await gate.Task.WaitAsync(ct);
            }
            return "say \"done\"\ndone\n";
        });

        var pressedKeys = new List<string>();
        var pressRanTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sleepGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sleepEnteredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var desktop = new Wave1Desktop
        {
            OnExecute = cmd =>
            {
                if (cmd.Action is PressKeysAction p)
                {
                    pressedKeys.Add(p.Key);
                    pressRanTcs.TrySetResult();
                }
            },
            OnWaitEarlyExit = async (b, _, ct) =>
            {
                sleepEnteredTcs.TrySetResult();
                await sleepGate.Task.WaitAsync(ct);
                return (b, false, true);
            }
        };

        using var session = new AgentSession(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            new Wave1Overlay(),
            telemetry,
            new Wave1Archive(),
            new Wave1Memory(),
            new AgentSessionOptions { EnableInterCommandPacing = false },
            clock: () => clock);

        // Rapid un-acted voice turns ("慢一点" -> "上右" -> "下") during TTFT coalesce cleanly
        var e1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var g1 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var e2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var g2 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var e3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var g3 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var e4 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var g4 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var e5 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var g5 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        modelEntered.Enqueue(e1); modelGates.Enqueue(g1);
        modelEntered.Enqueue(e2); modelGates.Enqueue(g2);
        modelEntered.Enqueue(e3); modelGates.Enqueue(g3);
        modelEntered.Enqueue(e4); modelGates.Enqueue(g4);
        modelEntered.Enqueue(e5); modelGates.Enqueue(g5);

        var t1 = session.SubmitTurnAsync("慢一点", fromVoice: true);
        await e1.Task.WaitAsync(TimeSpan.FromSeconds(2));

        clock = clock.AddSeconds(1);
        var t2 = session.SubmitTurnAsync("上右", fromVoice: true);
        await e2.Task.WaitAsync(TimeSpan.FromSeconds(2));
        bool t2Coalesced = receivedUserTexts[1].Contains("[Earlier unexecuted voice]: 慢一点\n[Latest voice]: 上右", StringComparison.Ordinal);

        clock = clock.AddSeconds(1);
        var t3 = session.SubmitTurnAsync("下", fromVoice: true);
        await e3.Task.WaitAsync(TimeSpan.FromSeconds(2));
        bool t3Coalesced = receivedUserTexts[2].Contains("[Earlier unexecuted voice]: 慢一点 | 上右\n[Latest voice]: 下", StringComparison.Ordinal);

        // Explicit cancel ("算了") discards buffered fragments completely without coalescing
        clock = clock.AddSeconds(0.8);
        var t4 = session.SubmitTurnAsync("算了", fromVoice: true);
        await e4.Task.WaitAsync(TimeSpan.FromSeconds(2));
        bool cancelDiscarded = !receivedUserTexts[3].Contains("[Earlier unexecuted voice]", StringComparison.Ordinal) &&
                               receivedUserTexts[3].Contains("算了", StringComparison.Ordinal) &&
                               session.UnactedVoiceFragmentCount == 0 &&
                               telemetry.Events.Any(e => e.EventType == "voice.unacted_discarded");

        // Next voice turn after cancel does NOT coalesce the cancel utterance itself
        clock = clock.AddSeconds(0.5);
        var t5 = session.SubmitTurnAsync("上", fromVoice: true);
        await e5.Task.WaitAsync(TimeSpan.FromSeconds(2));
        bool cancelNotBuffered = !receivedUserTexts[4].Contains("[Earlier unexecuted voice]", StringComparison.Ordinal);

        // Once turn 5 executes an external action (`press up`), interrupting it MUST NOT coalesce its voice prompt!
        var e6 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var g6 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        modelEntered.Enqueue(e6); modelGates.Enqueue(g6);
        g5.TrySetResult("press up\nsleep 5000\n");
        await pressRanTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await sleepEnteredTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

        clock = clock.AddSeconds(0.5);
        var t6 = session.SubmitTurnAsync("左", fromVoice: true);
        await e6.Task.WaitAsync(TimeSpan.FromSeconds(2));
        bool afterActionNoCoalesce = !receivedUserTexts[5].Contains("[Earlier unexecuted voice]", StringComparison.Ordinal) &&
                                     receivedUserTexts[5].Contains("Interrupted prior turn executed: press up", StringComparison.Ordinal);

        // Stale un-acted fragment (> 10.0s) expires instead of coalescing
        var e7 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var g7 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        modelEntered.Enqueue(e7); modelGates.Enqueue(g7);
        clock = clock.AddSeconds(10.5);
        var t7 = session.SubmitTurnAsync("右", fromVoice: true);
        await e7.Task.WaitAsync(TimeSpan.FromSeconds(2));
        bool expiredAfter10s = !receivedUserTexts[6].Contains("[Earlier unexecuted voice]", StringComparison.Ordinal);

        // Max 4 earlier fragments enforced
        g7.TrySetResult("say \"ok\"\ndone\n");
        await t7;
        await Task.WhenAll(t1, t2, t3, t4, t5, t6);

        var fragTasks = new List<Task>();
        foreach (string label in new[] { "f1", "f2", "f3", "f4", "f5" })
        {
            var e = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var g = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            modelEntered.Enqueue(e);
            modelGates.Enqueue(g);
            clock = clock.AddSeconds(0.5);
            fragTasks.Add(session.SubmitTurnAsync(label, fromVoice: true));
            await e.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        bool max4Enforced = receivedUserTexts[^1].Contains("[Earlier unexecuted voice]: f1 | f2 | f3 | f4\n[Latest voice]: f5", StringComparison.Ordinal);
        await session.InterruptAsync("done_test");
        await Task.WhenAll(fragTasks);
        bool interruptCleared = session.UnactedVoiceFragmentCount == 0;

        check(t2Coalesced && t3Coalesced && cancelDiscarded && cancelNotBuffered &&
              afterActionNoCoalesce && expiredAfter10s && max4Enforced && interruptCleared,
            $"PR47: Un-acted voice coalesces (<=4 within 10s), discards on cancel, skips after external action, expires >10s, and clears on interrupt (t2={t2Coalesced}, t3={t3Coalesced}, cancel={cancelDiscarded}, noCancelBuf={cancelNotBuffered}, afterAct={afterActionNoCoalesce}, exp10s={expiredAfter10s}, max4={max4Enforced}, intClr={interruptCleared})");

        // 3. Cancelled un-acted preference ("记住以后默认用英文" -> "算了") MUST NOT leak into UnconsolidatedTrajectories,
        //    and a sleep-only interrupted voice turn STILL coalesces!
        var leakEntered1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leakGate1 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leakEntered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leakEntered3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leakGate3 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leakEntered4 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sleepOnlyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sleepOnlyGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int leakTurn = 0;
        var leakTexts = new List<string>();
        var leakModel = new Wave1Model(async (req, ct) =>
        {
            leakTexts.Add(req.UserText);
            int n = Interlocked.Increment(ref leakTurn);
            if (n == 1) { leakEntered1.TrySetResult(); return await leakGate1.Task.WaitAsync(ct); }
            if (n == 2) { leakEntered2.TrySetResult(); return "say \"已取消\"\ndone\n"; }
            if (n == 3) { leakEntered3.TrySetResult(); return await leakGate3.Task.WaitAsync(ct); }
            leakEntered4.TrySetResult();
            return "say \"收到\"\ndone\n";
        });
        var leakDesktop = new Wave1Desktop
        {
            OnWaitEarlyExit = async (b, _, ct) =>
            {
                sleepOnlyEntered.TrySetResult();
                await sleepOnlyGate.Task.WaitAsync(ct);
                return (b, false, true);
            }
        };

        using var leakSession = new AgentSession(
            leakModel,
            SkydiveWireProtocol.Default,
            leakDesktop,
            new Wave1Overlay(),
            NullTelemetrySink.Instance,
            new Wave1Archive(),
            new Wave1Memory(),
            new AgentSessionOptions { EnableInterCommandPacing = false },
            clock: () => clock);

        var lt1 = leakSession.SubmitTurnAsync("记住以后默认用英文", fromVoice: true);
        await leakEntered1.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var lt2 = leakSession.SubmitTurnAsync("算了", fromVoice: true);
        await leakEntered2.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await lt2;
        await lt1;
        bool noMemoryLeak = leakSession.UnconsolidatedTrajectories.All(r => !r.UserPrompt.Contains("记住以后默认用英文", StringComparison.Ordinal));

        // Sleep-only voice turn ("慢一点" runs `sleep 5000`, zero external actions) interrupted by "上右" STILL coalesces!
        var lt3 = leakSession.SubmitTurnAsync("慢一点", fromVoice: true);
        await leakEntered3.Task.WaitAsync(TimeSpan.FromSeconds(2));
        leakGate3.TrySetResult("sleep 5000\n");
        await sleepOnlyEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var lt4 = leakSession.SubmitTurnAsync("上右", fromVoice: true);
        await leakEntered4.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await lt4;
        await lt3;
        bool sleepOnlyCoalesced = leakTexts[^1].Contains("[Earlier unexecuted voice]: 慢一点\n[Latest voice]: 上右", StringComparison.Ordinal);

        check(noMemoryLeak && sleepOnlyCoalesced,
            "PR47: Cancelled un-acted voice preference never leaks into unconsolidatedTrajectories, and sleep-only voice turn still coalesces");
    }

    // MARK: - PR #47: `sleep <ms> [hard]`, JSON Validation & Clean `wait` Removal (`skydive_31`)

    private static void TestPr47SleepHardSyntaxJsonAndWaitCleanRemoval(Action<bool, string> check)
    {
        bool waitRemoved = !SkydiveWireProtocol.Default.SupportedToolNames.Contains("wait") &&
                           SkydiveWireProtocol.Default.SupportedToolNames.Contains("sleep") &&
                           SkydiveWireProtocol.CanonicalProtocolLabel == "skydive_31" &&
                           !SkydiveWireProtocol.TryParseLine("wait 123.4", out _, out _);

        // `wait` falls through cleanly to prose in resilient reply stream mode
        var resilient = SkydiveWireProtocol.Default.CreateResilientStreamParser();
        var waitResilient = resilient.Feed("wait 123.4\n").Concat(resilient.Finish()).ToList();
        bool waitFallsThroughToProse = waitResilient.Count == 1 && waitResilient[0].Action is ProseNarrationAction { Text: "wait 123.4" };

        // Valid sleep forms (line + JSON)
        bool validSleepForms =
            SkydiveWireProtocol.ParseLine("sleep").Action is SleepAction { Milliseconds: 0, Hard: false } &&
            SkydiveWireProtocol.ParseLine("sleep 1000").Action is SleepAction { Milliseconds: 1000, Hard: false } &&
            SkydiveWireProtocol.ParseLine("sleep 1000 hard").Action is SleepAction { Milliseconds: 1000, Hard: true } &&
            SkydiveWireProtocol.ParseLine("sleep 750 HARD").Action is SleepAction { Milliseconds: 750, Hard: true } &&
            SkydiveWireProtocol.ParseLine("sleep1000 hard").Action is SleepAction { Milliseconds: 1000, Hard: true } &&
            SkydiveWireProtocol.ParseAppActionJson("""{"command":"sleep","ms":1000}""").Action is SleepAction { Milliseconds: 1000, Hard: false } &&
            SkydiveWireProtocol.ParseAppActionJson("""{"command":"sleep","ms":1000,"hard":true}""").Action is SleepAction { Milliseconds: 1000, Hard: true };

        // Invalid line & JSON forms rejected cleanly
        string[] badLines = ["sleep hard", "sleep 1000 foo", "sleep 1000 hard extra", "sleep -10 hard", "sleep 100 200"];
        string[] badJson =
        [
            """{"command":"wait","timestamp":123.4}""",
            """{"command":"sleep","ms":1000,"hard":"yes"}""",
            """{"command":"sleep","ms":1000,"hard":1}""",
            """{"command":"sleep","ms":"1000"}""",
            """{"command":"sleep","milliseconds":"bad"}""",
            """{"command":"sleep","ms":true}"""
        ];
        bool allBadLinesRejected = badLines.All(l => !SkydiveWireProtocol.TryParseLine(l, out _, out _));
        bool allBadJsonRejected = badJson.All(j =>
        {
            try { _ = SkydiveWireProtocol.ParseAppActionJson(j); return false; }
            catch (AssistantException) { return true; }
        });

        check(waitRemoved && waitFallsThroughToProse && validSleepForms && allBadLinesRejected && allBadJsonRejected,
            "PR47: skydive_31 cleanly drops wait (prose fallback in reply mode, rejected in strict/JSON) and validates sleep <ms> [hard] in line & JSON modes");
    }

    private static async Task TestPr47SleepHardBypassSoftEarlyExitTelemetryAndFailActiveTurnAsync(Action<bool, string> check)
    {
        var epochCoord = new TurnEpochCoordinator();
        var telemetry = new RecordingTelemetry();
        var desktop = new Wave1Desktop();
        var waitController = new AdaptiveWaitController(epochCoord, desktop, telemetry, new AgentSessionOptions());

        int pidPolls = 0;
        int thumbPolls = 0;
        int? NextPid() => Interlocked.Increment(ref pidPolls) == 1 ? 100 : 200;
        byte[]? NextThumb()
        {
            int n = Interlocked.Increment(ref thumbPolls);
            var buf = new byte[640];
            Array.Fill(buf, n == 1 ? (byte)20 : (byte)140);
            return buf;
        }

        // 1. Soft sleep 1000ms invokes EarlyExitWaitDetector and exits early with saved_ms > 150
        var softOutcome = await waitController.PerformAdaptiveSleepAsync(1000, hard: false, epochCoord.CurrentEpoch, CancellationToken.None, NextPid, NextThumb);
        var softFields = softOutcome.ToTelemetryFields();
        bool softOk = pidPolls >= 2 && thumbPolls >= 2 &&
                      softOutcome.EarlyExited && softOutcome.ExitReason == SleepExitReason.EarlyExit &&
                      (string?)softFields["requested_mode"] == "soft" &&
                      (string?)softFields["effective_mode"] == "soft" &&
                      (int)softFields["saved_ms"]! > 150;

        // 2. Hard sleep 550ms MUST NEVER invoke PID or thumbnail polling and sleeps full duration
        pidPolls = 0;
        thumbPolls = 0;
        var hardSw = Stopwatch.StartNew();
        var hardOutcome = await waitController.PerformAdaptiveSleepAsync(550, hard: true, epochCoord.CurrentEpoch, CancellationToken.None, NextPid, NextThumb);
        hardSw.Stop();
        var hardFields = hardOutcome.ToTelemetryFields();
        bool hardOk = pidPolls == 0 && thumbPolls == 0 &&
                      hardSw.ElapsedMilliseconds >= 490 &&
                      !hardOutcome.EarlyExited && hardOutcome.ExitReason == SleepExitReason.Completed &&
                      (string?)hardFields["requested_mode"] == "hard" &&
                      (string?)hardFields["effective_mode"] == "hard";

        // 3. Micro-sleep 60ms runs effective_mode=hard without EarlyExitWaitDetector
        pidPolls = 0;
        thumbPolls = 0;
        var microOutcome = await waitController.PerformAdaptiveSleepAsync(60, hard: false, epochCoord.CurrentEpoch, CancellationToken.None, NextPid, NextThumb);
        bool microOk = pidPolls == 0 && thumbPolls == 0 &&
                       !microOutcome.RequestedHard && microOutcome.EffectiveHard &&
                       microOutcome.ExitReason == SleepExitReason.Completed;

        // 4. Hard sleep 2000ms wakes immediately (< 150ms) when TurnEpoch advances
        long epochForCancel = epochCoord.CurrentEpoch;
        var cancelTask = waitController.PerformAdaptiveSleepAsync(2000, hard: true, epochForCancel, CancellationToken.None, NextPid, NextThumb);
        await Task.Delay(35);
        var wakeSw = Stopwatch.StartNew();
        epochCoord.Advance();
        var cancelOutcome = await cancelTask;
        wakeSw.Stop();
        bool cancelOk = wakeSw.ElapsedMilliseconds < 150 && cancelOutcome.ExitReason == SleepExitReason.Cancelled;

        check(softOk && hardOk && microOk && cancelOk,
            $"PR47: PerformAdaptiveSleepAsync enforces soft early-exit (saved={softFields["saved_ms"]}ms), hard bypass ({hardSw.ElapsedMilliseconds}ms), micro-hard, and <150ms cancel ({wakeSw.ElapsedMilliseconds}ms)");

        // 5. AgentSession FailActiveTurnAsync mid-hard-sleep bumps TurnEpoch, aborts immediately, prevents trailing press, and emits skydive_31 + sleep.executed telemetry
        var failTelemetry = new RecordingTelemetry();
        var pressedAfterFail = new List<string>();
        var failDesktop = new Wave1Desktop
        {
            OnExecute = cmd =>
            {
                if (cmd.Action is PressKeysAction p) pressedAfterFail.Add(p.Key);
            }
        };
        var failModel = new Wave1Model((_, _) => Task.FromResult("sleep 2000 hard\npress return\n"));

        using var failSession = new AgentSession(
            failModel,
            SkydiveWireProtocol.Default,
            failDesktop,
            new Wave1Overlay(),
            failTelemetry,
            new Wave1Archive(),
            new Wave1Memory(),
            new AgentSessionOptions { EnableInterCommandPacing = false });

        long epochBefore = failSession.TurnEpoch;
        var runTask = failSession.SubmitTurnAsync("slow action", fromVoice: false);
        await Task.Delay(70);
        var failSw = Stopwatch.StartNew();
        await failSession.FailActiveTurnAsync("Simulated response.failed mid-sleep");
        var rep = await runTask.WaitAsync(TimeSpan.FromSeconds(2));
        failSw.Stop();

        bool protocolTiming31 = failTelemetry.Events.Any(e =>
            e.EventType == "protocol.timing" &&
            e.Fields is not null &&
            Equals(e.Fields["command_protocol"], "skydive_31"));
        bool sleepTelemetryLogged = failTelemetry.Events.Any(e =>
            e.EventType == "sleep.executed" &&
            e.Fields is not null &&
            Equals(e.Fields["requested_mode"], "hard") &&
            Equals(e.Fields["exit_reason"], "cancelled"));

        check(failSession.TurnEpoch > epochBefore &&
              failSw.ElapsedMilliseconds < 250 &&
              pressedAfterFail.Count == 0 &&
              rep.Interrupted &&
              protocolTiming31 &&
              sleepTelemetryLogged,
            "PR47: FailActiveTurnAsync mid-hard-sleep bumps epoch, wakes immediately, prevents trailing commands, and emits skydive_31 + sleep.executed telemetry");
    }

    // MARK: - PR #47: Hardened Search Launcher Pre-Hotkey Snapshot Guard 2 & Cross-Turn Persistence

    private static async Task TestPr47SearchLauncherPreHotkeySnapshotGuard2AndCrossTurnPersistenceAsync(Action<bool, string> check)
    {
        // 1. Pure Guard 2 truth table
        bool truthTableOk =
            SessionCaptureCoordinator.IsSearchLauncherVisibleAfterHotkey(
                SearchLauncherWindowSnapshot.Empty,
                new SearchLauncherWindowSnapshot(new HashSet<nint>(), new HashSet<nint>([1042]))) &&
            !SessionCaptureCoordinator.IsSearchLauncherVisibleAfterHotkey(
                new SearchLauncherWindowSnapshot(new HashSet<nint>(), new HashSet<nint>([9001])),
                new SearchLauncherWindowSnapshot(new HashSet<nint>(), new HashSet<nint>([9001]))) &&
            SessionCaptureCoordinator.IsSearchLauncherVisibleAfterHotkey(
                new SearchLauncherWindowSnapshot(new HashSet<nint>(), new HashSet<nint>([9001])),
                new SearchLauncherWindowSnapshot(new HashSet<nint>(), new HashSet<nint>([9001, 1042]))) &&
            SessionCaptureCoordinator.IsSearchLauncherVisibleAfterHotkey(
                new SearchLauncherWindowSnapshot(new HashSet<nint>([88]), new HashSet<nint>()),
                new SearchLauncherWindowSnapshot(new HashSet<nint>([88]), new HashSet<nint>())) &&
            !SessionCaptureCoordinator.IsSearchLauncherVisibleAfterHotkey(
                null,
                new SearchLauncherWindowSnapshot(new HashSet<nint>(), new HashSet<nint>([1042]))) &&
            SessionCaptureCoordinator.IsSearchLauncherVisibleAfterHotkey(
                null,
                new SearchLauncherWindowSnapshot(new HashSet<nint>([88]), new HashSet<nint>()));

        check(truthTableOk,
            "PR47: Guard 2 IsSearchLauncherVisibleAfterHotkey passes fresh/classic opens, rejects pre-existing overlay, and fails closed when preSnapshot is null");

        // 2. End-to-end AgentSession: pre-existing overlay [9001] + transient null poll + cross-turn continuation persistence
        var typedTexts = new List<string>();
        int pollIdx = 0;
        var desktop = new Wave1Desktop
        {
            OnExecute = cmd =>
            {
                if (cmd.Action is TextAction t) typedTexts.Add(t.Literal);
            },
            SnapshotProvider = () =>
            {
                int n = Interlocked.Increment(ref pollIdx);
                // Call 1 (pre-hotkey): [9001]; Call 2 (poll 0): transient null; Call 3+: [9001]
                if (n == 2) return (true, null);
                return (true, new SearchLauncherWindowSnapshot(new HashSet<nint>(), new HashSet<nint>([9001])));
            }
        };

        var model = new Wave1Model(
            (_, _) => Task.FromResult("hotkey search\nsleep 20\n"),
            (_, _) => Task.FromResult("text Notes\npress return\n"),
            (_, _) => Task.FromResult("say \"aborted safely\"\ndone\n"));

        using (var session = new AgentSession(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            new Wave1Overlay(),
            NullTelemetrySink.Instance,
            new Wave1Archive(),
            new Wave1Memory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                SearchLauncherVerificationTimeoutMs = 60,
                SearchLauncherVerificationPollIntervalMs = 15
            }))
        {
            var rep = await session.SubmitTurnAsync("open notes", fromVoice: false);
            bool abortedCrossTurn = rep.Completed && typedTexts.Count == 0 &&
                                    model.UserTexts.Count >= 3 &&
                                    model.UserTexts[2].Contains(SessionCaptureCoordinator.SearchLauncherVerificationFailureDiagnostic, StringComparison.Ordinal);
            check(abortedCrossTurn,
                "PR47: Pre-hotkey launcher snapshot survives continuation turns and transient null polls without false positive on pre-existing overlay");
        }

        // 3. End-to-end fail-closed when pre-hotkey snapshot is null
        typedTexts.Clear();
        int nilPreIdx = 0;
        var nilPreDesktop = new Wave1Desktop
        {
            OnExecute = cmd =>
            {
                if (cmd.Action is TextAction t) typedTexts.Add(t.Literal);
            },
            SnapshotProvider = () =>
            {
                int n = Interlocked.Increment(ref nilPreIdx);
                return n == 1
                    ? (true, null)
                    : (true, new SearchLauncherWindowSnapshot(new HashSet<nint>(), new HashSet<nint>([1042])));
            }
        };
        var nilPreModel = new Wave1Model(
            (_, _) => Task.FromResult("hotkey search\ntext Notes\n"),
            (_, _) => Task.FromResult("say \"failed closed\"\ndone\n"));

        using (var session = new AgentSession(
            nilPreModel,
            SkydiveWireProtocol.Default,
            nilPreDesktop,
            new Wave1Overlay(),
            NullTelemetrySink.Instance,
            new Wave1Archive(),
            new Wave1Memory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                SearchLauncherVerificationTimeoutMs = 60,
                SearchLauncherVerificationPollIntervalMs = 15
            }))
        {
            var rep = await session.SubmitTurnAsync("open notes", fromVoice: false);
            check(rep.Completed && typedTexts.Count == 0 &&
                  nilPreModel.UserTexts.Count >= 2 &&
                  nilPreModel.UserTexts[1].Contains(SessionCaptureCoordinator.SearchLauncherVerificationFailureDiagnostic, StringComparison.Ordinal),
                "PR47: Null pre-hotkey search launcher snapshot fails closed for modern overlays and aborts trailing text");
        }
    }

    // MARK: - Test Doubles

    private sealed class InkValidatingOverlay : IOverlayPresenter
    {
        private readonly InkLayerEngine _ink = new(1280, 720);
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct)
        {
            if (command.Action is DrawShapeAction shape && InkLayerEngine.TryParsePenTool(shape.Kind, out var tool))
            {
                var pts = shape.InkPoints ?? shape.Points.Select(static p => new InkPoint(p.X, p.Y)).ToArray();
                _ = _ink.Execute(new InkCommandRequest(tool, shape.Gesture, pts, shape.Color, shape.StrokeWidth));
            }
            return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        }
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class RecordingTelemetry : ITelemetrySink
    {
        public string? TelemetryDirectory => null;
        public List<(string EventType, int Turn, IReadOnlyDictionary<string, object?>? Fields)> Events { get; } = [];
        public void RecordEvent(string eventType, int turn, IReadOnlyDictionary<string, object?>? fields = null)
        {
            lock (Events) Events.Add((eventType, turn, fields));
        }
        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class Wave1Model(params Func<ModelTurnRequest, CancellationToken, Task<string>>[] steps) : IAgentModelClient
    {
        private int _idx;
        public List<string> UserTexts { get; } = [];
        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            UserTexts.Add(request.UserText);
            int i = Math.Min(_idx++, steps.Length - 1);
            string text = await steps[i](request, ct);
            onTextDelta(text);
            return new ModelTurnOutcome(text, $"resp_w1_{i}", "completed", true);
        }
        public void ResetConversation() => _idx = 0;
    }

    private sealed class Wave1Desktop : IDesktopEnvironment
    {
        public Action<WireCommand>? OnExecute { get; set; }
        public Func<CapturedFrame, int, CancellationToken, Task<(CapturedFrame, bool, bool)>>? OnWaitEarlyExit { get; set; }
        public Func<(bool Active, SearchLauncherWindowSnapshot? Snapshot)>? SnapshotProvider { get; set; }
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "Window";
        public IReadOnlyList<string> HeldInputs => [];
        public (bool Active, SearchLauncherWindowSnapshot? Snapshot) CaptureSearchLauncherSnapshot() =>
            SnapshotProvider is not null ? SnapshotProvider() : (false, null);
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, FakeJpeg, 1280, 720, new PixelRect(0, 0, 1920, 1080), 101, 1, ActiveAppName, ActiveWindowTitle));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForEarlyExitAsync(CapturedFrame baseline, int waitMs, CancellationToken ct) =>
            OnWaitEarlyExit is not null ? OnWaitEarlyExit(baseline, waitMs, ct) : Task.FromResult((baseline, false, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            OnExecute?.Invoke(command);
            return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true));
        }
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class Wave1Overlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class Wave1Archive : IScreenArchive
    {
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => 1;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class Wave1Memory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => "ok";
    }
}
