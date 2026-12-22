using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Skydive.Core;

public sealed class AssistantException(string message) : Exception(message) { }

public enum HintKind { Move, LeftClick, RightClick, MiddleClick, DoubleClick }

public readonly record struct PictureHint(double X, double Y, HintKind Kind);

public sealed record AssistantReply(string Text, PictureHint? Hint = null);

// This is a decoder for suggestions on a frozen image, never an input dispatcher.
internal sealed class WirePreview(int width, int height)
{
    private readonly StringBuilder _line = new();
    private readonly StringBuilder _answer = new();
    private PictureHint? _hint;
    private int _points;
    private bool _done;

    public string Text => _answer.ToString();

    public void Append(string delta)
    {
        foreach (var ch in delta)
        {
            if (ch is '\n' or '\r')
                FinishLine();
            else
                _line.Append(ch);
        }
    }

    public AssistantReply Complete()
    {
        FinishLine();
        if (!_done || string.IsNullOrWhiteSpace(Text))
            throw new AssistantException("图文回答缺少正文或结束标记，未显示位置建议。");
        return new AssistantReply(Text, _hint);
    }

    private void FinishLine()
    {
        if (_line.Length == 0) return;
        string line = _line.ToString().Trim();
        _line.Clear();
        if (line.Length == 0) return;
        if (_done) throw InvalidLine();
        if (line == "done")
        {
            _done = true;
            return;
        }
        if (line.StartsWith("say ", StringComparison.Ordinal))
        {
            string? text = JsonSerializer.Deserialize<string>(line.AsSpan(4));
            if (string.IsNullOrWhiteSpace(text)) throw InvalidLine();
            if (_answer.Length > 0) _answer.Append('\n');
            _answer.Append(text);
            return;
        }

        string[] tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var kind = tokens switch
        {
            ["move", _, _] => HintKind.Move,
            ["click", _, _] or ["click", _, _, "left"] => HintKind.LeftClick,
            ["click", _, _, "right"] => HintKind.RightClick,
            ["click", _, _, "middle"] => HintKind.MiddleClick,
            ["click", _, _, "double"] => HintKind.DoubleClick,
            _ => throw InvalidLine()
        };
        if (++_points > 16)
            throw new AssistantException("本次位置建议超过上限。");
        double x = Number(tokens[1]), y = Number(tokens[2]);
        bool relativeX = tokens[1][0] is '+' or '-';
        bool relativeY = tokens[2][0] is '+' or '-';
        if (relativeX || relativeY)
        {
            if (_hint is not { } anchor)
                throw new AssistantException("相对位移缺少本图内的起点，不能猜测鼠标位置。");
            if (relativeX) x += anchor.X;
            if (relativeY) y += anchor.Y;
        }
        else if (x <= 1 && y <= 1 && (x is > 0 and < 1 || y is > 0 and < 1))
        {
            x *= width;
            y *= height;
        }

        if (x < 0 || x >= width || y < 0 || y >= height)
            throw new AssistantException("建议位置超出了本次图片的范围。");
        _hint = new PictureHint(x, y, kind);
    }

    private static double Number(string token)
    {
        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (!double.TryParse(token, style, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
            throw InvalidLine();
        return value;
    }

    private static AssistantException InvalidLine() =>
        new("图文回答包含不支持的 Wire 指令或参数。本次未执行任何桌面操作。");
}
