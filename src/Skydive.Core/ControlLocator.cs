using System.Text;

namespace Skydive.Core;

public readonly record struct NamedRegion(string Name, PixelRect Bounds);

public enum MatchKind { NotFound, Found, Ambiguous, InvalidQuery }

public readonly record struct ControlMatch(MatchKind Kind, PixelRect Bounds = default);

public static class ControlLocator
{
    public static ControlMatch Find(string query, PixelRect window, IEnumerable<NamedRegion> candidates)
    {
        if (!window.IsValid)
            throw new ArgumentOutOfRangeException(nameof(window));

        string label = Normalize(query);
        if (label.StartsWith("高亮", StringComparison.Ordinal) && label.Length > 2)
            label = label[2..].TrimStart();

        string side = label.Length >= 3 && label[..3] is "左侧的" or "右侧的" or "上方的" or "下方的"
            ? label[..3] : "";
        label = label[side.Length..].TrimStart();
        if (label.Length == 0)
            return new(MatchKind.InvalidQuery);

        PixelRect? match = null;
        foreach (var candidate in candidates)
        {
            var box = candidate.Bounds;
            if (!window.Contains(box) || !InRequestedHalf(side, window, box) ||
                !string.Equals(label, Normalize(candidate.Name), StringComparison.OrdinalIgnoreCase))
                continue;

            if (match.HasValue && match.Value != box)
                return new(MatchKind.Ambiguous);
            match = box;
        }

        return match.HasValue ? new(MatchKind.Found, match.Value) : new(MatchKind.NotFound);
    }

    private static string Normalize(string text) => text.Trim().Normalize(NormalizationForm.FormKC);

    private static bool InRequestedHalf(string side, PixelRect window, PixelRect box) => side switch
    {
        "左侧的" => box.Left + box.Right < window.Left + window.Right,
        "右侧的" => box.Left + box.Right > window.Left + window.Right,
        "上方的" => box.Top + box.Bottom < window.Top + window.Bottom,
        "下方的" => box.Top + box.Bottom > window.Top + window.Bottom,
        _ => true
    };
}
