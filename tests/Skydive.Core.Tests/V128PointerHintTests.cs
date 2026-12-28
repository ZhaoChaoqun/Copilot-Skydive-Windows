using Skydive.Core;

namespace Skydive.Core.Tests;

internal static class V128PointerHintTests
{
    private static readonly CapturedFrame Screen = new(
        1, DateTimeOffset.UtcNow, [0xAA, 0xBB, 0xCC, 0xDD], 1000, 500,
        new PixelRect(0, 0, 2000, 1000), 1, 10, "StubApp", "StubWin",
        LumaThumbnail: Enumerable.Repeat((byte)120, 32 * 20).ToArray());

    public static async Task RunAsync(Action<bool, string> check)
    {
        TestProjection(check);
        foreach (string suffix in new[] { "", "\nsleep 50", "\nsee_screen" })
        {
            var model = new ScriptedModel($"move 300 200\nclick{suffix}", "sleep 50", "done");
            using var session = CreateSession(model, new StubDesktop());
            var report = await session.SubmitTurnAsync("Click then observe", false);
            check(report.Completed && model.Requests.Count == 3 &&
                  model.Requests[1].Images is [{ Jpeg: var jpeg }] && ReferenceEquals(jpeg, Screen.Jpeg) &&
                  model.Requests[1].UserText.Contains("Last pointer: click at (300,200) in picture px", StringComparison.Ordinal),
                $"Click keeps the original 2x JPEG and landed coordinate hint ({suffix.Trim()})");
            check(model.Requests[2].Images.Count == 0 &&
                  model.Requests[2].UserText.Contains("[Screen unchanged after sleep]", StringComparison.Ordinal) &&
                  !model.Requests[2].UserText.Contains("Last pointer:", StringComparison.Ordinal),
                $"Unchanged sleep after a click omits both the JPEG and the stale pointer hint ({suffix.Trim()})");
        }

        foreach (string command in new[] { "hold left", "hold shift", "move 300 200\nclick" })
        {
            var model = new ScriptedModel(command, "done");
            using var session = CreateSession(model, new StubDesktop { RejectClick = true, CursorSession = new() });
            await session.SubmitTurnAsync("Check landing", false);
            string text = model.Requests[1].UserText;
            check(command == "hold left"
                    ? text.Contains("Last pointer: hold at (300,200) in picture px", StringComparison.Ordinal)
                    : !text.Contains("Last pointer:", StringComparison.Ordinal),
                $"Only an actual mouse landing emits a pointer hint ({command.Replace('\n', ' ')})");
        }
    }

    private static void TestProjection(Action<bool, string> check)
    {
        static string? Hint(DesktopPixel point, CapturedFrame frame) =>
            SessionCaptureCoordinator.FormatLastPointerHint("click", point, (123, 45), frame);

        check(Hint(new(1999, 999), Screen) == "click at (999,499) in picture px" &&
              Hint(new(500, 250), Screen) == "click at (250,125) in picture px",
            "Physical pixels scale into the picture and clamp rounded edge pixels");
        check(Hint(new(2400, 300), Screen) is null &&
              Hint(new(-1, 100), Screen with { DesktopBounds = new(-2000, 0, 2000, 1000) }) == "click at (999,50) in picture px",
            "A landing on another display never falls back to stale picture coordinates");
        var zoom = Screen with
        {
            ImageWidth = 400, ImageHeight = 200, IsZoomed = true,
            ZoomRegionInFullImage = new PixelRect(500, 200, 400, 200),
            FullImageWidth = 1000, FullImageHeight = 500
        };
        check(Hint(new(1200, 600), zoom) == "click at (100,100) in picture px" &&
              Hint(new(200, 200), zoom) is null && Hint(new(1200, 600), zoom with { ZoomRegionInFullImage = null }) is null,
            "Zoom maps the landed pixel into the ROI and rejects missing or out-of-region geometry");
    }

    private static AgentSession CreateSession(ScriptedModel model, StubDesktop desktop) =>
        new(model, SkydiveWireProtocol.Default, desktop, new StubOverlay(), NullTelemetrySink.Instance,
            new StubArchive(), new StubMemory(), new AgentSessionOptions { MaxStepsPerTurn = 4, EnableInterCommandPacing = false });

    private sealed class StubDesktop : IDesktopEnvironment
    {
        public bool RejectClick { get; init; }
        public VirtualCursorSessionController? CursorSession { get; init; }
        public bool TryGetLiveCursorPixel(out DesktopPixel pixel) { pixel = new(100, 100); return true; }
        public string ActiveAppName => Screen.ActiveApp;
        public string ActiveWindowTitle => Screen.ActiveWindowTitle;
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(Screen);
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(
            CapturedFrame baseline, int maxWaitMs, CancellationToken ct) => Task.FromResult((Screen, true, true));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForEarlyExitAsync(
            CapturedFrame baseline, int waitMs, CancellationToken ct) => Task.FromResult((Screen, false, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame,
            DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct) =>
            Task.FromResult(command.Action is ClickAction && RejectClick
                ? ToolExecutionResult.Failure("target.blocked", "blocked")
                : ToolExecutionResult.Success("{}", landedPixel: new DesktopPixel(600, 400), landedImagePoint: (123, 45), visualChange: true));
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class ScriptedModel(params string[] responses) : IAgentModelClient
    {
        public List<ModelTurnRequest> Requests { get; } = [];
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            string body = responses[Requests.Count];
            Requests.Add(request);
            onTextDelta(body);
            return Task.FromResult(new ModelTurnOutcome(body, $"resp-{Requests.Count}", "completed", true));
        }
        public void ResetConversation() { }
    }

    private sealed class StubOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class StubArchive : IScreenArchive
    {
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => 1;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class StubMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => "ok";
    }
}
