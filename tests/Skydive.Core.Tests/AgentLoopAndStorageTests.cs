using System.Globalization;
using System.Text;
using System.Text.Json;
using Skydive.Core;

namespace Skydive.Core.Tests;

public static class AgentLoopAndStorageTests
{
    private static readonly byte[] CleanJpegA = [0xFF, 0xD8, 0xAA, 0x01, 0xFF, 0xD9];
    private static readonly byte[] CleanJpegB = [0xFF, 0xD8, 0xBB, 0x02, 0xFF, 0xD9];
    private static readonly byte[] CrosshairJpegMarker = [0xFF, 0xD8, 0xCC, 0x99, 0xFF, 0xD9];

    public static async Task RunAsync(Action<bool, string> check)
    {
        await TestMultiStepClosedLoopAsync(check);
        await TestAnchorZoomWaitMemoryAndRecallAsync(check);
        await TestAntiPrematureStopAsync(check);
        await TestBatchFailureTruncationAndHeldInputsAsync(check);
        await TestUserTakeoverAsync(check);
        await TestBargeInInterruptAndResetAsync(check);
        await TestPermissionDenialAsync(check);
        await TestBudgetExhaustionAsync(check);
        await TestVoicePrefetchReuseAndExpiryAsync(check);
        await TestTelemetryLoggerAsync(check);
        TestScreenHistoryArchive(check);
        TestVFSMemoryStore(check);
    }

