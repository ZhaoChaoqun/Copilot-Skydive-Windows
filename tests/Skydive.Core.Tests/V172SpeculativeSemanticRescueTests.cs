using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Skydive.Core.Tests;

internal static class V172SpeculativeSemanticRescueTests
{
    private static readonly SpeechUtteranceMetrics Near = new(.06, .03, 300, 10);
    private static readonly AzureConnection FakeConnection = new(_ => ValueTask.FromResult("test-bearer-token"));

    public static Task RunAsync(Action<bool, string> check)
    {
        TestDeterministicPreGateInvariants(check);
        return Task.CompletedTask;
    }

    private static void TestDeterministicPreGateInvariants(Action<bool, string> check)
    {
        // Positive cases: strictly equivalent after benign filler / polite lead-in removal
        var p1 = SpeculativeSemanticRescueGate.Evaluate("嗯，我们打开 Teams", "打开 Teams");
        var p2 = SpeculativeSemanticRescueGate.Evaluate("uh please open Chrome", "open Chrome");
        var p3 = SpeculativeSemanticRescueGate.Evaluate("那个，帮我打开设置", "打开设置");
        var p4 = SpeculativeSemanticRescueGate.Evaluate("打开 嗯，设置", "打开 设置");
        var p5 = SpeculativeSemanticRescueGate.Evaluate("打开 Chrome", "嗯，打开 Chrome");

        check(p1.IsEligible && p1.Kind == SpeculativeSemanticRescueKind.Equivalent &&
              p2.IsEligible && p3.IsEligible && p4.IsEligible && p5.IsEligible,
            $"v1.72 gate: benign filler & polite lead-in equivalents pass deterministic pre-gate (p1={p1.Reason}, p2={p2.Reason}, p3={p3.Reason}, p4={p4.Reason}, p5={p5.Reason})");

        // Negative cases: MUST fail closed without ever invoking Gemma!
        var nStrict = SpeculativeSemanticRescueGate.Evaluate("打开 Teams", "打开 Teams。");
        var nAdditive = SpeculativeSemanticRescueGate.Evaluate("打开 Teams", "打开 Teams 并搜索 Alice");
        var nCjkSwap = SpeculativeSemanticRescueGate.Evaluate("给张三打电话", "给李四打电话");
        var nAppSwap = SpeculativeSemanticRescueGate.Evaluate("打开微信", "打开日历");
        var nHomophone = SpeculativeSemanticRescueGate.Evaluate("找玉林", "找玉玲");
        var nAsciiSwap = SpeculativeSemanticRescueGate.Evaluate("open Teams", "open Chrome");
        var nCaseOnly = SpeculativeSemanticRescueGate.Evaluate("open Teams", "open teams");
        var nLeadCaseDiff = SpeculativeSemanticRescueGate.Evaluate("我们打开 Teams", "打开 teams");
        var nDictation = SpeculativeSemanticRescueGate.Evaluate("发消息说 嗯 你好", "发消息说 你好");
        var nQuoted = SpeculativeSemanticRescueGate.Evaluate("查找 \"um hello\"", "查找 \"hello\"");
        var nDigits = SpeculativeSemanticRescueGate.Evaluate("设置 1 分钟", "设置 1.5 分钟");
        var nSymbols = SpeculativeSemanticRescueGate.Evaluate("打开 a+b", "打开 a$b");
        var nInternalPunct = SpeculativeSemanticRescueGate.Evaluate("打开 C:\\a", "打开 C:/a");
        var nOverride = SpeculativeSemanticRescueGate.Evaluate("打开 Chrome", "不对打开 Chrome");
        var nBrake = SpeculativeSemanticRescueGate.Evaluate("打开 Chrome", "停下算了");
        var nPossessive = SpeculativeSemanticRescueGate.Evaluate("我的文档", "文档");
        var nPoliteQuestion = SpeculativeSemanticRescueGate.Evaluate("请问现在几点", "现在几点");
        var nConnector = SpeculativeSemanticRescueGate.Evaluate("打开 Chrome 然后搜索", "打开 Chrome 搜索");

        check(!nStrict.IsEligible && nStrict.Reason == "already_strict_match" &&
              !nAdditive.IsEligible &&
              !nCjkSwap.IsEligible &&
              !nAppSwap.IsEligible &&
              !nHomophone.IsEligible &&
              !nAsciiSwap.IsEligible && nAsciiSwap.Reason == "ascii_entity_mismatch" &&
              !nCaseOnly.IsEligible && nCaseOnly.Reason == "case_only" &&
              !nLeadCaseDiff.IsEligible &&
              !nDictation.IsEligible && nDictation.Reason == "dictation_mismatch" &&
              !nQuoted.IsEligible && nQuoted.Reason == "quoted_literal_mismatch" &&
              !nDigits.IsEligible && nDigits.Reason == "digit_mismatch" &&
              !nSymbols.IsEligible && nSymbols.Reason == "symbol_mismatch" &&
              !nInternalPunct.IsEligible && nInternalPunct.Reason == "internal_punctuation" &&
              !nOverride.IsEligible && nOverride.Reason == "brake_or_override" &&
              !nBrake.IsEligible &&
              !nPossessive.IsEligible &&
              !nPoliteQuestion.IsEligible &&
              !nConnector.IsEligible,
            "v1.72 gate: strictly rejects additive tails, CJK/app/ASCII entity swaps, dictation/quotes/digits/symbols/case/override/possessive/connectors");

        // StrictPromotionKey MUST remain untouched!
        check(!PartialASRShadowEvaluator.MatchesForSpeculativePromotion("嗯，我们打开 Teams", "打开 Teams"),
            "v1.72 gate: StrictPromotionKey / MatchesForSpeculativePromotion remains strictly unchanged");

        // Multi-segment chain gate rejects cross-fragment dictation payload drift, prefix entity swap (Grok P1),
        // mid-sentence pronoun recipient swap (Codex P1#4a), and ALL-CAPS English acronyms UM/UH (Codex P1#4b)!
        var chainDict = SpeculativeSemanticRescueGate.EvaluateChain(
            "嗯 你好", "你好",
            "发消息说 嗯 你好", "发消息说 你好");
        var chainPrefixSwap = SpeculativeSemanticRescueGate.EvaluateChain(
            "嗯，查天气", "查天气",
            "给张三发邮件 嗯，查天气", "给李四发邮件 查天气");
        var chainRecipientSwap = SpeculativeSemanticRescueGate.EvaluateChain(
            "我发邮件", "我们发邮件",
            "请给 我发邮件", "请给 我们发邮件");
        var allCapsAcronym = SpeculativeSemanticRescueGate.Evaluate(
            "Open the UM admissions page",
            "Open the UH admissions page");
        var dictationPunct = SpeculativeSemanticRescueGate.Evaluate(
            "please type Ready?",
            "type Ready!");
        check(!chainDict.IsEligible && chainDict.Reason == "chain_dictation_mismatch" &&
              !chainPrefixSwap.IsEligible && chainPrefixSwap.Reason == "chain_prefix_mismatch" &&
              !chainRecipientSwap.IsEligible &&
              !allCapsAcronym.IsEligible && allCapsAcronym.Reason == "ascii_entity_mismatch" &&
              !dictationPunct.IsEligible && dictationPunct.Reason == "dictation_mismatch",
            $"v1.72 gate: blocks cross-fragment dictation, prefix swap, mid-sentence recipient swap, UM/UH acronyms, and dictation trailing punct (dict={chainDict.Reason}, pref={chainPrefixSwap.Reason}, recip={chainRecipientSwap.Reason}, acro={allCapsAcronym.Reason}, dpunct={dictationPunct.Reason})");
    }






