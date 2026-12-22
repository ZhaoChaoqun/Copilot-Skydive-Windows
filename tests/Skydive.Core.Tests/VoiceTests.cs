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
    private static readonly byte[] Samples = [1, 0, 2, 0, 3, 0, 4, 0];

    public static async Task RunAsync(Action<bool, string> check)
    {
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
            check(messages.Select(m => m.GetProperty("type").GetString()).SequenceEqual(
                    ["session.update", "input_audio_buffer.append", "input_audio_buffer.commit"]) &&
                  messages[1].GetProperty("audio").GetBytesFromBase64().SequenceEqual(Samples),
                "raw PCM frame followed by a single commit");
            check(preview.Text.SequenceEqual(["上", "上午", "上班", "上午好"]) && final == "上午好！",
                "fragmented UTF-8, replacement hypotheses, cumulative deltas, canonical final");
        }

        foreach (string update in new[] { Failed, """{"type":"session.updated"}""", Updated.Replace("24000", "16000"),
                     Updated.Replace("mai-transcribe-2-streaming", "wrong-model") })
        {
            opened = false;
            using var socket = new Replay { Update = update };
            await RejectAsync(socket, Audio(() => opened = true), check);
            check(!opened && socket.Sent.Count == 1, "failed negotiation sends no microphone data");
        }
        using (var socket = new Replay { Final = Completed.Replace("one", "other") })
            await RejectAsync(socket, Audio(() => { }), check);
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
                check(false, "cancelled dictation returned a final transcript");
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

    private sealed class Preview : IProgress<DictationUpdate>
    {
        public ConcurrentQueue<string> Text { get; } = new();
        public TaskCompletionSource FirstText { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Report(DictationUpdate update)
        {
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
                case "input_audio_buffer.append":
                    _incoming.Writer.TryWrite("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"one","delta":"上"}""");
                    _incoming.Writer.TryWrite("""{"type":"conversation.item.input_audio_transcription.intermediate","intermediate":"午"}""");
                    _incoming.Writer.TryWrite("""{"type":"conversation.item.input_audio_transcription.intermediate","intermediate":"班"}""");
                    _incoming.Writer.TryWrite("""{"type":"conversation.item.input_audio_transcription.delta","delta":"午好"}""");
                    break;
                case "input_audio_buffer.commit":
                    _incoming.Writer.TryWrite(Committed);
                    _incoming.Writer.TryWrite(Final);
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
