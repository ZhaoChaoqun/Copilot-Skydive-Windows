namespace Skydive.Core;

/// <summary>
/// Pure policy helpers that distinguish real voice commands / barge-in speech from
/// empty transcripts, punctuation-only fragments, and short ambient filler interjections (e.g. "Uh.", "嗯").
/// </summary>
public static class VoiceBargeInPolicy
{
    private static readonly char[] TrimPunctuation =
    [
        '.', ',', '!', '?', '。', '，', '！', '？', '…', '、', ';', ':'
    ];

    private static readonly HashSet<string> FillerInterjections = new(StringComparer.OrdinalIgnoreCase)
    {
        "uh", "um", "erm", "er", "ah", "eh", "hm", "hmm", "mm", "mhm", "huh", "oh",
        "嗯", "呃", "啊", "哦", "唔", "额"
    };

    public static string Normalize(string? transcript)
    {
        if (string.IsNullOrWhiteSpace(transcript))
            return string.Empty;

        string trimmed = transcript.Trim();
        while (trimmed.Length > 0)
        {
            string next = trimmed.Trim(TrimPunctuation).Trim();
            if (next.Length == trimmed.Length)
                break;
            trimmed = next;
        }

        return trimmed;
    }

    public static bool ShouldInterruptActiveTurn(string? transcript, bool isFinal)
    {
        _ = isFinal;
        string normalized = Normalize(transcript);
        if (normalized.Length == 0)
            return false;

        return !FillerInterjections.Contains(normalized);
    }

    public static bool ShouldDropNoiseFinalTranscript(string? transcript, bool hasActiveTurn = false)
    {
        string normalized = Normalize(transcript);
        if (normalized.Length == 0)
            return true;

        return hasActiveTurn && FillerInterjections.Contains(normalized);
    }
}
