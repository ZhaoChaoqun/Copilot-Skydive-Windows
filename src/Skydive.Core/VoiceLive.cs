using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Skydive.Core;

public enum VoicePhase { Listening, Speaking, Recognizing }
public readonly record struct VoiceUpdate(VoicePhase Phase, string Text = "");

public sealed class VoiceLive : IDisposable
{
    public const int SampleRate = 24_000;
    private const string Transcript = "conversation.item.input_audio_transcription.";
    private readonly HttpMessageInvoker _transport;

    public VoiceLive() : this(AzureConnection.CreateHandler()) { }
    internal VoiceLive(HttpMessageHandler handler) => _transport = new HttpMessageInvoker(handler);
    public void Dispose() => _transport.Dispose();

    public async Task<string> TranscribeAsync(AzureConnection connection, IAsyncEnumerable<byte[]> audio,
        IProgress<VoiceUpdate> progress, CancellationToken cancellation)
    {
        Uri voiceUri = connection.VoiceLiveUri;
        string speechModel = connection.EffectiveSpeechModel;
        var authHeaders = await connection.GetWebSocketAuthHeadersForTargetAsync(voiceUri, cancellation, forTranscription: true).ConfigureAwait(false);
        using var socket = new ClientWebSocket();
        foreach (var (key, value) in authHeaders)
            socket.Options.SetRequestHeader(key, value);
        socket.Options.CollectHttpResponseDetails = true;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        session.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            await socket.ConnectAsync(voiceUri, _transport, session.Token).ConfigureAwait(false);
            return await RunSessionAsync(socket, audio, progress, session, speechModel).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new AssistantException("语音连接或识别超时，已停止。");
        }
        catch (JsonException)
        {
            throw InvalidEvent();
        }
        catch (Exception error) when (error is WebSocketException or IOException or HttpRequestException)
        {
            cancellation.ThrowIfCancellationRequested();
            if (socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                connection.NotifyAuthRejected(AzureConnection.TryExtractBearerToken(authHeaders));
            throw new AssistantException(socket.HttpStatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => AzureConnection.AccessDenied,
                HttpStatusCode.TooManyRequests => "语音服务已达到速率限制，请稍后再试。",
                _ => "未能完成 Voice Live 转写，已停止录音。请检查网络后重试。"
            });
        }
    }

    internal static async Task<string> RunSessionAsync(WebSocket socket, IAsyncEnumerable<byte[]> audio,
        IProgress<VoiceUpdate> progress, CancellationTokenSource session, string? speechModel = null)
    {
        var token = session.Token;
        var buffer = new byte[65_536];
        await ConfigureAsync(socket, buffer, token, speechModel ?? AzureConnection.SpeechModel).ConfigureAwait(false);

        // The microphone is a lazy stream: don't enumerate it before the server acknowledges the session.
        token.ThrowIfCancellationRequested();
        session.CancelAfter(Timeout.InfiniteTimeSpan);
        var committing = new TaskCompletionSource();
        var receive = ReceiveTranscriptAsync(socket, buffer, committing.Task, progress, token);
        if (receive.IsCompleted) return await receive.ConfigureAwait(false);
        var send = UploadAsync();
        var first = await Task.WhenAny(receive, send).ConfigureAwait(false);
        if (!first.IsCompletedSuccessfully) session.Cancel();
        await Task.WhenAll(receive, send).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return await receive.ConfigureAwait(false);

        async Task UploadAsync()
        {
            bool started = false;
            await foreach (var pcm in VoiceActivity.OneTurnAsync(audio, progress, token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (!started) session.CancelAfter(TimeSpan.FromSeconds(75));
                started = true;
                await SendAsync(socket, new { type = "input_audio_buffer.append", audio = pcm }, token)
                    .ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (!started) throw new AssistantException("未收到麦克风音频，请检查输入设备。");
            progress.Report(new VoiceUpdate(VoicePhase.Recognizing));
            session.CancelAfter(TimeSpan.FromSeconds(15));
            committing.SetResult();
            await SendAsync(socket, new { type = "input_audio_buffer.commit" }, token).ConfigureAwait(false);
        }
    }

    private static async Task ConfigureAsync(WebSocket socket, byte[] buffer, CancellationToken token, string speechModel)
    {
        var created = await ReadEventAsync(socket, buffer, token).ConfigureAwait(false);
        if (Text(created, "type") != "session.created") throw InvalidEvent();
        await SendAsync(socket, new
        {
            type = "session.update",
            session = new
            {
                type = "transcription",
                audio = new
                {
                    input = new
                    {
                        format = new { type = "audio/pcm", rate = SampleRate },
                        transcription = new { model = speechModel },
                        turn_detection = (object?)null
                    }
                }
            }
        }, token).ConfigureAwait(false);
        var updated = await ReadEventAsync(socket, buffer, token).ConfigureAwait(false);
        var settings = Field(updated, "session");
        var input = Field(Field(settings, "audio"), "input");
        var format = Field(input, "format");
        var rate = Field(format, "rate");
        if (Text(updated, "type") != "session.updated" ||
            Text(settings, "type") != "transcription" ||
            Text(Field(input, "transcription"), "model") != speechModel ||
            Text(format, "type") != "audio/pcm" || rate.ValueKind != JsonValueKind.Number ||
            !rate.TryGetInt32(out var hz) || hz != SampleRate ||
            Field(input, "turn_detection").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new AssistantException("语音服务未确认本次转写设置，未开启麦克风。");
    }

    private static async Task<string> ReceiveTranscriptAsync(WebSocket socket, byte[] buffer, Task committing,
        IProgress<VoiceUpdate> progress, CancellationToken token)
    {
        var partialBuffer = new StreamingPartialTranscriptBuffer();
        string? item = null;
        bool committed = false;
        while (true)
        {
            var message = await ReadEventAsync(socket, buffer, token).ConfigureAwait(false);
            var type = Text(message, "type") ?? throw InvalidEvent();
            if (type != "input_audio_buffer.committed" && !type.StartsWith(Transcript, StringComparison.Ordinal))
                continue;
            string? id = Text(message, "item_id");
            if (id != null && (string.IsNullOrWhiteSpace(id) || (item ??= id) != id)) throw InvalidEvent();
            if (Field(message, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw InvalidEvent();
            switch (type)
            {
                case "input_audio_buffer.committed":
                    if (!committing.IsCompleted || committed || id == null) throw InvalidEvent();
                    committed = true;
                    break;
                case Transcript + "delta":
                    string delta = Text(message, "delta") ?? throw InvalidEvent();
                    Report(partialBuffer.ApplyDelta(delta));
                    break;
                case Transcript + "intermediate":
                    // Voice Live v1: `intermediate` replaces provisionalSuffix (explicit "" clears suffix only).
                    string rawIntermediate = Text(message, "intermediate") ?? throw InvalidEvent();
                    string normalizedIntermediate = string.IsNullOrWhiteSpace(rawIntermediate) ? string.Empty : rawIntermediate;
                    Report(partialBuffer.ApplyIntermediate(normalizedIntermediate));
                    break;
                case Transcript + "completed":
                    if (!committed || id == null ||
                        (Field(message, "status").ValueKind != JsonValueKind.Undefined &&
                         Text(message, "status") != "completed")) throw InvalidEvent();
                    partialBuffer.Reset();
                    string text = Text(message, "transcript") ?? throw InvalidEvent();
                    if (text.Length > 4000) throw TooLong();
                    return text.Trim();
                default:
                    // Unknown terminal states, including cancellation, cannot precede a usable final.
                    partialBuffer.Reset();
                    throw InvalidEvent();
            }
        }

        void Report(string text)
        {
            if (text.Length > 4000) throw TooLong();
            progress.Report(new VoiceUpdate(committing.IsCompleted ? VoicePhase.Recognizing : VoicePhase.Speaking, text));
        }
    }

    private static ValueTask SendAsync(WebSocket socket, object message, CancellationToken token) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message).AsMemory(), WebSocketMessageType.Text, true, token);

    private static async Task<JsonElement> ReadEventAsync(WebSocket socket, byte[] buffer, CancellationToken token)
    {
        int size = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var part = await socket.ReceiveAsync(buffer.AsMemory(size), token).ConfigureAwait(false);
            if (part.MessageType != WebSocketMessageType.Text) throw InvalidEvent();
            size += part.Count;
            if (part.EndOfMessage) break;
            if (size == buffer.Length) throw InvalidEvent();
        }
        using var doc = JsonDocument.Parse(buffer.AsMemory(0, size));
        var root = doc.RootElement;
        if (Text(root, "type") is "error" or Transcript + "failed" or "session.closed"
            or "session.cancelled" or "input_audio_buffer.cleared")
            throw new AssistantException("语音服务未能完成本次转写，已丢弃临时结果。");
        return root.Clone();
    }

    private static JsonElement Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var field) ? field : default;

    private static string? Text(JsonElement element, string name) =>
        Field(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static AssistantException InvalidEvent() => new("语音事件不完整或顺序异常，本轮未发送。");
    private static AssistantException TooLong() => new("转写超过 4000 字，请分段提问。");
}