    private static TerraResponsesClient CreateTerra(Func<HttpResponseMessage> reply) =>
        CreateTerra(_ => reply());

    private static TerraResponsesClient CreateTerra(Func<string, HttpResponseMessage> reply)
    {
        var terra = new TerraResponsesClient(FakeConnection, new LambdaHttpHandler(async req =>
        {
            string body = req.Content is not null ? await req.Content.ReadAsStringAsync() : "";
            return reply(body);
        }));
        terra.SyncPictureGeometry(1056, 594, 1.5, CursorSpeedPreset.Balanced);
        return terra;
    }

    private static AgentSession CreateSession(TerraResponsesClient terra, ControllableDesktop desktop, RecordingTelemetry telemetry, CloudDecisionSidecar sidecar)
    {
        var opts = new AgentSessionOptions
        {
            EnableInterCommandPacing = false,
            SpeculativePartialAsrEnabled = true,
            VoiceHoldEnabled = false,
            VadMinUtterancePeakRms = 0.015
        };
        var session = new AgentSession(
            terra,
            SkydiveWireProtocol.Default,
            desktop,
            new NullOverlay(),
            telemetry,
            new NullArchive(),
            new NullMemory(),
            opts,
            cloudDecision: sidecar);
        session.DesktopControlEnabled = true;
        session.ScreenAccessEnabled = true;
        return session;
    }

