using System.Net;
using System.Text;
using System.Text.Json;
using Skydive.Core;

internal static class AssistantTests
{
    private static readonly AzureConnection Profile = new(_ => ValueTask.FromResult("offline-bearer"));
    private static readonly WindowImage Picture = new([0xff, 0xd8, 0xff, 0xd9], 640, 360);
    private const string End = """{"type":"response.completed","response":{"id":"r1","status":"completed"}}""";

    public static async Task RunAsync(Action<bool, string> check)
    {
        await VoiceRequestsAsync(check);
        var blocked = new TestHandler((_, _) => throw new InvalidOperationException("Unexpected request"));
        using (var service = new AzureResponses(blocked))
        {
            foreach (string invalid in new[] { "", "first\r\nanother: field" })
            {
                try
                {
                    await service.AskAsync(new(_ => ValueTask.FromResult(invalid)), "blocked", [], null,
                        new Recorder(), default);
                    check(false, "invalid authorization accepted");
                }
                catch (AssistantException) { check(blocked.Count == 0, "invalid bearer rejected before send"); }
            }
            using var cancelLogin = new CancellationTokenSource();
            var login = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = service.AskAsync(new(_ => new ValueTask<string>(login.Task)), "private", [], Picture,
                new Recorder(), cancelLogin.Token);
            cancelLogin.Cancel();
            login.SetResult("late-login");
            try
            {
                await pending;
                check(false, "cancelled sign-in should not send");
            }
            catch (OperationCanceledException) { check(blocked.Count == 0, "late sign-in cannot send a picture"); }
        }

        var history = Enumerable.Range(1, 5).Select(n => new TextExchange($"question-{n}", $"reply-{n}")).ToArray();
        var progress = new Recorder();
        var transport = new TestHandler((_, _) => StreamOf(
            """{"type":"response.created","response":{"id":"r1"}}""",
            Delta("你"), Delta("好"),
            """{"type":"response.output_text.done","text":"你好"}""",
            """{"type":"response.completed","response":{"id":"r1","status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"你好"}]}]}}"""));
        using (var service = new AzureResponses(transport))
        {
            var answer = await service.AskAsync(Profile, "新问题", history, null, progress, default);
            check(answer.Text == "你好" && progress.Values.SequenceEqual(["你", "你好"]),
                "byte-split UTF-8 and terminal text are not duplicated");
            using var body = JsonDocument.Parse(transport.LastBody);
            var input = body.RootElement.GetProperty("input");
            check(transport.SentTo == "https://voice-live-tip-resource.openai.azure.com/openai/v1/responses" &&
                transport.BearerOnly && body.RootElement.GetProperty("model").GetString() == "gpt-6.1-terra" &&
                body.RootElement.GetProperty("stream").GetBoolean() &&
                !body.RootElement.GetProperty("store").GetBoolean() &&
                !transport.LastBody.Contains("offline-bearer"), "pinned Foundry destination, model and header only");
            check(input.GetArrayLength() == 9 && input[0].GetProperty("content").GetString() == "question-2" &&
                !transport.LastBody.Contains("input_image"), "only four prior exchanges, no picture on text turns");
        }

        const string hints = "move 0.5,0.5 1.5\r\nmove +10 -5 2\nclick\nclick\nsay \"看这里\\n第二行\"\ndone";
        transport = new TestHandler((_, _) => StreamOf(
            Delta("move 0.5,0.5 1.5\r"), Delta("\nmove +10 -5 2\ncli"), Delta("ck\nclick\nsay \"看这里\\n"),
            Delta("第二行\"\ndone"), JsonSerializer.Serialize(new { type = "response.output_text.done", text = hints }), End));
        using (var service = new AzureResponses(transport))
        {
            var reply = await service.AskAsync(Profile, "哪里？", history, Picture, new Recorder(), default);
            var click = new PictureHint(330, 175, HintKind.LeftClick);
            check(reply.Text == "看这里\n第二行" && reply.Hints.SequenceEqual([
                new PictureHint(320, 180, HintKind.Move, 1.5), new PictureHint(330, 175, HintKind.Move, 2),
                click, click]), "split Wire keeps two intentional clicks, not two copies of the stream");
            using var body = JsonDocument.Parse(transport.LastBody);
            string prompt = body.RootElement.GetProperty("instructions").GetString()!;
            check(prompt.Contains("move X,Y [SPEED]") && prompt.Contains("move X Y [SPEED]") &&
                prompt.Contains("click [left|right|middle]") && !prompt.Contains("click x y"),
                "image instructions specify the new grammar despite the unchanged Wire name");
            check(!transport.LastBody.Contains("question-") && transport.LastBody.Contains("input_image") &&
                transport.BearerOnly && !transport.LastBody.Contains("previous_response_id"),
                "image turn uses Entra and is isolated from prior context");
        }

        foreach (var (suffix, kind) in new[]
        {
            ("", HintKind.LeftClick), (" left", HintKind.LeftClick), (" right", HintKind.RightClick),
            (" middle", HintKind.MiddleClick)
        })
        {
            var decoder = new WirePreview(640, 360);
            decoder.Append($"move 3 7\nmove +2,-3\nclick{suffix}\nsay \"提示\"\ndone");
            check(decoder.Complete().Hint == new PictureHint(5, 4, kind), "anchored click " + kind);
        }
        foreach (var line in new[]
        {
            "click", "click left", "click right", "move 1,2\nclick double", "move 1 2\nclick right left",
            "move 1 2\nclick 3 4", "move 1 2\nclick 3 4 right", "move 1 2\nclick button=left",
            "move 1,2 0.99", "move 1 2 -1", "move 1,2 Infinity", "move 1 2 NaN", "move 1,2 3 4",
            "move ,3", "move 1,,2", "move 1,2,3", "move 640 0", "move 0 360", "move 1 2\nmove -2,+1",
            "move 639,359\nmove +1 +0", "move 1,2\nclick\nscroll down", "move 1,2\nclick\npress return",
            "text hello", "press return", "move 1 2\nhold left\nmove 3 4\nrelease",
            "move 1,2\n" + string.Concat(Enumerable.Repeat("click\n", 16)),
            "hover 5 6", "double_click 4 5", "click 3 4 button=right", "click 3 4 triple",
            "click 3 4 right double", "click 3 4 mod=shift", "click 640 5", "move +2 -1", "move NaN 5",
            "open_app example", "hold shift", "done\nmove 20 30"
        })
        {
            await RejectAsync(StreamOf(Delta(line + "\nsay \"ok\"\ndone"), End), Picture, check, "unsafe line " + line);
        }
        await RejectAsync(StreamOf(Delta("say \"not finished\""), End), Picture, check, "Wire missing done");
        var isolated = new TestHandler((attempt, _) => StreamOf(Delta(attempt switch
        {
            1 => "move 639,359\nclick\nsay \"first\"\ndone",
            2 => "click\nsay \"stale\"\ndone",
            _ => "move 5,6\nclick"
        }), End));
        using (var service = new AzureResponses(isolated))
        {
            await service.AskAsync(Profile, "first", [], Picture, new Recorder(), default);
            var nextFrame = new VoiceFrameSource(_ => Task.FromResult(Picture), _ => { });
            try
            {
                await service.AskVoiceAsync(Profile, "second", [], nextFrame, new Recorder(), default);
                check(false, "the previous image must not anchor a new voice frame");
            }
            catch (AssistantException) { check(isolated.Count == 2, "voice cannot reuse the previous image anchor"); }
            var plain = await service.AskAsync(Profile, "third", [], null, new Recorder(), default);
            check(plain.Text == "move 5,6\nclick" && plain.Hints.Count == 0,
                "plain text that resembles Wire stays plain text");
        }
        await RejectAsync(StreamOf(Delta("partial"), "[DONE]"), null, check, "missing response.completed");
        await RejectAsync(StreamOf(Delta("partial"), """{"type":"response.incomplete"}"""), null, check, "incomplete");
        await RejectAsync(StreamOf(Delta("partial"), """{"type":"response.failed"}"""), null, check, "failed");
        await RejectAsync(StreamOf(Delta("partial"),
            """{"type":"response.output_text.done","text":"different"}""", End), null, check, "conflicting final text");
        await RejectAsync(StreamOf(Delta("partial"),
            """{"type":"response.completed","response":{"status":"incomplete"}}"""), null, check, "conflicting status");
        await RejectAsync(StreamOf("""{"type":"response.created","response":{"id":"other"}}""", Delta("ok"), End),
            null, check, "wrong response id");
        await RejectAsync(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        { Content = new StringContent("private-response-body") }, null, check, "no raw service error");

        transport = new TestHandler((attempt, _) => attempt == 1
            ? throw new HttpRequestException(HttpRequestError.ConnectionError)
            : StreamOf(Delta("retry ok"), End));
        using (var service = new AzureResponses(transport))
        {
            var result = await service.AskAsync(Profile, "retry", [], null, new Recorder(), default);
            check(transport.Count == 2 && result.Text == "retry ok", "one text retry before events");
        }
        transport = new TestHandler((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError));
        using (var service = new AzureResponses(transport))
        {
            try
            {
                await service.AskAsync(Profile, "once", [], Picture, new Recorder(), default);
                check(false, "expected network failure");
            }
            catch (AssistantException) { check(transport.Count == 1, "image is never automatically resent"); }
        }

        using var stop = new CancellationTokenSource();
        transport = new TestHandler((_, _) => StreamOf(Delta("first"), Delta("late"), End));
        using (var service = new AzureResponses(transport))
        {
            try
            {
                await service.AskAsync(Profile, "cancel", [], null, new Recorder(stop), stop.Token);
                check(false, "stop must cancel stream");
            }
            catch (OperationCanceledException) { check(transport.Count == 1, "no retry on cancellation"); }
        }
    }

