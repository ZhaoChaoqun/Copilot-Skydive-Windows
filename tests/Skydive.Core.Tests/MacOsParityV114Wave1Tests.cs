using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Skydive.Core;

namespace Skydive.Core.Tests;

public static class MacOsParityV114Wave1Tests
{
    private static readonly AzureConnection FakeConnection = new(_ => ValueTask.FromResult("offline-entra-token"));
    private static readonly byte[] FakeJpegA = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xAA, 0xFF, 0xD9];
    private static readonly byte[] FakeJpegB = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xBB, 0xFF, 0xD9];
    private static readonly byte[] FakeBackdropJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xCC, 0xFF, 0xD9];

    public static async Task RunAsync(Action<bool, string> check)
    {
        await RunPr32BackdropAndLauncherFocusChecksAsync(check);
        await RunPr33VoiceDisconnectRollbackAndVisionChecksAsync(check);
        await RunPr36ContinuousSpeedEngineChecksAsync(check);
        await RunPr39HybridVadAndBargeInGuardChecksAsync(check);
        await RunPr41CoordinatorAndDisplaySwitchChecksAsync(check);
    }

    // MARK: - PR #32: Uncomposed Prewarmed Backdrop (#27) & Interrupted Action / Launcher Focus Guard (#29)

    private static async Task RunPr32BackdropAndLauncherFocusChecksAsync(Action<bool, string> check)
    {
        // 1. Issue #27: CapturedFrame preserves uncomposed BackdropJpeg across prewarmed turns & prose narration
        var now = DateTimeOffset.UtcNow;
        var composedWithBackdrop = new CapturedFrame(
            FrameId: 10,
            CapturedAtUtc: now,
            Jpeg: FakeJpegA,
            ImageWidth: 1056,
            ImageHeight: 594,
            DesktopBounds: new PixelRect(0, 0, 1920, 1080),
            MonitorHandle: 101,
            WindowHandle: 1,
            ActiveApp: "Code",
            ActiveWindowTitle: "Editor",
            BackdropJpeg: FakeBackdropJpeg);

        var desktop27 = new ConfigurableFakeDesktop { NextFrame = composedWithBackdrop };
        var overlay27 = new TrackingOverlay();
        var model27 = new ScriptedStepModel("Checking now.\nsay \"Done\"\ndone\n");
        var narrations = new List<ProseNarrationEvent>();

        using (var session = new AgentSession(
            model27,
            SkydiveWireProtocol.Default,
            desktop27,
            overlay27,
            NullTelemetrySink.Instance,
            new SimpleArchive(),
            new SimpleMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false },
            clock: () => now))
        {
            session.NarrationUpdated += narrations.Add;
            await session.PreFetchVoiceFrameAsync();
            var report = await session.SubmitTurnAsync("Check screen", fromVoice: true);

            bool preservedOnSession = session.LatestBackdropJpeg is not null &&
                                      session.LatestBackdropJpeg.SequenceEqual(FakeBackdropJpeg);
            bool preservedOnNarration = narrations.Count > 0 &&
                                        narrations.All(n => n.BackdropFrame is not null &&
                                                            n.BackdropFrame.EffectiveBackdropJpeg.SequenceEqual(FakeBackdropJpeg));
            check(report.Completed && preservedOnSession && preservedOnNarration,
                "PR32 #27: preserves uncomposed prewarmed BackdropJpeg across session and prose narration events");
        }

        // 2. Issue #29: Reject stale prewarmed frame captured before last external action & non-cancellable capture race
        var clockTime = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        var desktop29 = new ConfigurableFakeDesktop
        {
            NextFrameFactory = () => new CapturedFrame(
                FrameId: ++_frameIdSeq,
                CapturedAtUtc: clockTime,
                Jpeg: FakeJpegA,
                ImageWidth: 1056,
                ImageHeight: 594,
                DesktopBounds: new PixelRect(0, 0, 1920, 1080),
                MonitorHandle: 101,
                WindowHandle: 1,
                ActiveApp: "Notepad",
                ActiveWindowTitle: "Doc")
        };

        var model29 = new ScriptedStepModel("say \"ok\"\ndone\n");
        var events29 = new List<(string Event, Dictionary<string, object?> Fields)>();
        using (var session = new AgentSession(
            model29,
            SkydiveWireProtocol.Default,
            desktop29,
            new TrackingOverlay(),
            new CapturingTelemetry(events29),
            new SimpleArchive(),
            new SimpleMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false },
            clock: () => clockTime))
        {
            // Simulate voice prefetch at T=0, then an external OS action at T=+100ms
            await session.PreFetchVoiceFrameAsync();
            clockTime = clockTime.AddMilliseconds(100);
            session.CaptureCoordinator.RecordExternalOsActionExecuted();
            clockTime = clockTime.AddMilliseconds(50);

            int capturesBefore = desktop29.CaptureCount;
            var rep = await session.SubmitTurnAsync("After action", fromVoice: true);
            bool rejectedStale = desktop29.CaptureCount == capturesBefore + 1 &&
                                 !events29.Any(e => e.Event == "capture.prefetch_reused");
            check(rep.Completed && rejectedStale,
                "PR32 #29: rejects stale prewarmed voice frame captured prior to LastExternalActionAtUtc");
        }

        // 3. Issue #29: Non-cancellable pre-action capture race (capture starts BEFORE external action, finishes AFTER)
        var raceClock = new DateTimeOffset(2026, 12, 24, 12, 5, 0, TimeSpan.Zero);
        var captureStartedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCaptureTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var raceDesktop = new ConfigurableFakeDesktop
        {
            OnCaptureAsync = async _ =>
            {
                captureStartedTcs.TrySetResult();
                await releaseCaptureTcs.Task.ConfigureAwait(false);
                return new CapturedFrame(99, raceClock, FakeJpegA, 1056, 594, new PixelRect(0, 0, 1920, 1080), 101, 1, "App", "Win");
            }
        };
        using (var raceSession = new AgentSession(
            new ScriptedStepModel("say \"ok\"\ndone\n"),
            SkydiveWireProtocol.Default,
            raceDesktop,
            new TrackingOverlay(),
            NullTelemetrySink.Instance,
            new SimpleArchive(),
            new SimpleMemory(),
            clock: () => raceClock))
        {
            var prefetchTask = raceSession.PreFetchVoiceFrameAsync();
            await captureStartedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
            raceClock = raceClock.AddMilliseconds(80);
            raceSession.CaptureCoordinator.RecordExternalOsActionExecuted();
            raceClock = raceClock.AddMilliseconds(20);
            releaseCaptureTcs.TrySetResult();
            await prefetchTask.WaitAsync(TimeSpan.FromSeconds(2));

            bool consumedStale = raceSession.CaptureCoordinator.TryConsumeFreshPrefetchedFrame(false, out _, out _);
            check(!consumedStale,
                "PR32 #29 review fix: non-cancellable pre-action prefetch completing after external action is discarded");
        }

        var suspended = new TaskCompletionSource<CapturedFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var onsetDesktop = new ConfigurableFakeDesktop { NextFrame = composedWithBackdrop };
        using (var session = new AgentSession(new ScriptedStepModel("done\n"), SkydiveWireProtocol.Default,
                   onsetDesktop, new TrackingOverlay(), NullTelemetrySink.Instance, new SimpleArchive(), new SimpleMemory(),
                   clock: () => now))
        {
            session.OnVoiceSessionStarted();
            session.OnVoiceSpeechStarted("one");
            await session.PreFetchVoiceFrameAsync();
            session.OnVoiceSpeechStarted("two");
            bool replaced = !session.CaptureCoordinator.TryPeekFreshPrefetchedFrame(out _, out _);
            onsetDesktop.OnCaptureAsync = _ => suspended.Task;
            var prefetch = session.PreFetchVoiceFrameAsync();
            bool miss = !session.CaptureCoordinator.TryConsumeFreshPrefetchedFrame(false, out _, out _);
            suspended.SetResult(composedWithBackdrop);
            await prefetch.WaitAsync(TimeSpan.FromSeconds(2));
            check(replaced && miss && !session.CaptureCoordinator.TryPeekFreshPrefetchedFrame(out _, out _),
                "A new onset invalidates its predecessor and consumption fences a late, non-cancellable prefetch");

            var queuedBeforeLock = session.OnVoiceSpeechStarted("before-lock");
            session.CaptureCoordinator.FinalizeCapturedFrame(composedWithBackdrop);
            session.InvalidateVoiceSessionGeneration(markSessionInactive: true);
            session.CaptureCoordinator.Reset();
            bool cleared = session.LatestCapturedFrame is null && session.LatestBackdropJpeg is null &&
                           session.ActiveCapturedDisplayHandle == 0 && session.CaptureCoordinator.LastFullFrameWidth == 0;
            session.OnVoiceSessionStarted();
            var freshOnset = session.OnVoiceSpeechStarted("after-unlock");
            onsetDesktop.OnCaptureAsync = null;
            onsetDesktop.NextFrame = composedWithBackdrop with { FrameId = 11 };
            await session.PreFetchVoiceFrameAsync(onsetRevision: freshOnset);
            int captures = onsetDesktop.CaptureCount;
            await session.PreFetchVoiceFrameAsync(onsetRevision: queuedBeforeLock);
            bool fresh = session.CaptureCoordinator.TryConsumeFreshPrefetchedFrame(false, out var accepted, out _);
            await session.PreFetchVoiceFrameAsync(onsetRevision: freshOnset);
            check(cleared && fresh && accepted?.FrameId == 11 && onsetDesktop.CaptureCount == captures &&
                  !session.CaptureCoordinator.TryPeekFreshPrefetchedFrame(out _, out _),
                "A queued pre-lock worker cannot replace the new frame; the fresh onset can only be consumed once");

            await session.PreFetchVoiceFrameAsync();
            onsetDesktop.ActivePidProvider = () =>
            {
                session.CaptureCoordinator.RecordExternalOsActionExecuted();
                return 0;
            };
            check(!session.CaptureCoordinator.TryConsumeFreshPrefetchedFrame(false, out _, out _),
                "An external action during live focus validation invalidates even a same-tick prefetch");
        }

        // 4. Issue #29: Single-use Tier-2 interrupted external action summary
        var interruptGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstActionDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var modelInt = new RecordingScriptedModel(
            (_, _) => Task.FromResult("hotkey search\nsleep 5000\n"),
            (_, _) => Task.FromResult("say \"recovered\"\ndone\n"),
            (_, _) => Task.FromResult("say \"clean\"\ndone\n"));
        var desktopInt = new ConfigurableFakeDesktop
        {
            OnExecuteAction = cmd =>
            {
                if (cmd.Action is HotkeyAction)
                    firstActionDone.TrySetResult();
                return ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true);
            },
            OnWaitEarlyExitAsync = async (baseline, _, ct) =>
            {
                await interruptGate.Task.WaitAsync(ct).ConfigureAwait(false);
                return (baseline, false, true);
            }
        };
        using (var sessionInt = new AgentSession(
            modelInt,
            SkydiveWireProtocol.Default,
            desktopInt,
            new TrackingOverlay(),
            NullTelemetrySink.Instance,
            new SimpleArchive(),
            new SimpleMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false }))
        {
            var turn1 = sessionInt.SubmitTurnAsync("Launch app", fromVoice: false);
            await firstActionDone.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await sessionInt.InterruptAsync("voice_barge_in");
            var rep1 = await turn1.WaitAsync(TimeSpan.FromSeconds(2));

            var rep2 = await sessionInt.SubmitTurnAsync("Do something else", fromVoice: true);
            var rep3 = await sessionInt.SubmitTurnAsync("Third turn", fromVoice: true);

            bool turn2SawSummary = modelInt.UserTexts.Count >= 2 &&
                                   modelInt.UserTexts[1].Contains("Interrupted prior turn executed: hotkey search", StringComparison.Ordinal);
            bool turn3Consumed = modelInt.UserTexts.Count >= 3 &&
                                 !modelInt.UserTexts[2].Contains("Interrupted prior turn executed:", StringComparison.Ordinal);
            check(rep1.Interrupted && rep2.Completed && rep3.Completed && turn2SawSummary && turn3Consumed,
                "PR32 #29: injects single-use Tier-2 'Interrupted prior turn executed' summary after interrupting external OS action");
        }

        // 5. Issue #29: Windows Search launcher focus verification (success on delayed open & fail-closed abort when missing)
        int pollCalls = 0;
        var launcherOkDesktop = new ConfigurableFakeDesktop
        {
            LauncherProbe = () => ++pollCalls >= 2
        };
        var modelLauncherOk = new ScriptedStepModel(
            "hotkey search\ntext Calculator\npress return\n",
            "say \"Opened\"\ndone\n");
        using (var sessionOk = new AgentSession(
            modelLauncherOk,
            SkydiveWireProtocol.Default,
            launcherOkDesktop,
            new TrackingOverlay(),
            NullTelemetrySink.Instance,
            new SimpleArchive(),
            new SimpleMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                SearchLauncherVerificationTimeoutMs = 150,
                SearchLauncherVerificationPollIntervalMs = 10
            }))
        {
            var r = await sessionOk.SubmitTurnAsync("Open Calculator", fromVoice: false);
            check(r.Completed && launcherOkDesktop.ExecutedTools.SequenceEqual(["hotkey", "text", "press"]) && pollCalls >= 2,
                "PR32 #29: Windows Search focus verification polls until overlay opens then executes trailing text/press");
        }

        var launcherFailEvents = new List<(string Event, Dictionary<string, object?> Fields)>();
        var launcherFailDesktop = new ConfigurableFakeDesktop
        {
            LauncherProbe = () => false
        };
        var modelLauncherFail = new RecordingScriptedModel(
            (_, _) => Task.FromResult("hotkey search\ntext SecretCommand\npress return\n"),
            (_, _) => Task.FromResult("say \"Aborted safely\"\ndone\n"));
        using (var sessionFail = new AgentSession(
            modelLauncherFail,
            SkydiveWireProtocol.Default,
            launcherFailDesktop,
            new TrackingOverlay(),
            new CapturingTelemetry(launcherFailEvents),
            new SimpleArchive(),
            new SimpleMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                SearchLauncherVerificationTimeoutMs = 40,
                SearchLauncherVerificationPollIntervalMs = 10
            }))
        {
            var r = await sessionFail.SubmitTurnAsync("Open app", fromVoice: false);
            bool leakedKeystrokes = launcherFailDesktop.ExecutedTools.Contains("text") || launcherFailDesktop.ExecutedTools.Contains("press");
            bool loggedFail = launcherFailEvents.Any(e => e.Event == "search_launcher.focus_verification_failed" &&
                                                          (int)e.Fields["skipped_commands"]! == 2);
            bool reportedDiag = modelLauncherFail.UserTexts.Count >= 2 &&
                                modelLauncherFail.UserTexts[1].Contains("Windows Search overlay did not appear", StringComparison.Ordinal);
            check(r.Completed && !leakedKeystrokes && loggedFail && reportedDiag,
                "PR32 #29: aborts trailing text/press commands when Windows Search overlay fails to open (zero keystroke leak)");
        }
    }

    // MARK: - PR #33: Immediate Voice WS Disconnect (#28), Orphan-Frame Rollback & Vision Slimming (#31)

    private static async Task RunPr33VoiceDisconnectRollbackAndVisionChecksAsync(Action<bool, string> check)
    {
        // 1. VoiceForwardingGate monotonic generation & stale callback rejection
        var gate = new VoiceForwardingGate();
        long g1 = gate.BeginStart();
        bool enabledBefore = gate.TryGetActiveGeneration(out _);
        bool enabledG1 = gate.EnableIfMatching(g1) && gate.TryGetActiveGeneration(out long activeGen) && activeGen == g1;
        long g2 = gate.DisableAndAdvance();
        bool disabledAfter = !gate.TryGetActiveGeneration(out _) && !gate.IsEnabled(g1) && !gate.EnableIfMatching(g1) && g2 > g1;
        check(!enabledBefore && enabledG1 && disabledAfter,
            "PR33 #28: VoiceForwardingGate rejects stale generation callbacks and enforces monotonic start/stop ordering");

        // 2. PersistentVoiceClient.StopVoiceTranscriptionAsync immediately closes WS & suppresses late connected callbacks
        var slowConnectReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int disposedSockets = 0;
        bool connectedEventFired = false;

        using (var vc = new PersistentVoiceClient(
            () => new SlowConnectVoiceSocket(slowConnectReady, releaseConnect, () => Interlocked.Increment(ref disposedSockets)),
            connectOnStart: true))
        {
            vc.TranscriptionConnected += (_, _) => connectedEventFired = true;
            var ch = Channel.CreateUnbounded<byte[]>();
            var runTask = vc.RunAsync(ch.Reader.ReadAllAsync(), CancellationToken.None);
            await slowConnectReady.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Stop while handshake is still in-flight
            var stopTask = vc.StopVoiceTranscriptionAsync();
            releaseConnect.TrySetResult();
            await stopTask.WaitAsync(TimeSpan.FromSeconds(3));
            ch.Writer.TryComplete();
            await runTask.WaitAsync(TimeSpan.FromSeconds(3));

            check(vc.ConnectionState == VoiceConnectionState.Disconnected && disposedSockets >= 1 && !connectedEventFired,
                "PR33 #28: StopVoiceTranscriptionAsync immediately aborts in-flight WS handshake without emitting stale connected event");
        }

        // 3. TerraResponsesClient orphan-frame rollback preserves PreviousResponseId and emits terra.aborted_turn_rollback
        var terraEvents = new List<(string Event, Dictionary<string, object?> Fields)>();
        var requestBodies = new List<string>();
        int turnReq = 0;
        var cancelSecondTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new AsyncDelegateHttpHandler(async (req, ct) =>
        {
            string body = await req.Content!.ReadAsStringAsync(ct).ConfigureAwait(false);
            requestBodies.Add(body);
            int n = Interlocked.Increment(ref turnReq);
            if (n == 2)
            {
                cancelSecondTcs.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }

            string sse =
                $"data: {{\"type\":\"response.created\",\"response\":{{\"id\":\"resp_rb_{n}\"}}}}\r\n\r\n" +
                $"data: {{\"type\":\"response.output_text.delta\",\"delta\":\"say \\\"ok {n}\\\"\\ndone\"}}\r\n\r\n" +
                $"data: {{\"type\":\"response.completed\",\"response\":{{\"id\":\"resp_rb_{n}\",\"status\":\"completed\"}}}}\r\n\r\n";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
        });

        using (var terra = new TerraResponsesClient(
            FakeConnection,
            handler,
            TerraClientOptions.FromEnvironment(k => k == SkydiveEnvConfig.ImageDetailEnvVar ? "high" : null, enableChaining: true),
            new CapturingTelemetry(terraEvents)))
        {
            // Turn 1 commits cleanly -> resp_rb_1
            await terra.StreamTurnAsync(
                new ModelTurnRequest("inst", "Turn 1", [new FrameAttachment(FakeJpegA, 1056, 594, "F1")]),
                _ => { },
                CancellationToken.None);

            // Turn 2 gets cancelled mid-flight -> must roll back its orphan image while keeping resp_rb_1!
            using var cts2 = new CancellationTokenSource();
            var t2 = terra.StreamTurnAsync(
                new ModelTurnRequest("inst", "Turn 2 aborted", [new FrameAttachment(FakeJpegB, 1056, 594, "F2")]),
                _ => { },
                cts2.Token);
            await cancelSecondTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cts2.Cancel();
            try { await t2; } catch (OperationCanceledException) { }

            // Turn 3 replacement turn -> must reuse previous_response_id=resp_rb_1 and send ONLY 1 image (F3), NOT F2+F3!
            await terra.StreamTurnAsync(
                new ModelTurnRequest("inst", "Turn 3 replacement", [new FrameAttachment(FakeJpegA, 1056, 594, "F3")]),
                _ => { },
                CancellationToken.None);

            var rbEv = terraEvents.FirstOrDefault(e => e.Event == "terra.aborted_turn_rollback");
            using var req3Doc = JsonDocument.Parse(requestBodies[2]);
            bool preservedPrevId = req3Doc.RootElement.TryGetProperty("previous_response_id", out var prevProp) &&
                                   prevProp.GetString() == "resp_rb_1";
            int imagesInReq3 = CountJsonPropertyValue(requestBodies[2], "\"type\":\"input_image\"");
            bool detailHighApplied = requestBodies[2].Contains("\"detail\":\"high\"", StringComparison.Ordinal);

            check(rbEv.Event != null &&
                  (int)rbEv.Fields["rolled_back_images"]! == 1 &&
                  (bool)rbEv.Fields["preserved_chain"]! &&
                  preservedPrevId &&
                  imagesInReq3 == 1 &&
                  detailHighApplied &&
                  terra.Window.ImageCount == 2,
                "PR33 #31: orphan-frame rollback restores window, preserves previous_response_id cache chain, sends 1 replacement image, and honors SKYDIVE_IMAGE_DETAIL");
        }

        // 4. EnvConfig SKYDIVE_CAPTURE_MAX_WIDTH (default 1056, clamped 640..1600) & Multi-display strip cadence
        check(SkydiveEnvConfig.ParseCaptureMaxWidth(null) == 1056 &&
              SkydiveEnvConfig.ParseCaptureMaxWidth("500") == 640 &&
              SkydiveEnvConfig.ParseCaptureMaxWidth("1280") == 1280 &&
              SkydiveEnvConfig.ParseCaptureMaxWidth("4000") == 1600 &&
              SkydiveEnvConfig.ParseImageDetail("low") == TerraImageDetail.Low &&
              SkydiveEnvConfig.ParseImageDetail("invalid") == TerraImageDetail.Auto &&
              !SessionCaptureCoordinator.ShouldIncludeMultiDisplayStripOnContinuation(1, false, false, false) &&
              !SessionCaptureCoordinator.ShouldIncludeMultiDisplayStripOnContinuation(5, false, false, false) &&
              SessionCaptureCoordinator.ShouldIncludeMultiDisplayStripOnContinuation(6, false, false, false) &&
              SessionCaptureCoordinator.ShouldIncludeMultiDisplayStripOnContinuation(2, isPeekingDisplay: true, false, false) &&
              SessionCaptureCoordinator.ShouldIncludeMultiDisplayStripOnContinuation(2, false, holdingDisplaySwitchFrames: true, false) &&
              SessionCaptureCoordinator.ShouldIncludeMultiDisplayStripOnContinuation(2, false, false, hasPendingDisplayNotice: true),
            "PR33 #31: EnvConfig clamps SKYDIVE_CAPTURE_MAX_WIDTH (default 1056) & SKYDIVE_IMAGE_DETAIL, and multi-display strip gates to every 6th/transition turn");
    }

    // MARK: - PR #36: High-Speed Continuous Control Engine (25ms pacing, motion stabilization, RapidPressBurstWatchdog)

    private static async Task RunPr36ContinuousSpeedEngineChecksAsync(Action<bool, string> check)
    {
        // 1. PressPacingProfile: ~25ms rapid unmodified vs ~42ms boundary/modified/chord
        var rapidArrow = PressPacingProfile.Resolve("down");
        var rapidLetter = PressPacingProfile.Resolve("a");
        var returnKey = PressPacingProfile.Resolve("return");
        var tabKey = PressPacingProfile.Resolve("tab");
        var escKey = PressPacingProfile.Resolve("escape");
        var heldMod = PressPacingProfile.Resolve("down", heldInputs: ["ctrl"]);
        var chord = PressPacingProfile.Resolve("ctrl+c");

        check(rapidArrow is { KeyDownHoldMs: 10, PostKeyUpSettleMs: 15, IsRapidUnmodified: true, TotalMs: 25 } &&
              rapidLetter.IsRapidUnmodified &&
              !returnKey.IsRapidUnmodified && returnKey.TotalMs == 42 &&
              !tabKey.IsRapidUnmodified &&
              !escKey.IsRapidUnmodified &&
              !heldMod.IsRapidUnmodified &&
              !chord.IsRapidUnmodified,
            "PR36: PressPacingProfile assigns 25ms (10+15) to rapid unmodified keys and 42ms (18+24) to boundary/modified keys");

        // 2. 4x4 local max-block MAD catches localized ~25% board change while whole-screen MAD dilutes it
        byte[] baseThumb = MakeSolidThumb(40);
        byte[] localMoved = MakeSolidThumb(40);
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
                localMoved[y * 32 + x] = 90; // 64/640 = 10% of screen changed by +50 luma -> global MAD=5, max-block MAD=50
        double globalMad = LumaThumbnailMetrics.ComputeMeanAbsDiff(baseThumb, localMoved);
        double maxBlockMad = LumaThumbnailMetrics.ComputeMaxBlockMad(baseThumb, localMoved);
        check(Math.Abs(globalMad - 5.0) < 0.01 && Math.Abs(maxBlockMad - 50.0) < 0.01,
            "PR36: LumaThumbnailMetrics.ComputeMaxBlockMad detects localized 4x4 tile motion without whole-screen dilution");

        // 3. StreamThumbnailBuffer idle heartbeat keeps static frame fresh across 3s LLM TTFT
        var ring = new StreamThumbnailBuffer(capacity: 4);
        ring.Start(displayHandle: 101, excludedSelf: true, nowSeconds: 10.0);
        ring.RecordFrame(baseThumb, nowSeconds: 10.1);
        ring.RecordIdleHeartbeat(nowSeconds: 12.5);
        var freshAt13 = ring.GetLatestSample(targetDisplayHandle: 101, nowSeconds: 13.0, maxAgeSeconds: 2.0);
        var wrongDisplay = ring.GetLatestSample(targetDisplayHandle: 202, nowSeconds: 13.0, maxAgeSeconds: 2.0);
        var staleAt15 = ring.GetLatestSample(targetDisplayHandle: 101, nowSeconds: 15.0, maxAgeSeconds: 2.0);
        check(freshAt13 is { Sequence: 1 } && wrongDisplay is null && staleAt15 is null,
            "PR36: StreamThumbnailBuffer idle heartbeats preserve static thumbnails across 2-3s TTFT while scoping by display");

        // 4. Sequence-aware MotionStabilizationDetector: repeated identical sequence never falsely stabilizes early
        var seqDet = new MotionStabilizationDetector(baseThumb, initialSequence: 10, requiredStableFrames: 2);
        var p1 = seqDet.Observe(elapsedMs: 16, currentThumb: baseThumb, sequence: 10);
        var p2 = seqDet.Observe(elapsedMs: 32, currentThumb: baseThumb, sequence: 10);
        var p3 = seqDet.Observe(elapsedMs: 48, currentThumb: baseThumb, sequence: 10);
        var p4 = seqDet.Observe(elapsedMs: 64, currentThumb: localMoved, sequence: 11); // motion seen!
        var p5 = seqDet.Observe(elapsedMs: 80, currentThumb: localMoved, sequence: 12); // stable #1
        var p6 = seqDet.Observe(elapsedMs: 96, currentThumb: localMoved, sequence: 13); // stable #2 -> stabilizedEarly!
        check(p1 == MotionStabilizationStepResult.KeepWaiting &&
              p2 == MotionStabilizationStepResult.KeepWaiting &&
              p3 == MotionStabilizationStepResult.KeepWaiting &&
              p4 == MotionStabilizationStepResult.KeepWaiting &&
              p5 == MotionStabilizationStepResult.KeepWaiting &&
              p6 == MotionStabilizationStepResult.StabilizedEarly &&
              seqDet.SawMotion,
            "PR36: MotionStabilizationDetector requires distinct sequences (never falsely stabilizes on repeated 15fps polls)");

        // 4b. Static no-damage quiet window (95ms) stabilizes cleanly
        var quietDet = new MotionStabilizationDetector(baseThumb, initialSequence: 20);
        var qEarly = quietDet.Observe(elapsedMs: 80, currentThumb: baseThumb, sequence: 20);
        var qQuiet = quietDet.Observe(elapsedMs: 96, currentThumb: baseThumb, sequence: 20);
        check(qEarly == MotionStabilizationStepResult.KeepWaiting && qQuiet == MotionStabilizationStepResult.StabilizedEarly,
            "PR36: MotionStabilizationDetector stabilizes static screen cleanly after 95ms no-damage quiet window");

        async Task<MotionStabilizationOutcome> SimulateAsync(Func<int, (byte[] Thumbnail, long Sequence)> sample)
        {
            int ms = 0;
            return await MotionStabilizationDetector.WaitAsync(
                () =>
                {
                    var (thumb, sequence) = sample(ms);
                    return ValueTask.FromResult<StreamThumbnailSample?>(new(sequence, 101, ms / 1000.0, thumb));
                },
                delay => { ms += delay; return Task.FromResult(true); },
                baselineThumb: baseThumb, nowMs: () => ms);
        }

        var slowFrame = await SimulateAsync(ms => ms < 32 ? (baseThumb, 1L) : (localMoved, ms < 99 ? 2L : 3L));
        var inMotion = await SimulateAsync(ms => ms < 67 ? (localMoved, 1L) : (baseThumb, 2L));
        var staticFrames = await SimulateAsync(ms => (baseThumb, ms / 16));
        var seeded = await SimulateAsync(ms => (localMoved, ms < 67 ? 1L : 2L));
        var frozenAfterMotion = await SimulateAsync(_ => (localMoved, 1L));
        check(frozenAfterMotion is { Reason: MotionStabilizationReason.Capped, SawMotion: true, ElapsedMs: 120 },
            "A reused WGC sequence is not a distinct quiet frame after motion");
        var gradual = new MotionStabilizationDetector(baseThumb, initialSequence: 1);
        check(gradual.Observe(16, MakeSolidThumb(42), 2) == MotionStabilizationStepResult.KeepWaiting &&
              gradual.Observe(32, MakeSolidThumb(44), 3) == MotionStabilizationStepResult.KeepWaiting &&
              gradual.SawMotion && gradual.Observe(64, MakeSolidThumb(44), 4) == MotionStabilizationStepResult.StabilizedEarly,
            "A slow cumulative change crossing the motion threshold needs a later quiet frame");
        check(slowFrame is { Reason: MotionStabilizationReason.StabilizedEarly, SawMotion: true, ElapsedMs: 112 } &&
              seeded is { Reason: MotionStabilizationReason.StabilizedEarly, SawMotion: true, ElapsedMs: 80 } &&
              inMotion is { Reason: MotionStabilizationReason.Capped, SawMotion: true, ElapsedMs: 120 } &&
              staticFrames is { Reason: MotionStabilizationReason.StabilizedEarly, SawMotion: false, ElapsedMs: 96 },
            $"15fps settle: delayed frame {slowFrame.ElapsedMs}, seeded {seeded.ElapsedMs}, animation {inMotion.ElapsedMs}, quiet {staticFrames.ElapsedMs} ms");

        var intermediate = MakeSolidThumb(43);
        var repaint = new MotionStabilizationDetector(baseThumb, initialSequence: 1);
        check(repaint.Observe(32, intermediate, 2) == MotionStabilizationStepResult.KeepWaiting &&
              repaint.Observe(64, intermediate, 3) == MotionStabilizationStepResult.KeepWaiting &&
              repaint.Observe(96, intermediate, 4) == MotionStabilizationStepResult.KeepWaiting &&
              repaint.Observe(120, intermediate, 4) == MotionStabilizationStepResult.Capped && !repaint.SawMotion,
            "Intermediate repaint below the motion threshold restarts static quiet time; stale sequence cannot settle it");

        // 5. RapidPressBurstWatchdog: Tier 1 PID change (1-step), Tier 2 2-consecutive-no-ops, and lagging pre-step frame sync
        var wdPid = new RapidPressBurstWatchdog();
        wdPid.BeginIfNeeded(initialPid: 500, initialReading: new RapidPressBurstWatchdog.ThumbnailReading(baseThumb, 1, 1.0), nowSeconds: 1.0);
        var pidAbort = wdPid.RecordExecutedStep(currentPid: 600, reading: null, stepStartedAtSeconds: 1.01, nowSeconds: 1.03, remainingQueuedPressCount: 4);
        check(pidAbort is { Reason: RapidPressBurstAbortReason.ForegroundAppChanged, AbortedCount: 4, ExecutedInBurst: 1 },
            "PR36: RapidPressBurstWatchdog Tier 1 aborts immediately on 1-step foreground PID change");

        var wdNoOp = new RapidPressBurstWatchdog();
        wdNoOp.BeginIfNeeded(initialPid: 500, initialReading: new RapidPressBurstWatchdog.ThumbnailReading(baseThumb, 1, 1.0), nowSeconds: 1.0);
        // Lagging pre-step frame (timestamp 1.005 < stepStartedAt 1.01) syncs baseline without counting as no-op!
        var lagStep = wdNoOp.RecordExecutedStep(500, new RapidPressBurstWatchdog.ThumbnailReading(baseThumb, 2, 1.005), stepStartedAtSeconds: 1.01, nowSeconds: 1.03, remainingQueuedPressCount: 5);
        int noOpsAfterLag = wdNoOp.ConsecutiveNoOps;
        var noop1 = wdNoOp.RecordExecutedStep(500, new RapidPressBurstWatchdog.ThumbnailReading(baseThumb, 3, 1.04), stepStartedAtSeconds: 1.03, nowSeconds: 1.06, remainingQueuedPressCount: 4);
        var noop2 = wdNoOp.RecordExecutedStep(500, new RapidPressBurstWatchdog.ThumbnailReading(baseThumb, 4, 1.08), stepStartedAtSeconds: 1.06, nowSeconds: 1.09, remainingQueuedPressCount: 3);
        check(lagStep is null && noOpsAfterLag == 0 && noop1 is null &&
              noop2 is { Reason: RapidPressBurstAbortReason.ConsecutiveVisualNoOps, AbortedCount: 3 },
            "PR36: RapidPressBurstWatchdog syncs lagging pre-step frame without false no-op and aborts on 2 consecutive visual no-ops");

        // 6. AgentSession end-to-end rapid press burst watchdog abort + motion-stabilized settle telemetry
        var burstEvents = new List<(string Event, Dictionary<string, object?> Fields)>();
        int stepCounter = 0;
        var burstDesktop = new ConfigurableFakeDesktop
        {
            ActivePid = 700,
            StreamSampleProvider = () => new StreamThumbnailSample(++stepCounter, 101, StreamThumbnailBuffer.MonotonicNowSeconds(), baseThumb),
            OnExecuteAction = _ =>
            {
                if (stepCounter >= 2)
                    burstDesktopPidShift = 888;
                return ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true);
            }
        };
        burstDesktop.ActivePidProvider = () => burstDesktopPidShift ?? 700;
        burstDesktopPidShift = null;

        var burstModel = new ScriptedStepModel(
            "press right\npress right\npress right\npress right\npress right\n",
            "say \"Stopped burst\"\ndone\n");
        using (var burstSession = new AgentSession(
            burstModel,
            SkydiveWireProtocol.Default,
            burstDesktop,
            new TrackingOverlay(),
            new CapturingTelemetry(burstEvents),
            new SimpleArchive(),
            new SimpleMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false }))
        {
            var rep = await burstSession.SubmitTurnAsync("Fast arrows", fromVoice: false);
            bool abortedEarly = burstDesktop.ExecutedTools.Count < 5;
            bool loggedAbort = burstEvents.Any(e => e.Event == "rapid_press_burst.aborted");
            bool loggedMotionSettle = burstEvents.Any(e => e.Event == "capture.motion_stabilized_settle");
            check(rep.Completed && abortedEarly && loggedAbort && loggedMotionSettle,
                "PR36: AgentSession aborts runaway rapid press micro-batch via watchdog and runs motion-stabilized capture");
        }
    }

    private static int? burstDesktopPidShift;

    // MARK: - PR #39: HybridVoiceActivityDetector & Issue #18 Far-Field Voice / Active-Turn Barge-In Guard

    private static async Task RunPr39HybridVadAndBargeInGuardChecksAsync(Action<bool, string> check)
    {
        // 1. EnvConfig parsing & clamping for far-field and active-turn RMS floors
        check(Math.Abs(SkydiveEnvConfig.ParseVadPeakRms(null, SkydiveEnvConfig.DefaultVadMinUtterancePeakRms) - 0.015) < 1e-9 &&
              Math.Abs(SkydiveEnvConfig.ParseVadPeakRms(null, SkydiveEnvConfig.DefaultVadActiveTurnMinPeakRms) - 0.024) < 1e-9 &&
              Math.Abs(SkydiveEnvConfig.ParseVadPeakRms("0", 0.015) - 0.0) < 1e-9 &&
              Math.Abs(SkydiveEnvConfig.ParseVadPeakRms("0.9", 0.015) - 0.5) < 1e-9 &&
              Math.Abs(SkydiveEnvConfig.ParseVadPeakRms("-0.2", 0.015) - 0.0) < 1e-9,
            "PR39: EnvConfig parses and clamps SKYDIVE_VAD_MIN_UTTERANCE_PEAK_RMS (0.015) and SKYDIVE_VAD_ACTIVE_TURN_MIN_PEAK_RMS (0.024)");

        // 2. HybridVoiceActivityDetector: far-field rejection clears chunksToSend unconditionally, near-field commits with metrics
        byte[] floor40 = MakeSinePcm16(40, targetRms: 0.002);
        byte[] mediumFar40 = MakeSinePcm16(40, targetRms: 0.012); // >= neural onset floor (~0.00975), < 0.015 minPeak
        byte[] nearField40 = MakeSinePcm16(40, targetRms: 0.060);

        var stubNeural = new SequenceSpeechDetector(
            0.92f, 0.92f, 0.92f, 0.92f, // 4 medium-far frames (160ms)
            0.05f, 0.05f, 0.05f, 0.05f, 0.05f, // 5 silence frames (200ms) -> end & reject as far-field!
            0.95f, 0.95f, 0.95f,        // 3 near-field frames (120ms)
            0.05f, 0.05f, 0.05f, 0.05f, 0.05f); // 5 silence frames -> commit!

        var vad = new HybridVoiceActivityDetector(
            new HybridVadConfiguration
            {
                SilenceDurationMs = 200,
                PreRollChunks = 2,
                NeuralMinSpeechMs = 80,
                NeuralMinOnsetFrames = 1,
                MinUtterancePeakRms = 0.015
            },
            speechDetector: stubNeural);

        for (int i = 0; i < 4; i++) _ = vad.Process(mediumFar40);
        HybridVadDecision? farDecision = null;
        for (int i = 0; i < 5; i++)
        {
            var d = vad.Process(floor40);
            if (d.DidEndSpeech) farDecision = d;
        }

        for (int i = 0; i < 3; i++) _ = vad.Process(nearField40);
        HybridVadDecision? nearDecision = null;
        for (int i = 0; i < 5; i++)
        {
            var d = vad.Process(floor40);
            if (d.DidEndSpeech) nearDecision = d;
        }

        check(farDecision is { ShouldCommit: false, ShouldClearBuffer: true, RejectedAsFarField: true } &&
              farDecision.ChunksToSend.Count == 0 &&
              nearDecision is { ShouldCommit: true, ShouldClearBuffer: false, RejectedAsFarField: false, UtteranceMetrics: not null } &&
              Math.Abs(nearDecision.UtteranceMetrics!.PeakRms - 0.060) < 0.004 &&
              nearDecision.UtteranceMetrics.FrameCount == 3,
            "PR39: HybridVoiceActivityDetector rejects far-field speech (<0.015) with cleared chunks and commits near-field speech with accurate metrics");

        // 2b. ForceEndTurn resets dirty neural detector cleanly
        var dirtyDet = new SequenceSpeechDetector(0.9f);
        var vadDirty = new HybridVoiceActivityDetector(new HybridVadConfiguration { NeuralMinOnsetFrames = 2 }, speechDetector: dirtyDet);
        _ = vadDirty.Process(nearField40); // 1 frame -> pending onset, detector dirty
        _ = vadDirty.ForceEndTurn();
        check(dirtyDet.ResetCount == 1 && !vadDirty.IsSpeaking && vadDirty.PendingOnsetCount == 0,
            "PR39 review fix: HybridVoiceActivityDetector.ForceEndTurn resets dirty neural detector even during pending onset");

        // 3. ActiveTurnBargeInGuard bilingual classification
        var guard = new ActiveTurnBargeInGuard(minUtterancePeakRms: 0.015, activeTurnMinPeakRms: 0.024);
        var ghostMetrics = new SpeechUtteranceMetrics(PeakRms: 0.010, MeanRms: 0.008, SpeechDurationMs: 200, FrameCount: 5);
        var softNearMetrics = new SpeechUtteranceMetrics(PeakRms: 0.019, MeanRms: 0.015, SpeechDurationMs: 200, FrameCount: 5);
        var loudNearMetrics = new SpeechUtteranceMetrics(PeakRms: 0.055, MeanRms: 0.040, SpeechDurationMs: 240, FrameCount: 6);

        check(!guard.Evaluate("停", ghostMetrics).ShouldAllow && guard.Evaluate("停", ghostMetrics).Reason == "far_field_ghost" &&
              !guard.Evaluate("stop", ghostMetrics).ShouldAllow &&
              guard.Evaluate("先停一下", softNearMetrics).ShouldAllow &&
              guard.Evaluate("oh, please stop", softNearMetrics).ShouldAllow &&
              guard.Evaluate("往上", softNearMetrics).ShouldAllow &&
              guard.Evaluate("right", softNearMetrics).ShouldAllow &&
              !guard.Evaluate("open settings please", softNearMetrics).ShouldAllow &&
              guard.Evaluate("open settings please", softNearMetrics).Reason == "low_energy_during_active_turn" &&
              !guard.Evaluate("是的，然后。", loudNearMetrics).ShouldAllow &&
              !guard.Evaluate("因为因为", loudNearMetrics).ShouldAllow &&
              !guard.Evaluate("嗯好的", loudNearMetrics).ShouldAllow &&
              !guard.Evaluate("um, yeah, okay", loudNearMetrics).ShouldAllow &&
              guard.Evaluate("改打开记事本", loudNearMetrics).ShouldAllow &&
              guard.Evaluate("actually open calculator", loudNearMetrics).ShouldAllow,
            "PR39: ActiveTurnBargeInGuard enforces bilingual control/directional allowlist, interjection stripping, far-field ghost & active-turn RMS floors, and DP filler rejection");

        // 4. PersistentVoiceClient commit error classifier + 1:1 FIFO metrics correlation + FarFieldRejected event
        check(PersistentVoiceClient.IsCommitError("input_audio_buffer_commit_empty", "empty") &&
              PersistentVoiceClient.IsCommitError("audio_too_short", "") &&
              PersistentVoiceClient.IsCommitError(null, "buffer too small to commit") &&
              !PersistentVoiceClient.IsCommitError("rate_limit_exceeded", "slow down"),
            "PR39: PersistentVoiceClient.IsCommitError classifies commit errors cleanly for FIFO alignment");

        // End-to-end PersistentVoiceClient: far-field utterance rejected before commit, near-field utterance carries metrics on final event
        SpeechUtteranceMetrics? rejectedFar = null;
        VoiceTranscriptEvent? finalEv = null;
        int commitCount = 0;

        var turnDet = new AcousticTurnDetector(new AcousticTurnOptions
        {
            OnsetWindowFrames = 2,
            OnsetRequiredVoicedFrames = 2,
            EndSilenceMs = 40,
            MinSpeechMs = 40,
            MinSpeechRms = 100.0,
            MinUtterancePeakRms = 0.015,
            RmsPreGateThreshold = 0.002
        });

        using (var vc = new PersistentVoiceClient(
            () => new CommitTranscribingVoiceSocket(() => Interlocked.Increment(ref commitCount)),
            turnDetector: turnDet,
            connectOnStart: true))
        {
            vc.FarFieldRejected += m => rejectedFar = m;
            vc.TranscriptReceived += ev => { if (ev.IsFinal) finalEv = ev; };

            var ch = Channel.CreateUnbounded<byte[]>();
            var runTask = vc.RunAsync(ch.Reader.ReadAllAsync(), CancellationToken.None);

            // Utterance 1: far-field (peak RMS ~0.010 < 0.015, > MinSpeechRms 100/32768=0.003) -> rejected before commit!
            byte[] far20 = MakeSinePcm16(20, targetRms: 0.010);
            byte[] sil20 = new byte[PersistentVoiceClient.FrameBytes20ms];
            for (int i = 0; i < 4; i++) await ch.Writer.WriteAsync(far20);
            for (int i = 0; i < 4; i++) await ch.Writer.WriteAsync(sil20);

            // Utterance 2: near-field (peak RMS ~0.06) -> commits and correlates metrics onto final event!
            byte[] near20 = MakeSinePcm16(20, targetRms: 0.060);
            for (int i = 0; i < 4; i++) await ch.Writer.WriteAsync(near20);
            for (int i = 0; i < 4; i++) await ch.Writer.WriteAsync(sil20);

            ch.Writer.TryComplete();
            await runTask.WaitAsync(TimeSpan.FromSeconds(5));

            check(rejectedFar is not null && rejectedFar.PeakRms < 0.015 &&
                  commitCount == 1 &&
                  finalEv is { IsFinal: true, Text: "near field command", UtteranceMetrics: not null } &&
                  finalEv.UtteranceMetrics!.PeakRms > 0.04,
                "PR39: PersistentVoiceClient rejects far-field utterances before ASR commit and attaches correlated SpeechUtteranceMetrics to final transcript");
        }
    }

    // MARK: - PR #41: Focused Coordinators & Atomic Issue #35 Display-Switch Sync Order

    private static async Task RunPr41CoordinatorAndDisplaySwitchChecksAsync(Action<bool, string> check)
    {
        // 1. Atomic Issue #35 sync order: SetLatestFrame -> UpdateCoordinateSpace -> SetActiveDisplay -> SyncOverlayState -> ActiveDisplayChanged LAST
        var orderLog = new List<string>();
        var overlay = new OrderTrackingOverlay(orderLog);
        var desktop = new ConfigurableFakeDesktop();
        var coord = new SessionCaptureCoordinator(desktop, overlay, NullTelemetrySink.Instance, new AgentSessionOptions(), () => DateTimeOffset.UtcNow);
        coord.ActiveDisplayChanged += h =>
        {
            orderLog.Add($"display_published:{h}|overlay_display={overlay.ActiveDisplayHandle}|frame_display={coord.LatestCapturedFrame?.MonitorHandle}");
        };

        var frame1 = new CapturedFrame(1, DateTimeOffset.UtcNow, FakeJpegA, 1056, 594, new PixelRect(0, 0, 1920, 1080), 101, 1, "App1", "Win1", BackdropJpeg: FakeBackdropJpeg);
        var frame2 = new CapturedFrame(2, DateTimeOffset.UtcNow, FakeJpegB, 1056, 594, new PixelRect(1920, 0, 2560, 1440), 202, 2, "App2", "Win2");

        coord.FinalizeCapturedFrame(frame1);
        orderLog.Clear();
        coord.FinalizeCapturedFrame(frame2);

        bool exactOrder =
            orderLog.Count == 4 &&
            orderLog[0] == "update_coordinate_space:202" &&
            orderLog[1] == "set_active_display:202" &&
            orderLog[2] == "sync_overlay_state:202" &&
            orderLog[3] == "display_published:202|overlay_display=202|frame_display=202";
        check(exactOrder,
            $"PR41 #35: FinalizeCapturedFrame enforces exact atomic sync order (got: {string.Join(" -> ", orderLog)})");

        // 2. TurnEpochCoordinator wakes SleepCheckingEpochAsync immediately when epoch advances
        var epochCoord = new TurnEpochCoordinator();
        var waitCtrl = new AdaptiveWaitController(epochCoord, desktop, NullTelemetrySink.Instance, new AgentSessionOptions());
        long e0 = epochCoord.CurrentEpoch;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var sleepTask = waitCtrl.SleepCheckingEpochAsync(delayMs: 5_000, expectedEpoch: e0, CancellationToken.None);
        await Task.Delay(25);
        epochCoord.Advance();
        bool completedFull = await sleepTask.WaitAsync(TimeSpan.FromSeconds(1));
        sw.Stop();
        check(!completedFull && sw.ElapsedMilliseconds < 500,
            $"PR41: TurnEpochCoordinator wakes in-flight sleep immediately on epoch advance ({sw.ElapsedMilliseconds}ms)");

        // 3. EarlyExitWaitDetector: static 2-quiet-frame exit & foreground PID switch continuous motion exit
        byte[] tBase = MakeSolidThumb(30);
        byte[] tChanged = MakeSolidThumb(180);
        var detStatic = new EarlyExitWaitDetector(baselinePid: 100, baselineThumb: tBase);
        bool s1 = detStatic.Observe(100, 100, tChanged); // macro jump before minFloor
        bool s2 = detStatic.Observe(200, 100, tChanged); // quiet #1
        bool s3 = detStatic.Observe(300, 100, tChanged); // quiet #2 -> early exit!
        check(!s1 && !s2 && s3, "PR41: EarlyExitWaitDetector exits early on macro visual jump + 2 quiet frames");

        var detLive = new EarlyExitWaitDetector(baselinePid: 100, baselineThumb: tBase);
        bool l1 = detLive.Observe(100, 200, MakeSolidThumb(40)); // PID switch + macro jump at 100ms, steady #1
        bool l2 = detLive.Observe(300, 200, MakeSolidThumb(50)); // delta=10 <= 18 steady #2, sinceSwitch=200 < 400
        bool l3 = detLive.Observe(500, 200, MakeSolidThumb(60)); // sinceSwitch=400 >= 400 + macro jump + steady #3 -> early exit!
        var detLiveNoMacro = new EarlyExitWaitDetector(baselinePid: 100, baselineThumb: tBase);
        bool nm1 = detLiveNoMacro.Observe(100, 200, MakeSolidThumb(33)); // PID switch at 100ms, diff 3 < 8 (no macro jump)
        bool nm2 = detLiveNoMacro.Observe(500, 200, MakeSolidThumb(36)); // sinceSwitch=400 < 600, steady #2 -> keep waiting
        bool nm3 = detLiveNoMacro.Observe(700, 200, MakeSolidThumb(33)); // sinceSwitch=600 >= 600, steady #3 -> early exit!
        check(!l1 && !l2 && l3 && !nm1 && !nm2 && nm3, "PR41: EarlyExitWaitDetector exits early on PID switch + steady live-surface motion (with and without macro jump)");
    }

    private static int _frameIdSeq;

    private static byte[] MakeSolidThumb(byte luma)
    {
        var buf = new byte[32 * 20];
        Array.Fill(buf, luma);
        return buf;
    }

    private static byte[] MakeSinePcm16(int durationMs, double targetRms, int sampleRate = VoiceLive.SampleRate)
    {
        int samples = sampleRate * durationMs / 1000;
        double peak = Math.Clamp(targetRms * Math.Sqrt(2.0), 0.0, 1.0);
        var buf = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            double v = peak * Math.Sin(2.0 * Math.PI * 300.0 * i / sampleRate);
            short s = (short)Math.Clamp((int)Math.Round(v * 32768.0), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(i * 2, 2), s);
        }
        return buf;
    }

    private static int CountJsonPropertyValue(string json, string needle)
    {
        int count = 0;
        int idx = 0;
        while ((idx = json.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }

    private sealed class CapturingTelemetry(List<(string Event, Dictionary<string, object?> Fields)> list) : ITelemetrySink
    {
        public string? TelemetryDirectory => null;
        public void RecordEvent(string eventType, int turn, IReadOnlyDictionary<string, object?>? fields = null) =>
            list.Add((eventType, fields is null ? [] : new Dictionary<string, object?>(fields)));
        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class AsyncDelegateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private sealed class ScriptedStepModel(params string[] steps) : IAgentModelClient
    {
        private int _idx;
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            string text = _idx < steps.Length ? steps[_idx++] : "say \"done\"\ndone\n";
            onTextDelta(text);
            return Task.FromResult(new ModelTurnOutcome(text, $"resp_{_idx}", "completed", true));
        }
        public void ResetConversation() { }
    }

    private sealed class RecordingScriptedModel(params Func<ModelTurnRequest, CancellationToken, Task<string>>[] steps) : IAgentModelClient
    {
        private int _idx;
        public List<string> UserTexts { get; } = [];
        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            UserTexts.Add(request.UserText);
            string text = _idx < steps.Length
                ? await steps[_idx++](request, ct).ConfigureAwait(false)
                : "say \"done\"\ndone\n";
            onTextDelta(text);
            return new ModelTurnOutcome(text, $"resp_{_idx}", "completed", true);
        }
        public void ResetConversation() { }
    }

    private sealed class ConfigurableFakeDesktop : IDesktopEnvironment
    {
        public List<string> ExecutedTools { get; } = [];
        public int CaptureCount { get; private set; }
        public CapturedFrame? NextFrame { get; set; }
        public Func<CapturedFrame>? NextFrameFactory { get; set; }
        public Func<CancellationToken, Task<CapturedFrame>>? OnCaptureAsync { get; set; }
        public Func<WireCommand, ToolExecutionResult>? OnExecuteAction { get; set; }
        public Func<CapturedFrame, int, CancellationToken, Task<(CapturedFrame, bool, bool)>>? OnWaitEarlyExitAsync { get; set; }
        public Func<bool>? LauncherProbe { get; set; }
        public Func<StreamThumbnailSample?>? StreamSampleProvider { get; set; }
        public Func<int>? ActivePidProvider { get; set; }
        public int ActivePid { get; set; }

        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "Window";
        public int ActiveExternalProcessId => ActivePidProvider?.Invoke() ?? ActivePid;
        public IReadOnlyList<string> HeldInputs => [];
        public bool? CheckSearchLauncherVisible() => LauncherProbe?.Invoke();
        public StreamThumbnailSample? GetLatestStreamThumbnail() => StreamSampleProvider?.Invoke();
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);

        public async Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct)
        {
            CaptureCount++;
            if (OnCaptureAsync is not null)
                return await OnCaptureAsync(ct).ConfigureAwait(false);
            if (NextFrameFactory is not null)
                return NextFrameFactory();
            return NextFrame ?? new CapturedFrame(1, DateTimeOffset.UtcNow, FakeJpegA, 1056, 594, new PixelRect(0, 0, 1920, 1080), 101, 1, "TestApp", "Window");
        }

        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));

        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForEarlyExitAsync(CapturedFrame baseline, int waitMs, CancellationToken ct) =>
            OnWaitEarlyExitAsync is not null ? OnWaitEarlyExitAsync(baseline, waitMs, ct) : Task.FromResult((baseline, true, true));

        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            ExecutedTools.Add(command.ToolName);
            if (OnExecuteAction is not null)
                return Task.FromResult(OnExecuteAction(command));
            return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true));
        }

        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class TrackingOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class OrderTrackingOverlay(List<string> log) : IOverlayPresenter
    {
        public nint ActiveDisplayHandle { get; private set; }
        public void UpdateCoordinateSpace(CapturedFrame frame) => log.Add($"update_coordinate_space:{frame.MonitorHandle}");
        public void SetActiveDisplay(nint displayHandle)
        {
            ActiveDisplayHandle = displayHandle;
            log.Add($"set_active_display:{displayHandle}");
        }
        public void SyncOverlayState() => log.Add($"sync_overlay_state:{ActiveDisplayHandle}");
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class SimpleArchive : IScreenArchive
    {
        private int _seq;
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => ++_seq;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class SimpleMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => "ok";
    }

    private sealed class SequenceSpeechDetector(params float[] probs) : ISpeechActivityDetector
    {
        private int _idx;
        public int ResetCount { get; private set; }
        public SpeechActivityEvaluation? Evaluate(ReadOnlySpan<byte> pcm24kMono, float startThreshold, float stopThreshold, bool isCurrentlySpeaking)
        {
            float p = _idx < probs.Length ? probs[_idx++] : 0.0f;
            float threshold = isCurrentlySpeaking ? stopThreshold : startThreshold;
            return new SpeechActivityEvaluation(p, p >= threshold);
        }
        public void Reset() => ResetCount++;
    }

    private sealed class SlowConnectVoiceSocket(TaskCompletionSource started, TaskCompletionSource release, Action onDispose) : IVoiceSocketAdapter
    {
        public WebSocketState State { get; private set; } = WebSocketState.None;
        public async Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            State = WebSocketState.Open;
        }
        public Task SendTextAsync(string json, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> ReceiveTextAsync(CancellationToken ct) => Task.FromResult<string?>(null);
        public Task CloseAsync(WebSocketCloseStatus status, string? statusDescription, CancellationToken ct)
        {
            State = WebSocketState.Closed;
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            State = WebSocketState.Closed;
            onDispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CommitTranscribingVoiceSocket(Action onCommit) : IVoiceSocketAdapter
    {
        private readonly Channel<string?> _inbound = Channel.CreateUnbounded<string?>();
        private int _itemSeq;
        public WebSocketState State { get; private set; } = WebSocketState.None;
        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            State = WebSocketState.Open;
            _inbound.Writer.TryWrite("""{"type":"session.created"}""");
            return Task.CompletedTask;
        }
        public Task SendTextAsync(string json, CancellationToken ct)
        {
            if (json.Contains("session.update", StringComparison.Ordinal))
            {
                _inbound.Writer.TryWrite("""{"type":"session.updated","session":{"type":"transcription","audio":{"input":{"format":{"type":"audio/pcm","rate":24000},"transcription":{"model":"azure-streaming-asr"},"turn_detection":null}}}}""");
            }
            else if (json.Contains("input_audio_buffer.commit", StringComparison.Ordinal))
            {
                onCommit();
                string itemId = $"item_{Interlocked.Increment(ref _itemSeq)}";
                _inbound.Writer.TryWrite($"{{\"type\":\"input_audio_buffer.committed\",\"item_id\":\"{itemId}\"}}");
                _inbound.Writer.TryWrite($"{{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"{itemId}\",\"status\":\"completed\",\"transcript\":\"near field command\"}}");
            }
            return Task.CompletedTask;
        }
        public async Task<string?> ReceiveTextAsync(CancellationToken ct) =>
            await _inbound.Reader.WaitToReadAsync(ct) && _inbound.Reader.TryRead(out var msg) ? msg : null;
        public Task CloseAsync(WebSocketCloseStatus status, string? statusDescription, CancellationToken ct)
        {
            State = WebSocketState.Closed;
            _inbound.Writer.TryWrite(null);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            State = WebSocketState.Closed;
            _inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
