using Skydive.Core;

namespace Skydive.Core.Tests;

internal static class V166InputIsolationAndOverlayScopeTests
{
    public static void Run(Action<bool, string> check)
    {
        TestPhysicalModifierScrollConflictAndReleaseParity(check);
        TestStrictPidSemanticKeysAndLiveHoverTargets(check);
        TestCanvasAndClearSelectorFailClosedHardening(check);
    }

    private static void TestPhysicalModifierScrollConflictAndReleaseParity(Action<bool, string> check)
    {
        double now = 10.0;
        var input = new PhysicalInputGate(new PhysicalQuietPeriods(300, 500, 600), () => now);

        // 1. Bare modifier press+release leaves zero fence.
        input.ObserveKey(0xA2, down: true, modifier: true);
        input.ObserveKey(0xA2, down: false, modifier: true);
        bool bareClean = input.Current is null;

        // 2. Physically held Ctrl MUST conflict with Scroll (preventing Ctrl+Wheel -> Zoom) and MouseButton/Keyboard!
        input.ObserveKey(0xA2, down: true, modifier: true);
        var scrollConflict = input.Conflict(CommandInputScope.Scroll);
        bool scrollBlockedOnHold = scrollConflict is { Scope: PhysicalInputScope.Keyboard, Reason: "modifier_hold" };

        // 3. Even when a Keyboard fence already exists (e.g. non-modifier key down while Ctrl remains held),
        //    Scroll MUST remain blocked until Ctrl is released!
        now += 0.1;
        input.ObserveKey(0x41, down: true, modifier: false);
        input.ObserveKey(0x41, down: false, modifier: false);
        var scrollBlockedUnderKeyboardFence = input.Conflict(CommandInputScope.Scroll);

        // 4. Once Ctrl is released, the remaining Keyboard fence still permits plain Scroll!
        now += 0.1;
        input.ObserveKey(0xA2, down: false, modifier: true);
        var scrollAllowedAfterRelease = input.Conflict(CommandInputScope.Scroll);
        var mouseStillBlocked = input.Conflict(CommandInputScope.MouseButton);

        check(bareClean &&
              scrollBlockedOnHold &&
              scrollBlockedUnderKeyboardFence is not null &&
              scrollAllowedAfterRelease is null &&
              mouseStillBlocked is not null,
            "v1.66 #178: Physically held modifier conflicts with Scroll (preventing Ctrl+Wheel zoom) even under an existing Keyboard fence, and releases cleanly on modifier UP");
    }

    private static void TestStrictPidSemanticKeysAndLiveHoverTargets(Action<bool, string> check)
    {
        // Strict desktop PID separation across Shape, Platter, and Drawing/Ink Labels; shared namespace on Canvas!
        var shapeA = DrawnShapeSemanticKey.Create("badge", null, 101, 6101);
        var shapeB = DrawnShapeSemanticKey.Create("badge", null, 101, 7202);
        var shapeCanvasA = DrawnShapeSemanticKey.Create("badge", "board", 101, 6101);
        var shapeCanvasB = DrawnShapeSemanticKey.Create("badge", "board", 101, 7202);

        var platterA = GlassPlatterSemanticKey.Create("card", null, 101, 6101);
        var platterB = GlassPlatterSemanticKey.Create("card", null, 101, 7202);
        var platterCanvasA = GlassPlatterSemanticKey.Create("card", "board", 101, 6101);
        var platterCanvasB = GlassPlatterSemanticKey.Create("card", "board", 101, 7202);

        var labelDrawA = FloatingLabelSemanticKey.Create(FloatingLabelSource.Drawing, "note", null, 101, 6101);
        var labelDrawB = FloatingLabelSemanticKey.Create(FloatingLabelSource.Drawing, "note", null, 101, 7202);
        var labelInkA = FloatingLabelSemanticKey.Create(FloatingLabelSource.Ink, "note", null, 101, 6101);
        var labelCanvasA = FloatingLabelSemanticKey.Create(FloatingLabelSource.Drawing, "note", "board", 101, 6101);
        var labelCanvasB = FloatingLabelSemanticKey.Create(FloatingLabelSource.Drawing, "note", "board", 101, 7202);

        bool keysOk =
            shapeA != shapeB && shapeCanvasA == shapeCanvasB &&
            platterA != platterB && platterCanvasA == platterCanvasB &&
            labelDrawA != labelDrawB && labelDrawA != labelInkA && labelCanvasA == labelCanvasB;

        // Live instance / display / owner verification for Label & Platter hover targets
        var inst1 = new object();
        var inst2 = new object();
        var liveLabel = new InkCloseLabelDescriptor("same", "Hello", 120, 120, 16, true, true, 101, FloatingLabelSource.Drawing, 6101, inst1);
        var replacedLabel = liveLabel with { Instance = inst2 };
        var otherDisplayLabel = liveLabel with { DisplayHandle = 202 };
        var otherOwnerLabel = liveLabel with { OwnerPid = 7202 };

        var displayRect = new OverlayRect(0, 0, 1280, 720);
        var hitLabel = InkCloseHitTester.HitTest(new OverlayPoint(135, 130), [], [liveLabel], displayRect);
        bool labelLiveOk =
            hitLabel is { Kind: InkCloseTargetKind.Label, DisplayHandle: 101, OwnerPid: 6101 } &&
            InkCloseHitTester.IsLiveLabelTarget(hitLabel, [liveLabel]) &&
            !InkCloseHitTester.IsLiveLabelTarget(hitLabel, [replacedLabel]) &&
            !InkCloseHitTester.IsLiveLabelTarget(hitLabel, [otherDisplayLabel]) &&
            !InkCloseHitTester.IsLiveLabelTarget(hitLabel, [otherOwnerLabel]);

        var pInst1 = new object();
        var pInst2 = new object();
        var livePlatter = new InkClosePlatterDescriptor("card", new OverlayRect(100, 100, 300, 160), 101, 6101, pInst1);
        var replacedPlatter = livePlatter with { Instance = pInst2 };
        var otherDisplayPlatter = livePlatter with { DisplayHandle = 202 };
        var otherOwnerPlatter = livePlatter with { OwnerPid = 7202 };
        var hitPlatter = InkCloseHitTester.HitTest(new OverlayPoint(200, 150), [], [], displayRect, platters: [livePlatter]);
        var hitReplacedPlatter = InkCloseHitTester.HitTest(new OverlayPoint(200, 150), [], [], displayRect, platters: [replacedPlatter]);
        bool platterLiveOk =
            hitPlatter is { Kind: InkCloseTargetKind.Platter, DisplayHandle: 101, OwnerPid: 6101 } &&
            InkCloseHitTester.IsLivePlatterTarget(hitPlatter, [livePlatter]) &&
            !InkCloseHitTester.IsLivePlatterTarget(hitPlatter, [replacedPlatter]) &&
            !InkCloseHitTester.IsLivePlatterTarget(hitPlatter, [otherDisplayPlatter]) &&
            !InkCloseHitTester.IsLivePlatterTarget(hitPlatter, [otherOwnerPlatter]) &&
            hitReplacedPlatter is not null &&
            !InkCloseHitTester.IsSameTarget(hitPlatter, hitReplacedPlatter);

        check(keysOk && labelLiveOk && platterLiveOk,
            $"v1.66 #141: Strict desktop PID semantic keys and instance/display/owner live hover validation hold across shapes, labels, and platters (keys={keysOk}, label={labelLiveOk}, platter={platterLiveOk})");
    }

