using System.Globalization;

namespace Skydive.Core;

public sealed class ScreenHistoryArchive : IScreenArchive
{
    public const int MaxRecallCount = 5;

    private static readonly string[] TimeFormats =
    [
        "HH:mm:ss",
        "H:mm:ss",
        "HH:mm",
        "H:mm",
        "HH:mm:ss.fff",
        "H:mm:ss.fff"
    ];

    private sealed record ArchivedEntry(ArchivedFrameInfo Info, int Width, int Height);

    private readonly object _gate = new();
    private readonly List<ArchivedEntry> _entries = [];
    private readonly string _archiveDirectory;
    private readonly Func<DateTimeOffset> _clock;
    private readonly DateTimeOffset _sessionStart;
    private int _nextSeq;

    public ScreenHistoryArchive(
        string? archiveDirectory = null,
        int maxArchivedFrames = 500,
        Func<DateTimeOffset>? clock = null)
    {
        if (maxArchivedFrames <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxArchivedFrames), "Maximum archived frames must be positive.");

        _clock = clock ?? (() => DateTimeOffset.Now);
        _sessionStart = _clock();
        MaxArchivedFrames = maxArchivedFrames;

        string resolvedDir = string.IsNullOrWhiteSpace(archiveDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CopilotSkydive",
                "archive",
                $"session-{_sessionStart.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..8]}")
            : archiveDirectory;

