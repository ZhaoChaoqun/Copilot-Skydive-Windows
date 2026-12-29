using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Skydive.Core;
using Skydive.Windows;

internal static class AssistantChecks
{
    public static async Task CheckScrollAsync(WindowTarget target, StreamReader fixture, CancellationToken limit)
    {
        var handler = new LocalReplay();
        int logins = 0;
        var account = new AzureConnection(_ => ValueTask.FromResult($"offline-{++logins}"));
        var sources = Channel.CreateUnbounded<Source>();
        using var pane = new AssistantPane(new AzureResponses(handler), account, (_, progress, token) =>
        {
            var source = new Source(progress, token);
            sources.Writer.TryWrite(source);
            return source.Final.Task.WaitAsync(token);
        });
        var pending = pane.StartVoiceAsync(new VoiceGrant(target, false, true));
        async Task<Source> Next()
        {
            var next = sources.Reader.ReadAsync(limit).AsTask();
            if (await Task.WhenAny(next, pending) == pending)
            {
                await pending;
                throw new InvalidOperationException($"Voice stopped during the scroll fixture: {pane.Status.Text}");
            }
            return await next;
        }
        var current = await Next();
        foreach (var (prompt, expected) in new[] { ("向下滚动。", "down"), ("向上滚动。", "up") })
        {
            current.Final.SetResult(prompt);
            current = await Next();
            Check(pane.Answer.Text.StartsWith("已滚动列表", StringComparison.Ordinal),
                $"Voice UIA {expected} verified: {pane.Answer.Text}");
            Check(await fixture.ReadLineAsync(limit) == expected && !handler.Bodies[^1].Contains("input_image"),
                "Only control consent: fixture confirmed movement and no image was sent");
        }
        handler.HoldNext = true;
        current.Final.SetResult("向下滚动");
        await handler.VoicePending.Task.WaitAsync(limit);
        pane.StopCurrent();
        handler.FinishVoice.TrySetResult();
        await pending.WaitAsync(limit);
        Check(current.Token.IsCancellationRequested && handler.Bodies.Count == 3 && !pane.VoiceActive &&
              !sources.Reader.TryPeek(out _), "Stop during model wait revokes a bound scroll ticket");
    }

