using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Skydive.Core;

/// <summary>
/// Coarse session lifecycle state tracked by the single-track voice orchestrator
/// (aligned 1:1 with macOS PR #196 <c>VoiceRouterState</c>).
/// </summary>
public enum VoiceRouterState
{
    Idle,
    Running,
    ConfirmPending
}

/// <summary>
/// 3-class pure-text speech gate outcome emitted by <see cref="LocalDecisionSidecar"/> and
/// <see cref="CloudDecisionSidecar"/> (aligned 1:1 with macOS PR #196 <c>VoiceRouteDecision</c>:
/// <c>wait</c> / <c>chat</c> / <c>run</c>, zero voice-side <c>.stop</c>/<c>.redirect</c>).
/// </summary>
public enum SemanticVoiceRouteDecision
{
    Wait,
    Chat,
    Run
}

/// <summary>
/// Streaming speaker hint produced by sliding-window CAM++ evaluation and consumed by the
/// 3-class speech gate (aligned 1:1 with macOS PR #196 <c>LiveSpeakerHint</c>).
/// </summary>
public enum LiveSpeakerHint
{
    Owner,
    Other,
    Overlap,
    Unknown
}

public static class VoiceSemanticRouterExtensions
{
    public static readonly SemanticVoiceRouteDecision[] AllDecisions =
    [
        SemanticVoiceRouteDecision.Wait,
        SemanticVoiceRouteDecision.Chat,
        SemanticVoiceRouteDecision.Run
    ];

    public static string ToWireValue(this VoiceRouterState state) => state switch
    {
        VoiceRouterState.Idle => "idle",
        VoiceRouterState.Running => "running",
        VoiceRouterState.ConfirmPending => "confirm_pending",
        _ => "idle"
    };

    /// <summary>
    /// Exact lowercase single-token label scored by <c>llama-server</c> (<c>wait</c>/<c>chat</c>/<c>run</c>).
    /// </summary>
    public static string ToSemanticTokenLabel(this SemanticVoiceRouteDecision decision) => decision switch
    {
        SemanticVoiceRouteDecision.Wait => "wait",
        SemanticVoiceRouteDecision.Chat => "chat",
        SemanticVoiceRouteDecision.Run => "run",
        _ => "wait"
    };

    public static string ToWireValue(this LiveSpeakerHint hint) => hint switch
    {
        LiveSpeakerHint.Owner => "owner",
        LiveSpeakerHint.Other => "other",
        LiveSpeakerHint.Overlap => "overlap",
        LiveSpeakerHint.Unknown => "unknown",
        _ => "unknown"
    };
}

/// <summary>
/// Pure-text input payload evaluated by the 1-slot 3-class local speech gate
/// (aligned 1:1 with macOS PR #196 <c>VoiceRouterInput</c>).
/// </summary>
public sealed record VoiceRouterInput(
    string Text = "",
    LiveSpeakerHint LiveSpeaker = LiveSpeakerHint.Unknown);

/// <summary>
/// Routing decision, full 3-class normalized probabilities (empty on cancellation/fallback),
/// measured latency, and optional short-circuit / fallback reason.
/// </summary>
public sealed record VoiceRouterVerdict(
    SemanticVoiceRouteDecision Decision,
    IReadOnlyDictionary<SemanticVoiceRouteDecision, double> Probabilities,
    double LatencyMs,
    string? ShortCircuitedReason = null)
{
    public bool IsFallback =>
        ShortCircuitedReason is not null &&
        ShortCircuitedReason.StartsWith("fallback:", StringComparison.Ordinal);
}

/// <summary>
/// Bounded FIFO buffer holding recent ambient / side-chat utterances (<c>chat</c> / non-owner speech)
/// for optional Tier-2 read-only background context without mutating Tier-1 KV prefixes
/// (aligned 1:1 with macOS PR #187 <c>RouterRecentAmbientBuffer</c>).
/// Coexists cleanly with the legacy 15 s <see cref="RecentAmbientBuffer"/> in <c>VoiceAdmissionPolicy.cs</c>.
/// </summary>
public sealed class RouterRecentAmbientBuffer
{
    public const int DefaultMaxEntries = 3;
    public const int DefaultMaxTotalChars = 200;
    public const double DefaultTtlSeconds = 90.0;

