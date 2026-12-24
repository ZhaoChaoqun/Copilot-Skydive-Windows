namespace Skydive.Core;

public enum TranscriptHudPhase
{
    Hidden,
    ListeningPartial,
    Transcribing,
    Acknowledged
}

public readonly record struct TranscriptHudSnapshot(
    TranscriptHudPhase Phase,
    string Text,
    string Source,
    ulong Revision)
{
    public bool IsVisible => Phase != TranscriptHudPhase.Hidden && !string.IsNullOrEmpty(Text);
}

/// <summary>
/// Dedicated lightweight leaf observable for immediate <c>&lt;200ms</c> live voice transcript &amp; turn
/// acknowledgement HUD feedback (<c>TTFAcknowledge</c>), completely isolated from top-level
/// <see cref="AgentHudSnapshot"/> so rapid partial ASR updates never trigger broad HUD invalidation fanout
/// (aligned 1:1 with macOS PR #50 <c>TranscriptHUDModel</c>).
/// </summary>
public sealed class TranscriptHudModel
{
    public const int MaxDisplayCharacters = 48;

    private readonly object _gate = new();
    private TranscriptHudPhase _phase = TranscriptHudPhase.Hidden;
    private string _text = string.Empty;
    private string _source = "voice";
    private ulong _revision;

    public event Action<TranscriptHudSnapshot>? Changed;

    public TranscriptHudPhase Phase { get { lock (_gate) return _phase; } }
    public string Text { get { lock (_gate) return _text; } }
    public string Source { get { lock (_gate) return _source; } }
    public ulong Revision { get { lock (_gate) return _revision; } }

    public bool IsVisible
    {
        get
        {
            lock (_gate)
                return _phase != TranscriptHudPhase.Hidden && !string.IsNullOrEmpty(_text);
        }
    }

    public TranscriptHudSnapshot Snapshot
    {
        get
        {
            lock (_gate)
                return new TranscriptHudSnapshot(_phase, _text, _source, _revision);
        }
    }

    /// <summary>
    /// Collapses newlines and runs of Unicode whitespace into a single clean HUD snippet capped at
    /// <paramref name="maxCharacters"/> so live updates never cause multi-line expansion or layout jitter.
    /// </summary>
    public static string FormatSnippet(string? raw, int maxCharacters = MaxDisplayCharacters)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string[] parts = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return string.Empty;

        string collapsed = string.Join(' ', parts);
        int limit = Math.Max(2, maxCharacters);
        if (collapsed.Length <= limit)
            return collapsed;
        return collapsed[..(limit - 1)] + "…";
    }

    public bool ShowListeningPartial(string? rawText)
    {
        string snippet = FormatSnippet(rawText);
        if (snippet.Length == 0)
        {
            lock (_gate)
            {
                if (_phase != TranscriptHudPhase.ListeningPartial)
                    return false;
            }
            return Clear();
        }

        TranscriptHudSnapshot snap;
        lock (_gate)
        {
            if (_phase == TranscriptHudPhase.ListeningPartial &&
                string.Equals(_text, snippet, StringComparison.Ordinal) &&
                string.Equals(_source, "voice", StringComparison.Ordinal))
            {
                return false;
            }

            _phase = TranscriptHudPhase.ListeningPartial;
            _text = snippet;
            _source = "voice";
            unchecked { _revision++; }
            snap = new TranscriptHudSnapshot(_phase, _text, _source, _revision);
        }

        Changed?.Invoke(snap);
        return true;
    }

    public bool ShowTranscribing(string? partialText = null)
    {
        string formatted = FormatSnippet(partialText);
        string display = formatted.Length == 0 ? "转写中…" : formatted;

        TranscriptHudSnapshot snap;
        lock (_gate)
        {
            if (_phase == TranscriptHudPhase.Transcribing &&
                string.Equals(_text, display, StringComparison.Ordinal) &&
                string.Equals(_source, "voice", StringComparison.Ordinal))
            {
                return false;
            }

            _phase = TranscriptHudPhase.Transcribing;
            _text = display;
            _source = "voice";
            unchecked { _revision++; }
            snap = new TranscriptHudSnapshot(_phase, _text, _source, _revision);
        }

        Changed?.Invoke(snap);
        return true;
    }

    public bool ShowAcknowledged(string? rawText, string source)
    {
        string snippet = FormatSnippet(rawText);
        if (snippet.Length == 0)
            return false;

        string resolvedSource = string.IsNullOrWhiteSpace(source) ? "voice" : source.Trim();
        TranscriptHudSnapshot snap;
        lock (_gate)
        {
            _phase = TranscriptHudPhase.Acknowledged;
            _text = snippet;
            _source = resolvedSource;
            unchecked { _revision++; }
            snap = new TranscriptHudSnapshot(_phase, _text, _source, _revision);
        }

        Changed?.Invoke(snap);
        return true;
    }

    public bool ClearIfAcknowledged()
    {
        lock (_gate)
        {
            if (_phase != TranscriptHudPhase.Acknowledged)
                return false;
        }
        return Clear();
    }

    public bool Clear()
    {
        TranscriptHudSnapshot snap;
        lock (_gate)
        {
            if (_phase == TranscriptHudPhase.Hidden && _text.Length == 0)
                return false;

            _phase = TranscriptHudPhase.Hidden;
            _text = string.Empty;
            unchecked { _revision++; }
            snap = new TranscriptHudSnapshot(_phase, _text, _source, _revision);
        }

        Changed?.Invoke(snap);
        return true;
    }
}