    private sealed class NullOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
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

    private static HttpResponseMessage CompletedReply(string say)
    {
        string sse =
            "data: {\"type\":\"response.created\",\"response\":{\"id\":\"r_v172\"}}\n\n" +
            $"data: {{\"type\":\"response.output_text.delta\",\"delta\":{JsonSerializer.Serialize($"say \"{say}\"\ndone\n")}}}\n\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"r_v172\",\"status\":\"completed\"}}\n\n";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };
    }

    private static async Task WaitUntilAsync(Func<bool> cond, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(10);
    }

    private sealed class ControlledLocalPredictor : ILocalDecisionPredictor
    {
        public int HandoffCalls;
        public Func<string, string, string, CancellationToken, Task<LocalDecisionOutcome>>? ClassifyFactory { get; set; }
        public Func<string, string, CancellationToken, Task<LocalHandoffVerdict>>? HandoffVerdictFactory { get; set; }

        public Task WarmUpAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<string?> EnsureSetupAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<LocalDecisionOutcome> ClassifyAsync(string partialTranscript, string frontmostApp, string activeTurnStatus, CancellationToken ct = default, bool allowSetup = true) =>
            ClassifyFactory is not null
                ? ClassifyFactory(partialTranscript, frontmostApp, activeTurnStatus, ct)
                : Task.FromResult(LocalDecisionOutcome.FromScores(0.05, 0.01));

        public Task<LocalHandoffVerdict> VerifyEarlyHandoffCompatibilityAsync(string dispatchedPartial, string finalTranscript, CancellationToken ct = default)
        {
            Interlocked.Increment(ref HandoffCalls);
            return HandoffVerdictFactory is not null
                ? HandoffVerdictFactory(dispatchedPartial, finalTranscript, ct)
                : Task.FromResult(LocalHandoffVerdict.Compatible(0.95));
        }

        public void Dispose() { }
    }

    private sealed class LambdaHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => fn(request);
    }

    private sealed class ControllableDesktop : IDesktopEnvironment
    {
        private static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xD9];
        public int CaptureCount;
        public uint InputTick = 42;
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "Window";
        public bool IsForegroundSelf => false;
        public int ActiveExternalProcessId => 1001;
        public nint ActiveExternalWindowHandle => (nint)2001;
        public nint ActiveDisplayHandle => (nint)3001;
        public bool IsInUnstableDisplayTransition => false;
        public long DisplayTopologyRevision => 1;
        public CursorSpeedPreset CursorSpeed => CursorSpeedPreset.Balanced;
        public IReadOnlyList<string> HeldInputs => Array.Empty<string>();
        public uint GetLastInputTick() => InputTick;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct)
        {
            int seq = Interlocked.Increment(ref CaptureCount);
            return Task.FromResult(new CapturedFrame(
                seq,
                DateTimeOffset.UtcNow,
                FakeJpeg,
                1056,
                594,
                new PixelRect(0, 0, 1584, 891),
                (nint)3001,
                (nint)2001,
                "TestApp",
                "Window"));
        }
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", mutatesDesktop: true));
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class RecordingTelemetry : ITelemetrySink
    {
        private int _seq;
        public Action<string, IReadOnlyDictionary<string, object?>?>? OnEvent { get; set; }
        public ConcurrentQueue<(string Name, int TurnId, Dictionary<string, object?> Fields)> Events { get; } = new();
        public string TelemetryDirectory => string.Empty;
        public int AllocateTurnId() => Interlocked.Increment(ref _seq);
        public string AllocateUtteranceId() => $"u_v172_{Interlocked.Increment(ref _seq)}";
        public string SaveFrame(int turnId, int step, string label, byte[] jpeg) => string.Empty;
        public string? GenerateHtmlReport() => null;
        public void RecordEvent(string eventName, int turnId, IReadOnlyDictionary<string, object?>? fields = null)
        {
            var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (fields is not null)
                foreach (var kv in fields)
                    copy[kv.Key] = kv.Value;
            Events.Enqueue((eventName, turnId, copy));
            OnEvent?.Invoke(eventName, copy);
        }
    }
}
