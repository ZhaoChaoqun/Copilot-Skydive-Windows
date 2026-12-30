using System.Buffers.Binary;
using System.Text.RegularExpressions;
using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Architecture Contract Tests (aligned 1:1 with macOS PR #42 `ArchitectureContractTests.swift`) locking in all 5
/// core architectural invariants across overlay policy, multi-display zero-resurrection, system prompt semantics,
/// 2x DPI scaling &amp; 0.002 mic-floor VAD, and single-source atomic sync / zero concrete Terra downcasts / zero fanout.
/// </summary>
public static class ArchitectureContractTests
{
    private static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xFF, 0xD9];

    public static async Task RunAsync(Action<bool, string> check)
    {
        RunContract1OverlayCaptureAndClickEffects(check);
        RunContract2MultiDisplayZeroResurrection(check);
        RunContract3SystemPromptSemanticInvariants(check);
        RunContract4PtScaleAndRealisticMicFloorVad(check);
        await RunContract5AtomicDisplaySyncProtocolDispatchAndAudioMeterSilenceAsync(check);
        RunContract6SyntheticInputIsolationStaticFence(check);
    }

    // MARK: - Contract 1: Overlay Capture & Click Effects

    private static void RunContract1OverlayCaptureAndClickEffects(Action<bool, string> check)
    {
        bool overlayDefaultOn = SkydiveEnvConfig.ResolveOverlayCapturable(_ => null);
        bool overlayExplicitOff = !SkydiveEnvConfig.ResolveOverlayCapturable(k => k == SkydiveEnvConfig.OverlayCapturableEnvVar ? "0" : null) &&
                                  !SkydiveEnvConfig.ResolveOverlayCapturable(k => k == SkydiveEnvConfig.OverlayCapturableEnvVar ? "false" : null);
        bool overlayExplicitOn = SkydiveEnvConfig.ResolveOverlayCapturable(k => k == SkydiveEnvConfig.OverlayCapturableEnvVar ? "1" : null);

        bool clickEffectEnvUnset = SkydiveEnvConfig.ResolveClickEffectStyle(_ => null) is null;
        bool clickEffectEnvSpark = SkydiveEnvConfig.ResolveClickEffectStyle(k => k == SkydiveEnvConfig.ClickEffectStyleEnvVar ? "spark" : null) == ClickEffectStyle.Spark;
        bool clickEffectEnvOff = SkydiveEnvConfig.ResolveClickEffectStyle(k => k == SkydiveEnvConfig.ClickEffectStyleEnvVar ? "off" : null) == ClickEffectStyle.Off;

        check(overlayDefaultOn && overlayExplicitOff && overlayExplicitOn &&
              clickEffectEnvUnset && clickEffectEnvSpark && clickEffectEnvOff,
            "Contract 1: SKYDIVE_OVERLAY_CAPTURABLE and SKYDIVE_CLICK_EFFECT_STYLE honor defaults and explicit overrides");
    }

    // MARK: - Contract 2: Multi-Display Display 1 -> Display 2 -> Display 1 Zero-Resurrection

    private static void RunContract2MultiDisplayZeroResurrection(Action<bool, string> check)
    {
        var overlay = new MultiDisplayCanonicalOverlayMock();
        var projector = new DesktopOverlayProjector(overlay);
        var coord = new SessionCaptureCoordinator(
            new MinimalDesktop(),
            overlay,
            NullTelemetrySink.Instance,
            new AgentSessionOptions(),
            () => DateTimeOffset.UtcNow);

        var frameD1 = new CapturedFrame(1, DateTimeOffset.UtcNow, FakeJpeg, 1056, 594, new PixelRect(0, 0, 1920, 1080), 101, 1, "App", "D1");
        var frameD2 = new CapturedFrame(2, DateTimeOffset.UtcNow, FakeJpeg, 1056, 594, new PixelRect(1920, 0, 2560, 1440), 202, 2, "App", "D2");

        // Step 1: Display 1 primitives + 1 survivor
        coord.FinalizeCapturedFrame(frameD1);
        overlay.AddItem(101, "d1_box");
        overlay.AddItem(101, "ink_pen_1");
        overlay.AddItem(101, "d1_survivor");

        // Step 2: Dismiss shape group on Display 1 via DesktopOverlayProjector
        bool removed = projector.HandleShapeGroupDismissed(new HashSet<string>(["d1_box", "ink_pen_1"]));
        bool immediatelyGone = overlay.VisibleItems.SequenceEqual(["d1_survivor"]);

        // Step 3: Switch to Display 2 and add Display 2 item
        coord.FinalizeCapturedFrame(frameD2);
        overlay.AddItem(202, "d2_keep");
        bool d2Isolated = overlay.VisibleItems.SequenceEqual(["d2_keep"]);

        // Step 4: Switch BACK to Display 1 -> zero resurrection!
        coord.FinalizeCapturedFrame(frameD1);
        bool zeroResurrection = overlay.VisibleItems.SequenceEqual(["d1_survivor"]);

        check(removed && immediatelyGone && d2Isolated && zeroResurrection,
            "Contract 2: Display 1 -> Display 2 -> Display 1 enforces strict per-display isolation and zero resurrection");
    }

    // MARK: - Contract 3: System Prompt Semantic Invariants & Example Round-Trip

    private static void RunContract3SystemPromptSemanticInvariants(Action<bool, string> check)
    {
        string prompt = SkydiveWireProtocol.Default.BuildSystemPrompt(
            SkydiveWireProtocol.Default.SupportedToolNames, 1056, 594);

        string[] disallowedAppOrGameNames =
        [
            "Teams", "2048", "Slack", "Chrome", "Safari", "WeChat", "Discord",
            "Tetris", "Snake", "Wordle", "Outlook", "Messages", "WhatsApp",
            "Firefox", "Finder", "VSCode", "Terminal.app", "iTerm",
            "SketchUp", "SkyDev", "Scar Dark"
        ];
        string[] forbiddenMagicBatchQuotas = ["1–4", "1-4", "3–6", "3-6", "4–10", "4-10", "6–10", "6-10"];
        string[] forbiddenTtsPhrases = ["speak aloud", "text-to-speech", "audio output", "play audio", "voice reply"];

        bool appAgnostic = disallowedAppOrGameNames.All(a => !prompt.Contains(a, StringComparison.OrdinalIgnoreCase));
        bool noMagicQuotas = forbiddenMagicBatchQuotas.All(q => !prompt.Contains(q, StringComparison.Ordinal));
        bool hasThroughputPrinciple =
            prompt.Contains("outcomes are predictable from the current screenshot", StringComparison.Ordinal) &&
            prompt.Contains("batch aggressively during continuous keyboard-driven tasks", StringComparison.Ordinal) &&
            prompt.Contains("whenever the user asks for faster execution", StringComparison.Ordinal) &&
            !prompt.Contains("ONLY when transitions are predictable and deterministic", StringComparison.Ordinal) &&
            !prompt.Contains("NEVER emit long blind bursts", StringComparison.Ordinal) &&
            prompt.Contains("focus change", StringComparison.Ordinal) &&
            prompt.Contains("consecutive visual no-ops", StringComparison.Ordinal);
        bool hasBoundaryPrinciple =
            prompt.Contains("unseen UI state", StringComparison.Ordinal) &&
            prompt.Contains("app/dialog/modal/irreversible boundary", StringComparison.Ordinal) &&
            prompt.Contains("high outcome uncertainty", StringComparison.Ordinal);
        bool hasAppBoundaryRule = prompt.Contains("App boundaries & dialogs:", StringComparison.Ordinal);
        bool hasVoiceHomophoneRule =
            prompt.Contains("You are Skydive (Copilot Skydive)", StringComparison.Ordinal) &&
            prompt.Contains("ASR homophones", StringComparison.Ordinal) &&
            prompt.Contains("ASR often mishears your product name `Skydive`", StringComparison.Ordinal) &&
            prompt.Contains("interpret those phonetic mishearings as `Skydive` rather than an unrelated application", StringComparison.Ordinal);
        bool zeroTts = prompt.Contains("(no TTS)", StringComparison.Ordinal) &&
                       forbiddenTtsPhrases.All(p => !prompt.Contains(p, StringComparison.OrdinalIgnoreCase));
        bool orthogonalDsl = !SkydiveWireProtocol.Default.SupportedToolNames.Contains("open_app") &&
                             !SkydiveWireProtocol.Default.SupportedToolNames.Contains("open_url") &&
                             !SkydiveWireProtocol.Default.SupportedToolNames.Contains("drag") &&
                             !SkydiveWireProtocol.Default.SupportedToolNames.Contains("wait") &&
                             SkydiveWireProtocol.Default.SupportedToolNames.Contains("sleep") &&
                             SkydiveWireProtocol.CanonicalProtocolLabel == "skydive_31";
        bool hasSleepHardAndAntiFalseCompletion =
            prompt.Contains("sleep MS hard", StringComparison.Ordinal) &&
            prompt.Contains("sleep 1000 hard", StringComparison.Ordinal) &&
            prompt.Contains("Never claim a send, submit, or save action succeeded unless you actually executed that action", StringComparison.Ordinal);

        check(appAgnostic && noMagicQuotas && hasThroughputPrinciple && hasBoundaryPrinciple &&
              hasAppBoundaryRule && hasVoiceHomophoneRule && zeroTts && orthogonalDsl && hasSleepHardAndAntiFalseCompletion,
            "Contract 3: System prompt is app-agnostic, principle-based (zero magic quotas), zero-TTS, ASR-homophone-aware, skydive_31 (wait dropped, sleep [hard] + anti-false-completion), and orthogonal DSL");

        // Round-trip every example line inside `Examples:` through resilient stream parser
        int examplesIdx = prompt.IndexOf("Examples:", StringComparison.Ordinal);
        bool roundTripOk = examplesIdx >= 0;
        int parsedCmdCount = 0;
        int parsedProseCount = 0;
        if (roundTripOk)
        {
            string body = prompt[(examplesIdx + "Examples:".Length)..];
            foreach (string rawLine in body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.EndsWith(':'))
                    continue;

                var parser = SkydiveWireProtocol.Default.CreateResilientStreamParser();
                var events = parser.Feed(line + "\n").Concat(parser.Finish()).ToList();
                if (events.Count != 1 || events[0].Action is InvalidCommandAction)
                {
                    roundTripOk = false;
                    break;
                }
                if (events[0].Action is ProseNarrationAction)
                    parsedProseCount++;
                else
                    parsedCmdCount++;
            }
        }

        check(roundTripOk && parsedProseCount >= 1 && parsedCmdCount >= 10,
            $"Contract 3: Every command & narration line in SystemPrompt Examples round-trips cleanly (prose={parsedProseCount}, cmds={parsedCmdCount})");
    }

    // MARK: - Contract 4: Non-1.0 ptScale = 2.0 & Realistic 0.002 Mic Floor VAD

    private static void RunContract4PtScaleAndRealisticMicFloorVad(Action<bool, string> check)
    {
        // 1. Single-pass 2x scale coordinate mapping & InkTextLayout bounds stability (zero double-scaling)
        var map = new ScreenshotMap(1280, 720, 0, 0, 2560, 1440);
        bool mapped = map.TryMap(320, 180, out var px) && px == new DesktopPixel(640, 360);
        var b1 = InkTextLayout.EstimatePictureBounds(320, 180, "Scaled Pill", 20, true, 1280);
        var b2 = InkTextLayout.EstimatePictureBounds(320, 180, "Scaled Pill", 20, true, 1280);
        check(mapped && b1 == b2 && b1.Width > 0 && b1.Height > 0,
            "Contract 4: 2.0x picture-to-desktop mapping & InkTextLayout bounds are deterministic without double-scaling");

        // 2. HybridVoiceActivityDetector with realistic 0.002 mic floor, 0.008 far-field, 0.012 medium-far, 0.06 near-field
        byte[] floorChunk = MakeSinePcm16(40, 0.002);
        byte[] farFieldChunk = MakeSinePcm16(40, 0.008);
        byte[] mediumFarChunk = MakeSinePcm16(40, 0.012);
        byte[] nearFieldChunk = MakeSinePcm16(40, 0.060);

        var probs = new List<float>();
        probs.AddRange(Enumerable.Repeat(0.90f, 5)); // medium-far speech
        probs.AddRange(Enumerable.Repeat(0.05f, 5)); // medium-far trailing floor
        probs.AddRange(Enumerable.Repeat(0.94f, 3)); // near-field single syllable (120ms)
        probs.AddRange(Enumerable.Repeat(0.05f, 5)); // near-field trailing floor (200ms)
        var detector = new ContractStubSpeechDetector(probs);

        var vad = new HybridVoiceActivityDetector(
            new HybridVadConfiguration
            {
                SilenceDurationMs = 200,
                PreRollChunks = 2,
                NeuralMinSpeechMs = 80,
                NeuralMinOnsetFrames = 1,
                SileroRmsPreGateThreshold = HybridVadConfiguration.DefaultSileroRmsPreGateThreshold,
                MinUtterancePeakRms = HybridVadConfiguration.DefaultMinUtterancePeakRms
            },
            speechDetector: detector);

        bool idleSilentClean = true;
        for (int i = 0; i < 5; i++)
        {
            var d = vad.Process(floorChunk);
            if (d.DidStartSpeech || d.ShouldCommit) idleSilentClean = false;
        }
        for (int i = 0; i < 6; i++)
        {
            var d = vad.Process(farFieldChunk);
            if (d.DidStartSpeech || d.ShouldCommit) idleSilentClean = false;
        }
        bool bypassedCompletely = detector.EvaluateCount == 0;

        for (int i = 0; i < 5; i++) _ = vad.Process(mediumFarChunk);
        HybridVadDecision? medEnd = null;
        for (int i = 0; i < 5; i++)
        {
            var d = vad.Process(floorChunk);
            if (d.DidEndSpeech) medEnd = d;
        }

        bool sawNearStart = false;
        for (int i = 0; i < 3; i++)
        {
            var d = vad.Process(nearFieldChunk);
            if (d.DidStartSpeech) sawNearStart = true;
        }
        HybridVadDecision? nearEnd = null;
        for (int i = 0; i < 5; i++)
        {
            var d = vad.Process(floorChunk);
            if (d.DidEndSpeech) nearEnd = d;
        }

        check(idleSilentClean && bypassedCompletely &&
              medEnd is { ShouldCommit: false, ShouldClearBuffer: true, RejectedAsFarField: true } &&
              sawNearStart &&
              nearEnd is { ShouldCommit: true, RejectedAsFarField: false, UtteranceMetrics: not null } &&
              Math.Abs(nearEnd.UtteranceMetrics!.PeakRms - 0.060) < 0.004,
            "Contract 4: HybridVAD bypasses 0.002 floor & 0.008 far-field completely, rejects 0.012 before commit, and commits 0.06 near-field single syllable");
    }

    // MARK: - Contract 5: Atomic Sync, Zero Concrete Terra Downcasts & Zero Mic-Floor Fanout

    private static async Task RunContract5AtomicDisplaySyncProtocolDispatchAndAudioMeterSilenceAsync(Action<bool, string> check)
    {
        // 1. AgentSession dispatches SyncPictureGeometry & ResetConversation via IAgentModelClient without Terra downcasts
        var mockModel = new ContractMockModelClient();
        var overlay = new MultiDisplayCanonicalOverlayMock();
        using var session = new AgentSession(
            mockModel,
            SkydiveWireProtocol.Default,
            new MinimalDesktop(),
            overlay,
            NullTelemetrySink.Instance,
            new NullArchive(),
            new NullMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false });

        var report = await session.SubmitTurnAsync("Check protocol dispatch", fromVoice: false);
        session.ResetSession(rotateCacheKey: true);
        check(report.Completed && mockModel.SyncGeometryCalls == 1 && mockModel.ResetCalls == 1 && mockModel.LastRotateCacheKey,
            "Contract 5: AgentSession dispatches SyncPictureGeometry and ResetConversation(rotateCacheKey) cleanly via IAgentModelClient");

        // 2. Static source scan across AgentSession & coordinator files confirming ZERO concrete TerraResponsesClient downcasts
        string? coreDir = LocateSkydiveCoreDirectory();
        bool sourceScanOk = coreDir is not null;
        if (coreDir is not null)
        {
            string[] coordinatorFiles =
            [
                "AgentSession.cs",
                "AgentSession.Speculative.cs",
                "SessionCaptureCoordinator.cs",
                "AdaptiveWaitController.cs",
                "DesktopOverlayProjector.cs",
                "ModelPrewarmCoordinator.cs"
            ];
            foreach (string file in coordinatorFiles)
            {
                string fullPath = Path.Combine(coreDir, file);
                if (!File.Exists(fullPath))
                {
                    sourceScanOk = false;
                    break;
                }
                string src = File.ReadAllText(fullPath);
                if (src.Contains("as TerraResponsesClient", StringComparison.Ordinal) ||
                    src.Contains("is TerraResponsesClient", StringComparison.Ordinal) ||
                    src.Contains("(TerraResponsesClient)", StringComparison.Ordinal))
                {
                    sourceScanOk = false;
                    break;
                }
            }
        }
        check(sourceScanOk,
            "Contract 5: AgentSession and all 3 focused coordinators contain zero concrete TerraResponsesClient downcasts");

        // 3. AudioMeterModel silent mic floor (0.002 < 0.005 deadband) emits ZERO broadcasts; active speech publishes once
        var meter = new AudioMeterModel();
        int broadcasts = 0;
        meter.LevelPublished += (_, _) => broadcasts++;
        meter.Update(0.002f, 0.004f);
        meter.Update(0.002f, 0.004f);
        bool silentZero = broadcasts == 0;
        meter.Update(0.08f, 0.15f);
        bool speechOnce = broadcasts == 1;
        check(silentZero && speechOnce,
            "Contract 5: AudioMeterModel keeps realistic 0.002 mic floor at zero broadcasts while publishing active speech once");
    }

    // MARK: - Contract 6: Synthetic OS Input Single-Exit Tagging Static Fence (macOS #178 Windows Parity)

    private static void RunContract6SyntheticInputIsolationStaticFence(Action<bool, string> check)
    {
        string? coreDir = LocateSkydiveCoreDirectory();
        string? srcRoot = coreDir is not null ? Directory.GetParent(coreDir)?.FullName : null;
        bool fenceOk = srcRoot is not null && Directory.Exists(srcRoot);
        string diag = string.Empty;

        if (fenceOk)
        {
            var commentStripper = new Regex(@"//[^\r\n]*|/\*[\s\S]*?\*/", RegexOptions.Compiled);
            var bannedLegacyApi = new Regex(@"\b(?:keybd_event|mouse_event)\s*\(", RegexOptions.Compiled);
            var bannedEntryPointAlias = new Regex(@"EntryPoint\s*=\s*""(?:SendInput|keybd_event|mouse_event)""", RegexOptions.Compiled);
            var user32EntryPointAttr = new Regex(@"\[(?:DllImport|LibraryImport)\s*\([^\]]*user32[^\]]*EntryPoint\s*=", RegexOptions.Compiled | RegexOptions.IgnoreCase);
            var sendInputRegex = new Regex(@"\bSendInput\s*\(", RegexOptions.Compiled);

            int desktopActionSendInputCount = 0;
            bool invokeStampsUnconditionally = false;
            var violations = new List<string>();

            foreach (string file in Directory.EnumerateFiles(srcRoot!, "*.cs", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(srcRoot!, file);
                if (rel.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    rel.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                    continue;

                string code = commentStripper.Replace(File.ReadAllText(file), string.Empty);
                bool isDesktopActions = string.Equals(Path.GetFileName(file), "DesktopActions.cs", StringComparison.OrdinalIgnoreCase);
                if (bannedLegacyApi.IsMatch(code))
                    violations.Add($"banned-legacy-input:{rel}");
                if (bannedEntryPointAlias.IsMatch(code))
                    violations.Add($"banned-pinvoke-alias:{rel}");
                if (!isDesktopActions && user32EntryPointAttr.IsMatch(code))
                    violations.Add($"banned-user32-entrypoint:{rel}");

                int sendMatches = sendInputRegex.Matches(code).Count;
                if (sendMatches > 0)
                {
                    if (isDesktopActions)
                    {
                        desktopActionSendInputCount += sendMatches;
                        int invokeIdx = code.IndexOf("private uint InvokeSendInput(", StringComparison.Ordinal);
                        int nextMethodIdx = invokeIdx >= 0 ? code.IndexOf("private void SendInputs(", invokeIdx, StringComparison.Ordinal) : -1;
                        if (invokeIdx >= 0 && nextMethodIdx > invokeIdx)
                        {
                            string invokeBody = code[invokeIdx..nextMethodIdx];
                            int openBraceIdx = invokeBody.IndexOf('{');
                            int tagDeclIdx = invokeBody.IndexOf("PhysicalMouseTakeoverTracker.SkydiveInjectedExtraInfoTag", StringComparison.Ordinal);
                            int loopIdx = invokeBody.IndexOf("for (int i = 0; i < inputs.Length; i++)", StringComparison.Ordinal);
                            int mouseStampIdx = invokeBody.IndexOf(".Mouse.ExtraInfo = tag", StringComparison.Ordinal);
                            int kbStampIdx = invokeBody.IndexOf(".Keyboard.ExtraInfo = tag", StringComparison.Ordinal);
                            int testHookIdx = invokeBody.IndexOf("if (SendInputInvokerForTesting", StringComparison.Ordinal);
                            int prodCallIdx = invokeBody.IndexOf("return SendInput(", StringComparison.Ordinal);

                            // No `if (` or early `return` may appear before the unconditional tagging loop,
                            // and tagging MUST precede BOTH the test hook branch AND the production SendInput call!
                            string preamble = openBraceIdx >= 0 && loopIdx > openBraceIdx ? invokeBody[openBraceIdx..loopIdx] : string.Empty;
                            bool preambleUnconditional =
                                preamble.Length > 0 &&
                                !preamble.Contains("if (", StringComparison.Ordinal) &&
                                !preamble.Contains("if(", StringComparison.Ordinal) &&
                                !preamble.Contains("return", StringComparison.Ordinal);

                            invokeStampsUnconditionally =
                                preambleUnconditional &&
                                tagDeclIdx > openBraceIdx &&
                                loopIdx > tagDeclIdx &&
                                mouseStampIdx > loopIdx &&
                                kbStampIdx > loopIdx &&
                                testHookIdx > mouseStampIdx &&
                                testHookIdx > kbStampIdx &&
                                prodCallIdx > testHookIdx &&
                                sendInputRegex.Matches(invokeBody).Count == 1;
                        }
                    }
                    else
                    {
                        violations.Add($"direct-SendInput:{rel}({sendMatches})");
                    }
                }
            }

            // DesktopActions.cs must contain strictly 2 SendInput( tokens: P/Invoke declaration + InvokeSendInput call.
            fenceOk = violations.Count == 0 && desktopActionSendInputCount == 2 && invokeStampsUnconditionally;
            diag = $"sendCount={desktopActionSendInputCount}, stampsUnconditional={invokeStampsUnconditionally}, violations=[{string.Join(',', violations)}]";
        }

        check(fenceOk,
            $"Contract 6 (#178): All production OS input injection routes solely through DesktopActions.InvokeSendInput with unconditional SkydiveInjectedExtraInfoTag ({diag})");
    }

    private static string? LocateSkydiveCoreDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            string candidate = Path.Combine(dir.FullName, "src", "Skydive.Core");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        string cwdCandidate = Path.Combine(Environment.CurrentDirectory, "src", "Skydive.Core");
        return Directory.Exists(cwdCandidate) ? cwdCandidate : null;
    }

    private static byte[] MakeSinePcm16(int durationMs, double targetRms)
    {
        int samples = VoiceLive.SampleRate * durationMs / 1000;
        double peak = Math.Clamp(targetRms * Math.Sqrt(2.0), 0.0, 1.0);
        var buf = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            double v = peak * Math.Sin(2.0 * Math.PI * 300.0 * i / VoiceLive.SampleRate);
            short s = (short)Math.Clamp((int)Math.Round(v * 32768.0), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(i * 2, 2), s);
        }
        return buf;
    }

    private sealed class ContractStubSpeechDetector(List<float> probs) : ISpeechActivityDetector
    {
        private int _idx;
        public int EvaluateCount { get; private set; }
        public SpeechActivityEvaluation? Evaluate(ReadOnlySpan<byte> pcm24kMono, float startThreshold, float stopThreshold, bool isCurrentlySpeaking)
        {
            EvaluateCount++;
            float p = _idx < probs.Count ? probs[_idx++] : 0.0f;
            float threshold = isCurrentlySpeaking ? stopThreshold : startThreshold;
            return new SpeechActivityEvaluation(p, p >= threshold);
        }
        public void Reset() { }
    }

    private sealed class ContractMockModelClient : IAgentModelClient
    {
        public int SyncGeometryCalls { get; private set; }
        public int ResetCalls { get; private set; }
        public bool LastRotateCacheKey { get; private set; }

        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            const string reply = "say \"ok\"\ndone\n";
            onTextDelta(reply);
            return Task.FromResult(new ModelTurnOutcome(reply, "resp_contract", "completed", true));
        }
        public void ResetConversation() => ResetCalls++;
        public void ResetConversation(bool rotateCacheKey)
        {
            LastRotateCacheKey = rotateCacheKey;
            ResetCalls++;
        }
        public int? SyncPictureGeometry(int pictureWidth, int pictureHeight, double displayPointsPerPixel, CursorSpeedPreset cursorSpeedPreset)
        {
            SyncGeometryCalls++;
            return 1024;
        }
    }

    private sealed class MultiDisplayCanonicalOverlayMock : IOverlayPresenter
    {
        private readonly Dictionary<nint, List<string>> _byDisplay = [];
        public nint ActiveDisplayHandle { get; private set; }
        public IReadOnlyList<string> VisibleItems { get; private set; } = [];

        public void AddItem(nint displayHandle, string id)
        {
            if (!_byDisplay.TryGetValue(displayHandle, out var list))
            {
                list = [];
                _byDisplay[displayHandle] = list;
            }
            list.Add(id);
            SyncOverlayState();
        }

        public void SetActiveDisplay(nint displayHandle) => ActiveDisplayHandle = displayHandle;

        public void SyncOverlayState()
        {
            VisibleItems = _byDisplay.TryGetValue(ActiveDisplayHandle, out var list)
                ? list.ToArray()
                : [];
        }

        public bool RemoveShapeGroup(IReadOnlySet<string> shapeIds)
        {
            bool any = false;
            foreach (var list in _byDisplay.Values)
                if (list.RemoveAll(shapeIds.Contains) > 0)
                    any = true;
            return any;
        }

        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Join(",", VisibleItems);
    }

    private sealed class MinimalDesktop : IDesktopEnvironment
    {
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "Window";
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, FakeJpeg, 1056, 594, new PixelRect(0, 0, 1920, 1080), 101, 1, "TestApp", "Window"));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class NullArchive : IScreenArchive
    {
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => 1;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class NullMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => "ok";
    }
}
