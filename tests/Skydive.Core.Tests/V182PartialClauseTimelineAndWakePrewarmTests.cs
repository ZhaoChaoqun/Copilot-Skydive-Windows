using System.Collections.Concurrent;

namespace Skydive.Core.Tests;

internal static class V182PartialClauseTimelineAndWakePrewarmTests
{
    private static readonly SpeechUtteranceMetrics Near = new(0.05, 0.03, 400, 20);

    public static async Task RunAsync(Action<bool, string> check)
    {
        TestActionableClausePrefixAndTimelineEvaluation(check);
        await TestPartialVsFinalTurnStartAndTtfAcknowledgeTelemetryAsync(check).ConfigureAwait(false);
    }

    private static void TestActionableClausePrefixAndTimelineEvaluation(Action<bool, string> check)
    {
        // 1. ZH & EN actionable clause prefix extraction + negation/cancel rejection + short-prefix rejection
        string? zhPrefix = PartialASRShadowEvaluator.ExtractActionableClausePrefix("打开微软浏览器然后搜索西雅图天气");
        string? enPrefix = PartialASRShadowEvaluator.ExtractActionableClausePrefix("open notepad and write the summary");
        string? negated = PartialASRShadowEvaluator.ExtractActionableClausePrefix("不要打开浏览器然后退出");
        string? tooShortZh = PartialASRShadowEvaluator.ExtractActionableClausePrefix("打开然后关掉");
        string? tooShortEn = PartialASRShadowEvaluator.ExtractActionableClausePrefix("open and close");

        // 2. EvaluateClauseTimeline separates acoustic EOS lead (LastVoicedFrameAt) from Smart-Turn commit lead (SmartTurnCommitAt)
        var snap = new PartialASRShadowSnapshot(
            LastVoicedFrameAt: 12.000,
            SmartTurnCommitAt: 12.450,
            FirstStablePartialAt: 12.200,
            PartialTranscript: "打开微软浏览器然后搜索西雅图天气",
            FirstStablePartial: "打开微软浏览器然后搜索西雅图天气",
            SpeechStartedAt: 10.000,
            FirstPartialAt: 10.250,
            PartialRevisionCount: 4,
            FirstActionableClauseAt: 11.100,
            ClausePrefixCandidate: zhPrefix);

        PartialClauseTimelineEvaluation eval = PartialASRShadowEvaluator.EvaluateClauseTimeline(
            snap,
            "打开微软浏览器然后搜索西雅图天气预报",
            finalReceivedAt: 12.700);

        bool leadsExact =
            eval.PartialRevisionCount == 4 &&
            eval.HadStablePartial &&
            eval.ClausePrefixMatchedFinal &&
            eval.ClausePrefixChars == "打开微软浏览器".Length &&
            eval.FirstActionablePrefixBeforeAcousticEosMs is { } acMs && Math.Abs(acMs - 900.0) < 0.1 &&
            eval.FirstActionablePrefixBeforeCommitMs is { } cmMs && Math.Abs(cmMs - 1350.0) < 0.1 &&
            eval.FirstActionablePrefixBeforeEosMs is { } eosMs && Math.Abs(eosMs - 900.0) < 0.1 &&
            eval.UtteranceDurationMs is { } durMs && Math.Abs(durMs - 2000.0) < 0.1;

        check(string.Equals(zhPrefix, "打开微软浏览器", StringComparison.Ordinal) &&
              string.Equals(enPrefix, "open notepad", StringComparison.Ordinal) &&
              negated is null &&
              tooShortZh is null &&
              tooShortEn is null &&
              leadsExact,
            $"v1.82 #137/#172: ExtractActionableClausePrefix (zh='{zhPrefix}', en='{enPrefix}', neg={negated is null}) and EvaluateClauseTimeline acoustic/commit leads exact ({leadsExact})");
    }

    private static async Task TestPartialVsFinalTurnStartAndTtfAcknowledgeTelemetryAsync(Action<bool, string> check)
    {
        // #162: Unconfirmed Partial-started turn MUST record turn.start(is_final=false, input_stage="partial")
        // WITHOUT fake speech_end/stt_final and WITHOUT borrowing a previous utterance's ms_since_speech_stop,
        // whereas confirmed Final-started turn MUST record is_final=true, input_stage="final", speech_end & stt_final!
        var telemetry = new RecordingTelemetry();
        var partialDone = new TaskCompletionSource<AgentTurnReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new AgentSession(
            new SimpleModel(_ => Task.FromResult("say \"OK\"\ndone\n")),
            SkydiveWireProtocol.Default,
            new SimpleDesktop(),
            new SimpleOverlay(),
            telemetry,
            new SimpleArchive(),
            new SimpleMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false, VoiceHoldEnabled = false });

