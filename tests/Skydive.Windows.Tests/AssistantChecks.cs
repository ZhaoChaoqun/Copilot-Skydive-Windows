using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Skydive.Core;
using Skydive.Windows;

internal static class AssistantChecks
{
    public static async Task RunAsync(WindowFrame? sample, CancellationToken limit)
    {
        var handler = new LocalReplay();
        using var pane = new AssistantPane(new AzureResponses(handler));
        var host = new Window { Content = pane, Width = 660, Height = 740, Title = "Skydive chat fixture" };
        host.Show();
        try
        {
            pane.Question.Text = "text-only";
            await pane.SendAsync();
            Check(handler.Bodies.Count == 0, "No request before configuration");
            pane.Endpoint.Text = "https://fixture.openai.azure.com";
            pane.Deployment.Text = "synthetic-deployment";
            pane.ApiKey.Password = "test-only";
            Press(pane.ApplyButton);
            Check(handler.Bodies.Count == 0 && pane.ApiKey.Password.Length == 0, "Configuration is not a network call");
            await pane.SendAsync().WaitAsync(limit);
            Check(pane.History.Items.Count == 1 && !handler.Bodies[0].Contains("input_image"),
                "Plain chat does not capture or attach a window");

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
            Press(pane.DisconnectButton);
            pane.Question.Text = "cannot-send";
            int sent = handler.Bodies.Count;
            await pane.SendAsync();
            Check(pane.History.Items.Count == 0 && pane.Picture.Source == null && sent == handler.Bodies.Count,
                "Disconnect clears conversation and requires new credentials");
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
