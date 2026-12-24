using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace Skydive.Core;

/// <summary>
/// Shared monotonic HTTP 429 / TPM rate-limit cooldown gate coordinating <see cref="TerraResponsesClient"/>,
/// KV cache warmup, connection prewarm, speculative Partial ASR, and <see cref="MemoryConsolidator"/>
/// (aligned 1:1 with macOS PR #62 <c>TerraRateLimitGate</c>).
/// </summary>
public sealed class TerraRateLimitGate
{
    public static TerraRateLimitGate Shared { get; } = new();

    public const double DefaultCooldownSeconds = 35.0;
    public const double MaxCooldownSeconds = 120.0;

    private static readonly Regex RetryHintRegex = new(
        @"\b(?:retry|try\s+again)\s+(?:after|in)\s+([0-9]+(?:\.[0-9]+)?)\s*(ms|milliseconds?|s|sec|secs|seconds?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DurationTokenRegex = new(
        @"([0-9]+(?:\.[0-9]+)?)\s*(ms|h|m|s)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly object _lock = new();
    private readonly Func<double> _clock;
    private double _deadline;

    public TerraRateLimitGate(Func<double>? clock = null)
    {
        _clock = clock ?? DefaultMonotonicSeconds;
    }

    private static double DefaultMonotonicSeconds() =>
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    /// <summary>
    /// Resolves the effective gate: honors an explicit override, isolates default gates under test harnesses
    /// so parallel/sequential unit tests never poison each other, and shares <see cref="Shared"/> in production.
    /// </summary>
    public static TerraRateLimitGate ResolveDefault(TerraRateLimitGate? overrideGate) =>
        overrideGate ?? (TelemetryLogger.IsRunningUnderTestHarness ? new TerraRateLimitGate() : Shared);

    public double RemainingSeconds
    {
        get
        {
            double now = _clock();
            lock (_lock)
                return Math.Max(0.0, _deadline - now);
        }
    }

    public bool IsCoolingDown => RemainingSeconds > 0.0;

    /// <summary>
    /// Monotonically arms or extends cooldown clamped to <c>[35s, 120s]</c>.
    /// </summary>
    public void Arm(double? retryAfterSeconds = null)
    {
        double now = _clock();
        double requested = retryAfterSeconds is { } r && double.IsFinite(r)
            ? r
            : DefaultCooldownSeconds;
        double duration = Math.Clamp(requested, DefaultCooldownSeconds, MaxCooldownSeconds);
        lock (_lock)
            _deadline = Math.Max(_deadline, now + duration);
    }

    /// <summary>
    /// Extracts the largest valid non-negative retry delay (seconds) from HTTP response headers
    /// (<c>retry-after-ms</c>, <c>x-ms-retry-after-ms</c>, <c>x-ratelimit-reset-tokens</c>, <c>Retry-After</c>)
    /// and/or an error message body.
    /// </summary>
    public static double? ExtractRetryAfterSeconds(HttpResponseMessage? response, string? message = null)
    {
        double? best = null;
        void Consider(double? candidate)
        {
            if (candidate is { } v && double.IsFinite(v) && v >= 0.0)
                best = best is { } b ? Math.Max(b, v) : v;
        }

        if (response is not null)
        {
            foreach (string msHeader in new[] { "retry-after-ms", "x-ms-retry-after-ms" })
            {
                if (TryGetHeaderValue(response.Headers, msHeader, out string? rawMs) &&
                    double.TryParse(rawMs.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double ms))
                {
                    Consider(ms / 1000.0);
                }
            }

            if (TryGetHeaderValue(response.Headers, "x-ratelimit-reset-tokens", out string? resetTokens))
                Consider(ParseCompoundDurationSeconds(resetTokens));

            if (response.Headers.RetryAfter is { } typedRetry)
            {
                if (typedRetry.Delta is { } delta)
                    Consider(delta.TotalSeconds);
                else if (typedRetry.Date is { } date)
                    Consider((date - DateTimeOffset.UtcNow).TotalSeconds);
            }
            else if (TryGetHeaderValue(response.Headers, "Retry-After", out string? rawRetry))
            {
                if (double.TryParse(rawRetry.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
                    Consider(sec);
                else if (DateTimeOffset.TryParse(rawRetry.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                    Consider((dt - DateTimeOffset.UtcNow).TotalSeconds);
            }
        }

        if (!string.IsNullOrWhiteSpace(message))
        {
            var match = RetryHintRegex.Match(message);
            if (match.Success &&
                double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
            {
                string unit = match.Groups[2].Value.ToLowerInvariant();
                Consider(unit.StartsWith("ms", StringComparison.Ordinal) || unit.StartsWith("milli", StringComparison.Ordinal)
                    ? val / 1000.0
                    : val);
            }
        }

        return best;
    }

    internal static double? ParseCompoundDurationSeconds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        string trimmed = raw.Trim();
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double plain))
            return double.IsFinite(plain) && plain >= 0.0 ? plain : null;

        var matches = DurationTokenRegex.Matches(trimmed);
        if (matches.Count == 0)
            return null;

        double total = 0.0;
        int consumed = 0;
        foreach (Match m in matches)
        {
            consumed += m.Length;
            if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                return null;
            switch (m.Groups[2].Value.ToLowerInvariant())
            {
                case "ms": total += val / 1000.0; break;
                case "s": total += val; break;
                case "m": total += val * 60.0; break;
                case "h": total += val * 3600.0; break;
                default: return null;
            }
        }

        int nonSpaceLen = 0;
        foreach (char ch in trimmed)
        {
            if (!char.IsWhiteSpace(ch))
                nonSpaceLen++;
        }

        int consumedNonSpace = 0;
        foreach (Match m in matches)
        {
            foreach (char ch in m.Value)
            {
                if (!char.IsWhiteSpace(ch))
                    consumedNonSpace++;
            }
        }

        return consumedNonSpace == nonSpaceLen && double.IsFinite(total) && total >= 0.0 ? total : null;
    }

    /// <summary>
    /// Matches Azure / OpenAI TPM rate-limit error phrases without false-matching bare numeric <c>"429"</c> substrings.
    /// </summary>
    public static bool IsRateLimitMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;
        return message.Contains("rate_limit_exceeded", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("too many requests", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("exceeded token rate limit", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetHeaderValue(HttpResponseHeaders headers, string name, out string value)
    {
        if (headers.TryGetValues(name, out var values))
        {
            string? first = values.FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v));
            if (first is not null)
            {
                value = first;
                return true;
            }
        }
        value = string.Empty;
        return false;
    }
}
