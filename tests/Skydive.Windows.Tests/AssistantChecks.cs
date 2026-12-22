using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Skydive.Core;
using Skydive.Windows;

internal static class AssistantChecks
{
    public static async Task RunAsync(WindowFrame? sample, CancellationToken limit)
    {
        var handler = new LocalReplay();
        int logins = 0, recordings = 0;
        var account = new AzureConnection(_ => ValueTask.FromResult($"offline-{++logins}"));
        var late = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken recordingToken = default;
        async Task<string> Dictate(AzureConnection connection, IProgress<DictationUpdate> progress,
            CancellationToken finish, CancellationToken cancellation)
        {
            Check(connection == account, "Dictation shares the active Entra credential");
            recordingToken = cancellation;
            progress.Report(new DictationUpdate("临时文字"));
            if (++recordings == 1)
            {
                var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = finish.Register(() => stopped.TrySetResult());
                await stopped.Task.WaitAsync(cancellation);
                return "最终文字";
            }
            string result = await late.Task;
            progress.Report(new DictationUpdate(result));
            return result;
        }
        using var pane = new AssistantPane(new AzureResponses(handler), account, Dictate);
        var host = new Window { Content = pane, Width = 660, Height = 740, Title = "Skydive chat fixture" };
        host.Show();
        try
        {
            Check(logins == 0 && recordings == 0 && handler.Bodies.Count == 0, "Launch does not sign in or listen");
            pane.Question.Text = "text-only";
            await pane.SendAsync().WaitAsync(limit);
            Check(logins == 1 && recordings == 0 && pane.History.Items.Count == 1 &&
                  !handler.Bodies[0].Contains("input_image"), "First send needs no setup, microphone or screen");

            pane.Question.Text = "原稿";
            var dictation = pane.DictateAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(pane.Interim.Text == "临时文字" && pane.Question.Text == "原稿" && !pane.SendButton.IsEnabled,
                "Listening keeps tentative speech out of the draft");
            await pane.DictateAsync();
            await dictation.WaitAsync(limit);
            Check(pane.Question.Text == "原稿" + Environment.NewLine + "最终文字" && pane.Interim.Text.Length == 0 &&
                  pane.SendButton.IsEnabled && handler.Bodies.Count == 1, "Finish appends once without auto-sending");
            var abandoned = pane.DictateAsync();
            pane.LeavePage();
            pane.Question.Text = "new draft";
            late.SetResult("迟到文字");
            await abandoned.WaitAsync(limit);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(recordingToken.IsCancellationRequested && pane.Interim.Text.Length == 0 &&
                  pane.Question.Text == "new draft" && handler.Bodies.Count == 1,
                "Leaving cancels capture and discards late partial and final transcripts");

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
                      Canvas.GetLeft(pane.Marker) + pane.Marker.Width / 2 == 30,
                    "Approved JPEG sent once; Wire result marks only the preview");
                pane.Question.Text = "after-picture";
                await pane.SendAsync().WaitAsync(limit);
                Check(!handler.Bodies[4].Contains("input_image") && !handler.Bodies[4].Contains("\"point\"") &&
                      pane.Picture.Source == null && pane.History.Items.Count == 3,
                    "Follow-up contains neither the image nor its exchange");
            }
            int sent = handler.Bodies.Count;
            Press(pane.ResetButton);
            Check(pane.History.Items.Count == 0 && pane.Picture.Source == null && pane.Question.Text == "" &&
                  sent == handler.Bodies.Count && logins == sent, "Reset clears data without a request");
        }
        finally
        {
            handler.Continue.TrySetResult();
            host.Close();
        }
    }

    private sealed class LocalReplay : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public TaskCompletionSource Pending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string body = await request.Content!.ReadAsStringAsync(token);
            Bodies.Add(body);
            if (request.Headers.Authorization?.ToString() != $"Bearer offline-{Bodies.Count}" ||
                request.Headers.Contains("api-key"))
                throw new InvalidOperationException("The credential must be consulted for each new request");
            if (body.Contains("cancel-me"))
            {
                Pending.SetResult();
                await Continue.Task;
            }
            string delta = body.Contains("input_image")
                ? "move 18 18\nclick +12 +7 right\nsay \"这里\"\ndone"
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
