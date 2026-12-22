using Skydive.Core;

internal static class InputRehearsalTests
{
    public static void Run(Action<bool, string> check)
    {
        var frame = new RehearsalFrame(21, 3, 640, 360);
        void Reject(Action attempt, string message)
        {
            try
            {
                attempt();
                check(false, message);
            }
            catch (AssistantException) { check(true, message); }
        }

        const string path = @"C:\new\tools\notes  中文 🚀  ";
        var text = new InputRehearsal(frame, "text " + path);
        check(text.Advance(frame) == $"文字「{path}」" && text.Finished && !text.NeedsConfirmation,
            "literal backslashes, spaces and non-BMP characters; text never implies return");
        string exact = new string('a', 4094) + "🚀";
        var submit = new InputRehearsal(frame, $"text {exact}\r\npress return");
        check(submit.Advance(frame) == $"文字「{exact}」" && submit.NeedsConfirmation,
            "4096 UTF-16 units accepted, return pending");
        submit.Advance(frame, confirmReturn: true);
        Reject(() => submit.Advance(frame, confirmReturn: true), "confirmed return cannot be replayed");
        var pending = new InputRehearsal(frame, "text first\npress return");
        pending.Advance(frame);
        Reject(() => pending.Advance(frame), "return cannot use the text step's authorization");
        Reject(() => pending.Advance(frame, true), "failed plan cannot be resumed");
        var stale = new InputRehearsal(frame, "text first\npress return");
        stale.Advance(frame);
        Reject(() => stale.Advance(frame with { FrameId = 4 }, true), "confirmation cannot cross frames");

        foreach (string script in new[]
        {
            "text " + exact + "x", "text ", "text a\0b", "text \uD83D", "text \uDE80", "text \uD83Dx",
            "type hello", "type_text hello", "type_submit hi", "type_and_submit hi", "press return",
            "text x\npress enter", "text x\npress return\npress return", "text x\npress return\ntext y",
            "click", "move +1,+2", "move 1 2\nclick double", "move 1 2\nclick 4 5", "move 1 2\nsay \"ok\"",
            "hold left", "release", "move 1 2\nhold left\nrelease", "move 1 2\nhold left\nmove 3 4",
            "move 1 2\nhold left\nhold left\nmove 3 4\nrelease", "move 1 2\nhold left\nclick\nmove 3 4\nrelease",
            "move 1 2\nhold left\nmove 3 4\ntext x\nrelease", "move 1 2\nhold left\nmove 3 4\nrelease\nrelease"
        })
            Reject(() => new InputRehearsal(frame, script), "reject invalid script before the first step");

        var clicks = new InputRehearsal(frame, "move 5,6 1\nclick\nclick");
        clicks.Advance(frame);
        string first = clicks.Advance(frame);
        check(!clicks.Finished && clicks.Advance(frame) == first && clicks.Finished,
            "identical click lines consume two distinct steps");

        InputRehearsal Held()
        {
            var plan = new InputRehearsal(frame, "move 10,10\nhold left\nmove +4 -2\nrelease");
            plan.Advance(frame);
            plan.Advance(frame);
            check(plan.HoldingLeft, "only an explicit hold acquires the simulated button");
            return plan;
        }

        var drag = Held();
        check(drag.Advance(frame).EndsWith("(14, 8)") && drag.HoldingLeft, "drag keeps its image anchor");
        drag.Advance(frame);
        check(drag.Finished && !drag.HoldingLeft && !drag.Stop(), "normal release has no extra cleanup");
        var stopped = Held();
        check(stopped.Stop() && !stopped.Stop() && stopped.Finished, "stop releases exactly once");
        foreach (RehearsalFrame? current in new RehearsalFrame?[]
        {
            null, frame with { WindowId = 22 }, frame with { FrameId = 4 }, frame with { Width = 320 }
        })
        {
            var interrupted = Held();
            Reject(() => interrupted.Advance(current), "focus, window or frame change invalidates drag");
            check(interrupted.Finished && !interrupted.HoldingLeft && !interrupted.Stop(), "interruption cleans up");
            Reject(() => interrupted.Advance(frame), "returning to the old window cannot revive a drag");
        }

        var failed = Held();
        Reject(() => failed.Advance(frame, confirmReturn: true), "cannot preauthorize a future return");
        check(failed.Finished && !failed.HoldingLeft, "failure clears held state and pending steps");
        var cancelled = Held();
        try
        {
            cancelled.Advance(frame, cancellation: new CancellationToken(true));
            check(false, "cancelled drag advanced");
        }
        catch (OperationCanceledException)
        {
            check(cancelled.Finished && !cancelled.HoldingLeft && !cancelled.Stop(), "cancel releases once");
        }
    }
}