        _archiveDirectory = Path.GetFullPath(resolvedDir);
    }

    public string ArchiveDirectory => _archiveDirectory;

    public int MaxArchivedFrames { get; }

    public int Count
    {
        get
        {
            lock (_gate)
                return _entries.Count;
        }
    }

    public int RecordFrame(
        byte[] jpeg,
        int width,
        int height,
        string app,
        string windowTitle,
        string action,
        string hint)
    {
        ArgumentNullException.ThrowIfNull(jpeg);

        lock (_gate)
        {
            int seq = ++_nextSeq;
            DateTimeOffset timestamp = _clock();
            string timeString = timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            int elapsedSeconds = (int)Math.Max(0, (timestamp - _sessionStart).TotalSeconds);

            Directory.CreateDirectory(_archiveDirectory);
            string filePath = Path.Combine(_archiveDirectory, $"frame_{seq:D6}.jpg");
            File.WriteAllBytes(filePath, jpeg);

            var info = new ArchivedFrameInfo(
                Seq: seq,
                Timestamp: timestamp,
                TimeString: timeString,
                ElapsedSeconds: elapsedSeconds,
                App: app ?? string.Empty,
                WindowTitle: windowTitle ?? string.Empty,
                Action: action ?? string.Empty,
                Hint: hint ?? string.Empty,
                FilePath: filePath);

            _entries.Add(new ArchivedEntry(info, width, height));

            while (_entries.Count > MaxArchivedFrames)
            {
                ArchivedEntry evicted = _entries[0];
                _entries.RemoveAt(0);
                TryDeleteFile(evicted.Info.FilePath);
            }

            return seq;
        }
    }

    public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(filter))
                return _entries.Select(static e => e.Info).ToArray();

            string trimmed = filter.Trim();
            return _entries
                .Where(e => MatchesFilter(e.Info, trimmed))
                .Select(static e => e.Info)
                .ToArray();
        }
    }

    public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query)
    {
        ArgumentNullException.ThrowIfNull(query);

        string mode = (query.Mode ?? "list").Trim().ToLowerInvariant();
        if (mode == "list")
            return Array.Empty<FrameAttachment>();

        List<ArchivedEntry> selected;
        lock (_gate)
        {
            selected = mode switch
            {
                "frames" => SelectByNumbersLocked(query.FrameNumbers),
                "last" => SelectByLastSecondsLocked(query.LastSeconds, query.Filter),
                "range" => SelectByRangeLocked(query.StartTime, query.EndTime, query.Filter),
                _ => []
            };
        }

        if (selected.Count == 0)
            return Array.Empty<FrameAttachment>();

        var attachments = new List<FrameAttachment>(selected.Count);
        foreach (ArchivedEntry entry in selected)
        {
            if (!File.Exists(entry.Info.FilePath))
                continue;

            byte[] jpeg;
            try
            {
                jpeg = File.ReadAllBytes(entry.Info.FilePath);
            }
            catch
            {
                continue;
            }

            string windowLabel = string.IsNullOrWhiteSpace(entry.Info.WindowTitle) ? "-" : entry.Info.WindowTitle;
            string caption = $"[Recalled frame #{entry.Info.Seq} | {entry.Info.TimeString} | {entry.Info.App} | {windowLabel} | {entry.Info.Action}]";
            attachments.Add(new FrameAttachment(jpeg, entry.Width, entry.Height, caption));
        }

        return attachments;
    }

    private List<ArchivedEntry> SelectByNumbersLocked(IReadOnlyList<int>? frameNumbers)
    {
        if (frameNumbers is null || frameNumbers.Count == 0)
            return [];

        var bySeq = new Dictionary<int, ArchivedEntry>(_entries.Count);
        foreach (ArchivedEntry entry in _entries)
            bySeq[entry.Info.Seq] = entry;

        var result = new List<ArchivedEntry>(Math.Min(MaxRecallCount, frameNumbers.Count));
        var seen = new HashSet<int>();
        foreach (int seq in frameNumbers)
        {
            if (result.Count >= MaxRecallCount)
                break;
            if (!seen.Add(seq))
                continue;
            if (bySeq.TryGetValue(seq, out ArchivedEntry? found))
                result.Add(found);
        }

        return result;
    }

    private List<ArchivedEntry> SelectByLastSecondsLocked(int? lastSeconds, string? filter)
    {
        int seconds = Math.Max(1, lastSeconds ?? 60);
        DateTimeOffset cutoff = _clock() - TimeSpan.FromSeconds(seconds);
        string? trimmedFilter = string.IsNullOrWhiteSpace(filter) ? null : filter.Trim();

        var matches = new List<ArchivedEntry>();
        foreach (ArchivedEntry entry in _entries)
        {
            if (entry.Info.Timestamp < cutoff)
                continue;
            if (trimmedFilter is not null && !MatchesFilter(entry.Info, trimmedFilter))
                continue;
            matches.Add(entry);
        }

        return SampleEvenly(matches, MaxRecallCount);
    }

    private List<ArchivedEntry> SelectByRangeLocked(string? startTime, string? endTime, string? filter)
    {
        bool hasStart = TryParseTimeOfDay(startTime, out TimeSpan start);
        bool hasEnd = TryParseTimeOfDay(endTime, out TimeSpan end);
        if (!hasStart && !hasEnd)
            return [];

        if (!hasStart) start = TimeSpan.Zero;
        if (!hasEnd) end = new TimeSpan(23, 59, 59);

        string? trimmedFilter = string.IsNullOrWhiteSpace(filter) ? null : filter.Trim();
        var matches = new List<ArchivedEntry>();

        foreach (ArchivedEntry entry in _entries)
        {
            TimeSpan rawTod = entry.Info.Timestamp.TimeOfDay;
            TimeSpan tod = new(rawTod.Hours, rawTod.Minutes, rawTod.Seconds);
            bool inRange = start <= end
                ? tod >= start && tod <= end
                : tod >= start || tod <= end;

            if (!inRange)
                continue;
            if (trimmedFilter is not null && !MatchesFilter(entry.Info, trimmedFilter))
                continue;
            matches.Add(entry);
        }

        return SampleEvenly(matches, MaxRecallCount);
    }

    private static List<ArchivedEntry> SampleEvenly(List<ArchivedEntry> matches, int maxCount)
    {
        if (matches.Count <= maxCount)
            return matches;

        if (maxCount == 1)
            return [matches[^1]];

        var sampled = new List<ArchivedEntry>(maxCount);
        int lastIndex = matches.Count - 1;
        for (int i = 0; i < maxCount; i++)
        {
            int index = (int)Math.Round((double)i * lastIndex / (maxCount - 1), MidpointRounding.AwayFromZero);
            index = Math.Clamp(index, 0, lastIndex);
            sampled.Add(matches[index]);
        }

        return sampled;
    }

    private static bool MatchesFilter(ArchivedFrameInfo info, string filter) =>
        info.App.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        info.WindowTitle.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        info.Action.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        info.Hint.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private static bool TryParseTimeOfDay(string? raw, out TimeSpan result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string trimmed = raw.Trim();
        if (TimeOnly.TryParseExact(trimmed, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out TimeOnly timeOnly))
        {
            result = new TimeSpan(timeOnly.Hour, timeOnly.Minute, timeOnly.Second);
            return true;
        }

        if (TimeSpan.TryParse(trimmed, CultureInfo.InvariantCulture, out TimeSpan parsedSpan) &&
            parsedSpan >= TimeSpan.Zero && parsedSpan < TimeSpan.FromDays(1))
        {
            result = new TimeSpan(parsedSpan.Hours, parsedSpan.Minutes, parsedSpan.Seconds);
            return true;
        }

        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset dto))
        {
            result = new TimeSpan(dto.Hour, dto.Minute, dto.Second);
            return true;
        }

        return false;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of evicted frame file.
        }
    }
}
