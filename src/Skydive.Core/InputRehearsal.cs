namespace Skydive.Core;

public readonly record struct RehearsalFrame(nint WindowId, long FrameId, int Width, int Height);

// Local, single-threaded simulation. Neither the plan nor its output is an input dispatcher.
public sealed class InputRehearsal
{
    private enum Kind { Move, Click, Hold, Release, Text, Return }
    private readonly record struct Step(Kind Kind, string Label);

    private readonly RehearsalFrame _frame;
    private readonly Queue<Step> _steps = new();

    public bool HoldingLeft { get; private set; }
    public bool Finished => _steps.Count == 0;
    public bool NeedsConfirmation => _steps.TryPeek(out var step) && step.Kind == Kind.Return;

    public InputRehearsal(RehearsalFrame frame, string script)
    {
        if (frame.WindowId == 0 || frame.FrameId <= 0 || frame.Width <= 0 || frame.Height <= 0)
            throw new AssistantException("演练窗口或画面无效。");
        if (script.Length > 32_768)
            throw new AssistantException("演练内容过长。");
        _frame = frame;
        var pointer = new WirePointer(frame.Width, frame.Height);
        Kind? previous = null;
        bool dragging = false;
        using var reader = new StringReader(script);
        while (reader.ReadLine() is { } raw)
        {
            string line = raw.TrimStart();
            if (line.Length == 0) continue;
            if (_steps.Count >= 16) throw new AssistantException("每次演练最多 16 步。");
            if (previous == Kind.Return)
                throw new AssistantException("回车只能作为最后一步，不能重复提交。");

            Step step;
            if (line.StartsWith("text ", StringComparison.Ordinal))
            {
                if (dragging) throw InvalidDrag();
                string literal = line[5..];
                ValidateText(literal);
                step = new(Kind.Text, $"文字「{literal}」");
            }
            else if (line.TrimEnd() == "press return")
            {
                if (previous != Kind.Text)
                    throw new AssistantException("回车必须紧接一条 text，并单独确认。");
                step = new(Kind.Return, "回车（已单独确认）");
            }
            else if (line.TrimEnd() == "hold left")
            {
                if (dragging || previous != Kind.Move) throw InvalidDrag();
                dragging = true;
                step = new(Kind.Hold, "模拟按住左键");
            }
            else if (line.TrimEnd() == "release")
            {
                if (!dragging || previous != Kind.Move) throw InvalidDrag();
                dragging = false;
                step = new(Kind.Release, "模拟释放左键");
            }
            else
            {
                var point = pointer.Read(line);
                bool move = point.Kind == HintKind.Move;
                if (dragging && !move) throw InvalidDrag();
                step = new(move ? Kind.Move : Kind.Click, $"{line.TrimEnd()} → ({point.X}, {point.Y})");
            }
            _steps.Enqueue(step);
            previous = step.Kind;
        }
        if (dragging) throw InvalidDrag();
        if (Finished) throw new AssistantException("请填写演练指令。");
    }

    public string Advance(RehearsalFrame? current, bool confirmReturn = false, CancellationToken cancellation = default)
    {
        bool succeeded = false;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (current != _frame) throw new AssistantException("窗口失焦或画面已变化，请重新演练。");
            if (!_steps.TryPeek(out var step)) throw new AssistantException("演练已结束。");
            if (confirmReturn != (step.Kind == Kind.Return))
                throw new AssistantException("只可在回车这一步单独确认提交。");

            _steps.Dequeue();
            if (step.Kind == Kind.Hold) HoldingLeft = true;
            if (step.Kind == Kind.Release) ReleaseLeft();
            succeeded = true;
            return step.Label;
        }
        finally
        {
            if (!succeeded) Stop();
        }
    }

    public bool Stop()
    {
        _steps.Clear();
        return ReleaseLeft();
    }

    private bool ReleaseLeft()
    {
        if (!HoldingLeft) return false;
        HoldingLeft = false;
        return true;
    }

    private static void ValidateText(string literal)
    {
        if (string.IsNullOrWhiteSpace(literal) || literal.Length > 4096)
            throw new AssistantException("文字不能为空，且不得超过 4096 个 UTF-16 单元。");
        for (int i = 0; i < literal.Length; i++)
        {
            if (char.IsControl(literal[i]) || literal[i] is '\u2028' or '\u2029')
                throw new AssistantException("文字不得包含控制字符或换行。");
            if (!char.IsSurrogate(literal[i])) continue;
            if (!char.IsSurrogatePair(literal, i))
                throw new AssistantException("文字包含不完整的 UTF-16 代理对。");
            i++;
        }
    }

    private static AssistantException InvalidDrag() =>
        new("拖动必须按 move、hold left、move、release 配对，期间只能移动。");
}
