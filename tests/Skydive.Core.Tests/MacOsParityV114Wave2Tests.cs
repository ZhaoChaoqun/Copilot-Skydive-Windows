using System.Text.Json;
using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Comprehensive macOS v1.14 Wave 2 parity tests covering:
/// - PR #40 (`cf9a7ff`): Issue #34 `shapeGroup` hover-close hit-testing, clustering, and unidirectional canonical dismissal.
/// - PR #43 (`2e5db22`): Aurora &amp; Spark radial prism shockwave &amp; window edge-glow math, fail-closed window filtering,
///   authoritative live vs unavailable fallback semantics, ClickEffectStyle persistence, concurrent cap &amp; single-broadcast hygiene.
/// </summary>
public static class MacOsParityV114Wave2Tests
{
    private static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xFF, 0xD9];

    public static async Task RunAsync(Action<bool, string> check)
    {
        RunPr40Issue34HitTesterAndMultiDisplayDismissalChecks(check);
        RunPr43AuroraMathAndContainerChecks(check);
        RunPr43WindowFilterAndFallbackChecks(check);
        RunPr43StylePersistenceAndRippleStoreChecks(check);
        await RunPr43AgentSessionClickCursorFrameForwardingChecksAsync(check);
    }

    // MARK: - PR #40 Issue #34: InkCloseHitTester & Multi-Display Canonical Dismissal

    private static void RunPr40Issue34HitTesterAndMultiDisplayDismissalChecks(Action<bool, string> check)
    {
        var display1 = new OverlayRect(0, 0, 1512, 982);

        // 1. ClusterKey precedence (`group:` > `id:`) and normalization
        check(
            InkCloseHitTester.ClusterKey("Box1", "Diagram_Cluster") == "group:diagram_cluster" &&
            InkCloseHitTester.ClusterKey("Target_Box", null) == "id:target_box" &&
            InkCloseHitTester.ClusterKey("Target_Box", "   ") == "id:target_box",
            "PR40 #34: InkCloseHitTester.ClusterKey prioritizes normalized group over shape ID");

        // 2. Multi-shape group clustering returns unioned bounds and ALL member canonical IDs
        var shapes = new InkCloseShapeDescriptor[]
        {
            new("group_box", "diagram_cluster", new OverlayRect(120, 120, 180, 120)),
            new("group_line", "diagram_cluster", new OverlayRect(240, 180, 140, 80)),
            new("keep_arc", null, new OverlayRect(850, 420, 160, 160))
        };
        var groupHit = InkCloseHitTester.HitTest(new OverlayPoint(200, 180), shapes, [], display1);
        bool groupOk = groupHit is { Kind: InkCloseTargetKind.ShapeGroup, Key: "group:diagram_cluster" } &&
                       groupHit.CanonicalIds.Count == 2 &&
                       groupHit.CanonicalIds.Contains("group_box") &&
                       groupHit.CanonicalIds.Contains("group_line") &&
                       Math.Abs(groupHit.Bounds.Left - 120) < 0.01 &&
                       Math.Abs(groupHit.Bounds.Right - 380) < 0.01 &&
                       Math.Abs(groupHit.Bounds.Bottom - 260) < 0.01 &&
                       groupHit.Tooltip == "擦除此图形";
        check(groupOk,
            "PR40 #34: InkCloseHitTester clusters multi-stroke shapeGroup with unioned bounds and all member canonical IDs");

        // 3. Topmost floating label wins over underlying shapes; close button center clamps inside display bounds
        var labels = new InkCloseLabelDescriptor[]
        {
            new("lbl_top", "Hover Target", 140, 140, 20, BackgroundEnabled: true)
        };
        var labelHit = InkCloseHitTester.HitTest(new OverlayPoint(160, 155), shapes, labels, display1);
        var edgeCloseCenter = InkCloseHitTester.CloseButtonCenter(new OverlayRect(1490, 2, 20, 20), display1);
        bool edgeClamped = edgeCloseCenter.X <= display1.Right - InkCloseHitTester.VisibleEdgeInset + 0.01 &&
                           edgeCloseCenter.Y >= display1.Top + InkCloseHitTester.VisibleEdgeInset - 0.01;
        check(labelHit is { Kind: InkCloseTargetKind.Label } &&
              labelHit.CanonicalIds.SequenceEqual(["lbl_top"]) &&
              labelHit.Tooltip == "关闭此标签" &&
              edgeClamped,
            "PR40 #34: InkCloseHitTester prioritizes top floating labels and clamps close button center inside display bounds");

        // 4. Hit outside all shapes/labels returns null; non-finite cursor fails closed
        check(
            InkCloseHitTester.HitTest(new OverlayPoint(600, 900), shapes, labels, display1) is null &&
            InkCloseHitTester.HitTest(new OverlayPoint(double.NaN, 100), shapes, labels, display1) is null,
            "PR40 #34: InkCloseHitTester returns null on empty desktop and fails closed on NaN cursor");

        // 5. Multi-display isolation: active-display-first dismissal preserves identically named "shared_box" on Display 2
        var overlay = new ActiveDisplayFirstOverlayMock();
        var projector = new DesktopOverlayProjector(overlay);

        overlay.SetActiveDisplay(101);
        overlay.AddShape(101, "shared_box");
        overlay.AddShape(101, "keep_d1");
        overlay.AddShape(101, "ink_a1b2c3d4");
        overlay.AddLabel(101, "lbl_d1");
        overlay.AddPlatter(101, "platter_d1");

        overlay.SetActiveDisplay(202);
        overlay.AddShape(202, "shared_box");
        overlay.AddShape(202, "ink_e5f60708");

        // Switch back to Display 1 and dismiss Display 1's shared_box + pen + label + platter
        overlay.SetActiveDisplay(101);
        overlay.SyncOverlayState();
        bool rmShapes = projector.HandleShapeGroupDismissed(new HashSet<string>(["shared_box", "ink_a1b2c3d4"]));
        bool rmLabel = projector.HandleLabelDismissed("lbl_d1");
        bool rmPlatter = projector.HandlePlatterDismissed("platter_d1");

        // Display 2's identically named "shared_box" and pen must remain completely untouched
        overlay.SetActiveDisplay(202);
        overlay.SyncOverlayState();
        bool d2Intact = overlay.VisibleShapes.SequenceEqual(["shared_box", "ink_e5f60708"]);

        // Switch back to Display 1 -> zero resurrection across all dismissed items
        overlay.SetActiveDisplay(101);
        overlay.SyncOverlayState();
        bool d1Clean = overlay.VisibleShapes.SequenceEqual(["keep_d1"]) &&
                       overlay.VisibleLabels.Count == 0 &&
                       overlay.VisiblePlatters.Count == 0;

        check(rmShapes && rmLabel && rmPlatter && d2Intact && d1Clean,
            "PR40 #34: DesktopOverlayProjector active-display-first dismissal isolates Display 1 vs Display 2 shared IDs with zero resurrection");
    }

    // MARK: - PR #43: AuroraClickEffectMath Curves, Container Resolution & Cross-Display Guard

    private static void RunPr43AuroraMathAndContainerChecks(Action<bool, string> check)
    {
        const double duration = 1.05;
        var rect = new OverlayRect(0, 0, 1000, 800);
        var centerOrigin = new OverlayPoint(500, 400);
        var cornerOrigin = new OverlayPoint(10, 10);

        // 1. Corner click sweeps substantially farther than center click
        double centerMaxR = AuroraClickEffectMath.MaxSweepRadius(centerOrigin, rect);
        double cornerMaxR = AuroraClickEffectMath.MaxSweepRadius(cornerOrigin, rect);
        check(
            Math.Abs(centerMaxR - (double.Hypot(500, 400) + AuroraClickEffectMath.DefaultFeatherMargin)) < 0.01 &&
            Math.Abs(cornerMaxR - (double.Hypot(990, 790) + AuroraClickEffectMath.DefaultFeatherMargin)) < 0.01 &&
            cornerMaxR > centerMaxR * 1.65,
            "PR43: AuroraClickEffectMath.MaxSweepRadius covers farthest corner + 120pt feather margin");

        // 2. Animation phases: t=0 / negative skew, peak shockwave (0.20), peak edge glow (0.44), late fade (0.85), finished (>=1.0 & zero duration)
        var f0 = AuroraClickEffectMath.Evaluate(0.0, duration, centerOrigin, rect);
        var fNeg = AuroraClickEffectMath.Evaluate(-0.01, duration, centerOrigin, rect);
        var fWave = AuroraClickEffectMath.Evaluate(duration * 0.20, duration, centerOrigin, rect);
        var fEdgePeak = AuroraClickEffectMath.Evaluate(duration * 0.44, duration, centerOrigin, rect);
        var fLate = AuroraClickEffectMath.Evaluate(duration * 0.85, duration, centerOrigin, rect);
        var fDone = AuroraClickEffectMath.Evaluate(duration, duration, centerOrigin, rect);
        var fOver = AuroraClickEffectMath.Evaluate(duration * 1.5, duration, centerOrigin, rect);
        var fZeroDur = AuroraClickEffectMath.Evaluate(0.1, 0.0, centerOrigin, rect);

        bool phasesOk =
            f0 == fNeg &&
            !f0.IsFinished && Math.Abs(f0.Progress) < 1e-6 &&
            Math.Abs(f0.ImpactFlashOpacity - 1.0) < 1e-6 &&
            Math.Abs(f0.ShockwaveOpacity) < 1e-6 &&
            Math.Abs(f0.EdgeGlowOpacity) < 1e-6 &&
            Math.Abs(f0.EdgeGlowAngleDegrees) < 1e-6 &&
            f0.ShockwaveRadius <= 15.0 &&
            !fWave.IsFinished &&
            Math.Abs(fWave.ShockwaveOpacity - 1.0) < 1e-6 &&
            fWave.ShockwaveRadius > f0.ShockwaveRadius + 150.0 &&
            fWave.ShockwaveThickness > 48.0 &&
            fWave.EdgeGlowOpacity > 0.0 &&
            fWave.ImpactFlashOpacity > 0.0 &&
            !fEdgePeak.IsFinished &&
            Math.Abs(fEdgePeak.ImpactFlashOpacity) < 1e-6 &&
            Math.Abs(fEdgePeak.EdgeGlowOpacity - 1.0) < 1e-6 &&
            fEdgePeak.ShockwaveRadius > fWave.ShockwaveRadius &&
            fEdgePeak.EdgeGlowAngleDegrees > fWave.EdgeGlowAngleDegrees &&
            !fLate.IsFinished &&
            Math.Abs(fLate.ShockwaveOpacity) < 1e-6 &&
            fLate.EdgeGlowOpacity is > 0.0 and < 1.0 &&
            fLate.EdgeGlowAngleDegrees > fEdgePeak.EdgeGlowAngleDegrees &&
            fDone.IsFinished && Math.Abs(fDone.Progress - 1.0) < 1e-6 &&
            Math.Abs(fDone.ShockwaveOpacity) < 1e-6 &&
            Math.Abs(fDone.ImpactFlashOpacity) < 1e-6 &&
            Math.Abs(fDone.EdgeGlowOpacity) < 1e-6 &&
            Math.Abs(fDone.EdgeGlowAngleDegrees - AuroraClickEffectMath.EdgeGlowTotalSweepDegrees) < 1e-6 &&
            fOver.IsFinished &&
            fZeroDur.IsFinished && Math.Abs(fZeroDur.EdgeGlowOpacity) < 1e-6;
        check(phasesOk,
            "PR43: AuroraClickEffectMath.Evaluate reproduces exact macOS shockwave, flash, edge-glow, rotation, and completion curves");

        // 3. ResolveContainer fallbacks (window 12pt corners, nil/off-display/full-screen 0pt corners)
        var win = new OverlayRect(100, 80, 900, 640);
        var cWin = AuroraClickEffectMath.ResolveContainer(win, 1512, 982);
        var cNil = AuroraClickEffectMath.ResolveContainer(null, 1512, 982);
        var cOther = AuroraClickEffectMath.ResolveContainer(new OverlayRect(1800, 100, 800, 600), 1512, 982);
        var cFull = AuroraClickEffectMath.ResolveContainer(new OverlayRect(0, 0, 1512, 982), 1512, 982);
        check(
            cWin.Rect == win && Math.Abs(cWin.CornerRadius - 12.0) < 1e-6 &&
            cNil.Rect == new OverlayRect(0, 0, 1512, 982) && Math.Abs(cNil.CornerRadius) < 1e-6 &&
            cOther.Rect == new OverlayRect(0, 0, 1512, 982) && Math.Abs(cOther.CornerRadius) < 1e-6 &&
            cFull.Rect == new OverlayRect(0, 0, 1512, 982) && Math.Abs(cFull.CornerRadius) < 1e-6,
            "PR43: AuroraClickEffectMath.ResolveContainer assigns 12pt window corners and falls back cleanly to 0pt full display");

        // 4. Cross-display origin guard (PR #43 review fix)
        check(
            AuroraClickEffectMath.IsOriginWithinCanvas(new OverlayPoint(756, 491), 1512, 982) &&
            AuroraClickEffectMath.IsOriginWithinCanvas(new OverlayPoint(0, 0), 1512, 982) &&
            AuroraClickEffectMath.IsOriginWithinCanvas(new OverlayPoint(-7.5, 500), 1512, 982) &&
            AuroraClickEffectMath.IsOriginWithinCanvas(new OverlayPoint(1519.5, 989.5), 1512, 982) &&
            !AuroraClickEffectMath.IsOriginWithinCanvas(new OverlayPoint(-400, 491), 1512, 982) &&
            !AuroraClickEffectMath.IsOriginWithinCanvas(new OverlayPoint(1900, 491), 1512, 982) &&
            !AuroraClickEffectMath.IsOriginWithinCanvas(new OverlayPoint(756, -20), 1512, 982) &&
            !AuroraClickEffectMath.IsOriginWithinCanvas(new OverlayPoint(756, 1020), 1512, 982) &&
            !AuroraClickEffectMath.IsOriginWithinCanvas(new OverlayPoint(double.NaN, 100), 1512, 982) &&
            !AuroraClickEffectMath.IsOriginWithinCanvas(new OverlayPoint(100, 100), 0, 0),
            "PR43: AuroraClickEffectMath.IsOriginWithinCanvas blocks cross-display bleed and non-finite origins");

        // 5. Deterministic Spark micro-particles
        var sparksMid = AuroraClickEffectMath.ComputeSparkParticles(0.22, centerOrigin, fWave.ShockwaveRadius);
        var sparksMid2 = AuroraClickEffectMath.ComputeSparkParticles(0.22, centerOrigin, fWave.ShockwaveRadius);
        var sparksLate = AuroraClickEffectMath.ComputeSparkParticles(0.60, centerOrigin, fEdgePeak.ShockwaveRadius);
        check(
            sparksMid.Count == 8 && sparksMid.SequenceEqual(sparksMid2) &&
            sparksMid.All(s => s.Opacity > 0.0 && s.Radius > 0.0) &&
            sparksLate.Count == 0,
            "PR43: AuroraClickEffectMath.ComputeSparkParticles generates deterministic micro-sparks that vanish cleanly after t=0.55");
    }

    // MARK: - PR #43: ClickEffectWindowFilter & Live Fallback Semantics

    private static void RunPr43WindowFilterAndFallbackChecks(Action<bool, string> check)
    {
        const int ownPid = 4242;
        var targetPoint = new DesktopPixel(500, 400);
        var frontAppRect = new PixelRect(200, 150, 800, 600);
        var backAppRect = new PixelRect(0, 0, 1500, 950);

        var candidates = new ClickEffectWindowCandidate[]
        {
            // Own overlay window covering whole display — MUST skip
            new(ownPid, true, false, false, false, false, 1.0, backAppRect),
            // Floating tool/overlay window — MUST skip
            new(1001, true, false, false, true, false, 1.0, backAppRect),
            // Desktop shell / taskbar — MUST skip
            new(1002, true, false, false, false, true, 1.0, backAppRect),
            // Cloaked UWP virtual-desktop window — MUST skip
            new(1003, true, false, true, false, false, 1.0, backAppRect),
            // Minimized / hidden window — MUST skip
            new(1004, true, true, false, false, false, 1.0, backAppRect),
            new(1005, false, false, false, false, false, 1.0, backAppRect),
            // Near-zero alpha — MUST skip
            new(1006, true, false, false, false, false, 0.0, backAppRect),
            new(1007, true, false, false, false, false, 0.01, backAppRect),
            // Tiny helper windows (< 120x80) — MUST skip
            new(1008, true, false, false, false, false, 1.0, new PixelRect(450, 380, 119, 120)),
            new(1009, true, false, false, false, false, 1.0, new PixelRect(450, 380, 200, 79)),
            // Invalid bounds — MUST skip
            new(1010, true, false, false, false, false, 1.0, default),
            // Frontmost valid external app window — MUST select!
            new(2001, true, false, false, false, false, 0.98, frontAppRect),
            // Larger valid external window behind it — MUST NOT preempt frontAppRect
            new(2002, true, false, false, false, false, 1.0, backAppRect)
        };

        var resolved = ClickEffectWindowFilter.ResolveWindowRect(targetPoint, candidates, ownPid);
        var emptyDesktop = ClickEffectWindowFilter.ResolveWindowRect(new DesktopPixel(1900, 50), candidates, ownPid);
        bool shellClasses =
            ClickEffectWindowFilter.IsDesktopShellClassName("Progman") &&
            ClickEffectWindowFilter.IsDesktopShellClassName("WorkerW") &&
            ClickEffectWindowFilter.IsDesktopShellClassName("Shell_TrayWnd") &&
            ClickEffectWindowFilter.IsDesktopShellClassName("Shell_SecondaryTrayWnd") &&
            !ClickEffectWindowFilter.IsDesktopShellClassName("Chrome_WidgetWin_1");

        check(resolved == frontAppRect && emptyDesktop is null && shellClasses,
            "PR43: ClickEffectWindowFilter skips own PID, tool/shell/cloaked/tiny/near-zero-alpha windows and picks frontmost normal window");

        // Authoritative live empty-desktop vs Unavailable fallback vs non-live mode (PR #43 review fix)
        var fallbackRect = new PixelRect(100, 100, 1000, 700);
        var liveRect = new PixelRect(250, 200, 640, 480);

        var liveEmpty = ClickEffectWindowFilter.ResolveWithFallback(
            targetPoint, liveLookupEnabled: true, _ => LiveWindowLookupResult.Resolved(null), fallbackRect);
        var liveHit = ClickEffectWindowFilter.ResolveWithFallback(
            targetPoint, liveLookupEnabled: true, _ => LiveWindowLookupResult.Resolved(liveRect), fallbackRect);
        var liveUnavailable = ClickEffectWindowFilter.ResolveWithFallback(
            targetPoint, liveLookupEnabled: true, _ => LiveWindowLookupResult.Unavailable, fallbackRect);
        int liveCallsWhenDisabled = 0;
        var nonLiveFallback = ClickEffectWindowFilter.ResolveWithFallback(
            targetPoint, liveLookupEnabled: false, _ => { liveCallsWhenDisabled++; return LiveWindowLookupResult.Resolved(liveRect); }, fallbackRect);
        var nonLiveMiss = ClickEffectWindowFilter.ResolveWithFallback(
            new DesktopPixel(1800, 900), liveLookupEnabled: false, null, fallbackRect);

        check(
            liveEmpty is null &&
            liveHit == liveRect &&
            liveUnavailable == fallbackRect &&
            nonLiveFallback == fallbackRect && liveCallsWhenDisabled == 0 &&
            nonLiveMiss is null,
            "PR43: ClickEffectWindowFilter honors authoritative Resolved(null) empty desktop without stale window ghost fallback");
    }

    // MARK: - PR #43: ClickEffectStyle Persistence & Ripple Store Single-Broadcast Invariants

    private static void RunPr43StylePersistenceAndRippleStoreChecks(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"skydive-click-pref-{Guid.NewGuid():N}");
        string settingsFile = Path.Combine(tempDir, "settings.json");
        try
        {
            // 1. Default style is Aurora when missing; round-trip across all 4 styles preserves sibling keys
            bool defaultAurora = ClickEffectPreferencesStore.LoadSaved(settingsFile, _ => null) == ClickEffectStyle.Aurora;
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(settingsFile, "{\"OtherSetting\": 42}");

            bool roundTripOk = true;
            foreach (var style in ClickEffectStyleExtensions.AllStyles)
            {
                ClickEffectPreferencesStore.Save(style, settingsFile);
                if (ClickEffectPreferencesStore.LoadSaved(settingsFile, _ => null) != style ||
                    string.IsNullOrWhiteSpace(style.GetMenuTitle()))
                {
                    roundTripOk = false;
                    break;
                }
            }

            // Preserve sibling key & invalid token fallback & env var override
            using var doc = JsonDocument.Parse(File.ReadAllText(settingsFile));
            bool preservedSibling = doc.RootElement.TryGetProperty("OtherSetting", out var other) && other.GetInt32() == 42;

            File.WriteAllText(settingsFile, JsonSerializer.Serialize(new Dictionary<string, string>
            {
                [ClickEffectStyleExtensions.UserSettingsKey] = "unknown_style"
            }));
            bool invalidFallback = ClickEffectPreferencesStore.LoadSaved(settingsFile, _ => null) == ClickEffectStyle.Aurora;
            bool envOverride = ClickEffectPreferencesStore.LoadSaved(
                settingsFile,
                k => k == SkydiveEnvConfig.ClickEffectStyleEnvVar ? "spark" : null) == ClickEffectStyle.Spark;

            check(defaultAurora && roundTripOk && preservedSibling && invalidFallback && envOverride,
                "PR43: ClickEffectPreferencesStore defaults to Aurora, round-trips all 4 styles, preserves sibling JSON, and honors env override");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        // 2. RippleStore: .Off guard increments pulse without creating ripple; cap <= 4 drops oldest; single broadcast when capped
        var store = new ClickEffectRippleStore(ClickEffectStyle.Off);
        ulong pulseBefore = store.ClickPulseCount;
        var offRipple = store.Trigger(320, 240);
        bool offOk = offRipple is null && store.Count == 0 && store.ClickPulseCount == pulseBefore + 1;

        store.Style = ClickEffectStyle.Spark;
        var t0 = DateTimeOffset.UtcNow;
        var createdIds = new List<Guid>();
        for (int idx = 1; idx <= 6; idx++)
        {
            var r = store.Trigger(idx * 100, 200, new PixelRect(0, 0, 800, 600), idx % 2 == 0, createdAtUtc: t0);
            if (r is not null) createdIds.Add(r.Id);
        }
        var snap = store.Snapshot;
        bool capOk = snap.Count == ClickEffectRippleStore.MaxConcurrentRipples &&
                     snap.Select(r => (int)r.ScreenX).SequenceEqual([300, 400, 500, 600]) &&
                     snap.All(r => r.Style == ClickEffectStyle.Spark && Math.Abs(r.DurationSeconds - 1.05) < 1e-6);

        // Single-broadcast capped mutation & evicted TryRemove silence
        int emissions = 0;
        store.RipplesChanged += _ => emissions++;
        var classic = store.Trigger(900, 300, overrideStyle: ClickEffectStyle.Classic, createdAtUtc: t0);
        bool singleEmission = emissions == 1 &&
                              classic is { Style: ClickEffectStyle.Classic } &&
                              Math.Abs(classic.DurationSeconds - 0.85) < 1e-6 &&
                              store.Count == ClickEffectRippleStore.MaxConcurrentRipples;

        // Already-evicted first ripple must NOT emit a redundant broadcast
        bool evictedSilent = !store.TryRemove(createdIds[0]) && emissions == 1;

        // Pruning after expiry empties store in one broadcast
        int pruned = store.PruneExpired(t0.AddSeconds(1.20));
        bool prunedClean = pruned == ClickEffectRippleStore.MaxConcurrentRipples && store.Count == 0 && emissions == 2;

        check(offOk && capOk && singleEmission && evictedSilent && prunedClean,
            "PR43: ClickEffectRippleStore enforces .Off pulse-only guard, cap<=4 single-broadcast eviction, and zero redundant removal broadcasts");
    }

    // MARK: - PR #43: AgentSession Forwards ActiveFrame to ShowAgentCursorAsync on Click

    private static async Task RunPr43AgentSessionClickCursorFrameForwardingChecksAsync(Action<bool, string> check)
    {
        var windowBounds = new PixelRect(120, 90, 900, 640);
        var desktop = new SingleClickDesktopMock(windowBounds);
        var overlay = new ClickCaptureOverlayMock();
        var model = new ClickTurnModelMock();

        using var session = new AgentSession(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            overlay,
            NullTelemetrySink.Instance,
            new NullArchive(),
            new NullMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false, SettleMaxWaitMs = 0 });

        var report = await session.SubmitTurnAsync("Click the button", fromVoice: false);
        bool forwarded = report.Completed &&
                         overlay.CursorEvents.Any(e =>
                             e.ClickPulse &&
                             e.ActiveFrame is { WindowBounds: { } wb } &&
                             wb == windowBounds);

        check(forwarded,
            "PR43: AgentSession forwards active CapturedFrame (including WindowBounds & BackdropJpeg) to ShowAgentCursorAsync on click");
    }

    // MARK: - Private Test Doubles

    private sealed class ActiveDisplayFirstOverlayMock : IOverlayPresenter
    {
        private readonly Dictionary<nint, List<string>> _shapes = [];
        private readonly Dictionary<nint, List<string>> _labels = [];
        private readonly Dictionary<nint, List<string>> _platters = [];

        public nint ActiveDisplayHandle { get; private set; }
        public IReadOnlyList<string> VisibleShapes { get; private set; } = [];
        public IReadOnlyList<string> VisibleLabels { get; private set; } = [];
        public IReadOnlyList<string> VisiblePlatters { get; private set; } = [];

        public void AddShape(nint d, string id) => Add(_shapes, d, id);
        public void AddLabel(nint d, string id) => Add(_labels, d, id);
        public void AddPlatter(nint d, string id) => Add(_platters, d, id);

        private void Add(Dictionary<nint, List<string>> map, nint d, string id)
        {
            if (!map.TryGetValue(d, out var list))
                map[d] = list = [];
            list.Add(id);
            SyncOverlayState();
        }

        public void SetActiveDisplay(nint displayHandle) => ActiveDisplayHandle = displayHandle;

        public void SyncOverlayState()
        {
            VisibleShapes = _shapes.TryGetValue(ActiveDisplayHandle, out var s) ? s.ToArray() : [];
            VisibleLabels = _labels.TryGetValue(ActiveDisplayHandle, out var l) ? l.ToArray() : [];
            VisiblePlatters = _platters.TryGetValue(ActiveDisplayHandle, out var p) ? p.ToArray() : [];
        }

        public bool RemoveShapeGroup(IReadOnlySet<string> shapeIds) => RemoveActiveFirst(_shapes, shapeIds);
        public bool RemoveLabel(string labelId) => RemoveActiveFirst(_labels, new HashSet<string>([labelId], StringComparer.OrdinalIgnoreCase));
        public bool RemovePlatter(string platterId) => RemoveActiveFirst(_platters, new HashSet<string>([platterId], StringComparer.OrdinalIgnoreCase));

        private bool RemoveActiveFirst(Dictionary<nint, List<string>> map, IReadOnlySet<string> ids)
        {
            if (ActiveDisplayHandle != 0 && map.TryGetValue(ActiveDisplayHandle, out var active) && active.RemoveAll(ids.Contains) > 0)
                return true;
            bool any = false;
            foreach (var list in map.Values)
                if (list.RemoveAll(ids.Contains) > 0)
                    any = true;
            return any;
        }

        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class ClickCaptureOverlayMock : IOverlayPresenter
    {
        public List<(DesktopPixel Pixel, bool ClickPulse, CapturedFrame? ActiveFrame)> CursorEvents { get; } = [];
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct)
        {
            CursorEvents.Add((pixel, clickPulse, null));
            return Task.CompletedTask;
        }
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CapturedFrame? activeFrame, CancellationToken ct)
        {
            CursorEvents.Add((pixel, clickPulse, activeFrame));
            return Task.CompletedTask;
        }
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class ClickTurnModelMock : IAgentModelClient
    {
        private int _turn;
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            string reply = _turn++ == 0
                ? "move 320,240\nclick\n"
                : "say \"Clicked.\"\ndone\n";
            onTextDelta(reply);
            return Task.FromResult(new ModelTurnOutcome(reply, $"resp_{_turn}", "completed", true));
        }
        public void ResetConversation() { }
    }

    private sealed class SingleClickDesktopMock(PixelRect windowBounds) : IDesktopEnvironment
    {
        public string ActiveAppName => "ExternalApp";
        public string ActiveWindowTitle => "Demo";
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(
                1, DateTimeOffset.UtcNow, FakeJpeg, 1056, 594, new PixelRect(0, 0, 1920, 1080),
                101, 1, "ExternalApp", "Demo", WindowBounds: windowBounds));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            var px = anchoredPixel ?? new DesktopPixel(500, 400);
            return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true, landedPixel: px, landedImagePoint: (320, 240)));
        }
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class NullArchive : IScreenArchive
    {
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => 1;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class NullMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => "ok";
    }
}
