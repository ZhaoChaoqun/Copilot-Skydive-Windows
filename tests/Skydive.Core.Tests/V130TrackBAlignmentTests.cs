using System.Net;
using System.Text;

namespace Skydive.Core.Tests;

/// <summary>
/// Verification suite for v1.30.0 Track B alignment (macOS PRs #126, #127, #128, #130, #131) + Entra 401/403 token cache auto-clear.
/// </summary>
internal static class V130TrackBAlignmentTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestContinuationTurnCapEnvConfig(check);
        TestUnescapeDisplayTextAndMultilineSizing(check);
        TestInkTextPillGeometryProportionalScaling(check);
        await TestContinuationAndRecheckClearStaleExecutingStateAsync(check);
        await TestEntraAuthRejectedAutoClearOn401And403Async(check);
    }

    private static void TestContinuationTurnCapEnvConfig(Action<bool, string> check)
    {
        check(SkydiveEnvConfig.DefaultMaxContinuationTurns == 150 &&
              new AgentSessionOptions().MaxStepsPerTurn == 150 &&
              SkydiveEnvConfig.ParseMaxContinuationTurns(null) == 150 &&
              SkydiveEnvConfig.ParseMaxContinuationTurns("") == 150 &&
              SkydiveEnvConfig.ParseMaxContinuationTurns("   ") == 150 &&
              SkydiveEnvConfig.ParseMaxContinuationTurns("0") == 0 &&
              SkydiveEnvConfig.ParseMaxContinuationTurns("240") == 240 &&
              SkydiveEnvConfig.ParseMaxContinuationTurns("-10") == 150 &&
              SkydiveEnvConfig.ParseMaxContinuationTurns("abc") == 150 &&
              SkydiveEnvConfig.ResolveMaxContinuationTurns(_ => "95") == 95 &&
              SkydiveEnvConfig.ResolveMaxContinuationTurns(_ => null) == 150,
            "v1.30 PR#126: SKYDIVE_MAX_CONTINUATION_TURNS defaults to 150, supports 0 (unlimited), and rejects negative/invalid values");
    }

    private static void TestUnescapeDisplayTextAndMultilineSizing(Action<bool, string> check)
    {
        // 1. Parse ink text1, bare text1, and label with \n and \\ escapes while preserving Windows paths & other escapes
        WireCommand inkCmd = SkydiveWireProtocol.ParseLine("""ink text1 white 12 585,485:第一行。\n第二行。""", 0);
        WireCommand bareText1Cmd = SkydiveWireProtocol.ParseLine("""text1 white 12 585,485:Alpha\nBeta""", 1);
        WireCommand labelCmd = SkydiveWireProtocol.ParseLine("""label 315,220 black : Line 1\nLine 2""", 2);
        WireCommand escapedCmd = SkydiveWireProtocol.ParseLine("""ink text1 white 12 100,100:Literal \\n and \\\n and C:\foo\bar and C:\Users\tab\t1\""", 3);
        WireCommand pathLabelCmd = SkydiveWireProtocol.ParseLine("""label 315,220 black : Path C:\foo\bar keeps \\n""", 4);

        bool parsedExact =
            inkCmd.Action is LabelAction { IsInkText: true, Text: "第一行。\n第二行。" } &&
            bareText1Cmd.Action is LabelAction { IsInkText: true, Text: "Alpha\nBeta" } &&
            labelCmd.Action is LabelAction { IsInkText: false, Text: "Line 1\nLine 2" } &&
            escapedCmd.Action is LabelAction { IsInkText: true, Text: "Literal \\n and \\\n and C:\\foo\\bar and C:\\Users\\tab\\t1\\" } &&
            pathLabelCmd.Action is LabelAction { IsInkText: false, Text: "Path C:\\foo\\bar keeps \\n" };

        // 2. Pure newline-only payloads rejected as empty
        bool rejectedEmptyLabel = false;
        try { _ = SkydiveWireProtocol.ParseLine("""label 315,220 black : \n""", 5); }
        catch (AssistantException) { rejectedEmptyLabel = true; }

        bool rejectedEmptyInk = false;
        try { _ = SkydiveWireProtocol.ParseLine("""ink text1 white 12 100,100:\n""", 6); }
        catch (AssistantException) { rejectedEmptyInk = true; }

        // 3. Streaming partial preview holds back dangling trailing `\` across SSE chunk boundaries (prefix-monotonic!)
        var chunk1 = SkydiveWireProtocol.ParsePartialInkText1("""ink text1 white 12 585,485:第一行。\""", (1280, 720));
        var chunk2 = SkydiveWireProtocol.ParsePartialInkText1("""ink text1 white 12 585,485:第一行。\n第二行。""", (1280, 720));
        var evenBs1 = SkydiveWireProtocol.ParsePartialInkText1("""ink text1 white 12 585,485:A\\""", (1280, 720));
        var evenBs2 = SkydiveWireProtocol.ParsePartialInkText1("""ink text1 white 12 585,485:A\\n""", (1280, 720));
        var oddBs1 = SkydiveWireProtocol.ParsePartialInkText1("""ink text1 white 12 585,485:A\\\""", (1280, 720));
        var oddBs2 = SkydiveWireProtocol.ParsePartialInkText1("""ink text1 white 12 585,485:A\\\n""", (1280, 720));

        bool streamingMonotonic =
            chunk1?.Text == "第一行。" &&
            chunk2?.Text == "第一行。\n第二行。" &&
            evenBs1?.Text == "A\\" &&
            evenBs2?.Text == "A\\n" &&
            oddBs1?.Text == "A\\" &&
            oddBs2?.Text == "A\\\n";

        check(parsedExact && rejectedEmptyLabel && rejectedEmptyInk && streamingMonotonic,
            "v1.30 PR#127: ink text1/label unescape \\n & \\\\ preserving Windows paths, reject empty \\n-only payloads, and hold back dangling \\ while streaming");

        // 3b. Drive & UNC paths round-trip faithfully across streaming preview and final parse when backslashes are escaped (R1 #5)
        string driveFinal = ((LabelAction)SkydiveWireProtocol.ParseLine("""ink text1 white 12 100,100:C:\\new\\notes.txt""", 7).Action).Text;
        string uncFinal = ((LabelAction)SkydiveWireProtocol.ParseLine("""ink text1 white 12 100,100:\\\\server\\share\\file""", 8).Action).Text;
        string? driveStream = SkydiveWireProtocol.ParsePartialInkText1("""ink text1 white 12 100,100:C:\\new\\notes.txt""", (1280, 720))?.Text;
        string? uncStream = SkydiveWireProtocol.ParsePartialInkText1("""ink text1 white 12 100,100:\\\\server\\share\\file""", (1280, 720))?.Text;
        string sysPrompt = SkydiveWireProtocol.Default.BuildSystemPrompt(["label"], 1280, 720);
        check(driveFinal == @"C:\new\notes.txt" &&
              driveStream == @"C:\new\notes.txt" &&
              uncFinal == @"\\server\share\file" &&
              uncStream == @"\\server\share\file" &&
              sysPrompt.Contains(@"use \n for line breaks and \\ for literal backslashes", StringComparison.Ordinal),
            "v1.30 PR#127 R1#5: Escaped drive/UNC paths match across streaming preview and final parse and prompt documents \\n and \\\\ escaping");

        // 3c. Streaming preview with trailing `\n` shrinking on final Trim() restores non-overlapping stashed formal label (R1 P1#1)
        var engine = new InkLayerEngine(pictureWidth: 1280, pictureHeight: 720);
        var neighbor = engine.CommitFormalText1(100, 136, "Existing", color: "white", size: 12);
        var streamId = Guid.NewGuid();
        // Streaming preview `"A\n"` has 2 lines (~54px tall with #167 16/11 padding), overlapping `(100, 136)` and stashing `neighbor`
        _ = engine.BeginOrUpdateStreamingText1(streamId, 100, 100, "A\n", color: "white", size: 12);
        bool stashedDuringPreview = !engine.Texts.Any(t => t.Id == neighbor.Id);
        // Finalization receives trimmed `"A"` (1 line, ~30px tall) which no longer intersects `(100, 136)` -> MUST restore `neighbor`!
        _ = engine.FinalizeStreamingText1(streamId, 100, 100, "A", color: "white", size: 12);
        bool restoredAfterFinalize = engine.Texts.Any(t => t.Id == neighbor.Id) &&
                                     engine.Texts.Any(t => t.Id == streamId && t.Text == "A" && !t.IsStreaming);
        check(stashedDuringPreview && restoredAfterFinalize,
            "v1.30 PR#127 R1 P1#1: FinalizeStreamingText1 restores stashed formal label that no longer overlaps finalized ink bounds");

        // 4. Multiline layout & bounding-box sizing scale cleanly with logical line count
        var display = new OverlayRect(0, 0, 1512, 982);
        var (_, singleBadgeH) = FloatingLabelLayoutResolver.EstimateBadgeSize("第一行。", 24, true, 600, 1.0);
        var (_, multiBadgeH) = FloatingLabelLayoutResolver.EstimateBadgeSize("第一行。\n第二行。", 24, true, 600, 1.0);

        var singleLabel = new InkCloseLabelDescriptor("l1", "第一行。", 500, 300, 24, true, true);
        var multiLabel = new InkCloseLabelDescriptor("l2", "第一行。\n第二行。", 500, 300, 24, true, true);
        var singleHit = InkCloseHitTester.EstimatedLabelBounds(singleLabel, display);
        var multiHit = InkCloseHitTester.EstimatedLabelBounds(multiLabel, display);

        var singlePic = InkTextLayout.EstimatePictureBounds(585, 485, "第一行。", 12, true, 1280);
        var multiPic = InkTextLayout.EstimatePictureBounds(585, 485, "第一行。\n第二行。", 12, true, 1280);

        check(multiBadgeH > singleBadgeH * 1.5 &&
              multiHit.Height > singleHit.Height * 1.5 &&
              multiPic.Height > singlePic.Height * 1.5,
            "v1.30 PR#127: Multiline ink text1 & label bounds scale height across FloatingLabelLayoutResolver, InkCloseHitTester, and InkTextLayout");
    }

    private static void TestInkTextPillGeometryProportionalScaling(Action<bool, string> check)
    {
        var timing = InkTextPillTiming.Default;
        int chars = 16;

        // 1. Standard 40pt pill reference geometry preserved exactly
        var ringFrame = timing.Evaluate(timing.RingAppearDuration * 0.5, chars);
        var streamFrame = timing.Evaluate(timing.MiniPillEnd + 0.05, chars, isStreaming: true);
        var detachFrame = timing.Evaluate(timing.StreamEnd(chars) + timing.MetaballDetachDuration * 0.85, chars);
        var settledFrame = InkTextPillFrameState.Settled(chars);

        var g40Stream = InkTextPillGeometry.Compute(streamFrame, 200, 40, 40, 140, 20, 14, 10);
        var g40Ring = InkTextPillGeometry.Compute(ringFrame, 200, 40, 40, 140, 20, 14, 10);
        var g40Detach = InkTextPillGeometry.Compute(detachFrame, 200, 40, 40, 140, 20, 14, 10);

        bool ref40Exact =
            Math.Abs(g40Stream.DotOuterRadius - 9.6) < 0.05 &&
            Math.Abs(g40Ring.RingDiameter - 27.2) < 0.05 &&
            Math.Abs(g40Stream.OverhangWidth - 31.8) < 0.05 &&
            Math.Abs(g40Stream.StreamingDotReserve - (9.6 * 1.9 + 8.0)) < 0.05 &&
            g40Detach.DotCenter.X > 200.0;

        // 2. Large pill heights (80pt and 120pt) scale proportionally with ZERO low fixed upper caps (14.5 / 9.5 / 46.0 / 24.0)
        var g80Stream = InkTextPillGeometry.Compute(streamFrame, 420, 80, 80, 300, 48, 28, 16);
        var g120Stream = InkTextPillGeometry.Compute(streamFrame, 640, 120, 120, 460, 76, 40, 22);
        var g120Multi = InkTextPillGeometry.Compute(settledFrame, 640, 260, 120, 460, 220, 40, 22);
        var g80Ring = InkTextPillGeometry.Compute(ringFrame, 420, 80, 80, 300, 48, 28, 16);

        bool largeScalesProportionally =
            Math.Abs(g80Stream.DotOuterRadius - 19.2) < 0.05 &&        // exceeds old 14.5 cap
            Math.Abs(g120Stream.DotOuterRadius - 28.8) < 0.05 &&
            Math.Abs(g80Ring.RingDiameter - 54.4) < 0.05 &&            // exceeds old 46.0 cap
            Math.Abs(g120Stream.OverhangWidth - (120 * (0.165 + 0.48 + 0.15))) < 0.05 &&
            g120Stream.StreamingDotReserve > g80Stream.StreamingDotReserve &&
            g80Stream.StreamingDotReserve > g40Stream.StreamingDotReserve &&
            g120Multi.PillCornerRadius > 24.0 &&                       // exceeds old 24pt multiline cap
            g120Multi.RightCapRadius <= Math.Min(g120Multi.PillRect.Width, g120Multi.PillRect.Height) * 0.5 + 1e-6;

        check(ref40Exact && largeScalesProportionally,
            "v1.30 PR#131: InkTextPillGeometry preserves 40pt reference and scales dot/ring/reserve/overhang/corner proportionally on large pills");

        // 3. v1.57 PR #167: Multiline ink text1 card padding, 20pt seamless corner cap, last-line trailing dot/rightCap alignment, and 6-24s InkTextAutoDismissPolicy
        var pad20Single = FloatingLabelLayoutResolver.PillPadding(backgroundEnabled: true, 20.0, scale: 1.0, isMultiline: false);
        var pad20Multi = FloatingLabelLayoutResolver.PillPadding(backgroundEnabled: true, 20.0, scale: 1.0, isMultiline: true);
        var pad28Multi = FloatingLabelLayoutResolver.PillPadding(backgroundEnabled: true, 28.0, scale: 1.0, isMultiline: true);
        var pad48Multi = FloatingLabelLayoutResolver.PillPadding(backgroundEnabled: true, 48.0, scale: 1.0, isMultiline: true);
        var pad20Dpi150Multi = FloatingLabelLayoutResolver.PillPadding(backgroundEnabled: true, 30.0, scale: 1.5, isMultiline: true);
        bool paddingAligned =
            pad20Single == (16.0, 7.0) &&
            pad20Multi == (16.0, 11.0) &&
            pad28Multi == (22.0, 14.0) &&
            pad48Multi == (28.0, 18.0) &&
            Math.Abs(pad20Dpi150Multi.Horizontal - 24.0) < 1e-6 &&
            Math.Abs(pad20Dpi150Multi.Vertical - 16.5) < 1e-6;

        var resolvedSingle = FloatingLabelLayoutResolver.ResolveLayout(
            "Short", 100, 100, 20, true, true, new OverlayRect(0, 0, 1280, 720));
        var resolvedExplicitMulti = FloatingLabelLayoutResolver.ResolveLayout(
            "Line 1\nLine 2\nLine 3", 100, 100, 20, true, true, new OverlayRect(0, 0, 1280, 720));
        var resolvedWrappedMulti = FloatingLabelLayoutResolver.ResolveLayout(
            new string('A', 60), 1000, 100, 20, true, true, new OverlayRect(0, 0, 1280, 720));
        bool layoutMultilineOk = !resolvedSingle.IsMultiline && resolvedExplicitMulti.IsMultiline && resolvedWrappedMulti.IsMultiline;

        // 40pt baseline: 1-line capsule (h=40) and 4-line card (h=130) share 20pt corner cap; last-line trailing dot + rightCap align to bottom line!
        var g40OneLine = InkTextPillGeometry.Compute(settledFrame, 200, 40, 40, 168, 26, 16, 7, singleLineTextHeight: 26);
        var g40MultiStream = InkTextPillGeometry.Compute(streamFrame, 260, 130, 40, 228, 108, 16, 11, singleLineTextHeight: 26);
        var g40MultiDetach = InkTextPillGeometry.Compute(detachFrame, 260, 130, 40, 228, 108, 16, 11, singleLineTextHeight: 26);
        var g40MultiSettled = InkTextPillGeometry.Compute(settledFrame, 260, 130, 40, 228, 108, 16, 11, singleLineTextHeight: 26);
        var g40MultiRing = InkTextPillGeometry.Compute(ringFrame, 260, 130, 40, 228, 108, 16, 11, singleLineTextHeight: 26);
        double expectedLastLineY = 130.0 - 11.0 - 26.0 * 0.5; // 106.0 (within [20, 110])
        bool multilineGeomOk =
            Math.Abs(g40OneLine.PillCornerRadius - 20.0) < 0.05 &&
            Math.Abs(g40MultiSettled.PillCornerRadius - 20.0) < 0.05 &&
            Math.Abs(g40MultiStream.DotCenter.Y - expectedLastLineY) < 0.05 &&
            Math.Abs(g40MultiDetach.DotCenter.Y - expectedLastLineY) < 0.05 &&
            Math.Abs(g40MultiSettled.DotCenter.Y - expectedLastLineY) < 0.05 &&
            Math.Abs(g40MultiStream.RightCapCenter.Y - expectedLastLineY) < 0.05 &&
            Math.Abs(g40MultiDetach.RightCapCenter.Y - expectedLastLineY) < 0.05 &&
            Math.Abs(g40MultiSettled.RightCapCenter.Y - expectedLastLineY) < 0.05 &&
            Math.Abs(g40MultiRing.RightCapCenter.Y - 20.0) < 0.05;

        var policy = InkTextAutoDismissPolicy.Default;
        double dEmpty = policy.DwellDuration("   ");
        double dShort = policy.DwellDuration("Done.");
        string fiveLineList = "Tomorrow's schedule:\n10:00 Design sync\n11:30 Architecture review\n14:30 Project sync\n16:00 Customer demo";
        double dList = policy.DwellDuration(fiveLineList);
        double dBlankLines = policy.DwellDuration("A\n\nB"); // 4 chars (incl \n\n) -> 5.5 + 0.2 + 2.0 = 7.7s
        double dEmoji = policy.DwellDuration("🚀测试"); // 3 grapheme clusters -> 5.5 + 0.15 = 5.65 -> 6.0s; verify long emoji string counts graphemes not UTF-16 code units
        double dManyEmoji = policy.DwellDuration(string.Concat(Enumerable.Repeat("🚀", 40))); // 40 graphemes -> 5.5 + 2.0 = 7.5s (vs 80 UTF-16 chars -> 9.5s)
        double dLong = policy.DwellDuration(new string('x', 500) + "\nline2\nline3\nline4");
        bool dwellPolicyOk =
            Math.Abs(dEmpty - 6.0) < 1e-6 &&
            Math.Abs(dShort - 6.0) < 1e-6 &&
            dList >= 12.0 && dList <= 16.0 &&
            Math.Abs(dBlankLines - 7.7) < 0.05 &&
            Math.Abs(dEmoji - 6.0) < 1e-6 &&
            Math.Abs(dManyEmoji - 7.5) < 0.05 &&
            Math.Abs(dLong - 24.0) < 1e-6;

        check(paddingAligned && layoutMultilineOk && multilineGeomOk && dwellPolicyOk,
            $"v1.57 #167: multiline PillPadding (16/11), 20pt seamless corner cap, last-line trailing dot/rightCap alignment, and 6-24s InkTextAutoDismissPolicy (pad={paddingAligned}, multi={layoutMultilineOk}, geom={multilineGeomOk}, dwell={dwellPolicyOk})");
    }

    private static async Task TestContinuationAndRecheckClearStaleExecutingStateAsync(Action<bool, string> check)
    {
        var snapshots = new List<AgentHudSnapshot>();
        var step2Arrived = new TaskCompletionSource<AgentHudSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        int call = 0;

        var model = new ScriptedContinuationModel(async (_, ct) =>
        {
            int n = Interlocked.Increment(ref call);
            if (n == 1)
                return "press right\nsleep 50\n";
            // Capture the exact snapshot observed when the continuation model request is dispatched!
            step2Arrived.TrySetResult(snapshots[^1]);
            await Task.Yield();
            return "say \"Done\"\ndone\n";
        });

        using var session = new AgentSession(
            model,
            SkydiveWireProtocol.Default,
            new MinimalDesktopEnv(),
            new MinimalOverlay(),
            new MinimalTelemetry(),
            new MinimalArchive(),
            new MinimalMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false, EnableAutoCaptureOnTurnStart = false, MaxStepsPerTurn = 6 });
        session.ScreenAccessEnabled = true;
        session.DesktopControlEnabled = true;
        session.SnapshotChanged += s => { lock (snapshots) snapshots.Add(s); };

        var report = await session.SubmitTurnAsync("Navigate right", fromVoice: false);
        AgentHudSnapshot atStep2Dispatch = await step2Arrived.Task.WaitAsync(TimeSpan.FromSeconds(2));

        bool sawExecutingPress;
        lock (snapshots)
            sawExecutingPress = snapshots.Any(s => s.State == AgentSessionState.Executing && s.StatusText.Contains("press", StringComparison.OrdinalIgnoreCase));

        check(report.Completed &&
              sawExecutingPress &&
              atStep2Dispatch.State == AgentSessionState.Thinking &&
              !atStep2Dispatch.StatusText.Contains("press", StringComparison.OrdinalIgnoreCase),
            "v1.30 PR#127: Continuation dispatch clears stale Executing/press status before awaiting remote model response");
    }

    private static async Task TestEntraAuthRejectedAutoClearOn401And403Async(Action<bool, string> check)
    {
        var rejectedTokens = new List<string>();
        string? cachedToken = "token-v1";
        int issuedCount = 0;

        var conn = new AzureConnection(
            _ =>
            {
                if (cachedToken is null)
                {
                    issuedCount++;
                    cachedToken = $"token-v{issuedCount + 1}";
                }
                return ValueTask.FromResult(cachedToken);
            },
            envReader: _ => null,
            onAuthRejected: rejected =>
            {
                rejectedTokens.Add(rejected);
                if (string.Equals(cachedToken, rejected, StringComparison.Ordinal))
                    cachedToken = null;
            });

        // 1. TerraResponsesClient HTTP 403 -> invalidates exact rejected Bearer `token-v1` so next request actually sends `token-v2`!
        var observedAuthHeaders = new List<string?>();
        using (var terra = new TerraResponsesClient(conn, new ObservingStatusHandler(req =>
        {
            observedAuthHeaders.Add(req.Headers.Authorization?.Parameter);
            return observedAuthHeaders.Count == 1
                ? (HttpStatusCode.Forbidden, "{\"error\":\"forbidden\"}")
                : (HttpStatusCode.InternalServerError, "probe-stop");
        })))
        {
            try { _ = await terra.StreamTurnAsync(new ModelTurnRequest("hi", "sys", []), _ => { }, CancellationToken.None); }
            catch (AssistantException) { }
            try { _ = await terra.StreamTurnAsync(new ModelTurnRequest("hi2", "sys", []), _ => { }, CancellationToken.None); }
            catch (AssistantException) { }

            check(rejectedTokens.Count == 1 &&
                  rejectedTokens[0] == "token-v1" &&
                  observedAuthHeaders.Count == 2 &&
                  observedAuthHeaders[0] == "token-v1" &&
                  observedAuthHeaders[1] == "token-v2",
                "v1.30 Entra UX R1 P1#2: HTTP 403 invalidates exact rejected Bearer token-v1 and second request acquires & sends fresh token-v2");
        }

        // 2. Stale 401/403 notification for old `token-v1` MUST NOT invalidate newer `token-v2`!
        conn.NotifyAuthRejected("token-v1");
        check(cachedToken == "token-v2",
            "v1.30 Entra UX R1 P1#2: Stale rejection for older token-v1 never clobbers newer token-v2");

        // 3. AzureResponses HTTP 401 invalidates current `token-v2` and HTTP 500 does NOT spuriously invalidate!
        using (var resp401 = new AzureResponses(new StaticStatusHandler(HttpStatusCode.Unauthorized, "{\"error\":\"unauthorized\"}")))
        {
            bool threw = false;
            try { _ = await resp401.AskAsync(conn, "hi", [], null, new Progress<string>(), CancellationToken.None); }
            catch (AssistantException) { threw = true; }
            check(threw && cachedToken is null && rejectedTokens.Contains("token-v2"),
                "v1.30 Entra UX: AzureResponses HTTP 401 invalidates exact rejected Bearer token-v2");
        }

        int countBefore500 = rejectedTokens.Count;
        using (var resp500 = new AzureResponses(new StaticStatusHandler(HttpStatusCode.InternalServerError, "oops")))
        {
            try { _ = await resp500.AskAsync(conn, "hi", [], null, new Progress<string>(), CancellationToken.None); }
            catch (AssistantException) { }
            check(rejectedTokens.Count == countBefore500 && cachedToken == "token-v3",
                "v1.30 Entra UX: Non-auth HTTP 500 does not spuriously invalidate cached Entra token");
        }

        // 4. API-key auth HTTP 401/403 MUST NEVER invoke Entra onAuthRejected callback!
        int apiKeyRejectCalls = 0;
        var apiKeyConn = new AzureConnection(
            _ => ValueTask.FromResult("unused-entra-token"),
            envReader: key => key == SkydiveEnvConfig.AzureApiKeyEnvVar ? "sk-test-api-key" : null,
            onAuthRejected: _ => Interlocked.Increment(ref apiKeyRejectCalls));
        using (var apiKeyResp = new AzureResponses(new StaticStatusHandler(HttpStatusCode.Forbidden, "{\"error\":\"bad key\"}")))
        {
            try { _ = await apiKeyResp.AskAsync(apiKeyConn, "hi", [], null, new Progress<string>(), CancellationToken.None); }
            catch (AssistantException) { }
            check(apiKeyRejectCalls == 0,
                "v1.30 Entra UX R1 P1#2: API-key 403 never triggers Entra Bearer token cache invalidation");
        }
    }

    private sealed class ObservingStatusHandler(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = responder(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class StaticStatusHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
    }

    private sealed class ScriptedContinuationModel(Func<ModelTurnRequest, CancellationToken, Task<string>> handler) : IAgentModelClient
    {
        private ulong _gen;
        public ulong? ReserveResponseGeneration() => Interlocked.Increment(ref _gen);
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct) =>
            StreamTurnAsync(request, onTextDelta, null, ct);
        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, ulong? responseGeneration, CancellationToken ct)
        {
            string text = await handler(request, ct).ConfigureAwait(false);
            onTextDelta(text);
            return new ModelTurnOutcome(text, $"r-{responseGeneration ?? 0}", "completed", CompletedCleanly: true, ResponseGeneration: responseGeneration);
        }
        public void ResetConversation() { }
    }

    private sealed class MinimalDesktopEnv : IDesktopEnvironment
    {
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWin";
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        private static CapturedFrame MakeFrame() => new(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1000, 500, new PixelRect(0, 0, 1000, 500), 1, 1001, "TestApp", "TestWin");
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) => Task.FromResult(MakeFrame());
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) => Task.FromResult((MakeFrame(), true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true));
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class MinimalOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) => Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => "none";
    }

    private sealed class MinimalTelemetry : ITelemetrySink
    {
        private int _u;
        public string? TelemetryDirectory => null;
        public void RecordEvent(string eventType, int turn, IReadOnlyDictionary<string, object?>? fields = null) { }
        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;
        public string? GenerateHtmlReport() => null;
        public string AllocateUtteranceId() => $"u{Interlocked.Increment(ref _u):000}";
    }

    private sealed class MinimalArchive : IScreenArchive
    {
        private int _s;
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => Interlocked.Increment(ref _s);
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class MinimalMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => string.Empty;
    }
}
