using Skydive.Core;

var frame = new ScreenshotMap(960, 720, -1920, -240, 1920, 1080);
var cases = new (string Name, ScreenshotMap Map, double X, double Y, DesktopPixel? Expected)[]
{
    ("negative origin", frame, 0, 0, new DesktopPixel(-1920, -240)),
    ("independent scales", frame, 480, 360, new DesktopPixel(-960, 300)),
    ("fractional offsets", frame, 0.75, 1, new DesktopPixel(-1919, -239)),
    ("inside bottom right", frame, 959.75, 719.75, new DesktopPixel(-1, 839)),
    ("downscale", new ScreenshotMap(1600, 900, 1200, 0, 800, 600), 1599, 899, new DesktopPixel(1999, 599)),
    ("left of frame", frame, -0.1, 0, null),
    ("above frame", frame, 0, -0.1, null),
    ("exclusive right", frame, 960, 0, null),
    ("exclusive bottom", frame, 0, 720, null),
    ("not a number", frame, double.NaN, 0, null),
    ("infinite ordinate", frame, 0, double.PositiveInfinity, null),
    ("empty image", frame with { ImageWidth = 0 }, 0, 0, null),
    ("invalid desktop", frame with { DesktopHeight = -1 }, 0, 0, null),
    ("desktop overflow", frame with { DesktopLeft = int.MaxValue }, 0, 0, null),
};

int failures = 0;
foreach (var (name, map, x, y, expected) in cases)
{
    DesktopPixel? actual = map.TryMap(x, y, out var pixel) ? pixel : null;
    if (actual == expected)
        continue;

    failures++;
    Console.Error.WriteLine($"{name}: expected {expected?.ToString() ?? "rejection"}, got {actual?.ToString() ?? "rejection"}");
}

int total = cases.Length;
void Check(bool passed, string name)
{
    total++;
    if (passed) return;
    failures++;
    Console.Error.WriteLine(name);
}

var window = new PixelRect(-1920, -240, 1920, 1080);
Check(frame.TryMapRegion(new(0, 0, 960, 720), out var full) && full == window, "exclusive edges of whole frame");
Check(frame.TryMapRegion(new(480, 1, 480, 2), out var crop) && crop == new PixelRect(-960, -239, 960, 4),
    "crop rounds outer edges outwards");
Check(!frame.TryMapRegion(new(959, 700, 2, 8), out _), "reject partially out-of-frame crop");
Check(!PixelRect.TryEnclose(double.NaN, 0, 10, 10, out _), "reject invalid UIA bounds");
Check(!PixelRect.TryEnclose(int.MinValue, 0, int.MaxValue, 50, out _), "reject oversized rectangle");

var left = new PixelRect(-1800, -200, 100, 40);
var right = new PixelRect(-200, 400, 100, 40);
NamedRegion[] options = [new("设置", left), new("设置", right), new("设置", right)];
Check(ControlLocator.Find("设置", window, options).Kind == MatchKind.Ambiguous, "never choose first duplicate");
Check(ControlLocator.Find("高亮右侧的设置", window, options) == new ControlMatch(MatchKind.Found, right),
    "right half on negative-origin display, duplicate geometry");
Check(ControlLocator.Find("上方的设置", window, options) == new ControlMatch(MatchKind.Found, left), "upper half");
Check(ControlLocator.Find("左侧的", window, options).Kind == MatchKind.InvalidQuery, "reject empty label");
Check(ControlLocator.Find("21", window, [new("10:21", left), new("121", right)]).Kind == MatchKind.NotFound,
    "short numbers require an exact label");
Check(ControlLocator.Find(" ２１ ", window, [new("21", left), new("21", new(-10, 20, 20, 20))])
    == new ControlMatch(MatchKind.Found, left), "normalize fullwidth input and exclude overhanging controls");