    public sealed record Entry(string Text, LiveSpeakerHint Speaker, double CapturedAt, string? UtteranceId = null);

    private readonly object _sync = new();
    private readonly Func<double> _clock;
    private readonly List<Entry> _entries = [];

    public int MaxEntries { get; }
    public int MaxTotalChars { get; }
    public double TtlSeconds { get; }

    public RouterRecentAmbientBuffer(
        int maxEntries = DefaultMaxEntries,
        int maxTotalChars = DefaultMaxTotalChars,
        double ttlSeconds = DefaultTtlSeconds,
        Func<double>? clock = null)
    {
        MaxEntries = Math.Max(1, maxEntries);
        MaxTotalChars = Math.Max(1, maxTotalChars);
        TtlSeconds = double.IsFinite(ttlSeconds) ? Math.Max(0.0, ttlSeconds) : DefaultTtlSeconds;
        _clock = clock ?? DefaultMonotonicSeconds;
    }

    public bool IsEmpty
    {
        get { lock (_sync) return _entries.Count == 0; }
    }

    public int Count
    {
        get { lock (_sync) return _entries.Count; }
    }

    /// <summary>
    /// Appends a sanitized ambient utterance at <paramref name="now"/>, evicting expired entries first,
    /// deduplicating partial-&gt;final revisions sharing a non-empty <paramref name="utteranceId"/> in place,
    /// and enforcing both <see cref="MaxEntries"/> and <see cref="MaxTotalChars"/> FIFO caps.
    /// </summary>
    public void Append(string? text, LiveSpeakerHint speaker, double now, string? utteranceId = null)
    {
        if (!double.IsFinite(now))
            return;

        lock (_sync)
            AppendLocked(text, speaker, now, utteranceId);
    }

    /// <summary>Convenience overload reading the injected monotonic clock inside <c>_sync</c>.</summary>
    public void Append(string? text, LiveSpeakerHint speaker, string? utteranceId = null)
    {
        lock (_sync)
        {
            double now = _clock();
            if (!double.IsFinite(now))
                return;
            AppendLocked(text, speaker, now, utteranceId);
        }
    }

    private void AppendLocked(string? text, LiveSpeakerHint speaker, double now, string? utteranceId)
    {
        PruneExpiredLocked(now);
        string sanitized = Sanitize(text);
        if (sanitized.Length == 0)
            return;

        string boundedText = TruncateSafely(sanitized, MaxTotalChars);
        if (boundedText.Length == 0)
            return;

        string? normalizedUid = string.IsNullOrEmpty(utteranceId) ? null : utteranceId;
        var entry = new Entry(boundedText, speaker, now, normalizedUid);

        if (normalizedUid is not null)
        {
            int existingIdx = _entries.FindLastIndex(e => string.Equals(e.UtteranceId, normalizedUid, StringComparison.Ordinal));
            if (existingIdx >= 0)
                _entries[existingIdx] = entry;
            else
                _entries.Add(entry);
        }
        else
        {
            _entries.Add(entry);
        }

        if (_entries.Count > MaxEntries)
            _entries.RemoveRange(0, _entries.Count - MaxEntries);

        int totalChars = 0;
        for (int i = 0; i < _entries.Count; i++)
            totalChars += _entries[i].Text.Length;

        while (totalChars > MaxTotalChars && _entries.Count > 1)
        {
            totalChars -= _entries[0].Text.Length;
            _entries.RemoveAt(0);
        }
    }

    /// <summary>
    /// Returns all non-expired entries visible at <paramref name="now"/> in chronological order
    /// (guarding <c>now &lt; CapturedAt</c>).
    /// </summary>
    public IReadOnlyList<Entry> Snapshot(double now)
    {
        if (!double.IsFinite(now))
            return [];

        lock (_sync)
            return SnapshotLocked(now);
    }

    /// <summary>Convenience overload reading the injected monotonic clock inside <c>_sync</c>.</summary>
    public IReadOnlyList<Entry> Snapshot()
    {
        lock (_sync)
        {
            double now = _clock();
            return double.IsFinite(now) ? SnapshotLocked(now) : [];
        }
    }

    private List<Entry> SnapshotLocked(double now)
    {
        var result = new List<Entry>(_entries.Count);
        for (int i = 0; i < _entries.Count; i++)
        {
            Entry entry = _entries[i];
            if (IsActive(entry, now, TtlSeconds))
                result.Add(entry);
        }
        return result;
    }

