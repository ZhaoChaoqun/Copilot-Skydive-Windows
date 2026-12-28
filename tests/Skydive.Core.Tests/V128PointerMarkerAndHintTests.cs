using System.Text;
using System.Text.Json;

namespace Skydive.Core.Tests;

/// <summary>
/// Focused verification suite for v1.28.0 (macOS PR #122):
/// - SKYDIVE_POINTER_MARKER defaults to false (opt-in via "1"/"true")
/// - Sleep screenshot deduplication stays intact when opt-in crosshair re-encodes outbound JPEG
/// - Pointer marker command filtering (move/click/mouse-hold only; keyboard hold excluded)
/// - Out-of-display cached pointer points rejected (never edge-clamped onto wrong display)
/// - Last pointer continuation hint maps & clamps rounded picture coordinates to 0..(W-1), 0..(H-1)
/// </summary>
internal static class V128PointerMarkerAndHintTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestEnvDefaultsAndOptIn(check);
        TestPointerCommandFilteringAndCoordinateClamping(check);
        TestCrosshairOutOfDisplayGuard(check);
        await TestSleepDedupPreservedWithOptInCrosshairAndLastPointerHintAsync(check);
        await TestKeyboardHoldDoesNotEmitPointerHintOrCrosshairAsync(check);
    }

    private static void TestEnvDefaultsAndOptIn(Action<bool, string> check)
    {
        check(!SkydiveEnvConfig.ResolvePointerMarkerEnabled(_ => null),
            "v1.28 PR#122: SKYDIVE_POINTER_MARKER defaults to false when unset");
        check(!SkydiveEnvConfig.ResolvePointerMarkerEnabled(_ => ""),
            "v1.28 PR#122: SKYDIVE_POINTER_MARKER defaults to false when blank");
        check(SkydiveEnvConfig.ResolvePointerMarkerEnabled(k => k == SkydiveEnvConfig.PointerMarkerEnvVar ? "1" : null),
            "v1.28 PR#122: SKYDIVE_POINTER_MARKER=1 opts in");
        check(SkydiveEnvConfig.ResolvePointerMarkerEnabled(k => k == SkydiveEnvConfig.PointerMarkerEnvVar ? "true" : null),
            "v1.28 PR#122: SKYDIVE_POINTER_MARKER=true opts in");
        check(!SkydiveEnvConfig.ResolvePointerMarkerEnabled(k => k == SkydiveEnvConfig.PointerMarkerEnvVar ? "0" : null),
            "v1.28 PR#122: SKYDIVE_POINTER_MARKER=0 stays disabled");
    }

    private static void TestPointerCommandFilteringAndCoordinateClamping(Action<bool, string> check)
    {
        check(SessionCaptureCoordinator.IsPointerMarkerCommand(new MoveAction(10, 20, false, false, false)),
            "v1.28 PR#122: MoveAction qualifies as pointer marker command");
        check(SessionCaptureCoordinator.IsPointerMarkerCommand(new ClickAction("left")),
            "v1.28 PR#122: ClickAction qualifies as pointer marker command");
        check(SessionCaptureCoordinator.IsPointerMarkerCommand(new HoldAction("left", 10, 20)),
            "v1.28 PR#122: mouse HoldAction('left') qualifies as pointer marker command");
        check(SessionCaptureCoordinator.IsPointerMarkerCommand(new HoldAction("right")),
            "v1.28 PR#122: mouse HoldAction('right') qualifies as pointer marker command");
        check(!SessionCaptureCoordinator.IsPointerMarkerCommand(new HoldAction("shift")),
            "v1.28 PR#122: keyboard HoldAction('shift') does NOT qualify as pointer marker command");
        check(!SessionCaptureCoordinator.IsPointerMarkerCommand(new HoldAction("ctrl")),
            "v1.28 PR#122: keyboard HoldAction('ctrl') does NOT qualify as pointer marker command");
        check(!SessionCaptureCoordinator.IsPointerMarkerCommand(new TextAction("hello")),
            "v1.28 PR#122: TextAction does NOT qualify as pointer marker command");

        var frame = new CapturedFrame(
            FrameId: 1,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            Jpeg: [0xFF, 0xD8, 0xFF, 0xD9],
            ImageWidth: 1000,
            ImageHeight: 500,
            DesktopBounds: new PixelRect(0, 0, 2000, 1000),
            MonitorHandle: 1,
            WindowHandle: 10,
            ActiveApp: "TestApp",
            ActiveWindowTitle: "Win");

        // Exact right/bottom edge desktop pixel (1999, 999) projects to raw (999.5, 499.5) -> rounds to (1000, 500) -> MUST clamp to (999, 499)!
        string? edgeHint = SessionCaptureCoordinator.FormatLastPointerHint(
            "click",
            new DesktopPixel(1999, 999),
            null,
            frame);
        check(edgeHint == "click at (999,499) in picture px",
            $"v1.28 PR#122: right/bottom edge pixel clamps rounded coordinates to (999,499) (got '{edgeHint}')");

        // Mid-frame mapping
        string? midHint = SessionCaptureCoordinator.FormatLastPointerHint(
            "move",
            new DesktopPixel(500, 250),
            null,
            frame);
        check(midHint == "move at (250,125) in picture px",
            $"v1.28 PR#122: mid-frame screen pixel maps accurately to picture px (got '{midHint}')");

        // Out-of-display coordinate (e.g. secondary monitor at X=2400) MUST return null (no edge clamping!)
        string? outOfDisplayHint = SessionCaptureCoordinator.FormatLastPointerHint(
            "click",
            new DesktopPixel(2400, 300),
            null,
            frame);
        check(outOfDisplayHint is null,
            $"v1.28 PR#122: out-of-display cached pointer point returns null hint (got '{outOfDisplayHint}')");
    }

    private static void TestCrosshairOutOfDisplayGuard(Action<bool, string> check)
    {
        bool annotatorCalled = false;
        double annotatedX = -1;
        double annotatedY = -1;
        var coordinator = new SessionCaptureCoordinator(
            new StubDesktop(),
            new StubOverlay(),
            new SessionTelemetryNull(),
            new AgentSessionOptions(),
            crosshairAnnotator: (jpeg, w, h, x, y) =>
            {
                annotatorCalled = true;
                annotatedX = x;
                annotatedY = y;
                return [0xCA, 0xFE, .. jpeg];
            },
            clock: () => DateTimeOffset.UtcNow);

        var frame = new CapturedFrame(
            FrameId: 2,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            Jpeg: [0x01, 0x02, 0x03],
            ImageWidth: 1000,
            ImageHeight: 500,
            DesktopBounds: new PixelRect(0, 0, 2000, 1000),
            MonitorHandle: 1,
            WindowHandle: 10,
            ActiveApp: "TestApp",
            ActiveWindowTitle: "Win");

        // Out-of-display screen point MUST NOT invoke crosshair annotator even when opt-in is enabled.
        var (outJpeg, outHasCrosshair) = coordinator.AnnotateCrosshairIfNeeded(
            frame,
            clickPoint: (500, 250),
            pointerMarkerEnabled: true,
            pointerScreenPoint: new DesktopPixel(2500, 250));
        check(!annotatorCalled && !outHasCrosshair && ReferenceEquals(outJpeg, frame.Jpeg),
            "v1.28 PR#122: AnnotateCrosshairIfNeeded refuses out-of-display pointerScreenPoint instead of clamping to edge");

        // In-display edge screen point (1999, 999) clamps cleanly to (999, 499) when opt-in enabled.
        var (inJpeg, inHasCrosshair) = coordinator.AnnotateCrosshairIfNeeded(
            frame,
            clickPoint: null,
            pointerMarkerEnabled: true,
            pointerScreenPoint: new DesktopPixel(1999, 999));
        check(annotatorCalled && inHasCrosshair && !ReferenceEquals(inJpeg, frame.Jpeg) &&
              annotatedX == 999 && annotatedY == 499,
            $"v1.28 PR#122: AnnotateCrosshairIfNeeded clamps in-display edge pixel to (999,499) (got {annotatedX},{annotatedY})");
    }

    private static async Task TestSleepDedupPreservedWithOptInCrosshairAndLastPointerHintAsync(Action<bool, string> check)
    {
        byte[] rawJpeg = [0xAA, 0xBB, 0xCC, 0xDD];
        byte[] luma = Enumerable.Repeat((byte)120, 32 * 20).ToArray();
        int annotatorCalls = 0;

        var desktop = new StubDesktop
        {
            FixedJpeg = rawJpeg,
            FixedLuma = luma,
            ClickLandedPixel = new DesktopPixel(600, 400),
            ClickLandedImagePoint = (300, 200)
        };
        var model = new ScriptedModelClient(
            // Step 1: click at (300, 200) -> settled screenshot gets annotated with opt-in crosshair
            "move 300 200\nclick",
            // Step 2: pure sleep -> identical unannotated luma MUST still be deduplicated despite step 1 crosshair re-encoding!
            "sleep 50",
            // Step 3: done
            "say \"done\"\ndone");

        string tempDir = Path.Combine(Path.GetTempPath(), $"skydive-v128-dedup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var telemetry = new TelemetryLogger(tempDir);
            var archive = new ScreenHistoryArchive(Path.Combine(tempDir, "arch"));
            var memory = new VFSMemoryStore(Path.Combine(tempDir, "mem"));
            using var session = new AgentSession(
                model,
                SkydiveWireProtocol.Default,
                desktop,
                new StubOverlay(),
                telemetry,
                archive,
                memory,
                new AgentSessionOptions
                {
                    MaxStepsPerTurn = 6,
                    PointerMarkerEnabled = true // Opt-in SKYDIVE_POINTER_MARKER=1!
                },
                crosshairAnnotator: (jpeg, _, _, _, _) =>
                {
                    annotatorCalls++;
                    return [0xEE, 0xFF, .. jpeg];
                });

            var report = await session.SubmitTurnAsync("click then sleep", fromVoice: false);
            check(report.Completed && model.Requests.Count == 3,
                $"v1.28 PR#122: opt-in crosshair + sleep dedup turn completed in 3 steps (got {model.Requests.Count})");
            check(annotatorCalls == 1,
                $"v1.28 PR#122: opt-in crosshair annotator invoked once on click step (got {annotatorCalls})");

            // Step 2 request (continuation after click): carries annotated JPEG AND Last pointer hint!
            var req2 = model.Requests[1];
            check(req2.Images.Count == 1 && req2.Images[0].Jpeg.Length == rawJpeg.Length + 2 && req2.Images[0].Jpeg[0] == 0xEE,
                "v1.28 PR#122: opt-in crosshair produces re-encoded outbound JPEG on click continuation");
            check(req2.UserText.Contains("Last pointer: click at (300,200) in picture px", StringComparison.Ordinal),
                $"v1.28 PR#122: click continuation emits 'Last pointer: click at (300,200) in picture px' (got: {req2.UserText})");

            // Step 3 request (continuation after identical pure sleep): MUST deduplicate screenshot even though step 2 JPEG was re-encoded!
            var req3 = model.Requests[2];
            check(req3.Images.Count == 0 && req3.UserText.Contains("[Screen unchanged after sleep]", StringComparison.Ordinal),
                $"v1.28 PR#122: sleep screenshot dedup preserved when prior step used opt-in crosshair re-encoding (images={req3.Images.Count})");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestKeyboardHoldDoesNotEmitPointerHintOrCrosshairAsync(Action<bool, string> check)
    {
        byte[] rawJpeg = [0x11, 0x22, 0x33, 0x44];
        byte[] luma = Enumerable.Repeat((byte)90, 32 * 20).ToArray();
        int annotatorCalls = 0;

        var desktop = new StubDesktop
        {
            FixedJpeg = rawJpeg,
            FixedLuma = luma,
            ClickLandedPixel = new DesktopPixel(400, 300),
            ClickLandedImagePoint = (200, 150)
        };
        var model = new ScriptedModelClient(
            "hold shift",
            "say \"ok\"\ndone");

        string tempDir = Path.Combine(Path.GetTempPath(), $"skydive-v128-kbhold-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var telemetry = new TelemetryLogger(tempDir);
            var archive = new ScreenHistoryArchive(Path.Combine(tempDir, "arch"));
            var memory = new VFSMemoryStore(Path.Combine(tempDir, "mem"));
            using var session = new AgentSession(
                model,
                SkydiveWireProtocol.Default,
                desktop,
                new StubOverlay(),
                telemetry,
                archive,
                memory,
                new AgentSessionOptions
                {
                    MaxStepsPerTurn = 4,
                    PointerMarkerEnabled = true
                },
                crosshairAnnotator: (jpeg, _, _, _, _) =>
                {
                    annotatorCalls++;
                    return [0xEE, 0xFF, .. jpeg];
                });

            var report = await session.SubmitTurnAsync("hold shift", fromVoice: false);
            check(report.Completed && model.Requests.Count == 2,
                $"v1.28 PR#122: keyboard hold turn completed cleanly (requests={model.Requests.Count})");
            check(annotatorCalls == 0,
                $"v1.28 PR#122: keyboard hold ('hold shift') does NOT trigger crosshair annotator (calls={annotatorCalls})");
            check(!model.Requests[1].UserText.Contains("Last pointer:", StringComparison.Ordinal),
                "v1.28 PR#122: keyboard hold ('hold shift') does NOT emit Last pointer hint");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class SessionTelemetryNull : ITelemetrySink
    {
        public string? TelemetryDirectory => null;
        public void RecordEvent(string eventType, int turn, IReadOnlyDictionary<string, object?>? fields = null) { }
        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class StubOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct)
            => Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => "none";
    }

    private sealed class StubDesktop : IDesktopEnvironment
    {
        private long _frameId;
        public byte[] FixedJpeg { get; set; } = [0xFF, 0xD8, 0xFF, 0xD9];
        public byte[]? FixedLuma { get; set; }
        public DesktopPixel ClickLandedPixel { get; set; } = new(600, 400);
        public (double X, double Y) ClickLandedImagePoint { get; set; } = (300, 200);
        public string ActiveAppName => "StubApp";
        public string ActiveWindowTitle => "StubWin";
        public IReadOnlyList<string> HeldInputs { get; } = [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);

        private CapturedFrame MakeFrame() => new(
            FrameId: Interlocked.Increment(ref _frameId),
            CapturedAtUtc: DateTimeOffset.UtcNow,
            Jpeg: FixedJpeg,
            ImageWidth: 1000,
            ImageHeight: 500,
            DesktopBounds: new PixelRect(0, 0, 2000, 1000),
            MonitorHandle: 1,
            WindowHandle: 10,
            ActiveApp: ActiveAppName,
            ActiveWindowTitle: ActiveWindowTitle,
            LumaThumbnail: FixedLuma);

        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct)
            => Task.FromResult(MakeFrame());

        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(
            CapturedFrame baseline, int maxWaitMs, CancellationToken ct)
            => Task.FromResult((MakeFrame(), true, true));

        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForEarlyExitAsync(
            CapturedFrame baseline, int waitMs, CancellationToken ct)
            => Task.FromResult((MakeFrame(), false, true));

        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(
            WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            return command.Action switch
            {
                ClickAction or MoveAction => Task.FromResult(ToolExecutionResult.Success(
                    "{\"ok\":true}",
                    landedPixel: ClickLandedPixel,
                    landedImagePoint: ClickLandedImagePoint,
                    visualChange: true)),
                HoldAction h => Task.FromResult(ToolExecutionResult.Success(
                    "{\"ok\":true}",
                    landedPixel: SessionCaptureCoordinator.IsPointerMarkerCommand(h) ? ClickLandedPixel : null,
                    landedImagePoint: SessionCaptureCoordinator.IsPointerMarkerCommand(h) ? ClickLandedImagePoint : null,
                    visualChange: true)),
                _ => Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", visualChange: true))
            };
        }

        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class ScriptedModelClient : IAgentModelClient
    {
        private readonly Queue<string> _responses;
        public List<ModelTurnRequest> Requests { get; } = [];
        public string? PreviousResponseId { get; private set; }

        public ScriptedModelClient(params string[] responses) => _responses = new Queue<string>(responses);

        public Task<ModelTurnOutcome> StreamTurnAsync(
            ModelTurnRequest request,
            Action<string> onTextDelta,
            CancellationToken ct)
        {
            Requests.Add(request);
            string body = _responses.Count > 0 ? _responses.Dequeue() : "done";
            onTextDelta(body);
            string respId = $"resp-{Requests.Count}";
            PreviousResponseId = respId;
            return Task.FromResult(new ModelTurnOutcome(body, respId, "completed", CompletedCleanly: true));
        }

        public void ResetConversation() => PreviousResponseId = null;
    }
}
