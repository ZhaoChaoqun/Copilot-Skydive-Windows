using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Skydive.Core;

internal static class VoiceTests
{
    private const string Updated = """
        {"type":"session.updated","session":{"type":"transcription","audio":{"input":{"format":{"type":"audio/pcm","rate":24000},"transcription":{"model":"mai-transcribe-2-streaming"}}}}}
        """;
    private const string Committed = """{"type":"input_audio_buffer.committed","item_id":"one"}""";
    private const string Failed = """{"type":"error","error":{"message":"private-service-detail"}}""";
    private const string Completed = """
        {"type":"conversation.item.input_audio_transcription.completed","item_id":"one","transcript":"上午好！"}
        """;
    private static readonly byte[] Samples = Tone(12);
    private static readonly byte[] Silence = new byte[40 * 960];

    public static async Task RunAsync(Action<bool, string> check)
    {
        await CheckEndpointAsync(check);
        bool opened = false;
        var handshake = new RefuseHandshake();
        using (var voice = new VoiceLive(handshake))
        {
            try
            {
                await voice.TranscribeAsync(new(_ => ValueTask.FromResult("offline-voice")),
                    Audio(() => opened = true), new Preview(), default);
                check(false, "rejected handshake used the microphone");
            }
            catch (AssistantException error)
            {
                check(handshake.BearerOnly && !opened && error.Message == AzureConnection.AccessDenied,
                    "fixed Voice Live v1 URL, bearer only, no microphone before authorization");
            }
        }

        using (var socket = new Replay())
        using (var session = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            var preview = new Preview();
            string final = await VoiceLive.RunSessionAsync(socket,
                Audio(() => opened = socket.UpdateReceived), preview, session).WaitAsync(TimeSpan.FromSeconds(3));
            var messages = socket.Sent;
            var settings = messages[0].GetProperty("session");
            var input = settings.GetProperty("audio").GetProperty("input");
            check(opened && settings.GetProperty("type").GetString() == "transcription" &&
                  input.GetProperty("transcription").GetProperty("model").GetString() == "mai-transcribe-2-streaming" &&
                  input.GetProperty("turn_detection").ValueKind == JsonValueKind.Null &&
                  input.GetProperty("format").GetProperty("rate").GetInt32() == 24_000 &&
                  input.GetProperty("format").GetProperty("type").GetString() == "audio/pcm",
                "MAI deployment and PCM selected in session.update before opening the source");
            check(messages[0].GetProperty("type").GetString() == "session.update" &&
                  messages[^1].GetProperty("type").GetString() == "input_audio_buffer.commit" &&
                  messages.Skip(1).SkipLast(1).All(m => m.GetProperty("type").GetString() == "input_audio_buffer.append") &&
                  messages.Skip(1).SkipLast(1).SelectMany(m => m.GetProperty("audio").GetBytesFromBase64())
                      .SequenceEqual(Samples.Concat(Silence)),
                "one automatic commit at the endpoint, exactly the accepted PCM, duplicate finals ignored");
            check(preview.Text.SequenceEqual(["上", "上午", "上班", "上午好"]) && final == "上午好！",
                "fragmented UTF-8, replacement hypotheses, cumulative deltas, canonical final");
        }

        foreach (string update in new[] { Failed, """{"type":"session.updated"}""", Updated.Replace("24000", "16000"),
                     Updated.Replace("\"input\":{", "\"input\":{\"turn_detection\":{\"type\":\"server_vad\"},"),
                     Updated.Replace("mai-transcribe-2-streaming", "wrong-model") })
        {
            opened = false;
            using var socket = new Replay { Update = update };
            await RejectAsync(socket, Audio(() => opened = true), check);
            check(!opened && socket.Sent.Count == 1, "failed negotiation sends no microphone data");
        }
        foreach (string final in new[] { Completed.Replace("one", "other"), Completed.Replace("\"item_id\":\"one\",", ""),
                     Completed.Replace("\"transcript\":", "\"status\":\"failed\",\"transcript\":"),
                     Completed.Replace("\"transcript\":", "\"error\":{},\"transcript\":"),
                     Completed.Replace("completed", "cancelled"), Completed.Replace("completed", "failed") })
        {
            using var socket = new Replay { Final = final };
            await RejectAsync(socket, Audio(() => { }), check);
        }
        using (var socket = new Replay { Final = Completed.Replace("上午好！", "  ") })
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            string empty = await VoiceLive.RunSessionAsync(socket, Audio(() => { }), new Preview(), stop);
            check(empty.Length == 0, "empty final does not promote a provisional hypothesis");
        }
        using (var socket = new Replay())
        {
            var noise = new byte[960 * 50];
            new Random(77).NextBytes(noise);
            await RejectAsync(socket, Chunks([Silence, noise, Tone(11), Silence]), check);
            check(socket.Sent.Count == 1, "silence, broadband noise and a 220 ms false start never upload or commit");
        }
        using (var socket = new Replay { FailDuringAudio = true })
        {
            bool disposed = false;
            await RejectAsync(socket, WaitForStop(() => disposed = true), check);
            check(disposed && socket.Sent.Count == 2, "remote failure releases a live source without commit");
        }
        using (var socket = new Replay())
        using (var stop = new CancellationTokenSource())
        {
            bool disposed = false;
            var preview = new Preview();
            var pending = VoiceLive.RunSessionAsync(socket, WaitForStop(() => disposed = true), preview, stop);
            await preview.FirstText.Task.WaitAsync(TimeSpan.FromSeconds(3));
            stop.Cancel();
            try
            {
                await pending.WaitAsync(TimeSpan.FromSeconds(3));
                check(false, "cancelled capture returned a final transcript");
            }
            catch (OperationCanceledException)
            {
                check(disposed, "user cancellation releases the live source");
                check(socket.Sent.Select(m => m.GetProperty("type").GetString()).SequenceEqual(
                        ["session.update", "input_audio_buffer.append"]),
                    "user cancellation after the first audio frame sends no commit");
            }
        }
        using (var socket = new Replay { Update = null })
        using (var stop = new CancellationTokenSource())
        {
            opened = false;
            var pending = VoiceLive.RunSessionAsync(socket, Audio(() => opened = true), new Preview(), stop);
            stop.Cancel();
            try { await pending; check(false, "cancelled negotiation completed"); }
            catch (OperationCanceledException) { check(!opened, "cancel while connecting never opens microphone"); }
        }
    }

    private static byte[] Tone(int frames)
    {
        var bytes = new byte[frames * 960];
        for (int i = 0; i < bytes.Length / 2; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(2 * i), (short)(4000 * Math.Sin(i * Math.PI / 60)));
        return bytes;
    }

    private static async IAsyncEnumerable<byte[]> Chunks(IEnumerable<byte[]> blocks)
    {
        await Task.Yield();
        foreach (var block in blocks) yield return block;
    }

    private static async Task CheckEndpointAsync(Action<bool, string> check)
    {
        var audio = Silence.Concat(Tone(15)).Concat(new byte[39 * 960]).Concat(Tone(12))
            .Concat(Silence).Concat(Tone(20)).ToArray();
        var result = new List<byte>();
        var preview = new Preview();
        await foreach (byte[] block in VoiceActivity.OneTurnAsync(Chunks(audio.Chunk(638)), preview))
            result.AddRange(block);
        check(result.SequenceEqual(audio.Skip(27 * 960).Take((13 + 15 + 39 + 12 + 40) * 960)),
            "bounded pre-roll, 780 ms pause stays in-turn, 800 ms ends once, no following speech");
        check(preview.Phases.SequenceEqual([VoicePhase.Listening, VoicePhase.Speaking]),
            "one listening and one voice onset despite non-frame-aligned blocks");

        int total = 0;
        var continuous = Chunks(Enumerable.Repeat(Tone(50), 62));
        await foreach (byte[] block in VoiceActivity.OneTurnAsync(continuous, new Preview()))
            total += block.Length;
        check(total == 60 * 24_000 * 2, "continuous speech is capped at exactly 60 seconds including pre-roll");

        using var stop = new CancellationTokenSource();
        using var socket = new Replay();
        var listening = new Preview();
        var idle = VoiceLive.RunSessionAsync(socket, IdleAudio(stop.Token), listening, stop);
        await listening.Opened.Task.WaitAsync(TimeSpan.FromSeconds(3));
        stop.Cancel();
        try { await idle.WaitAsync(TimeSpan.FromSeconds(3)); check(false, "stopped silence produced a turn"); }
        catch (OperationCanceledException) { check(socket.Sent.Count == 1, "stop in pre-roll sends no audio"); }
    }

    private static async IAsyncEnumerable<byte[]> IdleAudio([EnumeratorCancellation] CancellationToken token)
    {
        yield return Silence;
        await Task.Delay(Timeout.Infinite, token);
    }

    private static async Task RejectAsync(Replay socket, IAsyncEnumerable<byte[]> input, Action<bool, string> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await VoiceLive.RunSessionAsync(socket, input, new Preview(), limit).WaitAsync(TimeSpan.FromSeconds(3));
            check(false, "unexpected transcript");
        }
        catch (AssistantException error)
        {
            check(!error.Message.Contains("private-service-detail"), "reject invalid event without raw service data");
        }
    }

    private static async IAsyncEnumerable<byte[]> Audio(Action start)
    {
        start();
        await Task.Yield();
        yield return Samples;
        yield return Silence;
    }

    private static async IAsyncEnumerable<byte[]> WaitForStop(Action stopped,
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        try
        {
            yield return Samples;
            await Task.Delay(Timeout.Infinite, cancellation);
        }
        finally { stopped(); }
    }

    private sealed class Preview : IProgress<VoiceUpdate>
    {
        public ConcurrentQueue<string> Text { get; } = new();
        public ConcurrentQueue<VoicePhase> Phases { get; } = new();
        public TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstText { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Report(VoiceUpdate update)
        {
            Phases.Enqueue(update.Phase);
            if (update.Phase == VoicePhase.Listening) Opened.TrySetResult();
            if (update.Text.Length == 0) return;
            Text.Enqueue(update.Text);
            FirstText.TrySetResult();
        }
    }

    private sealed class RefuseHandshake : HttpMessageHandler
    {
        public bool BearerOnly { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            BearerOnly = request.RequestUri?.AbsoluteUri ==
                "wss://voice-live-tip-resource.cognitiveservices.azure.com/voice-live/realtime?api-version=v1&intent=transcription" &&
                request.Headers.Authorization is { Scheme: "Bearer", Parameter: "offline-voice" } &&
                !request.Headers.Contains("api-key");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        }
    }

    private sealed class Replay : WebSocket
    {
        private readonly Channel<string> _incoming = Channel.CreateUnbounded<string>();
        private byte[]? _bytes;
        private int _position;
        public List<JsonElement> Sent { get; } = [];
        public string? Update { get; init; } = Updated;
        public bool UpdateReceived { get; private set; }
        public string Final { get; init; } = Completed;
        public bool FailDuringAudio { get; init; }

        public Replay() => _incoming.Writer.TryWrite("""{"type":"session.created"}""");

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var doc = JsonDocument.Parse(buffer.AsMemory());
            Sent.Add(doc.RootElement.Clone());
            switch (doc.RootElement.GetProperty("type").GetString())
            {
                case "session.update" when Update != null:
                    _incoming.Writer.TryWrite(Update);
                    break;
                case "input_audio_buffer.append" when FailDuringAudio:
                    _incoming.Writer.TryWrite(Failed);
                    break;
                case "input_audio_buffer.append" when Sent.Count == 2:
                    _incoming.Writer.TryWrite("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"one","delta":"上"}""");
                    _incoming.Writer.TryWrite("""{"type":"conversation.item.input_audio_transcription.intermediate","intermediate":"午"}""");
                    _incoming.Writer.TryWrite("""{"type":"conversation.item.input_audio_transcription.intermediate","intermediate":"班"}""");
                    _incoming.Writer.TryWrite("""{"type":"conversation.item.input_audio_transcription.delta","delta":"午好"}""");
                    break;
                case "input_audio_buffer.commit":
                    _incoming.Writer.TryWrite(Committed);
                    _incoming.Writer.TryWrite(Final);
                    _incoming.Writer.TryWrite(Completed);
                    break;
            }
            return Task.CompletedTask;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
        {
            _bytes ??= Encoding.UTF8.GetBytes(await _incoming.Reader.ReadAsync(token));
            buffer[0] = _bytes[_position++];
            bool last = _position == _bytes.Length;
            if (last)
            {
                if (Sent.Count == 1) UpdateReceived = true;
                _bytes = null;
                _position = 0;
            }
            return new WebSocketReceiveResult(1, WebSocketMessageType.Text, last);
        }

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override WebSocketState State => WebSocketState.Open;
        public override void Abort() => _incoming.Writer.TryComplete();
        public override void Dispose() => Abort();
        public override Task CloseAsync(WebSocketCloseStatus status, string? reason, CancellationToken token) =>
            throw new NotSupportedException();
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? reason, CancellationToken token) =>
            throw new NotSupportedException();
    }
}