    private static async Task TestMultiStepClosedLoopAsync(Action<bool, string> check)
    {
        using var tempDir = new TempTestDir();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero));
        var wire = new FakeWireProtocol();
        var desktop = new FakeDesktopEnvironment(clock);
        var overlay = new FakeOverlayPresenter();
        var archive = new ScreenHistoryArchive(Path.Combine(tempDir.Path, "archive"), clock: clock.Now);
        var memory = new VFSMemoryStore(Path.Combine(tempDir.Path, "memory"));
        using var telemetry = new TelemetryLogger(Path.Combine(tempDir.Path, "telemetry"), saveFrames: true, sessionId: "loop1");

        var crosshairCalls = new List<(double X, double Y, int W, int H)>();
        byte[] Annotate(byte[] jpeg, int w, int h, double x, double y)
        {
            crosshairCalls.Add((x, y, w, h));
            return CrosshairJpegMarker.ToArray();
        }

        var model = new FakeModelClient(
            (_, _) => Task.FromResult("move 100,200\nclick left\n"),
            (_, _) => Task.FromResult("say \"Clicked the submit button.\"\ndone\n"));

        using var session = new AgentSession(
            model, wire, desktop, overlay, telemetry, archive, memory,
            new AgentSessionOptions { MaxStepsPerTurn = 8, PointerMarkerEnabled = true },
            crosshairAnnotator: Annotate,
            clock: clock.Now);

        var sayEvents = new List<string>();
        session.SayUpdated += sayEvents.Add;

        AgentTurnReport report = await session.SubmitTurnAsync("Click submit", fromVoice: false);

        check(report.Completed && !report.Interrupted && !report.BudgetExhausted &&
              report.StepsExecuted == 2 && report.ToolCallsExecuted == 2 &&
              report.FinalSay == "Clicked the submit button." && report.StopReason == "completed",
            "closed loop completes in 2 steps with final say");

        check(desktop.RestoreFocusCalls == 1,
            "text turn restores external focus before capture");

        check(model.Requests.Count == 2 &&
              !model.Requests[0].IsContinuation &&
              model.Requests[1].IsContinuation &&
              model.Requests[1].UserText.Contains("[WIRE_RESULTS]", StringComparison.Ordinal),
            "continuation turn passes [WIRE_RESULTS] and IsContinuation=true");

        check(crosshairCalls.Count == 1 && crosshairCalls[0] == (100, 200, 1280, 720),
            "crosshair annotator invoked at landed click image point");

        check(model.Requests[1].Images.Count == 1 &&
              model.Requests[1].Images[0].Jpeg.SequenceEqual(CrosshairJpegMarker),
            "continuation image contains crosshair-annotated JPEG");

        var archivedPost = archive.RecallFrames(new RecallScreenAction("frames", FrameNumbers: [2]));
        check(archivedPost.Count == 1 && !archivedPost[0].Jpeg.SequenceEqual(CrosshairJpegMarker),
            "clean archived post-action frame is not mutated by crosshair annotator");

        check(overlay.CursorCalls.Count == 2 &&
              overlay.CursorCalls[0].ClickPulse == false &&
              overlay.CursorCalls[1].ClickPulse == true &&
              overlay.HideCursorCalls >= 1,
            "agent cursor shows move, pulses on click, and hides on turn exit");

        check(sayEvents.SequenceEqual(["Clicked the submit button."]) &&
              session.Snapshot.State == AgentSessionState.Idle,
            "SayUpdated emitted final answer and snapshot returned to Idle");
    }

    private static async Task TestAnchorZoomWaitMemoryAndRecallAsync(Action<bool, string> check)
    {
        using var tempDir = new TempTestDir();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 22, 10, 5, 0, TimeSpan.Zero));
        var wire = new FakeWireProtocol();
        var desktop = new FakeDesktopEnvironment(clock);
        var overlay = new FakeOverlayPresenter();
        var archive = new ScreenHistoryArchive(Path.Combine(tempDir.Path, "archive"), clock: clock.Now);
        var memory = new VFSMemoryStore(Path.Combine(tempDir.Path, "memory"));

        // 1. Anchor tracking within same window vs invalidation on window switch mid-batch.
        desktop.OnAfterExecute = (cmd, env) =>
        {
            if (cmd.Action is MoveAction && env.ExecutedCommands.Count == 1)
            {
                // Keep same window for first move -> click.
            }
            else if (cmd.Action is MoveAction && env.ExecutedCommands.Count >= 3)
            {
                // Simulate unexpected window switch right after second move.
                env.ActiveAppName = "OtherApp";
                env.ActiveWindowTitle = "Popup";
            }
        };

        var model = new FakeModelClient(
            (_, _) => Task.FromResult("move 120,240\nclick\nmove 300,400\nclick\n"),
            (_, _) => Task.FromResult("say \"done\"\ndone\n"));

        using (var session = new AgentSession(model, wire, desktop, overlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            await session.SubmitTurnAsync("anchor test", fromVoice: true);
        }

        check(desktop.ReceivedAnchors.Count == 4 &&
              desktop.ReceivedAnchors[1].Pixel == new DesktopPixel(120, 240) &&
              desktop.ReceivedAnchors[3].Pixel is null,
            "anchor persists from move to click in same window and invalidates on window change");

        // 2. Consecutive zooms map ROI against full frame (never compounding).
        var zoomDesktop = new FakeDesktopEnvironment(clock);
        var zoomModel = new FakeModelClient(
            (_, _) => Task.FromResult("zoom 100 100 500 400\nzoom 600 200 1000 500\n"),
            (_, _) => Task.FromResult("say \"zoomed\"\ndone\n"));

        using (var session = new AgentSession(zoomModel, wire, zoomDesktop, overlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            await session.SubmitTurnAsync("zoom twice", fromVoice: true);
        }

        check(zoomDesktop.CaptureRois.Count == 3 &&
              zoomDesktop.CaptureRois[0] is null &&
              zoomDesktop.CaptureRois[1] == new PixelRect(100, 100, 400, 300) &&
              zoomDesktop.CaptureRois[2] == new PixelRect(600, 200, 400, 300),
            "consecutive zooms map ROI directly against full frame and never compound");

        // 3. Wait early exit + memory read/patch + recall_screen (zero desktop execution, recalledOnly=true).
        var toolDesktop = new FakeDesktopEnvironment(clock) { SettleChanged = true };
        var toolWire = new FakeWireProtocol();
        var toolModel = new FakeModelClient(
            (_, _) => Task.FromResult("patch_memory prefs.md append theme=dark\nread_memory prefs.md\n"),
            (_, _) => Task.FromResult("sleep 250\n"),
            (_, _) => Task.FromResult("recall_screen frames 1\n"),
            (_, _) => Task.FromResult("say \"All non-desktop tools succeeded.\"\ndone\n"));

        using (var session = new AgentSession(toolModel, toolWire, toolDesktop, overlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            AgentTurnReport r = await session.SubmitTurnAsync("memory sleep recall", fromVoice: true);
            check(r.Completed && r.StepsExecuted == 4 && toolDesktop.ExecutedCommands.Count == 0,
                "memory, sleep, and recall_screen execute with zero desktop input actions");
        }

        check(toolDesktop.WaitCalls.Count == 1 && toolDesktop.WaitCalls[0] == 250,
            "sleep delegates to WaitForEarlyExitAsync with requested duration");

        check(memory.ReadMemory("prefs.md").Contains("theme=dark", StringComparison.Ordinal) &&
              toolWire.FormatCalls.Count == 3 &&
              toolWire.FormatCalls[0].HasScreenshot == false &&
              toolWire.FormatCalls[2].RecalledOnly == true &&
              toolWire.FormatCalls[2].ScreenshotCount == 1,
            "memory patch/read and recall_screen pass accurate screenshot and recalledOnly flags");
    }

    private static async Task TestAntiPrematureStopAsync(Action<bool, string> check)
    {
        using var tempDir = new TempTestDir();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 22, 10, 10, 0, TimeSpan.Zero));
        var wire = new FakeWireProtocol();
        var desktop = new FakeDesktopEnvironment(clock);
        var overlay = new FakeOverlayPresenter();
        var archive = new ScreenHistoryArchive(Path.Combine(tempDir.Path, "archive"), clock: clock.Now);
        var memory = new VFSMemoryStore(Path.Combine(tempDir.Path, "memory"));

        // Case 1: desktop action + say + done in same batch -> say suppressed, continuation forced.
        var model1 = new FakeModelClient(
            (_, _) => Task.FromResult("move 50,50\nclick\nsay \"Premature claim\"\ndone\n"),
            (_, _) => Task.FromResult("say \"Verified after screenshot.\"\ndone\n"));

        var sayLog1 = new List<string>();
        using (var session = new AgentSession(model1, wire, desktop, overlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            session.SayUpdated += sayLog1.Add;
            AgentTurnReport r = await session.SubmitTurnAsync("click safely", fromVoice: true);
            check(r.Completed && r.StepsExecuted == 2 && r.FinalSay == "Verified after screenshot.",
                "anti-premature-stop forces continuation after desktop action + say + done");
            check(!sayLog1.Contains("Premature claim") && sayLog1.Contains("Verified after screenshot."),
                "premature say after desktop action is never emitted to SayUpdated");
        }

        // Case 2: say BEFORE desktop action -> premature live say is cleared when desktop command arrives.
        var model2 = new FakeModelClient(
            (_, _) => Task.FromResult("say \"Early guess\"\nmove 10,10\nclick\ndone\n"),
            (_, _) => Task.FromResult("say \"Confirmed.\"\ndone\n"));

        var sayLog2 = new List<string>();
        using (var session = new AgentSession(model2, wire, desktop, overlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            session.SayUpdated += sayLog2.Add;
            AgentTurnReport r = await session.SubmitTurnAsync("say before move", fromVoice: true);
            check(r.Completed && r.StepsExecuted == 2 && sayLog2.Contains(string.Empty) && sayLog2[^1] == "Confirmed.",
                "premature say before desktop action is cleared before continuation");
        }

        // Case 3: pure overlay + say + done -> ends in 1 step with live say.
        var model3 = new FakeModelClient(
            (_, _) => Task.FromResult("highlight 10 10 100 100\nshow_card Tip|Click here\nsay \"Look at the highlight!\"\ndone\n"));

        var sayLog3 = new List<string>();
        using (var session = new AgentSession(model3, wire, desktop, overlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            session.SayUpdated += sayLog3.Add;
            AgentTurnReport r = await session.SubmitTurnAsync("point it out", fromVoice: true);
            check(r.Completed && r.StepsExecuted == 1 && r.ToolCallsExecuted == 2 &&
                  sayLog3.SequenceEqual(["Look at the highlight!"]),
                "pure overlay + say + done completes in 1 step with live SayUpdated");
        }

        // Case 4: failed overlay + say + done -> clears live say and forces continuation.
        var failingOverlay = new FakeOverlayPresenter { FailNext = true };
        var model4 = new FakeModelClient(
            (_, _) => Task.FromResult("highlight 10 10 100 100\nsay \"Shown!\"\ndone\n"),
            (_, _) => Task.FromResult("say \"Overlay failed, recovered.\"\ndone\n"));

        var sayLog4 = new List<string>();
        using (var session = new AgentSession(model4, wire, desktop, failingOverlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            session.SayUpdated += sayLog4.Add;
            AgentTurnReport r = await session.SubmitTurnAsync("overlay fail", fromVoice: true);
            check(r.Completed && r.StepsExecuted == 2 && r.FinalSay == "Overlay failed, recovered." &&
                  sayLog4.Contains(string.Empty),
                "failed overlay clears premature live say, suppresses terminal done, and forces continuation");
        }

        // Case 5: plain text response without Wire commands completes cleanly.
        var model5 = new FakeModelClient((_, _) => Task.FromResult("Just a plain text reply."));
        using (var session = new AgentSession(model5, wire, desktop, overlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            AgentTurnReport r = await session.SubmitTurnAsync("hello", fromVoice: true);
            check(r.Completed && r.StepsExecuted == 1 && r.FinalSay == "Just a plain text reply.",
                "plain text reply without Wire commands completes cleanly");
        }
    }

    private static async Task TestBatchFailureTruncationAndHeldInputsAsync(Action<bool, string> check)
    {
        using var tempDir = new TempTestDir();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 22, 10, 15, 0, TimeSpan.Zero));
        var wire = new FakeWireProtocol();
        var desktop = new FakeDesktopEnvironment(clock) { FailClick = true };
        var overlay = new FakeOverlayPresenter();
        var archive = new ScreenHistoryArchive(Path.Combine(tempDir.Path, "archive"), clock: clock.Now);
        var memory = new VFSMemoryStore(Path.Combine(tempDir.Path, "memory"));

        // Step 0: hold left succeeds, click fails -> text & release must NEVER execute -> held inputs released outside queue!
        var model1 = new FakeModelClient(
            (_, _) => Task.FromResult("hold left\nclick\ntext never_typed\nrelease\n"),
            (_, _) => Task.FromResult("say \"Recovered from failed click.\"\ndone\n"));

        using (var session = new AgentSession(model1, wire, desktop, overlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            AgentTurnReport r = await session.SubmitTurnAsync("drag and fail", fromVoice: true);
            check(r.Completed && r.StepsExecuted == 2,
                "turn continues and recovers after batch failure truncation");
            check(desktop.ExecutedCommands.Count == 2 &&
                  desktop.ExecutedCommands[0].ToolName == "hold" &&
                  desktop.ExecutedCommands[1].ToolName == "click",
                "commands after failing step in batch never execute");
            check(desktop.ReleaseAllCalls >= 1 && desktop.HeldInputs.Count == 0,
                "held inputs released out-of-queue after batch failure truncation");
        }

        // Multi-step intentional hold stays held across healthy continuation, then released in finally on turn exit!
        var desktop2 = new FakeDesktopEnvironment(clock);
        var wire2 = new FakeWireProtocol();
        var model2 = new FakeModelClient(
            (_, _) => Task.FromResult("hold shift\n"),
            (_, _) => Task.FromResult("say \"Done holding\"\ndone\n"));

        using (var session = new AgentSession(model2, wire2, desktop2, overlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            AgentTurnReport r = await session.SubmitTurnAsync("hold across step", fromVoice: true);
            check(r.Completed &&
                  wire2.FormatCalls.Count == 1 &&
                  wire2.FormatCalls[0].HeldInputs.SequenceEqual(["shift"]) &&
                  desktop2.ReleaseAllCalls >= 1 &&
                  desktop2.HeldInputs.Count == 0,
                "intentional hold persists into continuation results and always releases in finally on exit");
        }

        // MaxContinuationScreenshots caps attachments while preserving latest settled frame.
        var capDesktop = new FakeDesktopEnvironment(clock);
        for (int i = 0; i < 4; i++)
            archive.RecordFrame(CleanJpegA, 640, 360, "App", $"Win{i}", "snap", "");

        var capModel = new FakeModelClient(
            (_, _) => Task.FromResult("recall_screen frames 1,2,3\nsee_screen\nmove 10,10\nclick\n"),
            (_, _) => Task.FromResult("say \"capped\"\ndone\n"));

        using (var session = new AgentSession(
            capModel, wire, capDesktop, overlay, NullTelemetrySink.Instance, archive, memory,
            new AgentSessionOptions { MaxContinuationScreenshots = 2 },
            clock: clock.Now))
        {
            await session.SubmitTurnAsync("cap test", fromVoice: true);
            check(capModel.Requests[1].Images.Count == 2 &&
                  capModel.Requests[1].Images[^1].Caption.Contains("click=(10,10)", StringComparison.Ordinal),
                "MaxContinuationScreenshots caps attachments and always retains latest settled frame");
        }
    }

    private static async Task TestUserTakeoverAsync(Action<bool, string> check)
    {
        using var tempDir = new TempTestDir();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 22, 10, 20, 0, TimeSpan.Zero));
        var wire = new FakeWireProtocol();
        var overlay = new FakeOverlayPresenter();
        var archive = new ScreenHistoryArchive(Path.Combine(tempDir.Path, "archive"), clock: clock.Now);
        var memory = new VFSMemoryStore(Path.Combine(tempDir.Path, "memory"));

        // Case 1: our own actions advance LastInputTick -> must NOT false-positive as user takeover.
        var selfDesktop = new FakeDesktopEnvironment(clock) { AdvanceTickOnOwnAction = true };
        var selfModel = new FakeModelClient(
            (_, _) => Task.FromResult("move 20,30\nclick\ntext hello\n"),
            (_, _) => Task.FromResult("say \"All three ran.\"\ndone\n"));

        using (var session = new AgentSession(selfModel, wire, selfDesktop, overlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            AgentTurnReport r = await session.SubmitTurnAsync("own actions", fromVoice: true);
            check(r.Completed && !r.Interrupted && selfDesktop.ExecutedCommands.Count == 3,
                "own injected desktop actions updating input tick do not trigger user takeover");
        }

        // Case 2: user moves mouse mid-batch (after hold + move completed, before click) -> abort immediately + release held inputs!
        var takeoverDesktop = new FakeDesktopEnvironment(clock) { AdvanceTickOnOwnAction = true };
        var takeoverOverlay = new FakeOverlayPresenter
        {
            OnShowCursor = (_, clickPulse) =>
            {
                if (!clickPulse)
                {
                    // Simulate physical user moving mouse right after move finished and baseline tick was recorded.
                    takeoverDesktop.SimulateUserInput();
                }
            }
        };

        var takeoverModel = new FakeModelClient(
            (_, _) => Task.FromResult("hold left\nmove 100,100\nclick\ntext never\n"));

        using (var session = new AgentSession(takeoverModel, wire, takeoverDesktop, takeoverOverlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            AgentTurnReport r = await session.SubmitTurnAsync("user takes over", fromVoice: true);
            check(r.Interrupted && !r.Completed && r.StopReason == "user.interrupted",
                "user input tick change mid-batch triggers user.interrupted abort");
            check(takeoverDesktop.ExecutedCommands.Count == 2 &&
                  takeoverDesktop.ReleaseAllCalls >= 1 &&
                  takeoverDesktop.HeldInputs.Count == 0 &&
                  session.Snapshot.State == AgentSessionState.Interrupted,
                "user takeover executes zero further actions and releases held inputs");
        }

        // Case 3: user takes over between step 0 and step 1 (while model is thinking) -> step 1 executes 0 desktop actions!
        var betweenStepDesktop = new FakeDesktopEnvironment(clock) { AdvanceTickOnOwnAction = true };
        var betweenStepModel = new FakeModelClient(
            (_, _) => Task.FromResult("move 10,20\n"),
            (_, _) =>
            {
                betweenStepDesktop.SimulateUserInput();
                return Task.FromResult("click\n");
            });

        using (var session = new AgentSession(betweenStepModel, wire, betweenStepDesktop, overlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            AgentTurnReport r = await session.SubmitTurnAsync("takeover between steps", fromVoice: true);
            check(r.Interrupted && r.StopReason == "user.interrupted" && betweenStepDesktop.ExecutedCommands.Count == 1,
                "user input tick change between steps aborts next step before any desktop action runs");
        }
    }

    private static async Task TestBargeInInterruptAndResetAsync(Action<bool, string> check)
    {
        using var tempDir = new TempTestDir();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 22, 10, 25, 0, TimeSpan.Zero));
        var wire = new FakeWireProtocol();
        var desktop = new FakeDesktopEnvironment(clock);
        var overlay = new FakeOverlayPresenter();
        var archive = new ScreenHistoryArchive(Path.Combine(tempDir.Path, "archive"), clock: clock.Now);
        var memory = new VFSMemoryStore(Path.Combine(tempDir.Path, "memory"));

        // Case 1: Barge-in cancels Turn 1 immediately, increments TurnEpoch, executes 0 late actions from Turn 1, Turn 2 completes!
        var turn1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bargeModel = new FakeModelClient(
            async (_, ct) =>
            {
                turn1Entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return "move 99,99\nclick\n";
            },
            (_, _) => Task.FromResult("say \"Turn 2 won.\"\ndone\n"));

        using (var session = new AgentSession(bargeModel, wire, desktop, overlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            long epochBefore = session.TurnEpoch;
            Task<AgentTurnReport> turn1Task = session.SubmitTurnAsync("first slow turn", fromVoice: true);
            await turn1Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            long epochDuringTurn1 = session.TurnEpoch;

            AgentTurnReport turn2 = await session.SubmitTurnAsync("second urgent turn", fromVoice: true);
            AgentTurnReport turn1 = await turn1Task.WaitAsync(TimeSpan.FromSeconds(3));

            check(epochDuringTurn1 == epochBefore + 1 && session.TurnEpoch == epochDuringTurn1 + 1,
                "barge-in increments TurnEpoch for each submitted turn");
            check(turn1.Interrupted && !turn1.Completed && turn1.StopReason == "new_turn",
                "barge-in immediately cancels in-flight Turn 1 with new_turn reason");
            check(turn2.Completed && !turn2.Interrupted && turn2.FinalSay == "Turn 2 won." &&
                  desktop.ExecutedCommands.Count == 0,
                "barge-in runs Turn 2 cleanly with zero late actions from Turn 1");
        }

        // Case 2: Explicit InterruptAsync while turn is running + held inputs active.
        var interruptDesktop = new FakeDesktopEnvironment(clock);
        var step2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interruptModel = new FakeModelClient(
            (_, _) => Task.FromResult("hold ctrl\n"),
            async (_, ct) =>
            {
                step2Entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return "click\n";
            });

        using (var session = new AgentSession(interruptModel, wire, interruptDesktop, overlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            Task<AgentTurnReport> running = session.SubmitTurnAsync("hold then stop", fromVoice: true);
            await step2Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            long epochBeforeInterrupt = session.TurnEpoch;

            await session.InterruptAsync("user_stop");
            AgentTurnReport stopped = await running.WaitAsync(TimeSpan.FromSeconds(3));

            check(stopped.Interrupted && stopped.StopReason == "user_stop" &&
                  session.TurnEpoch > epochBeforeInterrupt &&
                  interruptDesktop.HeldInputs.Count == 0 &&
                  interruptDesktop.ReleaseAllCalls >= 1 &&
                  session.Snapshot.State == AgentSessionState.Interrupted,
                "InterruptAsync cancels turn, increments epoch, releases held inputs, and updates snapshot");
        }

        // Case 3: ResetSession interrupts active turn and resets model conversation.
        var resetEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resetModel = new FakeModelClient(
            async (_, ct) =>
            {
                resetEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return "say \"never\"\ndone\n";
            });

        using (var session = new AgentSession(resetModel, wire, desktop, overlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            Task<AgentTurnReport> active = session.SubmitTurnAsync("reset me", fromVoice: true);
            await resetEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            session.ResetSession();
            AgentTurnReport cancelled = await active.WaitAsync(TimeSpan.FromSeconds(3));

            check(cancelled.Interrupted && resetModel.ResetCount == 1 &&
                  session.Snapshot.State == AgentSessionState.Idle,
                "ResetSession interrupts active turn, resets model conversation, and restores Idle snapshot");
        }
    }

    private static async Task TestPermissionDenialAsync(Action<bool, string> check)
    {
        using var tempDir = new TempTestDir();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 22, 10, 30, 0, TimeSpan.Zero));
        var wire = new FakeWireProtocol();
        var desktop = new FakeDesktopEnvironment(clock);
        var overlay = new FakeOverlayPresenter();
        var archive = new ScreenHistoryArchive(Path.Combine(tempDir.Path, "archive"), clock: clock.Now);
        var memory = new VFSMemoryStore(Path.Combine(tempDir.Path, "memory"));

        // Case 1: DesktopControlEnabled = false -> zero desktop execution + explicit permission.denied!
        var model1 = new FakeModelClient(
            (_, _) => Task.FromResult("move 10,20\nclick\n"),
            (_, _) => Task.FromResult("say \"Desktop control is disabled.\"\ndone\n"));

        using (var session = new AgentSession(model1, wire, desktop, overlay, NullTelemetrySink.Instance, archive, memory, clock: clock.Now))
        {
            session.DesktopControlEnabled = false;
            AgentTurnReport r = await session.SubmitTurnAsync("try clicking", fromVoice: true);

            check(desktop.ExecutedCommands.Count == 0 && r.Completed && r.ToolCallsExecuted == 0,
                "DesktopControlEnabled=false executes zero desktop commands");
            check(wire.FormatCalls.Count == 1 &&
                  wire.FormatCalls[0].Results.Count == 1 &&
                  !wire.FormatCalls[0].Results[0].Ok &&
                  wire.FormatCalls[0].Results[0].SummaryJson.Contains("permission.denied", StringComparison.Ordinal),
                "DesktopControlEnabled=false reports explicit permission.denied in wire results");
            check(!wire.PromptEnabledTools[0].Contains("click", StringComparer.OrdinalIgnoreCase) &&
                  !wire.PromptEnabledTools[0].Contains("move", StringComparer.OrdinalIgnoreCase),
                "DesktopControlEnabled=false omits desktop tools from system prompt");
        }

        // Case 2: ScreenAccessEnabled = false with RequireScreenAccessForDesktop = true -> no auto-capture + permission.denied.
        var desktop2 = new FakeDesktopEnvironment(clock);
        var wire2 = new FakeWireProtocol();
        var model2 = new FakeModelClient(
            (_, _) => Task.FromResult("see_screen\n"),
            (_, _) => Task.FromResult("move 5,5\n"),
            (_, _) => Task.FromResult("say \"Screen access off.\"\ndone\n"));

        using (var session = new AgentSession(
            model2, wire2, desktop2, overlay, NullTelemetrySink.Instance, archive, memory,
            new AgentSessionOptions { RequireScreenAccessForDesktop = true },
            clock: clock.Now))
        {
            session.ScreenAccessEnabled = false;
            AgentTurnReport r = await session.SubmitTurnAsync("look and click", fromVoice: true);

            check(desktop2.CaptureCount == 0 && desktop2.ExecutedCommands.Count == 0 && r.Completed &&
                  wire2.FormatCalls.Count == 2 &&
                  wire2.FormatCalls[0].Results[0].SummaryJson.Contains("permission.denied", StringComparison.Ordinal) &&
                  wire2.FormatCalls[1].Results[0].SummaryJson.Contains("permission.denied", StringComparison.Ordinal),
                "ScreenAccessEnabled=false blocks auto-capture, see_screen, and desktop actions with permission.denied");
        }
    }

    private static async Task TestBudgetExhaustionAsync(Action<bool, string> check)
    {
        using var tempDir = new TempTestDir();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 22, 10, 35, 0, TimeSpan.Zero));
        var wire = new FakeWireProtocol();
        var desktop = new FakeDesktopEnvironment(clock);
        var overlay = new FakeOverlayPresenter();
        var archive = new ScreenHistoryArchive(Path.Combine(tempDir.Path, "archive"), clock: clock.Now);
        var memory = new VFSMemoryStore(Path.Combine(tempDir.Path, "memory"));

        // MaxStepsPerTurn = 2; model keeps trying actions even on the summary-only turn!
        var model1 = new FakeModelClient(
            (_, _) => Task.FromResult("move 10,10\n"),
            (_, _) => Task.FromResult("click\n"),
            (_, _) => Task.FromResult("click\nsay \"Ran out of steps after clicking.\"\ndone\n"));

        using (var session = new AgentSession(
            model1, wire, desktop, overlay, NullTelemetrySink.Instance, archive, memory,
            new AgentSessionOptions { MaxStepsPerTurn = 2 },
            clock: clock.Now))
        {
            AgentTurnReport r = await session.SubmitTurnAsync("keep going", fromVoice: true);

            check(r.BudgetExhausted && !r.Completed && !r.Interrupted &&
                  r.StepsExecuted == 2 && r.StopReason == "budget_exhausted",
                "budget exhaustion triggers after MaxStepsPerTurn=2");
            check(desktop.ExecutedCommands.Count == 2 && r.ToolCallsExecuted == 2,
                "summary-only budget turn executes zero tools even if model emits tool lines");
            check(wire.PromptEnabledTools.Count == 3 &&
                  wire.PromptEnabledTools[2].SequenceEqual(["say", "done"]) &&
                  r.FinalSay == "Ran out of steps after clicking.",
                "summary-only turn enables only [say, done] and returns model summary");
        }

        // Budget exhaustion fallback when model emits ONLY disallowed tools and no say!
        var desktop2 = new FakeDesktopEnvironment(clock);
        var wire2 = new FakeWireProtocol();
        var model2 = new FakeModelClient(
            (_, _) => Task.FromResult("move 10,10\n"),
            (_, _) => Task.FromResult("move 20,20\n"),
            (_, _) => Task.FromResult("click\ndone\n"));

        using (var session = new AgentSession(
            model2, wire2, desktop2, overlay, NullTelemetrySink.Instance, archive, memory,
            new AgentSessionOptions { MaxStepsPerTurn = 2 },
            clock: clock.Now))
        {
            AgentTurnReport r = await session.SubmitTurnAsync("stubborn model", fromVoice: true);
            check(r.BudgetExhausted && desktop2.ExecutedCommands.Count == 2 &&
                  !string.IsNullOrWhiteSpace(r.FinalSay) && !r.FinalSay.Contains("click", StringComparison.Ordinal),
                "budget exhaustion synthesizes safe fallback summary when model emits only disallowed tools");
        }
    }

    private static async Task TestVoicePrefetchReuseAndExpiryAsync(Action<bool, string> check)
    {
        using var tempDir = new TempTestDir();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 22, 10, 40, 0, TimeSpan.Zero));
        var wire = new FakeWireProtocol();
        var desktop = new FakeDesktopEnvironment(clock);
        var overlay = new FakeOverlayPresenter();
        var archive = new ScreenHistoryArchive(Path.Combine(tempDir.Path, "archive"), clock: clock.Now);
        var memory = new VFSMemoryStore(Path.Combine(tempDir.Path, "memory"));

        var model = new FakeModelClient(
            (_, _) => Task.FromResult("say \"ok1\"\ndone\n"),
            (_, _) => Task.FromResult("say \"ok2\"\ndone\n"),
            (_, _) => Task.FromResult("say \"ok3\"\ndone\n"),
            (_, _) => Task.FromResult("say \"ok4\"\ndone\n"));

        using var session = new AgentSession(
            model, wire, desktop, overlay, NullTelemetrySink.Instance, archive, memory,
            new AgentSessionOptions { PrefetchedFrameMaxAgeMs = 2000 },
            clock: clock.Now);

        // 1. Fresh prefetch (< 2s) reused on voice turn without recapturing.
        await session.PreFetchVoiceFrameAsync();
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await session.SubmitTurnAsync("voice 1", fromVoice: true);
        check(desktop.CaptureCount == 1 && desktop.RestoreFocusCalls == 0,
            "voice turn within PrefetchedFrameMaxAgeMs reuses prefetched frame without recapture or focus restore");

        // 2. Second voice turn does not reuse consumed prefetch -> captures fresh.
        await session.SubmitTurnAsync("voice 2", fromVoice: true);
        check(desktop.CaptureCount == 2,
            "consumed prefetched frame is never reused across multiple turns");

        // 3. Stale prefetch (> 2s) recaptures fresh frame.
        await session.PreFetchVoiceFrameAsync(); // capture #3
        clock.Advance(TimeSpan.FromMilliseconds(2500));
        await session.SubmitTurnAsync("voice 3 stale", fromVoice: true); // capture #4
        check(desktop.CaptureCount == 4,
            "stale prefetched voice frame (> 2s) triggers fresh capture on turn start");

        // 4. Text turn ignores prefetched voice frame and captures fresh + restores focus.
        await session.PreFetchVoiceFrameAsync(); // capture #5
        clock.Advance(TimeSpan.FromMilliseconds(200));
        await session.SubmitTurnAsync("text turn", fromVoice: false); // capture #6
        check(desktop.CaptureCount == 6 && desktop.RestoreFocusCalls == 1,
            "text turn does not reuse voice prefetch and restores external focus");
    }

    private static async Task TestTelemetryLoggerAsync(Action<bool, string> check)
    {
        using var tempDir = new TempTestDir();
        string telDir = Path.Combine(tempDir.Path, "telemetry");

        using (var logger = new TelemetryLogger(telDir, saveFrames: true, sessionId: "test42"))
        {
            logger.RecordEvent("turn.start", 1, new Dictionary<string, object?>
            {
                ["user_input"] = "Open <script>alert(1)</script> & click",
                ["from_voice"] = true,
                ["speech_end"] = "2026-12-22T10:45:00Z",
                ["stt_final"] = "2026-12-22T10:45:00.120Z"
            });

            string? frame1 = logger.SaveFrame(1, 0, "initial", CleanJpegA);
            string? frame1Dup = logger.SaveFrame(1, 0, "initial", CleanJpegB);

            logger.RecordEvent("tool.exec", 1, new Dictionary<string, object?>
            {
                ["step"] = 1,
                ["tool"] = "click",
                ["raw_line"] = "click left",
                ["ok"] = true,
                ["summary"] = """{"ok":true}""",
                ["tool_exec_ms"] = 18
            });
            logger.RecordEvent("tool.exec", 1, new Dictionary<string, object?>
            {
                ["step"] = 1,
                ["tool"] = "text",
                ["raw_line"] = "text hi",
                ["ok"] = false,
                ["summary"] = """{"ok":false,"code":"failed"}""",
                ["tool_exec_ms"] = 5
            });
            logger.RecordEvent("turn.done", 1, new Dictionary<string, object?>
            {
                ["completed"] = true,
                ["final_say"] = "All done!",
                ["stop_reason"] = "completed",
                ["capture_ms"] = 42,
                ["ttfb_ms"] = 115,
                ["tool_exec_ms"] = 23,
                ["turn_done_ms"] = 310
            });

            // Read JSONL while logger is STILL open (verifies no Windows file-lock conflict).
            string[] lines = File.ReadAllLines(logger.EventsFilePath);
            check(lines.Length == 4, "TelemetryLogger writes one compact JSONL line per event");

            using JsonDocument docStart = JsonDocument.Parse(lines[0]);
            using JsonDocument docDone = JsonDocument.Parse(lines[3]);
            check(docStart.RootElement.GetProperty("sid").GetString() == "test42" &&
                  docStart.RootElement.GetProperty("turn").GetInt32() == 1 &&
                  docStart.RootElement.GetProperty("event").GetString() == "turn.start" &&
                  docStart.RootElement.TryGetProperty("ts", out _) &&
                  docStart.RootElement.TryGetProperty("elapsed_ms", out _) &&
                  docStart.RootElement.GetProperty("speech_end").GetString() == "2026-12-22T10:45:00Z" &&
                  docStart.RootElement.GetProperty("stt_final").GetString() == "2026-12-22T10:45:00.120Z" &&
                  docDone.RootElement.GetProperty("capture_ms").GetInt32() == 42 &&
                  docDone.RootElement.GetProperty("ttfb_ms").GetInt32() == 115 &&
                  docDone.RootElement.GetProperty("tool_exec_ms").GetInt32() == 23 &&
                  docDone.RootElement.GetProperty("turn_done_ms").GetInt32() == 310,
                "JSONL lines include envelope fields and all 6-clock telemetry metrics");

            check(frame1 is not null && File.Exists(frame1) &&
                  Path.GetFileName(frame1) == "t001_s000_initial.jpg" &&
                  File.ReadAllBytes(frame1).SequenceEqual(CleanJpegA) &&
                  frame1Dup is not null && File.Exists(frame1Dup) &&
                  Path.GetFileName(frame1Dup) == "t001_s000_initial_2.jpg",
                "SaveFrame writes frames under t001_s000_tag.jpg and prevents collisions");

            string? htmlPath = logger.GenerateHtmlReport();
            check(htmlPath is not null && File.Exists(htmlPath) &&
                  Path.GetFileName(htmlPath).StartsWith("replay-", StringComparison.Ordinal) &&
                  Path.GetFileName(htmlPath).EndsWith("-test42.html", StringComparison.Ordinal),
                "GenerateHtmlReport creates replay-YYYYMMDD-sid.html");

            string html = File.ReadAllText(htmlPath!);
            check(html.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", StringComparison.Ordinal) &&
                  !html.Contains("<script>alert(1)</script>", StringComparison.Ordinal) &&
                  html.Contains("[OK]", StringComparison.Ordinal) &&
                  html.Contains("[ERR]", StringComparison.Ordinal) &&
                  html.Contains("click left", StringComparison.Ordinal) &&
                  html.Contains("t001_s000_initial.jpg", StringComparison.Ordinal) &&
                  html.Contains("All done!", StringComparison.Ordinal),
                "HTML replay report includes escaped prompt, frame thumbnails, Wire lines, [OK]/[ERR] badges, and final say");

            // Verify voice_session_started / voice.speech_started / voice_session_stopped flush immediately
            // to disk while an external read-only tail reader holds the JSONL file open without disposing the logger.
            logger.RecordEvent("voice_session_started", 0, new Dictionary<string, object?>
            {
                ["screen_access"] = true,
                ["desktop_control"] = true
            });
            using (var tailStream = new FileStream(logger.EventsFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var tailReader = new StreamReader(tailStream, Encoding.UTF8))
            {
                string initialTail = tailReader.ReadToEnd();
                bool sawStartedImmediately = initialTail.Contains("\"event\":\"voice_session_started\"", StringComparison.Ordinal) &&
                                             initialTail.Contains("\"screen_access\":true", StringComparison.Ordinal) &&
                                             initialTail.Contains("\"desktop_control\":true", StringComparison.Ordinal);

                logger.RecordEvent("voice.speech_started", 0, new Dictionary<string, object?>
                {
                    ["utterance_id"] = "utt-1"
                });
                logger.RecordEvent("voice_session_stopped", 0, new Dictionary<string, object?>
                {
                    ["reason"] = "user_stopped"
                });

                string incrementalTail = tailReader.ReadToEnd();
                bool sawSpeechAndStopImmediately =
                    incrementalTail.Contains("\"event\":\"voice.speech_started\"", StringComparison.Ordinal) &&
                    incrementalTail.Contains("\"utterance_id\":\"utt-1\"", StringComparison.Ordinal) &&
                    incrementalTail.Contains("\"event\":\"voice_session_stopped\"", StringComparison.Ordinal) &&
                    incrementalTail.Contains("\"reason\":\"user_stopped\"", StringComparison.Ordinal);

                check(sawStartedImmediately && sawSpeechAndStopImmediately,
                    "TelemetryLogger flushes voice_session_started/voice.speech_started/voice_session_stopped immediately to concurrent tail readers without Dispose");
            }
        }

        // NullTelemetrySink no-ops cleanly.
        NullTelemetrySink.Instance.RecordEvent("noop", 1);
        check(NullTelemetrySink.Instance.TelemetryDirectory is null &&
              NullTelemetrySink.Instance.SaveFrame(1, 0, "tag", CleanJpegA) is null &&
              NullTelemetrySink.Instance.GenerateHtmlReport() is null,
            "NullTelemetrySink no-ops safely");

        // End-to-end AgentSession + TelemetryLogger report check.
        string e2eDir = Path.Combine(tempDir.Path, "e2e-tel");
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 22, 10, 46, 0, TimeSpan.Zero));
        using var e2eTelemetry = new TelemetryLogger(e2eDir, saveFrames: true, sessionId: "e2e");
        var archive = new ScreenHistoryArchive(Path.Combine(tempDir.Path, "e2e-arch"), clock: clock.Now);
        var memory = new VFSMemoryStore(Path.Combine(tempDir.Path, "e2e-mem"));
        var model = new FakeModelClient(
            (_, _) => Task.FromResult("move 40,50\nclick\n"),
            (_, _) => Task.FromResult("say \"Finished e2e.\"\ndone\n"));

        using (var session = new AgentSession(
            model, new FakeWireProtocol(), new FakeDesktopEnvironment(clock), new FakeOverlayPresenter(),
            e2eTelemetry, archive, memory, clock: clock.Now))
        {
            await session.SubmitTurnAsync("Run e2e replay", fromVoice: false);
        }

        string? e2eHtmlPath = e2eTelemetry.GenerateHtmlReport();
        string e2eHtml = File.ReadAllText(e2eHtmlPath!);
        check(e2eHtml.Contains("Run e2e replay", StringComparison.Ordinal) &&
              e2eHtml.Contains("Finished e2e.", StringComparison.Ordinal) &&
              e2eHtml.Contains("move 40,50", StringComparison.Ordinal),
            "AgentSession telemetry integrates cleanly into HTML replay report");
    }

    private static void TestScreenHistoryArchive(Action<bool, string> check)
    {
        using var tempDir = new TempTestDir();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 22, 14, 0, 0, TimeSpan.Zero));
        var archive = new ScreenHistoryArchive(Path.Combine(tempDir.Path, "arch"), maxArchivedFrames: 10, clock: clock.Now);

        int s1 = archive.RecordFrame([0x01], 640, 360, "Edge", "Inbox - Mail", "turn_start", "check mail");
        clock.Advance(TimeSpan.FromSeconds(10)); // 14:00:10
        int s2 = archive.RecordFrame([0x02], 640, 360, "Code", "AgentSession.cs", "post_action", "build");
        clock.Advance(TimeSpan.FromSeconds(20)); // 14:00:30
        int s3 = archive.RecordFrame([0x03], 640, 360, "Edge", "Settings", "post_action", "dark mode");
        clock.Advance(TimeSpan.FromSeconds(30)); // 14:01:00
        int s4 = archive.RecordFrame([0x04], 640, 360, "Terminal", "PowerShell", "see_screen", "git status");
        clock.Advance(TimeSpan.FromSeconds(5));  // 14:01:05
        int s5 = archive.RecordFrame([0x05], 640, 360, "Edge", "Docs", "post_action", "scroll");
        clock.Advance(TimeSpan.FromSeconds(5));  // 14:01:10
        int s6 = archive.RecordFrame([0x06], 640, 360, "Edge", "Docs 2", "post_action", "click");
        clock.Advance(TimeSpan.FromSeconds(5));  // 14:01:15
        int s7 = archive.RecordFrame([0x07], 640, 360, "Edge", "Docs 3", "post_action", "zoom");
        clock.Advance(TimeSpan.FromSeconds(5));  // 14:01:20
        int s8 = archive.RecordFrame([0x08], 640, 360, "Edge", "Docs 4", "post_action", "done");

        check(s1 == 1 && s2 == 2 && s8 == 8 && archive.Count == 8,
            "ScreenHistoryArchive assigns monotonic 1-based sequence numbers");

        var all = archive.QueryList();
        var edgeOnly = archive.QueryList("edge");
        var hintMatch = archive.QueryList("GIT STATUS");
        check(all.Count == 8 && edgeOnly.Count == 6 && hintMatch.Count == 1 && hintMatch[0].Seq == 4,
            "QueryList filters case-insensitively across app, window title, action, and hint");

        var listRecall = archive.RecallFrames(new RecallScreenAction("list", Filter: "Edge"));
        check(listRecall.Count == 0,
            "RecallFrames mode=list returns zero image attachments");

        var byNumbers = archive.RecallFrames(new RecallScreenAction("frames", FrameNumbers: [2, 4, 2, 999]));
        check(byNumbers.Count == 2 &&
              byNumbers[0].Jpeg is [0x02] &&
              byNumbers[1].Jpeg is [0x04] &&
              byNumbers[0].Caption == "[Recalled frame #2 | 14:00:10 | Code | AgentSession.cs | post_action]",
            "RecallFrames mode=frames deduplicates, ignores missing seqs, and uses macOS-style caption");

        // Now is 14:01:20. Last 25 seconds => [14:00:55 .. 14:01:20] => frames #4,#5,#6,#7,#8 (5 frames).
        var last25 = archive.RecallFrames(new RecallScreenAction("last", LastSeconds: 25));
        check(last25.Count == 5 && last25[0].Jpeg[0] == 0x04 && last25[^1].Jpeg[0] == 0x08,
            "RecallFrames mode=last returns frames within requested seconds window");

        // Last 120 seconds with Edge filter => 6 matches (#1,#3,#5,#6,#7,#8) -> evenly sampled to 5 keeping first & last!
        var lastEdgeSampled = archive.RecallFrames(new RecallScreenAction("last", Filter: "Edge", LastSeconds: 120));
        check(lastEdgeSampled.Count == 5 &&
              lastEdgeSampled[0].Jpeg[0] == 0x01 &&
              lastEdgeSampled[^1].Jpeg[0] == 0x08,
            "RecallFrames mode=last caps and evenly samples to 5 frames while preserving endpoints");

        // Range 14:00:05 .. 14:01:05 => frames #2 (14:00:10), #3 (14:00:30), #4 (14:01:00), #5 (14:01:05).
        var rangeFrames = archive.RecallFrames(new RecallScreenAction("range", StartTime: "14:00:05", EndTime: "14:01:05"));
        check(rangeFrames.Count == 4 &&
              rangeFrames[0].Jpeg[0] == 0x02 &&
              rangeFrames[^1].Jpeg[0] == 0x05,
            "RecallFrames mode=range selects frames between HH:MM:SS start and end");

        // Range with filter.
        var rangeFiltered = archive.RecallFrames(new RecallScreenAction("range", Filter: "Edge", StartTime: "14:00:00", EndTime: "14:01:20"));
        check(rangeFiltered.Count == 5 && rangeFiltered[0].Jpeg[0] == 0x01 && rangeFiltered[^1].Jpeg[0] == 0x08,
            "RecallFrames mode=range applies filter and caps at 5 frames");

        // MaxArchivedFrames eviction deletes oldest disk file.
        var smallArchive = new ScreenHistoryArchive(Path.Combine(tempDir.Path, "small-arch"), maxArchivedFrames: 2, clock: clock.Now);
        smallArchive.RecordFrame([0x11], 10, 10, "A", "1", "act", "");
        string firstFilePath = smallArchive.QueryList()[0].FilePath;
        smallArchive.RecordFrame([0x22], 10, 10, "A", "2", "act", "");
        smallArchive.RecordFrame([0x33], 10, 10, "A", "3", "act", "");
        check(smallArchive.Count == 2 &&
              smallArchive.QueryList()[0].Seq == 2 &&
              !File.Exists(firstFilePath),
            "MaxArchivedFrames evicts oldest frame and deletes its JPEG from disk");
    }

    private static void TestVFSMemoryStore(Action<bool, string> check)
    {
        using var tempDir = new TempTestDir();
        var store = new VFSMemoryStore(Path.Combine(tempDir.Path, "mem"), maxFileBytes: 128);

        check(store.ReadMemory(null).Contains("no memory", StringComparison.OrdinalIgnoreCase),
            "VFSMemoryStore reports clean empty message when no files exist");

        check(store.ReadMemory("missing.md").Contains("does not exist", StringComparison.OrdinalIgnoreCase),
            "VFSMemoryStore returns clean not-found message for missing valid file");

        store.PatchMemory("notes.md", "First line", "append");
        store.PatchMemory("notes.md", "Second line", "append");
        check(store.ReadMemory("notes.md") == "First line\nSecond line",
            "VFSMemoryStore append creates file and appends cleanly");

        store.PatchMemory("notes.md", "Replaced body", "replace");
        check(store.ReadMemory("notes.md") == "Replaced body",
            "VFSMemoryStore replace atomically overwrites content");

        store.PatchMemory("todo.txt", "buy milk", "append");
        string listing = store.ReadMemory(null);
        check(listing.Contains("notes.md", StringComparison.Ordinal) &&
              listing.Contains("todo.txt", StringComparison.Ordinal) &&
              listing.Contains("bytes", StringComparison.Ordinal),
            "VFSMemoryStore ReadMemory(null) lists all files and sizes");

        foreach (string unsafePath in new[]
        {
            "../secret.md",
            "..\\secret.md",
            @"C:\Windows\win.ini",
            "/etc/passwd",
            "sub/notes.md",
            "script.exe",
            "data.json",
            "CON.md",
            ".hidden.md"
        })
        {
            bool rejected = false;
            try
            {
                store.PatchMemory(unsafePath, "evil", "replace");
            }
            catch (ArgumentException)
            {
                rejected = true;
            }
            check(rejected, $"VFSMemoryStore rejects unsafe path '{unsafePath}'");
        }

        bool badModeRejected = false;
        try { store.PatchMemory("notes.md", "x", "delete"); }
        catch (ArgumentException) { badModeRejected = true; }
        check(badModeRejected, "VFSMemoryStore rejects unsupported patch mode");

        bool oversizeRejected = false;
        try { store.PatchMemory("notes.md", new string('A', 200), "replace"); }
        catch (InvalidOperationException) { oversizeRejected = true; }
        check(oversizeRejected && store.ReadMemory("notes.md") == "Replaced body",
            "VFSMemoryStore enforces size cap without corrupting existing file");
    }

    // ---- Test Doubles (zero dependency on SkydiveWire.cs) ----

    private sealed class TempTestDir : IDisposable
    {
        public string Path { get; }

        public TempTestDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "skydive-tests-" + Guid.NewGuid().ToString("N")[..10]);
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private sealed class FakeClock(DateTimeOffset start)
    {
        private DateTimeOffset _now = start;
        public DateTimeOffset Now() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class FakeModelClient(params Func<ModelTurnRequest, CancellationToken, Task<string>>[] handlers) : IAgentModelClient
    {
        private int _index;
        public List<ModelTurnRequest> Requests { get; } = [];
        public int ResetCount { get; private set; }

        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            Requests.Add(request);
            ct.ThrowIfCancellationRequested();

            int current = _index < handlers.Length ? _index++ : handlers.Length - 1;
            string fullText = await handlers[current](request, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            // Stream in small chunks to exercise streaming Wire parser.
            const int chunkSize = 7;
            for (int pos = 0; pos < fullText.Length; pos += chunkSize)
            {
                ct.ThrowIfCancellationRequested();
                int len = Math.Min(chunkSize, fullText.Length - pos);
                onTextDelta(fullText.Substring(pos, len));
            }

            return new ModelTurnOutcome(fullText, $"resp-{Requests.Count}", "completed", CompletedCleanly: true);
        }

        public void ResetConversation() => ResetCount++;
    }

    private sealed class FakeDesktopEnvironment(FakeClock clock) : IDesktopEnvironment
    {
        private readonly List<string> _held = [];
        private long _frameSeq;
        private uint _lastInputTick = 1000;

        public string ActiveAppName { get; set; } = "TestApp";
        public string ActiveWindowTitle { get; set; } = "Main Window";
        public IReadOnlyList<string> HeldInputs => _held;

        public bool FailClick { get; set; }
        public bool SettleChanged { get; set; } = true;
        public bool AdvanceTickOnOwnAction { get; set; }
        public Action<WireCommand, FakeDesktopEnvironment>? OnAfterExecute { get; set; }

        public int RestoreFocusCalls { get; private set; }
        public int CaptureCount { get; private set; }
        public int ReleaseAllCalls { get; private set; }
        public List<PixelRect?> CaptureRois { get; } = [];
        public List<int> WaitCalls { get; } = [];
        public List<WireCommand> ExecutedCommands { get; } = [];
        public List<(DesktopPixel? Pixel, (double X, double Y)? ImagePoint)> ReceivedAnchors { get; } = [];

        public void SimulateUserInput() => _lastInputTick += 500;

        public uint GetLastInputTick() => _lastInputTick;

        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            RestoreFocusCalls++;
            return Task.FromResult(true);
        }

        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            CaptureCount++;
            CaptureRois.Add(roiOnFullImage);
            long id = ++_frameSeq;
            bool zoomed = roiOnFullImage is not null;
            int w = zoomed ? roiOnFullImage!.Value.Width : 1280;
            int h = zoomed ? roiOnFullImage!.Value.Height : 720;
            var frame = new CapturedFrame(
                FrameId: id,
                CapturedAtUtc: clock.Now(),
                Jpeg: (id % 2 == 1 ? CleanJpegA : CleanJpegB).ToArray(),
                ImageWidth: w,
                ImageHeight: h,
                DesktopBounds: new PixelRect(0, 0, 1280, 720),
                MonitorHandle: 1,
                WindowHandle: 100,
                ActiveApp: ActiveAppName,
                ActiveWindowTitle: ActiveWindowTitle,
                IsZoomed: zoomed,
                ZoomRegionInFullImage: roiOnFullImage,
                FullImageWidth: 1280,
                FullImageHeight: 720);
            return Task.FromResult(frame);
        }

        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(
            CapturedFrame baseline, int maxWaitMs, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            WaitCalls.Add(maxWaitMs);
            long id = ++_frameSeq;
            var next = baseline with
            {
                FrameId = id,
                CapturedAtUtc = clock.Now(),
                Jpeg = CleanJpegB.ToArray(),
                ActiveApp = ActiveAppName,
                ActiveWindowTitle = ActiveWindowTitle,
                IsZoomed = false,
                ZoomRegionInFullImage = null,
                ImageWidth = 1280,
                ImageHeight = 720,
                FullImageWidth = 1280,
                FullImageHeight = 720
            };
            return Task.FromResult((next, SettleChanged, true));
        }

        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(
            WireCommand command,
            CapturedFrame activeFrame,
            DesktopPixel? anchoredPixel,
            (double X, double Y)? anchoredImagePoint,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ExecutedCommands.Add(command);
            ReceivedAnchors.Add((anchoredPixel, anchoredImagePoint));

            if (AdvanceTickOnOwnAction)
                _lastInputTick += 10;

            ToolExecutionResult res;
            switch (command.Action)
            {
                case MoveAction m:
                    var px = new DesktopPixel((int)Math.Round(m.X), (int)Math.Round(m.Y));
                    res = ToolExecutionResult.Success(
                        """{"ok":true,"action":"move"}""",
                        mutatesDesktop: true,
                        landedPixel: px,
                        landedImagePoint: (m.X, m.Y));
                    break;
                case ClickAction:
                    res = FailClick
                        ? ToolExecutionResult.Failure("click.failed", "Simulated click failure")
                        : ToolExecutionResult.Success(
                            """{"ok":true,"action":"click"}""",
                            mutatesDesktop: true,
                            landedPixel: anchoredPixel ?? new DesktopPixel(10, 10),
                            landedImagePoint: anchoredImagePoint ?? (10, 10));
                    break;
                case HoldAction h:
                    if (!_held.Contains(h.Target, StringComparer.OrdinalIgnoreCase))
                        _held.Add(h.Target);
                    res = ToolExecutionResult.Success("""{"ok":true,"action":"hold"}""", mutatesDesktop: true);
                    break;
                case ReleaseAction:
                    _held.Clear();
                    res = ToolExecutionResult.Success("""{"ok":true,"action":"release"}""", mutatesDesktop: true);
                    break;
                default:
                    res = ToolExecutionResult.Success("""{"ok":true}""", mutatesDesktop: true);
                    break;
            }

            OnAfterExecute?.Invoke(command, this);
            return Task.FromResult(res);
        }

        public Task<int> ReleaseAllHeldInputsAsync()
        {
            ReleaseAllCalls++;
            int count = _held.Count;
            _held.Clear();
            if (AdvanceTickOnOwnAction && count > 0)
                _lastInputTick += 5;
            return Task.FromResult(count);
        }

        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class FakeOverlayPresenter : IOverlayPresenter
    {
        public bool FailNext { get; set; }
        public Action<DesktopPixel, bool>? OnShowCursor { get; set; }
        public List<WireCommand> AppliedCommands { get; } = [];
        public List<(DesktopPixel Pixel, bool ClickPulse)> CursorCalls { get; } = [];
        public int HideCursorCalls { get; private set; }

        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            AppliedCommands.Add(command);
            if (FailNext)
            {
                FailNext = false;
                return Task.FromResult(ToolExecutionResult.Failure("overlay.failed", "Simulated overlay failure"));
            }

            return Task.FromResult(ToolExecutionResult.Success("""{"ok":true,"overlay":true}"""));
        }

        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct)
        {
            CursorCalls.Add((pixel, clickPulse));
            OnShowCursor?.Invoke(pixel, clickPulse);
            return Task.CompletedTask;
        }

        public Task HideAgentCursorAsync(CancellationToken ct)
        {
            HideCursorCalls++;
            return Task.CompletedTask;
        }

        public string DescribeVisibleOverlays() => AppliedCommands.Count == 0 ? "none" : $"{AppliedCommands.Count} overlays";
    }

    private sealed class FakeWireProtocol : IWireProtocol
    {
        public sealed record FormatCallRecord(
            IReadOnlyList<WireLineResult> Results,
            bool HasScreenshot,
            string? ScreenshotCaption,
            int ScreenshotCount,
            bool RecalledOnly,
            IReadOnlyList<string> HeldInputs);

        private static readonly HashSet<string> OverlayTools = new(StringComparer.OrdinalIgnoreCase)
        {
            "highlight", "show_card", "clear_cards", "clear_highlights", "label", "clear_overlay"
        };

        private static readonly HashSet<string> AllTools = new(StringComparer.OrdinalIgnoreCase)
        {
            "move", "click", "hold", "release", "text", "press_keys", "hotkey", "scroll",
            "open_app", "open_url", "list_windows", "focus_window", "read_clipboard", "write_clipboard",
            "see_screen", "zoom", "recall_screen", "sleep", "read_memory", "patch_memory",
            "highlight", "show_card", "clear_cards", "clear_highlights", "label", "clear_overlay",
            "say", "done"
        };

        public List<IReadOnlyList<string>> PromptEnabledTools { get; } = [];
        public List<FormatCallRecord> FormatCalls { get; } = [];

        public IReadOnlySet<string> SupportedToolNames => AllTools;

        public IWireStreamParser CreateStreamParser() => new FakeWireStreamParser();

        public string BuildSystemPrompt(
            IReadOnlyCollection<string> enabledTools,
            int imageWidth,
            int imageHeight,
            string? visibleOverlaysSummary = null)
        {
            var copy = enabledTools.ToArray();
            PromptEnabledTools.Add(copy);
            return $"TOOLS={string.Join(',', copy)} SIZE={imageWidth}x{imageHeight}";
        }

        public string FormatWireResults(
            IReadOnlyList<WireLineResult> results,
            bool hasScreenshot,
            string? screenshotCaption = null,
            int screenshotCount = 1,
            bool recalledOnly = false,
            IReadOnlyList<string>? heldInputs = null,
            string? lastPointerHint = null)
        {
            FormatCalls.Add(new FormatCallRecord(
                results.ToArray(),
                hasScreenshot,
                screenshotCaption,
                screenshotCount,
                recalledOnly,
                heldInputs?.ToArray() ?? []));

            var sb = new StringBuilder();
            sb.AppendLine("[WIRE_RESULTS]");
            foreach (WireLineResult r in results)
                sb.AppendLine($"{(r.Ok ? "[OK]" : "[ERR]")} {r.RawLine} => {r.SummaryJson}");
            if (!string.IsNullOrWhiteSpace(lastPointerHint))
                sb.AppendLine($"Last pointer: {lastPointerHint.Trim()}");
            if (heldInputs is { Count: > 0 })
                sb.AppendLine($"[HELD_INPUTS] {string.Join(',', heldInputs)}");
            return sb.ToString();
        }

        public bool RequiresPostActionObservation(string toolName) =>
            !toolName.Equals("say", StringComparison.OrdinalIgnoreCase) &&
            !toolName.Equals("done", StringComparison.OrdinalIgnoreCase) &&
            !IsOverlayTool(toolName);

        public bool IsOverlayTool(string toolName) => OverlayTools.Contains(toolName);

        public bool IsTerminalDoneAllowedInBatch(
            IReadOnlyList<WireCommand> executedCommands,
            bool anyFailed,
            bool batchTruncated)
        {
            if (anyFailed || batchTruncated)
                return false;

            foreach (WireCommand cmd in executedCommands)
            {
                if (cmd.Action is SayAction or DoneAction)
                    continue;
                if (!IsOverlayTool(cmd.ToolName))
                    return false;
            }

            return true;
        }

        private sealed class FakeWireStreamParser : IWireStreamParser
        {
            private readonly StringBuilder _buf = new();
            private int _lineIndex;

            public IReadOnlyList<WireCommand> Feed(string delta)
            {
                var list = new List<WireCommand>();
                foreach (char ch in delta)
                {
                    if (ch == '\n')
                    {
                        WireCommand? cmd = ParseLine(_buf.ToString());
                        _buf.Clear();
                        if (cmd is not null)
                            list.Add(cmd);
                    }
                    else if (ch != '\r')
                    {
                        _buf.Append(ch);
                    }
                }

                return list;
            }

            public IReadOnlyList<WireCommand> Finish()
            {
                if (_buf.Length == 0)
                    return Array.Empty<WireCommand>();

                WireCommand? cmd = ParseLine(_buf.ToString());
                _buf.Clear();
                return cmd is null ? Array.Empty<WireCommand>() : [cmd];
            }

            private WireCommand? ParseLine(string raw)
            {
                string line = raw.Trim();
                if (line.Length == 0)
                    return null;

                int idx = _lineIndex++;
                if (line == "done")
                    return new WireCommand(idx, line, "done", new DoneAction());

                if (line.StartsWith("say ", StringComparison.Ordinal))
                {
                    string rest = line[4..].Trim();
                    string text = rest.StartsWith('"')
                        ? JsonSerializer.Deserialize<string>(rest) ?? string.Empty
                        : rest;
                    return new WireCommand(idx, line, "say", new SayAction(text));
                }

                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return parts[0] switch
                {
                    "move" => ParseMove(idx, line, parts),
                    "click" => new WireCommand(idx, line, "click", new ClickAction(parts.Length > 1 ? parts[1] : "left")),
                    "hold" => new WireCommand(idx, line, "hold", new HoldAction(parts.Length > 1 ? parts[1] : "left")),
                    "release" => new WireCommand(idx, line, "release", new ReleaseAction()),
                    "text" => new WireCommand(idx, line, "text", new TextAction(line.Length > 5 ? line[5..] : string.Empty)),
                    "sleep" => new WireCommand(idx, line, "sleep", new SleepAction(int.Parse(parts[1], CultureInfo.InvariantCulture), parts.Length > 2 && parts[2].Equals("hard", StringComparison.OrdinalIgnoreCase))),
                    "see_screen" => new WireCommand(idx, line, "see_screen", new SeeScreenAction(parts.Length > 1 && parts[1] == "high")),
                    "zoom" => new WireCommand(idx, line, "zoom", new ZoomAction(
                        double.Parse(parts[1], CultureInfo.InvariantCulture),
                        double.Parse(parts[2], CultureInfo.InvariantCulture),
                        double.Parse(parts[3], CultureInfo.InvariantCulture),
                        double.Parse(parts[4], CultureInfo.InvariantCulture))),
                    "recall_screen" => ParseRecall(idx, line, parts),
                    "read_memory" => new WireCommand(idx, line, "read_memory", new ReadMemoryAction(parts.Length > 1 ? parts[1] : null)),
                    "patch_memory" => new WireCommand(idx, line, "patch_memory", new PatchMemoryAction(
                        parts[1],
                        string.Join(' ', parts.Skip(3)),
                        parts[2])),
                    "highlight" => new WireCommand(idx, line, "highlight", new HighlightAction(
                        double.Parse(parts[1], CultureInfo.InvariantCulture),
                        double.Parse(parts[2], CultureInfo.InvariantCulture),
                        double.Parse(parts[3], CultureInfo.InvariantCulture),
                        double.Parse(parts[4], CultureInfo.InvariantCulture))),
                    "show_card" => ParseShowCard(idx, line),
                    _ => null
                };
            }

            private static WireCommand ParseMove(int idx, string line, string[] parts)
            {
                double x, y;
                if (parts[1].Contains(','))
                {
                    string[] xy = parts[1].Split(',');
                    x = double.Parse(xy[0], CultureInfo.InvariantCulture);
                    y = double.Parse(xy[1], CultureInfo.InvariantCulture);
                }
                else
                {
                    x = double.Parse(parts[1], CultureInfo.InvariantCulture);
                    y = double.Parse(parts[2], CultureInfo.InvariantCulture);
                }

                return new WireCommand(idx, line, "move", new MoveAction(x, y, false, false, false));
            }

            private static WireCommand ParseRecall(int idx, string line, string[] parts)
            {
                string mode = parts.Length > 1 ? parts[1] : "list";
                if (mode == "frames" && parts.Length > 2)
                {
                    int[] nums = parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => int.Parse(s, CultureInfo.InvariantCulture))
                        .ToArray();
                    return new WireCommand(idx, line, "recall_screen", new RecallScreenAction("frames", FrameNumbers: nums));
                }

                if (mode == "last" && parts.Length > 2)
                {
                    int sec = int.Parse(parts[2], CultureInfo.InvariantCulture);
                    return new WireCommand(idx, line, "recall_screen", new RecallScreenAction("last", LastSeconds: sec));
                }

                return new WireCommand(idx, line, "recall_screen", new RecallScreenAction(mode, Filter: parts.Length > 2 ? parts[2] : null));
            }

            private static WireCommand ParseShowCard(int idx, string line)
            {
                string rest = line.Length > 10 ? line[10..] : string.Empty;
                string[] split = rest.Split('|', 2);
                string title = split[0];
                string body = split.Length > 1 ? split[1] : string.Empty;
                return new WireCommand(idx, line, "show_card", new ShowCardAction(title, body));
            }
        }
    }
}