await AssistantTests.RunAsync(Check);
InputRehearsalTests.Run(Check);
await VoiceTests.RunAsync(Check);
await Skydive.Core.Tests.WireAndTerraTests.RunAsync(Check);
await Skydive.Core.Tests.AgentLoopAndStorageTests.RunAsync(Check);
await Skydive.Core.Tests.FullDuplexVoiceTests.RunAsync(Check);
await Skydive.Core.Tests.MacOsParityV19Tests.RunAsync(Check);
await Skydive.Core.Tests.MacOsParityV113Tests.RunAsync(Check);
await Skydive.Core.Tests.MacOsParityV114Wave1Tests.RunAsync(Check);
await Skydive.Core.Tests.MacOsParityV114Wave2Tests.RunAsync(Check);
await Skydive.Core.Tests.MemoryClosedLoopTests.RunAsync(Check);
await Skydive.Core.Tests.MacOsParityV115Wave1Tests.RunAsync(Check);
await Skydive.Core.Tests.SteppedSmartTurnAndPartialShadowTests.RunAsync(Check);
await Skydive.Core.Tests.TerraKvCacheWarmupTests.RunAsync(Check);
await Skydive.Core.Tests.TTFT3StreamingAndHudTests.RunAsync(Check);
await Skydive.Core.Tests.TTFT4SpeculativePartialAsrTests.RunAsync(Check);
await Skydive.Core.Tests.V115RoundtableHardeningTests.RunAsync(Check);
await Skydive.Core.Tests.TPMHardeningAndRateLimitTests.RunAsync(Check);
Skydive.Core.Tests.BlossomAndVoiceCueTests.Run(Check);
await Skydive.Core.Tests.CanvasContinuationAndVoiceWatchdogTests.RunAsync(Check);
await Skydive.Core.Tests.QAAudioFixtureBridgeTests.RunAsync(Check);
await Skydive.Core.Tests.V120SearchTransitionAndShadowTests.RunAsync(Check);
await Skydive.Core.Tests.V121ColorsVoiceAndShadowTests.RunAsync(Check);
await Skydive.Core.Tests.V121VirtualCursorDecouplingTests.RunAsync(Check);
await Skydive.Core.Tests.V122TelemetryLineageTests.RunAsync(Check);
await Skydive.Core.Tests.V123OverlayInkCaptureTests.RunAsync(Check);
await Skydive.Core.Tests.V124SpeculativeConvergenceTests.RunAsync(Check);
await Skydive.Core.Tests.V126SmartTurnCalibrationTests.RunAsync(Check);
await Skydive.Core.Tests.V127AsrDeadlineAndIsolationTests.RunAsync(Check);
await Skydive.Core.Tests.V128PointerHintTests.RunAsync(Check);
await Skydive.Core.Tests.V129VoiceSteeringAndCommitBarrierTests.RunAsync(Check);
await Skydive.Core.Tests.V130TrackBAlignmentTests.RunAsync(Check);
await Skydive.Core.Tests.V131TentativeAsrCommitTests.RunAsync(Check);
await Skydive.Core.Tests.V132InkClusterPlatterClearTests.RunAsync(Check);
await Skydive.Core.Tests.V161SpeakerEmbeddingAndProfileTests.RunAsync(Check);
await Skydive.Core.Tests.V162VoiceAdmissionAndDualRailTests.RunAsync(Check);
await Skydive.Core.Tests.V163VoiceHoldDecouplingTests.RunAsync(Check);
await Skydive.Core.Tests.V164FocusDispositionAndOverlayTests.RunAsync(Check);
await Skydive.Core.Tests.V165ReplyActionOrderTests.RunAsync(Check);
Skydive.Core.Tests.V166InputIsolationAndOverlayScopeTests.Run(Check);
await Skydive.Core.Tests.V167VoiceReliabilityTests.RunAsync(Check);
await Skydive.Core.Tests.V168EnvConfigIsolationTests.RunAsync(Check);
await Skydive.Core.Tests.V169ResponseTerminalTests.RunAsync(Check);
await Skydive.Core.Tests.V170PromptCacheAndDecisionTests.RunAsync(Check);
await Skydive.Core.Tests.V171LocalGemmaDecisionTests.RunAsync(Check);
await Skydive.Core.Tests.V172SpeculativeSemanticRescueTests.RunAsync(Check);
Skydive.Core.Tests.V174CommandReceiptAndEffectLedgerTests.Run(Check);
await Skydive.Core.Tests.V175AsrDormancyKeepaliveWakeTests.RunAsync(Check);
await Skydive.Core.Tests.V176SemanticGemmaRouterAndSlidingCamppTests.RunAsync(Check);
await Skydive.Core.Tests.V177SingleTrackCorePrimitivesTests.RunAsync(Check);
await Skydive.Core.Tests.V178Wave2BProductionSafetyAndCoordinatorTests.RunAsync(Check);
await Skydive.Core.Tests.V179SingleTrackProductionCutoverTests.RunAsync(Check);
await Skydive.Core.Tests.V180PermissionsOnboardingAndRouterWiringTests.RunAsync(Check);
Skydive.Core.Tests.V181KaldiFbankAndOnnxSpeakerTests.Run(Check);
await Skydive.Core.Tests.V182PartialClauseTimelineAndWakePrewarmTests.RunAsync(Check);
await Skydive.Core.Tests.V183ScreenFaceAnchorTrackingTests.RunAsync(Check);
await Skydive.Core.Tests.V185AsrHandshakeTelemetryAndLifecycleTests.RunAsync(Check);
await Skydive.Core.Tests.V186ThreeClassRouterNoVoiceBrakingAndPostEnterSettleTests.RunAsync(Check);
await Skydive.Core.Tests.ArchitectureContractTests.RunAsync(Check);

// Eval suite dry-run & storage isolation verification
{
    string prodRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CopilotSkydive", "telemetry");
    bool refusedProd = false;
    try { EvalRunner.AssertIsolatedStorage(prodRoot); }
    catch (InvalidOperationException) { refusedProd = true; }
    Check(refusedProd, "EvalRunner refuses production CopilotSkydive storage directory");

    string? evalJson = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "evals", "windows_core_cases.json"));
    if (!File.Exists(evalJson))
        evalJson = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "evals", "windows_core_cases.json"));
    Check(File.Exists(evalJson), $"Windows eval suite JSON exists ({evalJson})");
    if (File.Exists(evalJson))
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"skydive-eval-test-{Guid.NewGuid():N}");
        try
        {
            var suite = EvalRunner.LoadSuite(evalJson);
            var evalReport = await EvalRunner.RunDryRunAsync(suite, SkydiveWireProtocol.Default, tempRoot);
            Check(evalReport.IsolatedStorageVerified && evalReport.TotalCases == 6,
                $"Eval dry-run executed all 6 core scenarios (ran {evalReport.TotalCases})");
            foreach (var r in evalReport.Results)
                Check(r.Passed, $"Eval case [{r.Id}] ({r.Name}): {(r.Passed ? "PASS" : string.Join("; ", r.Failures))}");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}

Console.WriteLine($"{total - failures}/{total} passed");
return failures == 0 ? 0 : 1;
