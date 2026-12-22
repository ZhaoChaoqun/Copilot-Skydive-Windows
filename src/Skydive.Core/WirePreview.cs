using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Skydive.Core;

public sealed class AssistantException(string message) : Exception(message) { }

public enum HintKind { Move, LeftClick, RightClick, MiddleClick }

public readonly record struct PictureHint(double X, double Y, HintKind Kind, double? Speed = null);

public sealed record AssistantReply(string Text)
{
    public IReadOnlyList<PictureHint> Hints { get; init; } = [];
    public PictureHint? Hint => Hints.Count == 0 ? null : Hints[^1];
}

// This is a decoder for suggestions on a frozen image, never an input dispatcher.
internal sealed class WirePreview(int width, int height)
{
    private readonly StringBuilder _line = new();
    private readonly StringBuilder _answer = new();
    private readonly WirePointer _pointer = new(width, height);
    private readonly List<PictureHint> _hints = [];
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
        return new AssistantReply(Text) { Hints = _hints.ToArray() };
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

        if (_hints.Count >= 16)
            throw new AssistantException("本次位置建议超过上限。");
        var point = _pointer.Read(line);
        _hints.Add(new PictureHint(point.X, point.Y, point.Kind, point.Speed));
    }

    private static AssistantException InvalidLine() =>
        new("图文回答包含不支持的 Wire 指令或参数。本次未执行任何桌面操作。");
}

// One parser per frozen image or local rehearsal. Never consult the desktop cursor.
internal sealed class WirePointer(int width, int height)
{
    private (double X, double Y)? _anchor;

    public (double X, double Y, HintKind Kind, double? Speed) Read(string line)
    {
        string[] tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens is ["click", ..])
        {
            var kind = tokens switch
            {
                ["click"] or ["click", "left"] => HintKind.LeftClick,
                ["click", "right"] => HintKind.RightClick,
                ["click", "middle"] => HintKind.MiddleClick,
                _ => throw InvalidLine()
            };
            if (_anchor is not { } last)
                throw new AssistantException("点击前必须先在同一张图上移动到目标。");
            return (last.X, last.Y, kind, null);
        }

        if (tokens is not ["move", _, ..]) throw InvalidLine();
        string horizontal, vertical;
        double? speed;
        if (tokens[1].Contains(','))
        {
            if (tokens.Length > 3 || tokens[1].Split(',') is not [var first, var second])
                throw InvalidLine();
            (horizontal, vertical) = (first, second);
            speed = tokens.Length == 3 ? Number(tokens[2]) : null;
        }
        else
        {
            if (tokens.Length is not (3 or 4)) throw InvalidLine();
            (horizontal, vertical) = (tokens[1], tokens[2]);
            speed = tokens.Length == 4 ? Number(tokens[3]) : null;
        }
        if (speed is < 1) throw new AssistantException("移动速度必须是大于或等于 1 的有限数字。");
        double x = Number(horizontal), y = Number(vertical);
        bool relativeX = horizontal[0] is '+' or '-';
        bool relativeY = vertical[0] is '+' or '-';
        if (relativeX || relativeY)
        {
            if (_anchor is not { } anchor)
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
        _anchor = (x, y);
        return (x, y, HintKind.Move, speed);
    }

    private static double Number(string token)
    {
        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (token.Contains('\0') || !double.TryParse(token, style, CultureInfo.InvariantCulture, out double value) ||
            !double.IsFinite(value))
            throw InvalidLine();
        return value;
    }

    private static AssistantException InvalidLine() =>
        new("不支持的指令或参数。请使用 move X,Y [速度] 或不带坐标的 click [left|right|middle]。");
}