    private static void TestCanvasAndClearSelectorFailClosedHardening(Action<bool, string> check)
    {
        static bool RejectsWire(string line)
        {
            try
            {
                _ = SkydiveWireProtocol.ParseLine(line);
                return false;
            }
            catch (AssistantException)
            {
                return true;
            }
        }

        static bool RejectsAppJson(string json)
        {
            try
            {
                _ = SkydiveWireProtocol.ParseAppActionJson(json);
                return false;
            }
            catch (AssistantException)
            {
                return true;
            }
        }

        string[] invalidWireLines =
        [
            "canvas \"clear\"",
            "canvas \"close\"",
            "canvas clear id \"\"",
            "canvas clear \"   \"",
            "{\"command\":\"clear\",\"id\":\"   \"}",
            "{\"command\":\"clear\",\"id\":123}",
            "{\"command\":\"clear\",\"canvas\":\"   \"}"
        ];

        string[] invalidAppJsonLines =
        [
            "{\"command\":\"canvas\",\"operation\":\"clear\",\"canvasId\":\"board1\"}",
            "{\"command\":\"canvas\",\"operation\":\"clear\",\"id\":\"   \"}"
        ];

        bool allRejected = invalidWireLines.All(RejectsWire) && invalidAppJsonLines.All(RejectsAppJson);

        // Legal commands preserve exact semantics.
        var bareClear = SkydiveWireProtocol.ParseLine("clear");
        var clearAll = SkydiveWireProtocol.ParseLine("clear all");
        var clearIdAll = SkydiveWireProtocol.ParseLine("clear id all");
        var clearCanvasBoard = SkydiveWireProtocol.ParseLine("canvas clear id board1");
        var clearItemOnBoard = SkydiveWireProtocol.ParseLine("canvas board1 clear id badge");
        var jsonCanvasClear = SkydiveWireProtocol.ParseAppActionJson("{\"command\":\"canvas\",\"operation\":\"clear\",\"canvas_id\":\"board1\"}");

        bool legalOk =
            bareClear.Action is ClearOverlayAction { ActiveDesktopOnly: true, TargetId: null } &&
            clearAll.Action is ClearOverlayAction { Scope: "all", ActiveDesktopOnly: false, TargetId: null } &&
            clearIdAll.Action is ClearOverlayAction { TargetId: "all", CanvasId: null } &&
            clearCanvasBoard.Action is CanvasAction { Operation: "clear", Id: "board1", ExplicitId: true } &&
            clearItemOnBoard.Action is ClearOverlayAction { TargetId: "badge", CanvasId: "board1" } &&
            jsonCanvasClear.Action is CanvasAction { Operation: "clear", Id: "board1", ExplicitId: true };

        check(allRejected && legalOk,
            $"v1.66 #141: Malformed/quoted/misspelled clear & canvas selectors fail closed while preserving legal clear/canvas semantics (allRejected={allRejected}, legalOk={legalOk})");
    }
}
