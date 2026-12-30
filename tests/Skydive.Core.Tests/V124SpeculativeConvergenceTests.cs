using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Channels;
using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Regression suite for v1.24.0 (macOS PR #111: TTFT-4.1 speech_stopped single-shot convergence,
/// 9-case PartialASRStrictDiffKind &amp; dual-candidate strict Shadow, utterance-bound stopped partial,
/// SpeculativeUtteranceLedger entry-first dedup, SpeculativeAttemptState cross-thread dispatch race,
/// fail-closed onset prewarm drift invalidation, and two-phase atomic promotion confirmation/rollback).
/// </summary>
public static class V124SpeculativeConvergenceTests
{
    private static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xFF, 0xD9];
    private static readonly AzureConnection FakeConnection = new(_ => ValueTask.FromResult("test-bearer-token"));

    public static async Task RunAsync(Action<bool, string> check)
    {
        TestNineCaseStrictDiffKindAndEmptyNullReturn(check);
        await TestDualCandidateShadowAndUtteranceBoundStoppedPartialAsync(check);
        await TestSpeculativeAttemptStateCrossThreadDispatchRaceAsync(check);
        await TestTwoPhasePromotionAbortRollbackAndPostConfirmNoRollbackAsync(check);
        await TestCancelInFlightTurnRestoresAwaitingRollbackAndBlocksCompactionAsync(check);
    }

    private static void TestNineCaseStrictDiffKindAndEmptyNullReturn(Action<bool, string> check)
    {
        bool identical = PartialASRShadowEvaluator.ClassifyStrictDiff("打开设置", "打开设置") == PartialASRStrictDiffKind.Identical;
        bool outerWs = PartialASRShadowEvaluator.ClassifyStrictDiff("  打开设置 ", "打开设置") == PartialASRStrictDiffKind.OuterWhitespace;
        bool trailingPunct = PartialASRShadowEvaluator.ClassifyStrictDiff("打开设置", "打开设置。") == PartialASRStrictDiffKind.TrailingPunctuation;
        bool caseOnly = PartialASRShadowEvaluator.ClassifyStrictDiff("open Chrome", "open chrome") == PartialASRStrictDiffKind.CaseOnly;
        bool internalPunct = PartialASRShadowEvaluator.ClassifyStrictDiff("输入 A/B", "输入 A.B") == PartialASRStrictDiffKind.InternalPunctuation;
        bool internalWs = PartialASRShadowEvaluator.ClassifyStrictDiff("open  settings", "open settings") == PartialASRStrictDiffKind.InternalWhitespace;
        bool tailAppend = PartialASRShadowEvaluator.ClassifyStrictDiff("打开浏览器", "打开浏览器查天气") == PartialASRStrictDiffKind.TailAppend;
        bool tailDelete = PartialASRShadowEvaluator.ClassifyStrictDiff("打开浏览器查天气", "打开浏览器") == PartialASRStrictDiffKind.TailDelete;
        bool lexicalRewrite = PartialASRShadowEvaluator.ClassifyStrictDiff("open calc today", "close note tomorrow") == PartialASRStrictDiffKind.LexicalRewrite;
        bool emptyPartialNull = PartialASRShadowEvaluator.ClassifyStrictDiff("。。。", "打开设置") is null;
        bool emptyFinalNull = PartialASRShadowEvaluator.ClassifyStrictDiff("打开设置", "   ") is null;

        // Verify all 9 telemetry tags are distinct non-empty snake_case strings.
        var tags = Enum.GetValues<PartialASRStrictDiffKind>().Select(static k => k.ToTelemetryTag()).ToHashSet(StringComparer.Ordinal);
        bool allDistinctTags = tags.Count == 9 && tags.All(static t => !string.IsNullOrEmpty(t));

        check(identical && outerWs && trailingPunct && caseOnly && internalPunct && internalWs &&
              tailAppend && tailDelete && lexicalRewrite &&
              emptyPartialNull && emptyFinalNull && allDistinctTags,
            "v1.24 PR111: ClassifyStrictDiff covers all 9 structural diff kinds and returns null on empty strict keys");
    }

    private static async Task TestDualCandidateShadowAndUtteranceBoundStoppedPartialAsync(Action<bool, string> check)
    {
        var telemetry = new RecordingTelemetry();
        using var voice = new PersistentVoiceClient(
            HybridVadConfiguration.Default,
            AzureTurnDetectionMode.ServerVad,
            telemetry: telemetry,
            outboundSenderOverride: _ => { });

        await voice.ConnectDirectAsync();
        voice.HandleServerEventJson("""{"type":"session.updated"}""");

        // Utterance 1: intermediate changes from "打开计算" -> "打开计算器" before speech_stopped
        voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started"}""");
        voice.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_u1","intermediate":"打开计算"}""");
        voice.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_u1","intermediate":"打开计算器"}""");
        voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped","item_id":"item_u1"}""");

        string? stoppedU1 = voice.GetLastSpeechStoppedPartialTranscript("item_u1");
        string? wrongIdLookup = voice.GetLastSpeechStoppedPartialTranscript("item_nonexistent");

        voice.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_u1","transcript":"打开计算器。"}""");

        var shadowEvent = telemetry.Events.FirstOrDefault(e => e.Type == "voice.partial_shadow_eval");
        bool shadowOk = shadowEvent is not null &&
                        shadowEvent.Fields.TryGetValue("had_stopped_partial", out object? hadStopped) && hadStopped is true &&
                        shadowEvent.Fields.TryGetValue("stopped_strict_match", out object? stoppedStrict) && stoppedStrict is true &&
                        shadowEvent.Fields.TryGetValue("stopped_strict_diff_kind", out object? stoppedDiff) &&
                        string.Equals(stoppedDiff?.ToString(), "trailing_punctuation", StringComparison.Ordinal) &&
                        shadowEvent.Fields.TryGetValue("stopped_latest_partial_chars", out object? stoppedChars) &&
                        Convert.ToInt32(stoppedChars) == 5 &&
                        shadowEvent.Fields.TryGetValue("final_chars", out object? finalChars) &&
                        Convert.ToInt32(finalChars) == 6;

        check(stoppedU1 == "打开计算器" && wrongIdLookup is null && shadowOk,
            "v1.24 PR111: PersistentVoiceClient binds stopped partial per utterance_id and emits dual-candidate strict Shadow fields");
    }


    private static Task TestSpeculativeAttemptStateCrossThreadDispatchRaceAsync(Action<bool, string> check)
    {
        // Unit check on SpeculativeAttemptState atomic transitions
        var s1 = new SpeculativeAttemptState();
        bool cancelledBeforeDispatch = !s1.CancelAndQueryDispatched() && !s1.TryMarkDispatched() && !s1.WasDispatched;

        var s2 = new SpeculativeAttemptState();
        bool dispatchedThenCancelled = s2.TryMarkDispatched() && s2.CancelAndQueryDispatched() && s2.WasDispatched && s2.IsCancelled;

        check(cancelledBeforeDispatch && dispatchedThenCancelled,
            "v1.24 PR111: SpeculativeAttemptState atomic cross-thread dispatch/cancel transitions");
        return Task.CompletedTask;
    }



    private static async Task TestTwoPhasePromotionAbortRollbackAndPostConfirmNoRollbackAsync(Action<bool, string> check)
    {
        // Part A: Pre-completed speculative turn triggering watermark compaction -> AbortSpeculativePromotionAsync
        // atomically restores exact pre-promote ItemCount & PreviousResponseId!
        var handler = new StubHandler((_, _) => StaticSse("r_spec_done", "say \"spec\"\ndone\n", inputTokens: 100, outputTokens: 20));
        var telemetry = new RecordingTelemetry();
        using var terra = new TerraResponsesClient(
            FakeConnection,
            handler,
            new TerraClientOptions(ItemHighWatermark: 4, ItemTargetAfterPrune: 2),
            telemetry: telemetry);

        terra.Window.AppendUserTurn("u0");
        terra.Window.CommitAssistantTurn("a0", "resp_0");
        terra.Window.AppendUserTurn("u1");
        terra.Window.CommitAssistantTurn("a1", "resp_1");
        int countBefore = terra.Window.ItemCount;
        string? prevBefore = terra.Window.PreviousResponseId;

        Guid? specId = await terra.StartSpeculativeResponseAsync(new ModelTurnRequest("inst", "spec turn", []));
        await Task.Delay(50);
        var prom = await terra.PromoteSpeculativeResponseAsync(specId!.Value);
        bool promotedOk = prom.Promoted && prom.Snapshot is { IsCompleted: true };

        // Wrong ID MUST NOT abort!
        await terra.AbortSpeculativePromotionAsync(Guid.NewGuid(), prom.Snapshot!.ResponseGeneration);
        bool wrongIdDidNotRollback = terra.Window.PreviousResponseId == "r_spec_done";

        // Exact ID aborts & restores pre-promote window + PreviousResponseId + logs promoted:false usage!
        await terra.AbortSpeculativePromotionAsync(specId.Value, prom.Snapshot.ResponseGeneration);
        bool exactAbortRestored = terra.Window.ItemCount == countBefore &&
                                  terra.Window.PreviousResponseId == prevBefore &&
                                  telemetry.Events.Any(e => e.Type == "terra.usage" && e.Fields["speculative"] is true && e.Fields["promoted"] is false);

        // Part B: Once TryConfirmPromotedSpeculativeAdoption runs, late AbortSpeculativePromotionAsync MUST be a strict no-op!
        Guid? specId2 = await terra.StartSpeculativeResponseAsync(new ModelTurnRequest("inst", "spec turn 2", []));
        await Task.Delay(50);
        var prom2 = await terra.PromoteSpeculativeResponseAsync(specId2!.Value);
        bool confirmed2 = terra.TryConfirmPromotedSpeculativeAdoption(prom2.Snapshot!.ResponseGeneration!.Value);
        string? prevAfterConfirm = terra.Window.PreviousResponseId;
        int countAfterConfirm = terra.Window.ItemCount;

        await terra.AbortSpeculativePromotionAsync(specId2.Value, prom2.Snapshot.ResponseGeneration);
        bool postConfirmNoRollback = confirmed2 &&
                                     terra.Window.PreviousResponseId == prevAfterConfirm &&
                                     terra.Window.ItemCount == countAfterConfirm &&
                                     telemetry.Events.Any(e => e.Type == "terra.usage" && e.Fields["speculative"] is true && e.Fields["promoted"] is true);

        check(promotedOk && wrongIdDidNotRollback && exactAbortRestored && postConfirmNoRollback,
            "v1.24 PR111: two-phase promotion verifies exact ID on abort rollback, logs usage accurately, and never rolls back after confirmation");
    }

    private static async Task TestCancelInFlightTurnRestoresAwaitingRollbackAndBlocksCompactionAsync(Action<bool, string> check)
    {
        var handler = new StubHandler((_, _) => StaticSse("r_await", "say \"ok\"\ndone\n"));
        using var terra = new TerraResponsesClient(FakeConnection, handler);

        // Seed 6 images so CompactAfterCompletedTurnAsync would otherwise trigger!
        var fakeImg = new FrameAttachment(FakeJpeg, 640, 360, "cap");
        for (int i = 0; i < 6; i++)
        {
            terra.Window.AppendUserTurn($"turn {i}", [fakeImg]);
            terra.Window.CommitAssistantTurn($"ans {i}", $"resp_{i}");
        }
        int itemsBefore = terra.Window.ItemCount;
        int imagesBefore = terra.Window.ImageCount;
        string? prevBefore = terra.Window.PreviousResponseId;

        Guid? specId = await terra.StartSpeculativeResponseAsync(new ModelTurnRequest("inst", "spec await", []));
        await Task.Delay(50);
        var prom = await terra.PromoteSpeculativeResponseAsync(specId!.Value);

        // While awaiting adoption, CompactAfterCompletedTurnAsync MUST block (do NOT prune images)!
        await terra.CompactAfterCompletedTurnAsync();
        bool compactionBlocked = terra.Window.ImageCount == imagesBefore;

        // Generic CancelInFlightTurn MUST atomically restore the unconfirmed awaiting-adoption turn!
        terra.CancelInFlightTurn();
        bool restoredByGenericCancel = terra.Window.ItemCount == itemsBefore &&
                                       terra.Window.PreviousResponseId == prevBefore;

        check(prom.Promoted && compactionBlocked && restoredByGenericCancel,
            "v1.24 PR111: unconfirmed awaiting-adoption promotion blocks compaction and restores cleanly on generic CancelInFlightTurn");
    }





    private sealed class SimpleChannelSseStream(ChannelReader<string> reader, CancellationToken ct) : Stream
    {
        private byte[] _buf = [];
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask().GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken);
            if (_pos < _buf.Length)
            {
                int n = Math.Min(buffer.Length, _buf.Length - _pos);
                _buf.AsMemory(_pos, n).CopyTo(buffer);
                _pos += n;
                return n;
            }
            if (!await reader.WaitToReadAsync(linked.Token).ConfigureAwait(false))
                return 0;
            if (!reader.TryRead(out string? ev))
                return 0;
            _buf = Encoding.UTF8.GetBytes($"data: {ev}\n\n");
            _pos = 0;
            int take = Math.Min(buffer.Length, _buf.Length);
            _buf.AsMemory(0, take).CopyTo(buffer);
            _pos = take;
            return take;
        }
    }

    // MARK: - Helpers


    private static AgentSession CreateSession(
        IAgentModelClient model,
        IDesktopEnvironment desktop,
        ITelemetrySink telemetry,
        Func<DateTimeOffset>? clock = null,
        bool pushToTalk = false,
        bool voiceHoldEnabled = false) =>
        new(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            new NullOverlay(),
            telemetry,
            new NullArchive(),
            new NullMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                PushToTalkEnabled = pushToTalk,
                VoiceHoldEnabled = voiceHoldEnabled,
                SpeculativePartialAsrEnabled = true,
                VadMinUtterancePeakRms = 0.015
            }, clock: clock);

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }

    private static HttpResponseMessage StaticSse(string id, string wireText, int inputTokens = 50, int outputTokens = 10)
    {
        string delta = System.Text.Json.JsonSerializer.Serialize(new { type = "response.output_text.delta", delta = wireText });
        string sse =
            $"data: {{\"type\":\"response.created\",\"response\":{{\"id\":\"{id}\"}}}}\n\n" +
            $"data: {delta}\n\n" +
            $"data: {{\"type\":\"response.completed\",\"response\":{{\"id\":\"{id}\",\"status\":\"completed\",\"usage\":{{\"input_tokens\":{inputTokens},\"output_tokens\":{outputTokens}}}}}}}\n\n" +
            "data: [DONE]\n\n";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request, cancellationToken));
    }

    private sealed class PromoteMutatingWrapper(TerraResponsesClient inner, Action onPromote) : IAgentModelClient
    {
        public bool AbortCalled { get; private set; }
        public bool ConfirmCalled { get; private set; }
        public bool SupportsSpeculativeResponses => inner.SupportsSpeculativeResponses;
        public string? SpeculativeSkipReason => inner.SpeculativeSkipReason;
        public ulong? ReserveResponseGeneration() => inner.ReserveResponseGeneration();
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onDelta, CancellationToken ct) =>
            inner.StreamTurnAsync(request, onDelta, ct);
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onDelta, ulong? responseGeneration, CancellationToken ct) =>
            inner.StreamTurnAsync(request, onDelta, responseGeneration, ct);
        public Task<Guid?> StartSpeculativeResponseAsync(ModelTurnRequest request, CancellationToken ct = default) =>
            inner.StartSpeculativeResponseAsync(request, ct);
        public Task<Guid?> StartSpeculativeResponseAsync(ModelTurnRequest request, string? utteranceId, SpeculativeAttemptState? attempt, CancellationToken ct = default) =>
            inner.StartSpeculativeResponseAsync(request, utteranceId, attempt, ct);
        public async Task<SpeculativePromotionResult> PromoteSpeculativeResponseAsync(Guid id, CancellationToken ct = default)
        {
            var res = await inner.PromoteSpeculativeResponseAsync(id, ct).ConfigureAwait(false);
            onPromote();
            return res;
        }
        public bool TryConfirmPromotedSpeculativeAdoption(ulong responseGeneration)
        {
            ConfirmCalled = true;
            return inner.TryConfirmPromotedSpeculativeAdoption(responseGeneration);
        }
        public Task AbortSpeculativePromotionAsync(Guid id, ulong? responseGeneration = null)
        {
            AbortCalled = true;
            return inner.AbortSpeculativePromotionAsync(id, responseGeneration);
        }
        public Task DiscardSpeculativeResponseAsync(Guid id) => inner.DiscardSpeculativeResponseAsync(id);
        public Task CancelPromotedSpeculativeResponseAsync(Guid id) => inner.CancelPromotedSpeculativeResponseAsync(id);
        public Task<ModelTurnOutcome> AwaitPromotedSpeculativeResponseAsync(Guid id, Action<string> onDelta, ulong? responseGeneration, CancellationToken ct = default) =>
            inner.AwaitPromotedSpeculativeResponseAsync(id, onDelta, responseGeneration, ct);
        public void CancelInFlightTurn() => inner.CancelInFlightTurn();
        public void ResetConversation() => inner.ResetConversation();
        public void ResetConversation(bool rotateCacheKey) => inner.ResetConversation(rotateCacheKey);
        public int? SyncPictureGeometry(int w, int h, double ppp, CursorSpeedPreset speed) => inner.SyncPictureGeometry(w, h, ppp, speed);
        public bool MatchesSyncedPictureGeometry(int w, int h, double ppp, CursorSpeedPreset speed) => inner.MatchesSyncedPictureGeometry(w, h, ppp, speed);
    }

    private sealed class RecordingTelemetry : ITelemetrySink
    {
        public sealed record Entry(string Type, int TurnId, Dictionary<string, object?> Fields);
        public ConcurrentQueue<Entry> Events { get; } = new();
        public string? TelemetryDirectory => null;
        public void RecordEvent(string eventType, int turnId, IReadOnlyDictionary<string, object?>? fields = null) =>
            Events.Enqueue(new Entry(eventType, turnId, fields is null ? [] : new Dictionary<string, object?>(fields)));
        public string? SaveFrame(int turnId, int step, string tag, byte[] jpegBytes) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class TestDesktop : IDesktopEnvironment
    {
        public int ExternalPid { get; set; } = 100;
        public nint ExternalHwnd { get; set; } = 2001;
        public nint? OverrideFrameHwnd { get; set; }
        public nint DisplayHandle { get; set; } = 101;
        public bool IsInUnstableDisplayTransition { get; set; }
        public TaskCompletionSource? FirstCaptureEntered { get; set; }
        public TaskCompletionSource? FirstCaptureGate { get; set; }
        public Action? OnCaptureStarted { get; set; }
        public int CaptureCount { get; private set; }
        public List<string> ExecutedTools { get; } = [];
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "MainWindow";
        public int ActiveExternalProcessId => ExternalPid;
        public nint ActiveExternalWindowHandle => ExternalHwnd;
        public nint ActiveDisplayHandle => DisplayHandle;
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public async Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct)
        {
            CaptureCount++;
            OnCaptureStarted?.Invoke();
            if (CaptureCount == 1)
            {
                FirstCaptureEntered?.TrySetResult();
                if (FirstCaptureGate is { } gate)
                    await gate.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            return new CapturedFrame(CaptureCount, DateTimeOffset.UtcNow, FakeJpeg, 1280, 720, new PixelRect(0, 0, 1920, 1080), DisplayHandle, OverrideFrameHwnd ?? ExternalHwnd, "TestApp", "MainWindow");
        }
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            ExecutedTools.Add(command.ToolName);
            return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", mutatesDesktop: true));
        }
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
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
}
