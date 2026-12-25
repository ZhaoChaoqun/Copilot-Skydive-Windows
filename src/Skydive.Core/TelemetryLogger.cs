using System.Buffers;
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Skydive.Core;

public sealed class NullTelemetrySink : ITelemetrySink
{
    public static NullTelemetrySink Instance { get; } = new();

    public string? TelemetryDirectory => null;

    public void RecordEvent(string eventType, int turn, IReadOnlyDictionary<string, object?>? fields = null)
    {
    }

    public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;

    public string? GenerateHtmlReport() => null;
}

public sealed class TelemetryLogger : ITelemetrySink, IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonWriterOptions CompactJsonOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly HashSet<string> ReservedFieldKeys = new(StringComparer.Ordinal)
    {
        "ts", "seq", "sid", "turn", "elapsed_ms", "session_elapsed_ms", "mono_ns", "event"
    };

    private static long s_fallbackUtteranceSeq;

    /// <summary>Canonical multi-round LLM lineage call ID (<c>tNNN-rMM</c>, aligned 1:1 with macOS PR #96).</summary>
    public static string FormatCallId(int turn, int round) =>
        $"t{Math.Max(0, turn):000}-r{Math.Max(1, round):00}";

    /// <summary>Canonical voice utterance lineage ID (<c>uNNN</c>, aligned 1:1 with macOS PR #96).</summary>
    public static string FormatUtteranceId(long sequence) =>
        $"u{Math.Max(1, sequence):000}";

    internal static string AllocateFallbackUtteranceId() =>
        FormatUtteranceId(Interlocked.Increment(ref s_fallbackUtteranceSeq));

    internal static bool? IsRunningUnderTestHarnessOverride { get; set; }

    /// <summary>
    /// Detects whether the current process is executing under a unit/integration test harness
    /// (aligned with macOS <c>TelemetryLogger.isRunningUnderXCTest</c>) so live background network
    /// warmups and display queries never run unmocked during offline tests.
    /// </summary>
    public static bool IsRunningUnderTestHarness
    {
        get
        {
            if (IsRunningUnderTestHarnessOverride is { } overridden)
                return overridden;

            string? entryName = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name;
            if (!string.IsNullOrEmpty(entryName) &&
                (entryName.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase) ||
                 entryName.Contains("testhost", StringComparison.OrdinalIgnoreCase) ||
                 entryName.Contains("xunit", StringComparison.OrdinalIgnoreCase) ||
                 entryName.Contains("vstest", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            string friendly = AppDomain.CurrentDomain.FriendlyName;
            if (!string.IsNullOrEmpty(friendly) &&
                (friendly.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase) ||
                 friendly.Contains("testhost", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SKYDIVE_TEST_HARNESS"));
        }
    }

    private sealed record TelemetryEventEntry(
        DateTimeOffset TimestampUtc,
        long Seq,
        double ElapsedMs,
        int Turn,
        string EventType,
        Dictionary<string, object?> Fields);

    private sealed record SavedFrameEntry(
        int Turn,
        int Step,
        string Tag,
        string FileName,
        string RelativePath,
        string FullPath,
        int ByteLength,
        double ElapsedMs);

    private readonly object _gate = new();
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private readonly DateTimeOffset _sessionStartUtc = DateTimeOffset.UtcNow;
    private readonly string _telemetryDirectory;
    private readonly string _dateStamp;
    private readonly string _framesDirName;
    private readonly List<TelemetryEventEntry> _events = [];
    private readonly List<SavedFrameEntry> _frames = [];
    private long _seq;
    private long _utteranceSeq;
    private bool _disposed;

    public TelemetryLogger(
        string? telemetryDirectory = null,
        bool saveFrames = true,
        string? sessionId = null)
    {
        string resolvedDir = string.IsNullOrWhiteSpace(telemetryDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CopilotSkydive",
                "telemetry")
            : telemetryDirectory;

        _telemetryDirectory = Path.GetFullPath(resolvedDir);
        SaveFrames = saveFrames;
        SessionId = SanitizeToken(string.IsNullOrWhiteSpace(sessionId) ? Guid.NewGuid().ToString("N")[..8] : sessionId, "session");
        _dateStamp = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        _framesDirName = $"frames-{_dateStamp}-{SessionId}";

        EventsFilePath = Path.Combine(_telemetryDirectory, $"events-{_dateStamp}.jsonl");
        FramesDirectory = Path.Combine(_telemetryDirectory, _framesDirName);
        HtmlReportPath = Path.Combine(_telemetryDirectory, $"replay-{_dateStamp}-{SessionId}.html");
    }

    public string? TelemetryDirectory => _telemetryDirectory;

    public string SessionId { get; }

    public bool SaveFrames { get; }

    public string EventsFilePath { get; }

    public string FramesDirectory { get; }

    public string HtmlReportPath { get; }

    /// <summary>Session-scoped monotonic utterance ID allocator (never resets across voice client rebuilds, PR #96).</summary>
    public string AllocateUtteranceId() => FormatUtteranceId(Interlocked.Increment(ref _utteranceSeq));

    private static bool IsValidNumericDomainElapsed(object? value) => value switch
    {
        int or long or uint or ulong or short or ushort or byte or sbyte or decimal => true,
        double d => double.IsFinite(d),
        float f => float.IsFinite(f),
        _ => false
    };

    public void RecordEvent(string eventType, int turn, IReadOnlyDictionary<string, object?>? fields = null)
    {
        if (string.IsNullOrWhiteSpace(eventType))
            return;

        // PR #96 P1-1: Capture caller timestamp, monotonic ns, and 0.1ms session-relative elapsed on caller thread,
        // preserving any caller-supplied domain `elapsed_ms` (e.g. sleep/warmup/settle durations) while always
        // emitting `session_elapsed_ms`, then serialize `seq` allocation + JSON write strictly inside _gate for FIFO seq!
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        double sessionElapsedMs = Math.Round(_stopwatch.Elapsed.TotalMilliseconds, 1, MidpointRounding.AwayFromZero);
        long monoNs = QAAudioFixtureSource.MonotonicNowNs();
        object? domainElapsedMs = null;
        var copiedFields = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (fields is not null)
        {
            foreach (var kv in fields)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                    continue;
                if (string.Equals(kv.Key, "elapsed_ms", StringComparison.Ordinal))
                {
                    if (IsValidNumericDomainElapsed(kv.Value))
                        domainElapsedMs = kv.Value;
                    continue;
                }
                if (!ReservedFieldKeys.Contains(kv.Key))
                    copiedFields[kv.Key] = kv.Value;
            }
        }

        lock (_gate)
        {
            if (_disposed)
                return;

            long seq = ++_seq;
            string jsonLine = SerializeEventLine(
                nowUtc,
                seq,
                SessionId,
                turn,
                domainElapsedMs,
                sessionElapsedMs,
                monoNs,
                eventType,
                copiedFields);

            _events.Add(new TelemetryEventEntry(nowUtc, seq, sessionElapsedMs, turn, eventType, copiedFields));
            Directory.CreateDirectory(_telemetryDirectory);
            byte[] lineBytes = Utf8NoBom.GetBytes(jsonLine + "\n");
            using var fs = new FileStream(
                EventsFilePath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            fs.Write(lineBytes, 0, lineBytes.Length);
            fs.Flush();
        }
    }

    public string? SaveFrame(int turn, int step, string tag, byte[] jpeg)
    {
        if (!SaveFrames || jpeg is null || jpeg.Length == 0)
            return null;

        string safeTag = SanitizeToken(tag, "frame");
        double elapsedMs = Math.Round(_stopwatch.Elapsed.TotalMilliseconds, 1, MidpointRounding.AwayFromZero);

        lock (_gate)
        {
            if (_disposed)
                return null;

            Directory.CreateDirectory(FramesDirectory);

            string baseName = $"t{Math.Max(0, turn):000}_s{Math.Max(0, step):000}_{safeTag}";
            string fileName = $"{baseName}.jpg";
            string fullPath = Path.Combine(FramesDirectory, fileName);
            int suffix = 2;
            while (File.Exists(fullPath))
            {
                fileName = $"{baseName}_{suffix}.jpg";
                fullPath = Path.Combine(FramesDirectory, fileName);
                suffix++;
            }

            File.WriteAllBytes(fullPath, jpeg);

            string relativePath = $"{_framesDirName}/{fileName}";
            _frames.Add(new SavedFrameEntry(turn, step, safeTag, fileName, relativePath, fullPath, jpeg.Length, elapsedMs));
            return fullPath;
        }
    }

    public string? GenerateHtmlReport()
    {
        TelemetryEventEntry[] eventSnapshot;
        SavedFrameEntry[] frameSnapshot;

        lock (_gate)
        {
            if (_disposed)
                return null;

            eventSnapshot = _events.ToArray();
            frameSnapshot = _frames.ToArray();
        }

        string html = BuildHtmlReport(eventSnapshot, frameSnapshot);

        lock (_gate)
        {
            if (_disposed)
                return null;

            Directory.CreateDirectory(_telemetryDirectory);
            string tempPath = Path.Combine(_telemetryDirectory, $".replay-{SessionId}-{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(tempPath, html, Utf8NoBom);
                File.Move(tempPath, HtmlReportPath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort temp cleanup.
                }

                throw;
            }
        }

        return HtmlReportPath;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
    }

    private string BuildHtmlReport(TelemetryEventEntry[] events, SavedFrameEntry[] frames)
    {
        var sb = new StringBuilder(8192);
        var turns = new SortedSet<int>();
        foreach (var e in events) turns.Add(e.Turn);
        foreach (var f in frames) turns.Add(f.Turn);

        int nonZeroTurnCount = turns.Count(static t => t > 0);

        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"utf-8\">");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.AppendLine($"  <title>Copilot Skydive Replay — {Html(SessionId)}</title>");
        sb.AppendLine("  <style>");
        sb.AppendLine("    :root { color-scheme: dark; --bg:#0d1117; --card:#161b22; --border:#30363d; --text:#e6edf3; --muted:#8b949e; --ok:#238636; --err:#da3633; --accent:#58a6ff; --pill:#21262d; }");
        sb.AppendLine("    * { box-sizing: border-box; }");
        sb.AppendLine("    body { margin:0; padding:24px; font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,sans-serif; background:var(--bg); color:var(--text); line-height:1.45; }");
        sb.AppendLine("    header { max-width:1180px; margin:0 auto 24px; padding:20px 24px; background:var(--card); border:1px solid var(--border); border-radius:12px; }");
        sb.AppendLine("    header h1 { margin:0 0 8px; font-size:20px; font-weight:600; }");
        sb.AppendLine("    .meta { display:flex; flex-wrap:wrap; gap:12px; color:var(--muted); font-size:13px; }");
        sb.AppendLine("    main { max-width:1180px; margin:0 auto; display:flex; flex-direction:column; gap:18px; }");
        sb.AppendLine("    .turn { background:var(--card); border:1px solid var(--border); border-radius:12px; overflow:hidden; }");
        sb.AppendLine("    .turn-head { padding:14px 18px; border-bottom:1px solid var(--border); display:flex; justify-content:space-between; align-items:center; gap:12px; flex-wrap:wrap; }");
        sb.AppendLine("    .turn-title { font-weight:600; font-size:15px; display:flex; align-items:center; gap:8px; }");
        sb.AppendLine("    .prompt { margin:0; padding:12px 18px; background:#0b1320; border-bottom:1px solid var(--border); font-size:14px; white-space:pre-wrap; }");
        sb.AppendLine("    .metrics { padding:10px 18px; display:flex; flex-wrap:wrap; gap:8px; border-bottom:1px solid var(--border); }");
        sb.AppendLine("    .pill { background:var(--pill); border:1px solid var(--border); border-radius:999px; padding:3px 10px; font-size:12px; color:var(--muted); }");
        sb.AppendLine("    .pill strong { color:var(--text); }");
        sb.AppendLine("    .frames { padding:14px 18px; display:flex; flex-wrap:wrap; gap:12px; border-bottom:1px solid var(--border); }");
        sb.AppendLine("    .frame { width:220px; background:#0d1117; border:1px solid var(--border); border-radius:8px; overflow:hidden; }");
        sb.AppendLine("    .frame img { width:100%; height:132px; object-fit:cover; display:block; background:#010409; }");
        sb.AppendLine("    .frame figcaption { padding:6px 8px; font-size:11px; color:var(--muted); word-break:break-all; }");
        sb.AppendLine("    .timeline { width:100%; border-collapse:collapse; font-size:13px; }");
        sb.AppendLine("    .timeline th, .timeline td { padding:8px 12px; border-bottom:1px solid var(--border); text-align:left; vertical-align:top; }");
        sb.AppendLine("    .timeline th { color:var(--muted); font-weight:500; font-size:12px; background:#12171f; }");
        sb.AppendLine("    code { font-family:'Cascadia Code',Consolas,monospace; font-size:12px; background:#0d1117; padding:2px 5px; border-radius:4px; }");
        sb.AppendLine("    .badge { display:inline-block; padding:2px 7px; border-radius:6px; font-size:11px; font-weight:600; letter-spacing:0.02em; }");
        sb.AppendLine("    .badge-ok { background:rgba(35,134,54,0.25); color:#3fb950; border:1px solid rgba(63,185,80,0.4); }");
        sb.AppendLine("    .badge-err { background:rgba(218,54,51,0.25); color:#f85149; border:1px solid rgba(248,81,73,0.4); }");
        sb.AppendLine("    .badge-info { background:rgba(88,166,255,0.2); color:var(--accent); border:1px solid rgba(88,166,255,0.35); }");
        sb.AppendLine("    .say-box { padding:12px 18px; background:#0f1b14; border-top:1px solid var(--border); font-size:14px; white-space:pre-wrap; }");
        sb.AppendLine("  </style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("  <header>");
        sb.AppendLine($"    <h1>Copilot Skydive Session Replay</h1>");
        sb.AppendLine("    <div class=\"meta\">");
        sb.AppendLine($"      <span>Session: <code>{Html(SessionId)}</code></span>");
        sb.AppendLine($"      <span>Started (UTC): <code>{Html(_sessionStartUtc.ToString("O"))}</code></span>");
        sb.AppendLine($"      <span>Turns: <strong>{nonZeroTurnCount}</strong></span>");
        sb.AppendLine($"      <span>Events: <strong>{events.Length}</strong></span>");
        sb.AppendLine($"      <span>Frames: <strong>{frames.Length}</strong></span>");
        sb.AppendLine("    </div>");
        sb.AppendLine("  </header>");
        sb.AppendLine("  <main>");

        if (turns.Count == 0)
        {
            sb.AppendLine("    <section class=\"turn\"><div class=\"turn-head\"><span class=\"turn-title\">No events recorded yet.</span></div></section>");
        }

        foreach (int turn in turns)
        {
            var turnEvents = events.Where(e => e.Turn == turn).ToArray();
            var turnFrames = frames.Where(f => f.Turn == turn).ToArray();

            var startEvent = turnEvents.FirstOrDefault(e => e.EventType == "turn.start");
            var doneEvent = turnEvents.LastOrDefault(e => e.EventType == "turn.done");
            string? prompt = GetStringField(startEvent, "user_input") ?? GetStringField(startEvent, "prompt");
            bool? fromVoice = GetBoolField(startEvent, "from_voice");
            string? finalSay = GetStringField(doneEvent, "final_say");
            string? stopReason = GetStringField(doneEvent, "stop_reason");
            bool? completed = GetBoolField(doneEvent, "completed");

            sb.AppendLine("    <section class=\"turn\">");
            sb.AppendLine("      <div class=\"turn-head\">");
            sb.Append("        <div class=\"turn-title\">");
            sb.Append(turn == 0 ? "Session Events" : $"Turn #{turn}");
            if (fromVoice.HasValue)
                sb.Append($" <span class=\"badge badge-info\">{(fromVoice.Value ? "VOICE" : "TEXT")}</span>");
            if (completed.HasValue)
            {
                string statusClass = completed.Value ? "badge-ok" : "badge-err";
                string statusLabel = string.IsNullOrWhiteSpace(stopReason)
                    ? (completed.Value ? "COMPLETED" : "STOPPED")
                    : stopReason.ToUpperInvariant();
                sb.Append($" <span class=\"badge {statusClass}\">{Html(statusLabel)}</span>");
            }
            sb.AppendLine("</div>");
            if (turnEvents.Length > 0)
            {
                double firstMs = turnEvents[0].ElapsedMs;
                double lastMs = turnEvents[^1].ElapsedMs;
                double spanMs = Math.Round(Math.Max(0.0, lastMs - firstMs), 1, MidpointRounding.AwayFromZero);
                sb.AppendLine(FormattableString.Invariant($"        <div class=\"meta\"><span>t+{firstMs:0.#}ms .. t+{lastMs:0.#}ms ({spanMs:0.#}ms)</span></div>"));
            }
            sb.AppendLine("      </div>");

            if (!string.IsNullOrEmpty(prompt))
            {
                sb.AppendLine($"      <p class=\"prompt\"><strong>User:</strong> {Html(prompt)}</p>");
            }

            // Collect 6-clock metrics across turn events.
            var clockMetrics = CollectSixClockMetrics(turnEvents);
            if (clockMetrics.Count > 0)
            {
                sb.AppendLine("      <div class=\"metrics\">");
                foreach (var kv in clockMetrics)
                {
                    sb.AppendLine($"        <span class=\"pill\">{Html(kv.Key)}: <strong>{Html(kv.Value)}</strong></span>");
                }
                sb.AppendLine("      </div>");
            }

            if (turnFrames.Length > 0)
            {
                sb.AppendLine("      <div class=\"frames\">");
                foreach (var frame in turnFrames)
                {
                    sb.AppendLine("        <figure class=\"frame\">");
                    sb.AppendLine($"          <a href=\"{Html(frame.RelativePath)}\" target=\"_blank\" rel=\"noopener\"><img src=\"{Html(frame.RelativePath)}\" alt=\"{Html(frame.FileName)}\" loading=\"lazy\"></a>");
                    sb.AppendLine($"          <figcaption>s{frame.Step:000} · {Html(frame.Tag)} · {frame.ByteLength}B · +{frame.ElapsedMs}ms</figcaption>");
                    sb.AppendLine("        </figure>");
                }
                sb.AppendLine("      </div>");
            }

            if (turnEvents.Length > 0)
            {
                sb.AppendLine("      <table class=\"timeline\">");
                sb.AppendLine("        <thead><tr><th>Elapsed</th><th>Event</th><th>Status</th><th>Command / Details</th><th>Latency</th></tr></thead>");
                sb.AppendLine("        <tbody>");
                foreach (var ev in turnEvents)
                {
                    string badgeHtml = RenderStatusBadge(ev);
                    string detailsHtml = RenderEventDetails(ev);
                    string latencyText = FormatLatency(ev);
                    sb.AppendLine($"          <tr><td>+{ev.ElapsedMs}ms</td><td><code>{Html(ev.EventType)}</code></td><td>{badgeHtml}</td><td>{detailsHtml}</td><td>{Html(latencyText)}</td></tr>");
                }
                sb.AppendLine("        </tbody>");
                sb.AppendLine("      </table>");
            }

            if (!string.IsNullOrEmpty(finalSay))
            {
                sb.AppendLine($"      <div class=\"say-box\"><strong>Assistant:</strong> {Html(finalSay)}</div>");
            }

            sb.AppendLine("    </section>");
        }

        sb.AppendLine("  </main>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return sb.ToString();
    }

    private static List<KeyValuePair<string, string>> CollectSixClockMetrics(TelemetryEventEntry[] turnEvents)
    {
        string[] metricKeys = ["speech_end", "stt_final", "capture_ms", "ttfb_ms", "tool_exec_ms", "turn_done_ms"];
        var found = new List<KeyValuePair<string, string>>();
        foreach (string key in metricKeys)
        {
            for (int i = turnEvents.Length - 1; i >= 0; i--)
            {
                if (turnEvents[i].Fields.TryGetValue(key, out object? val) && val is not null)
                {
                    string formatted = key.EndsWith("_ms", StringComparison.Ordinal)
                        ? $"{FormatScalar(val)}ms"
                        : FormatScalar(val);
                    found.Add(new KeyValuePair<string, string>(key, formatted));
                    break;
                }
            }
        }

        return found;
    }

    private static string RenderStatusBadge(TelemetryEventEntry ev)
    {
        if (ev.Fields.TryGetValue("ok", out object? okVal) && okVal is bool ok)
        {
            return ok
                ? "<span class=\"badge badge-ok\">[OK]</span>"
                : "<span class=\"badge badge-err\">[ERR]</span>";
        }

        if (ev.EventType.Contains("error", StringComparison.OrdinalIgnoreCase) ||
            ev.EventType.Contains("interrupt", StringComparison.OrdinalIgnoreCase) ||
            ev.EventType.Contains("budget", StringComparison.OrdinalIgnoreCase))
        {
            return "<span class=\"badge badge-err\">[ERR]</span>";
        }

        return "<span class=\"badge badge-info\">INFO</span>";
    }

    private static string RenderEventDetails(TelemetryEventEntry ev)
    {
        if (ev.EventType == "tool.exec")
        {
            string? raw = GetStringField(ev, "raw_line");
            string? tool = GetStringField(ev, "tool");
            string? summary = GetStringField(ev, "summary");
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(raw))
                parts.Add($"<code>{Html(raw)}</code>");
            else if (!string.IsNullOrEmpty(tool))
                parts.Add($"<code>{Html(tool)}</code>");
            if (!string.IsNullOrEmpty(summary))
                parts.Add(Html(summary));
            return string.Join(" — ", parts);
        }

        if (ev.Fields.Count == 0)
            return "—";

        var pairs = new List<string>(ev.Fields.Count);
        foreach (var kv in ev.Fields)
        {
            if (kv.Value is null) continue;
            string text = FormatScalar(kv.Value);
            if (text.Length > 180)
                text = text[..180] + "…";
            pairs.Add($"<span>{Html(kv.Key)}=<code>{Html(text)}</code></span>");
        }

        return pairs.Count == 0 ? "—" : string.Join(" ", pairs);
    }

    private static string FormatLatency(TelemetryEventEntry ev)
    {
        string[] latencyKeys = ["tool_exec_ms", "model_ms", "ttfb_ms", "capture_ms", "turn_done_ms", "duration_ms"];
        foreach (string key in latencyKeys)
        {
            if (ev.Fields.TryGetValue(key, out object? val) && val is not null)
                return $"{FormatScalar(val)}ms";
        }

        return "—";
    }

    private static string? GetStringField(TelemetryEventEntry? ev, string key)
    {
        if (ev is null || !ev.Fields.TryGetValue(key, out object? val) || val is null)
            return null;
        return FormatScalar(val);
    }

    private static bool? GetBoolField(TelemetryEventEntry? ev, string key)
    {
        if (ev is null || !ev.Fields.TryGetValue(key, out object? val))
            return null;
        return val is bool b ? b : null;
    }

    private static string FormatScalar(object value) => value switch
    {
        string s => s,
        bool b => b ? "true" : "false",
        DateTimeOffset dto => dto.ToString("O"),
        DateTime dt => dt.ToString("O"),
        IEnumerable<string> list => string.Join(", ", list),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };

    private static string SerializeEventLine(
        DateTimeOffset tsUtc,
        long seq,
        string sid,
        int turn,
        object? domainElapsedMs,
        double sessionElapsedMs,
        long monoNs,
        string eventType,
        Dictionary<string, object?> fields)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, CompactJsonOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("ts", tsUtc.ToString("O"));
            writer.WriteNumber("seq", seq);
            writer.WriteString("sid", sid);
            writer.WriteNumber("turn", turn);
            writer.WritePropertyName("elapsed_ms");
            if (domainElapsedMs is not null)
                WriteJsonValue(writer, domainElapsedMs, depth: 0);
            else
                writer.WriteNumberValue(sessionElapsedMs);
            writer.WriteNumber("session_elapsed_ms", sessionElapsedMs);
            writer.WriteNumber("mono_ns", monoNs);
            writer.WriteString("event", eventType);

            foreach (var kv in fields)
            {
                writer.WritePropertyName(kv.Key);
                WriteJsonValue(writer, kv.Value, depth: 0);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteJsonValue(Utf8JsonWriter writer, object? value, int depth)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        if (depth > 4)
        {
            writer.WriteStringValue(value.ToString());
            return;
        }

        switch (value)
        {
            case string s:
                writer.WriteStringValue(s);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case uint u:
                writer.WriteNumberValue(u);
                break;
            case ulong ul:
                writer.WriteNumberValue(ul);
                break;
            case short sh:
                writer.WriteNumberValue(sh);
                break;
            case byte bt:
                writer.WriteNumberValue(bt);
                break;
            case double d:
                if (double.IsFinite(d)) writer.WriteNumberValue(d);
                else writer.WriteStringValue(d.ToString(CultureInfo.InvariantCulture));
                break;
            case float fl:
                if (float.IsFinite(fl)) writer.WriteNumberValue(fl);
                else writer.WriteStringValue(fl.ToString(CultureInfo.InvariantCulture));
                break;
            case decimal dec:
                writer.WriteNumberValue(dec);
                break;
            case DateTimeOffset dto:
                writer.WriteStringValue(dto.ToString("O"));
                break;
            case DateTime dt:
                writer.WriteStringValue(dt.ToString("O"));
                break;
            case JsonElement je:
                je.WriteTo(writer);
                break;
            case IReadOnlyDictionary<string, object?> dict:
                writer.WriteStartObject();
                foreach (var kv in dict)
                {
                    writer.WritePropertyName(kv.Key);
                    WriteJsonValue(writer, kv.Value, depth + 1);
                }
                writer.WriteEndObject();
                break;
            case IEnumerable enumerable:
                writer.WriteStartArray();
                foreach (object? item in enumerable)
                    WriteJsonValue(writer, item, depth + 1);
                writer.WriteEndArray();
                break;
            default:
                writer.WriteStringValue(value.ToString());
                break;
        }
    }

    private static string SanitizeToken(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw.Trim())
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-')
                sb.Append(ch);
            else
                sb.Append('_');
        }

        string cleaned = sb.ToString().Trim('_');
        return cleaned.Length == 0 ? fallback : cleaned;
    }

    private static string Html(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);
}