        session.VoiceRouterOverrideForTesting = (_, _, _) => Task.FromResult(
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0));
        session.OnVoiceSessionStarted();

        // First: confirmed Final turn (also sets _lastSpeechStoppedAtMonotonic!)
        session.OnVoiceSpeechStarted("u-final-1");
        session.OnVoiceSpeechStopped(Near, "u-final-1", "打开日历");
        AgentTurnReport? finalRep = await session.HandleVoiceFinalTranscriptAsync("打开日历", Near, "u-final-1").ConfigureAwait(false);

        // Second: unconfirmed Partial-started turn (speech has NOT stopped yet!)
        session.VoiceTurnCompleted += rep =>
        {
            if (rep.TurnId != finalRep?.TurnId)
                partialDone.TrySetResult(rep);
        };
        session.OnVoiceSpeechStarted("u-partial-2");
        session.OnVoicePartialTranscript("查看明天日程", "u-partial-2", Near, identityVerified: true);
        AgentTurnReport partialRep = await partialDone.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        var startEvents = telemetry.Events.Where(e => e.Name == "turn.start").ToArray();
        var ttfEvents = telemetry.Events.Where(e => e.Name == "turn.ttf_acknowledge").ToArray();

        var finalStart = startEvents.FirstOrDefault(e => e.TurnId == finalRep?.TurnId).Properties;
        var partialStart = startEvents.FirstOrDefault(e => e.TurnId == partialRep.TurnId).Properties;
        var finalTtf = ttfEvents.FirstOrDefault(e => e.TurnId == finalRep?.TurnId).Properties;
        var partialTtf = ttfEvents.FirstOrDefault(e => e.TurnId == partialRep.TurnId).Properties;

        bool finalStartOk = finalStart is not null &&
                            Equals(finalStart.GetValueOrDefault("is_final"), true) &&
                            Equals(finalStart.GetValueOrDefault("input_stage"), "final") &&
                            finalStart.ContainsKey("speech_end") &&
                            finalStart.ContainsKey("stt_final");

        bool partialStartOk = partialStart is not null &&
                              Equals(partialStart.GetValueOrDefault("is_final"), false) &&
                              Equals(partialStart.GetValueOrDefault("input_stage"), "partial") &&
                              !partialStart.ContainsKey("speech_end") &&
                              !partialStart.ContainsKey("stt_final") &&
                              partialStart.ContainsKey("partial_dispatch_at");

        bool ttfStageOk = finalTtf is not null &&
                          Equals(finalTtf.GetValueOrDefault("input_stage"), "final") &&
                          partialTtf is not null &&
                          Equals(partialTtf.GetValueOrDefault("input_stage"), "partial") &&
                          !partialTtf.ContainsKey("ms_since_speech_stop");

        check(finalStartOk && partialStartOk && ttfStageOk,
            $"v1.82 #162: turn.start & turn.ttf_acknowledge distinguish final ({finalStartOk}) vs unconfirmed partial ({partialStartOk}/{ttfStageOk}) without fake speech_end/stt_final");
    }

    private sealed class RecordingTelemetry : ITelemetrySink
    {
        public bool KeepText => true;
        public string? TelemetryDirectory => null;
        public ConcurrentQueue<(string Name, int TurnId, IReadOnlyDictionary<string, object?>? Properties)> Events { get; } = new();
        public void RecordEvent(string eventName, int turnId = 0, IReadOnlyDictionary<string, object?>? properties = null) =>
            Events.Enqueue((eventName, turnId, properties));
        public string? SaveFrame(int turnId, int step, string tag, byte[] jpegBytes) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class SimpleModel(Func<ModelTurnRequest, Task<string>> fn) : IAgentModelClient
    {
        private ulong _gen;
        public ulong? ReserveResponseGeneration() => Interlocked.Increment(ref _gen);
        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            string text = await fn(request).ConfigureAwait(false);
            onTextDelta(text);
            return new ModelTurnOutcome(text, "r1", "completed", CompletedCleanly: true, ResponseGeneration: Volatile.Read(ref _gen));
        }
        public void ResetConversation() { }
    }

    private sealed class SimpleDesktop : IDesktopEnvironment
    {
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWin";
        public IReadOnlyList<string> HeldInputs => [];
        public CursorSpeedPreset CursorSpeed { get; set; } = CursorSpeedPreset.Fast;
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<string> InspectFocusedUiAsync(CancellationToken ct) => Task.FromResult(string.Empty);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1000, 1000, new PixelRect(0, 0, 1000, 1000), 1, 1, "TestApp", "TestWin", true));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true));
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class SimpleOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => "none";
    }

    private sealed class SimpleArchive : IScreenArchive
    {
        private int _seq;
        public int RecordFrame(byte[] jpegBytes, int width, int height, string app, string windowTitle, string trigger, string? note = null) => Interlocked.Increment(ref _seq);
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class SimpleMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => string.Empty;
    }
}