    private static async Task VoiceRequestsAsync(Action<bool, string> check)
    {
        var failed = new TestHandler((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError));
        using (var once = new AzureResponses(failed))
        {
            try
            {
                await once.AskVoiceAsync(Profile, "once", [], null, new Recorder(), default);
                check(false, "connection failure must surface");
            }
            catch (AssistantException) { check(failed.Count == 1, "a voice final is never retried"); }
        }

        int captures = 0;
        var transport = new TestHandler((_, _) => StreamOf(Delta("say \"answer\"\ndone"), End));
        using var service = new AzureResponses(transport);
        var screen = new VoiceFrameSource(token =>
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new WindowImage([0xff, (byte)++captures], 16, 16));
        }, token => token.ThrowIfCancellationRequested());
        for (int n = 1; n <= 2; n++)
        {
            await service.AskVoiceAsync(Profile, "current", [new("old", "private")], screen, new Recorder(), default);
            using var body = JsonDocument.Parse(transport.LastBody);
            var input = body.RootElement.GetProperty("input");
            var parts = input[0].GetProperty("content");
            check(captures == n && transport.Count == n && input.GetArrayLength() == 1 &&
                parts[0].GetProperty("text").GetString() == "current" &&
                parts[1].GetProperty("image_url").GetString() ==
                    "data:image/jpeg;base64," + Convert.ToBase64String(new byte[] { 0xff, (byte)n }),
                "one fresh authorized image per voice turn, isolated from history");
        }

        using var revoked = new CancellationTokenSource();
        var delayed = new TaskCompletionSource<WindowImage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = service.AskVoiceAsync(Profile, "blocked", [], screen with
        {
            CaptureAsync = _ => { waiting.TrySetResult(); return delayed.Task; }
        }, new Recorder(), revoked.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
        revoked.Cancel();
        delayed.SetResult(Picture);
        try { await pending; check(false, "late capture sent"); }
        catch (OperationCanceledException) { check(transport.Count == 2, "revoked while capturing: no POST"); }

        int checks = 0;
        var invalid = screen with
        {
            RequireCurrent = _ =>
            {
                if (++checks == 2) throw new AssistantException("changed");
            }
        };
        try
        {
            await service.AskVoiceAsync(Profile, "changed", [], invalid, new Recorder(), default);
            check(false, "stale screen sent");
        }
        catch (AssistantException) { check(checks == 2 && transport.Count == 2, "recheck after capture, before POST"); }
        try
        {
            await service.AskVoiceAsync(Profile, "removed", [], screen, new Recorder(), revoked.Token);
            check(false, "revoked screen used");
        }
        catch (OperationCanceledException) { check(captures == 3 && transport.Count == 2, "no capture after stop"); }
    }

    private static async Task RejectAsync(HttpResponseMessage response, WindowImage? image,
        Action<bool, string> check, string name)
    {
        var transport = new TestHandler((_, _) => response);
        using var service = new AzureResponses(transport);
        try
        {
            await service.AskAsync(Profile, "test", [], image, new Recorder(), default);
            check(false, name);
        }
        catch (AssistantException e)
        {
            check(transport.Count == 1 && !e.Message.Contains("private-response-body"), name);
        }
    }

    private static string Delta(string delta) =>
        JsonSerializer.Serialize(new { type = "response.output_text.delta", delta },
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All) });

    private static HttpResponseMessage StreamOf(params string[] json)
    {
        string data = string.Concat(json.Select(line => $"data: {line}\r\n\r\n"));
        var content = new StreamContent(new ByteStream(Encoding.UTF8.GetBytes(data)));
        content.Headers.ContentType = new("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class ByteStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], token);
    }

    private sealed class Recorder(CancellationTokenSource? stop = null) : IProgress<string>
    {
        public List<string> Values { get; } = [];
        public void Report(string value)
        {
            Values.Add(value);
            stop?.Cancel();
        }
    }

    private sealed class TestHandler(Func<int, HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public int Count { get; private set; }
        public string LastBody { get; private set; } = "";
        public string? SentTo { get; private set; }
        public bool BearerOnly { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            LastBody = await request.Content!.ReadAsStringAsync(token);
            SentTo = request.RequestUri?.AbsoluteUri;
            BearerOnly = request.Headers.Authorization is { Scheme: "Bearer", Parameter: "offline-bearer" } &&
                         !request.Headers.Contains("api-key");
            return reply(++Count, request);
        }
    }
}