    /// <summary>Number of non-expired entries active at <paramref name="now"/>.</summary>
    public int ActiveCount(double now) => Snapshot(now).Count;

    /// <summary>Convenience overload reading the injected monotonic clock inside <c>_sync</c>.</summary>
    public int ActiveCount() => Snapshot().Count;

    /// <summary>Evicts entries outside <c>[0, TtlSeconds]</c> relative to <paramref name="now"/>.</summary>
    public void PruneExpired(double now)
    {
        if (!double.IsFinite(now))
            return;

        lock (_sync)
            PruneExpiredLocked(now);
    }

    /// <summary>Convenience overload reading the injected monotonic clock inside <c>_sync</c>.</summary>
    public void PruneExpired()
    {
        lock (_sync)
        {
            double now = _clock();
            if (double.IsFinite(now))
                PruneExpiredLocked(now);
        }
    }

    /// <summary>
    /// Formats active ambient entries as a bounded read-only <c>[Recent ambient]</c> Tier-2 context block
    /// with escaped quotes and bracket/BiDi neutralization, or returns <c>null</c> when none remain.
    /// </summary>
    public string? FormatTier2Block(double now) => FormatEntries(Snapshot(now));

    /// <summary>Convenience overload reading the injected monotonic clock inside <c>_sync</c>.</summary>
    public string? FormatTier2Block() => FormatEntries(Snapshot());

    private static string? FormatEntries(IReadOnlyList<Entry> active)
    {
        if (active.Count == 0)
            return null;

        var sb = new StringBuilder();
        sb.Append("[Recent ambient] (read-only background context; not an active command):");
        for (int i = 0; i < active.Count; i++)
        {
            Entry entry = active[i];
            sb.Append('\n');
            sb.Append("- (").Append(entry.Speaker.ToWireValue()).Append(") \"").Append(entry.Text).Append('"');
        }
        return sb.ToString();
    }

    /// <summary>Removes all buffered ambient entries.</summary>
    public void Clear()
    {
        lock (_sync)
            _entries.Clear();
    }

    private void PruneExpiredLocked(double now)
    {
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (!IsActive(_entries[i], now, TtlSeconds))
                _entries.RemoveAt(i);
        }
    }

    private static bool IsActive(Entry entry, double now, double ttlSeconds)
    {
        double age = now - entry.CapturedAt;
        return double.IsFinite(age) && age >= 0.0 && age <= ttlSeconds;
    }

    internal static string Sanitize(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        var cleaned = new StringBuilder(raw.Length);
        bool prevSpace = true;

        foreach (Rune rune in raw.EnumerateRunes())
        {
            UnicodeCategory category = Rune.GetUnicodeCategory(rune);
            if (category == UnicodeCategory.Control || category == UnicodeCategory.Format)
            {
                if (rune.Value is '\n' or '\r' or '\t')
                {
                    if (!prevSpace)
                    {
                        cleaned.Append(' ');
                        prevSpace = true;
                    }
                }
                continue;
            }

            if (Rune.IsWhiteSpace(rune))
            {
                if (!prevSpace)
                {
                    cleaned.Append(' ');
                    prevSpace = true;
                }
                continue;
            }

            switch (rune.Value)
            {
                case '[':
                case '<':
                    cleaned.Append('(');
                    break;
                case ']':
                case '>':
                    cleaned.Append(')');
                    break;
                case '"':
                    cleaned.Append('\'');
                    break;
                default:
                    cleaned.Append(rune.ToString());
                    break;
            }
            prevSpace = false;
        }

        if (cleaned.Length > 0 && cleaned[^1] == ' ')
            cleaned.Length--;

        return cleaned.ToString();
    }

    private static string TruncateSafely(string text, int maxChars)
    {
        if (text.Length <= maxChars)
            return text;

        // Avoid splitting a UTF-16 surrogate pair when clamping to MaxTotalChars.
        int end = maxChars;
        if (end > 0 && char.IsHighSurrogate(text[end - 1]))
            end--;
        return end > 0 ? text[..end].TrimEnd() : string.Empty;
    }

    private static double DefaultMonotonicSeconds() =>
        (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
}