    public static async Task RunAsync(WindowFrame? sample, CancellationToken limit)
    {
        foreach (var status in Enum.GetValues<ScrollStatus>())
        {
            string feedback = VoiceAccess.Describe(new ScrollResult(status, 25, 35, "fixture"));
            Check(feedback.StartsWith("已滚动列表", StringComparison.Ordinal) == (status == ScrollStatus.Verified),
                "Only a verified single-use ticket can report scroll success");
        }

        var handler = new LocalReplay();
        int logins = 0, recordings = 0;
        var account = new AzureConnection(_ => ValueTask.FromResult($"offline-{++logins}"));
        var sources = Channel.CreateUnbounded<Source>();
        Task<string> Listen(AzureConnection connection, IProgress<VoiceUpdate> progress, CancellationToken cancellation)
        {
            Check(connection == account && !cancellation.IsCancellationRequested, "Each turn uses the active account");
            recordings++;
            var source = new Source(progress, cancellation);
            progress.Report(new VoiceUpdate(VoicePhase.Listening));
            sources.Writer.TryWrite(source);
            return source.Final.Task; // Deliberately non-cooperative to exercise late completions.
        }
        ValueTask<Source> Next() => sources.Reader.ReadAsync(limit);
        var pane = new AssistantPane(new AzureResponses(handler), account, Listen);
        var hud = new HudWindow(pane);
        var host = hud.Panel;
        hud.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(!hud.VoiceBar.IsVisible && !pane.VoiceActive, "HUD starts with microphone and grants off");
        hud.OpenPanel();
        try
        {
            Check(logins == 0 && recordings == 0 && handler.Bodies.Count == 0, "Launch does not sign in or listen");
            pane.RequiresPushToTalk = true;
            await pane.ToggleVoiceAsync().WaitAsync(limit);
            Check(!pane.VoiceActive && recordings == 0 && logins == 0 && pane.Status.Text.Contains("按住说话"),
                "The full panel never falls back to automatic voice submission when PTT is required");
            pane.RequiresPushToTalk = false;
            pane.Question.Text = "text-only";
            await pane.SendAsync().WaitAsync(limit);
            Check(logins == 1 && recordings == 0 && pane.History.Items.Count == 1 &&
                  !handler.Bodies[0].Contains("input_image"), "First send needs no setup, microphone or screen");

            pane.Question.Text = "cancel-me";
            var old = pane.SendAsync();
            await handler.Pending.Task.WaitAsync(limit);
            Press(pane.StopButton);
            pane.Question.Text = "new-turn";
            await pane.SendAsync().WaitAsync(limit);
            handler.Continue.SetResult();
            await old.WaitAsync(limit);
            Check(pane.History.Items.Count == 2 &&
                  ((TextExchange)pane.History.Items[1]).Question == "new-turn" &&
                  !handler.Bodies[2].Contains("cancel-me"), "Late response cannot overwrite a newer turn");

            if (sample != null)
            {
                pane.Targets.ItemsSource = new[] { sample.Target };
                pane.Targets.SelectedIndex = 0;
                await pane.CaptureAsync().WaitAsync(limit);
                Check(pane.Picture.Source != null && pane.Picture.Width == sample.Bounds.Width &&
                      pane.Picture.Height == sample.Bounds.Height && handler.Bodies.Count == 3,
                    "Local preview matches only the synthetic window without sending");
                pane.Question.Text = "point";
                await pane.SendAsync();
                Check(handler.Bodies.Count == 3 && pane.ConfirmPicture.IsChecked == false, "Approval is mandatory");
                pane.ConfirmPicture.IsChecked = true;
                await pane.SendAsync().WaitAsync(limit);
                Check(handler.Bodies.Count == 4 && handler.Bodies[3].Contains("data:image/jpeg;base64,") &&
                      !handler.Bodies[3].Contains("text-only") && pane.Answer.Text == "这里" &&
                      pane.Marker.Visibility == Visibility.Visible &&
                      pane.HintLabel.Text.Split("右键").Length == 3 &&
                      Canvas.GetTop(pane.Marker) + pane.Marker.Height / 2 == 25 &&
                      Canvas.GetLeft(pane.Marker) + pane.Marker.Width / 2 == 30,
                    "Approved JPEG sent once; Wire result marks only the preview");
                pane.Question.Text = "after-picture";
                await pane.SendAsync().WaitAsync(limit);
                Check(!handler.Bodies[4].Contains("input_image") && !handler.Bodies[4].Contains("\"point\"") &&
                      pane.Picture.Source == null && pane.History.Items.Count == 3,
                    "Follow-up contains neither the image nor its exchange");

                var consent = new VoiceConsent([sample.Target, sample.Target with { Title = "Another fixture" }]);
                Check(consent.Choices.SelectedItem == null && consent.Share.IsChecked == false &&
                    consent.ControlList.IsChecked == false && !consent.Approve.IsEnabled,
                    "Window, view and control grants have no defaults");
                consent.Choices.SelectedIndex = 0;
                consent.Share.IsChecked = consent.ControlList.IsChecked = true;
                consent.Choices.SelectedIndex = 1;
                Check(consent.Share.IsChecked == false && consent.ControlList.IsChecked == false &&
                      !consent.Approve.IsEnabled, "Switching targets clears both permission choices");
                consent.Close();
                var sharing = pane.StartVoiceAsync(new VoiceGrant(sample.Target, true, false));
                (await Next()).Final.SetResult("fresh");
                var afterScreen = await Next();
                Check(handler.Bodies.Count == 6 && handler.Bodies[5].Contains("input_image") &&
                      !handler.Bodies[5].Contains("after-picture") && pane.History.Items.Count == 3 &&
                      pane.VoiceState.Text.Contains("只看屏"), "Voice sees only a newly authorized synthetic frame");
                Press(pane.StopButton);
                afterScreen.Final.SetResult("stale-share");
                await sharing.WaitAsync(limit);
                Check(afterScreen.Token.IsCancellationRequested && handler.Bodies.Count == 6,
                    "Stop revoked screen access before a late final");
                pane.Targets.ItemsSource = new[] { sample.Target };
                pane.Targets.SelectedIndex = 0;
                await pane.CaptureAsync().WaitAsync(limit);
                Check(pane.Picture.Source != null, "Synthetic pending attachment prepared");
                pane.ConfirmPicture.IsChecked = true;
            }
            int before = handler.Bodies.Count;
            pane.Question.Text = "private-draft";
            var session = pane.ToggleVoiceAsync();
            var empty = await Next();
            empty.Progress.Report(new VoiceUpdate(VoicePhase.Speaking, "partial-only"));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(pane.Interim.Text == "partial-only" && pane.Question.Text == "private-draft" &&
                  !pane.SendButton.IsEnabled && pane.VoiceButton.IsEnabled && pane.Picture.Source == null &&
                  pane.ConfirmPicture.IsChecked == false && handler.Bodies.Count == before,
                "Partial hypotheses, a pending JPEG and its approval are never submitted");
            empty.Final.SetResult("  ");
            var first = await Next();
            Check(handler.Bodies.Count == before, "Blank final resumes listening without a request");
            first.Final.SetResult("voice-one");
            var second = await Next();
            first.Progress.Report(new VoiceUpdate(VoicePhase.Speaking, "stale-partial"));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(pane.Interim.Text == "" && handler.Bodies.Count == before + 1 &&
                  pane.VoiceState.Text.Contains("监听中"), "Late partial cannot overwrite the next turn");
            second.Final.SetResult("voice-two");
            var third = await Next();
            Check(handler.Bodies.Count == before + 2 && handler.Bodies[before].Contains("voice-one") &&
                  handler.Bodies[before + 1].Contains("voice-two") && handler.Bodies[before + 1].Contains("voice-one") &&
                  handler.Bodies.Skip(before).All(body => !body.Contains("private-draft") &&
                      !body.Contains("partial-only") && !body.Contains("input_image") && !body.Contains("fresh")),
                "Two automatic turns send one request each with only successful text history");
            Press(pane.VoiceButton);
            third.Final.SetResult("late");
            await session.WaitAsync(limit);
            Check(third.Token.IsCancellationRequested && pane.Question.Text == "private-draft" &&
                  pane.SendButton.IsEnabled && !pane.VoiceActive && handler.Bodies.Count == before + 2,
                "Second mic click cancels rather than committing and keeps the draft");

            var abandoned = pane.ToggleVoiceAsync();
            var previous = await Next();
            host.Pages.SelectedIndex = 1;
            host.Pages.SelectedIndex = 0;
            previous.Final.SetResult("late-final");
            await abandoned.WaitAsync(limit);
            Check(previous.Token.IsCancellationRequested && handler.Bodies.Count == before + 2,
                "Leaving the page cancels and drops a late final");

            var failed = pane.ToggleVoiceAsync();
            (await Next()).Final.SetException(new AssistantException("fixture-failure"));
            await failed.WaitAsync(limit);
            Check(!pane.VoiceActive && pane.Status.Text.Contains("fixture-failure") &&
                  handler.Bodies.Count == before + 2, "Transcription failure closes without sending or restarting");

            var answering = pane.ToggleVoiceAsync();
            (await Next()).Final.SetResult("voice-cancel");
            await handler.VoicePending.Task.WaitAsync(limit);
            Press(pane.StopButton);
            handler.FinishVoice.TrySetResult();
            await answering.WaitAsync(limit);
            Check(!pane.VoiceActive && !sources.Reader.TryPeek(out _) &&
                  !pane.History.Items.Cast<TextExchange>().Any(t => t.Question == "voice-cancel"),
                "Stop during Responses prevents history insertion and microphone restart");

            Press(host.ReturnButton);
            Press(hud.Mic);
            var hudTurn = await Next();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(hud.MicroPill.Visibility == Visibility.Visible && hud.VoiceBar.IsVisible && hud.VoiceBadge.Text.Contains("不看屏") &&
                  hud.VoiceBadge.Text.Contains("监听中") && !hud.Editor.IsVisible,
                "HUD directly listens without opening the editor or inheriting permissions");
            // Top HUD NO-TRANSCRIPT parity: partial voice transcripts must NEVER surface in HUD Card/Reply,
            // and companion TranscriptFeedbackWindow stays strictly gated to ListeningOrb/WorkingOrb (PR #50).
            hudTurn.Progress.Report(new VoiceUpdate(VoicePhase.Speaking, "partial-hud-transcript"));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var feedbackModel = new TranscriptHudModel();
            feedbackModel.ShowListeningPartial("partial-hud-transcript");
            hud.ApplyTranscriptFeedbackForTesting(feedbackModel.Snapshot);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            bool feedbackInListeningOrb = hud.IsTranscriptFeedbackVisibleForTesting &&
                                          hud.Card.Visibility == Visibility.Collapsed &&
                                          !hud.Reply.Text.Contains("partial-hud-transcript");
            feedbackModel.Clear();
            hud.ApplyTranscriptFeedbackForTesting(feedbackModel.Snapshot);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(feedbackInListeningOrb && !hud.IsTranscriptFeedbackVisibleForTesting,
                "Voice partial transcripts never render on the top HUD Card and route strictly through click-through TranscriptFeedbackWindow");
            hudTurn.Final.SetResult("向下滚动。");
            var restarted = await Next();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(hud.Reply.Text.Contains("未执行") && !hud.Reply.Text.Contains("text response") &&
                  VoiceAccess.Direction("不要向下滚动") == null && VoiceAccess.Direction("向上滚动。") == ScrollDirection.Up &&
                  VoiceAccess.Direction("scroll down") == ScrollDirection.Down,
                "Without control consent model text cannot report scroll success");
            Press(hud.Mic);
            restarted.Final.SetResult("late-hud");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(restarted.Token.IsCancellationRequested && !hud.VoiceBar.IsVisible &&
                  hud.Draft.Text == "private-draft" && handler.Bodies.Count == before + 4,
                "HUD second click stops with no extra send");
            Press(hud.Mic);
            var minimized = await Next();
            hud.WindowState = WindowState.Minimized;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            minimized.Final.SetResult("late-minimized");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(minimized.Token.IsCancellationRequested && !pane.VoiceActive && handler.Bodies.Count == before + 4,
                "Minimizing the HUD stops record and drops the late final");
            int sent = handler.Bodies.Count;
            Press(pane.ResetButton);
            Check(pane.History.Items.Count == 0 && pane.Picture.Source == null && pane.Question.Text == "" &&
                  sent == handler.Bodies.Count && logins == sent, "Reset clears data without a request");
        }
        finally
        {
            handler.Continue.TrySetResult();
            handler.FinishVoice.TrySetResult();
            host.Close();
        }
    }

    private sealed record Source(IProgress<VoiceUpdate> Progress, CancellationToken Token)
    {
        public TaskCompletionSource<string> Final { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class LocalReplay : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public TaskCompletionSource Pending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource VoicePending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishVoice { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HoldNext { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string body = await request.Content!.ReadAsStringAsync(token);
            Bodies.Add(body);
            if (request.Headers.Authorization?.ToString() != $"Bearer offline-{Bodies.Count}" ||
                request.Headers.Contains("api-key"))
                throw new InvalidOperationException("The credential must be consulted for each new request");
            if (HoldNext || body.Contains("voice-cancel"))
            {
                HoldNext = false;
                VoicePending.SetResult();
                await FinishVoice.Task;
            }
            if (body.Contains("cancel-me"))
            {
                Pending.SetResult();
                await Continue.Task;
            }
            string delta = body.Contains("input_image")
                ? "move 18,18 2\nmove +12 +7\nclick right\nclick right\nsay \"这里\"\ndone"
                : "text response";
            string part = JsonSerializer.Serialize(new { type = "response.output_text.delta", delta });
            const string end = """{"type":"response.completed","response":{"status":"completed"}}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {part}\n\ndata: {end}\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
        Console.WriteLine(message);
    }
}
