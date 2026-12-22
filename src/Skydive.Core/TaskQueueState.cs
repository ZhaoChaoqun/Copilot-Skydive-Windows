namespace Skydive.Core;

public enum SessionTaskStatus
{
    Queued,
    Active,
    Finished,
    Dismissed
}

public sealed record SessionTaskItem(string Id, string Title, SessionTaskStatus Status);

/// <summary>
/// Thread-safe lightweight task queue aligned 1:1 with macOS SkydiveAppSession (966ab77),
/// backing task.activate, task.dismiss, and task.finish commands plus Tier-2 Active task headers.
/// </summary>
public sealed class TaskQueueState
{
    private readonly object _lock = new();
    private readonly List<MutableTask> _tasks = [];
    private int _nextSeq;

    private sealed class MutableTask(string id, string title, SessionTaskStatus status)
    {
        public string Id { get; } = id;
        public string Title { get; set; } = title;
        public SessionTaskStatus Status { get; set; } = status;
    }

    public static bool IsValidTaskId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64)
            return false;
        foreach (char c in id)
        {
            bool ok = (c is >= 'a' and <= 'z') ||
                      (c is >= 'A' and <= 'Z') ||
                      (c is >= '0' and <= '9') ||
                      c is '_' or '-';
            if (!ok) return false;
        }
        return true;
    }

    public string EnqueueAndActivate(string title, string? explicitId = null)
    {
        string normalizedTitle = NormalizeTitle(title);
        lock (_lock)
        {
            string id = !string.IsNullOrWhiteSpace(explicitId) && IsValidTaskId(explicitId.Trim())
                ? explicitId.Trim()
                : $"task-{++_nextSeq}";

            // Demote any previously active task back to Queued so interrupted tasks are preserved for resumption.
            foreach (var t in _tasks)
            {
                if (t.Status == SessionTaskStatus.Active)
                    t.Status = SessionTaskStatus.Queued;
            }

            var existing = _tasks.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
            if (existing != null)
            {
                existing.Title = normalizedTitle;
                existing.Status = SessionTaskStatus.Active;
            }
            else
            {
                _tasks.Add(new MutableTask(id, normalizedTitle, SessionTaskStatus.Active));
            }

            TrimHistoryLocked();
            return id;
        }
    }

    public IReadOnlyList<SessionTaskItem> Snapshot()
    {
        lock (_lock)
        {
            return _tasks.Select(t => new SessionTaskItem(t.Id, t.Title, t.Status)).ToArray();
        }
    }

    public SessionTaskItem? ActiveTask
    {
        get
        {
            lock (_lock)
            {
                var t = _tasks.FirstOrDefault(x => x.Status == SessionTaskStatus.Active);
                return t == null ? null : new SessionTaskItem(t.Id, t.Title, t.Status);
            }
        }
    }

    public string Activate(string id)
    {
        if (!IsValidTaskId(id))
            throw new AssistantException($"Invalid task ID '{id}'. Expected [a-zA-Z0-9_-].");

        lock (_lock)
        {
            var target = _tasks.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
            if (target == null)
                throw new AssistantException($"Unknown task ID '{id}'.");

            foreach (var t in _tasks)
            {
                if (t.Status == SessionTaskStatus.Active)
                    t.Status = SessionTaskStatus.Queued;
            }
            target.Status = SessionTaskStatus.Active;
            return target.Id;
        }
    }

    public string Dismiss(string id)
    {
        if (!IsValidTaskId(id))
            throw new AssistantException($"Invalid task ID '{id}'. Expected [a-zA-Z0-9_-].");

        lock (_lock)
        {
            var target = _tasks.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
            if (target == null)
                throw new AssistantException($"Unknown task ID '{id}'.");

            target.Status = SessionTaskStatus.Dismissed;
            return target.Id;
        }
    }

    public string Finish(string? id = null)
    {
        lock (_lock)
        {
            MutableTask? target;
            if (!string.IsNullOrWhiteSpace(id))
            {
                if (!IsValidTaskId(id))
                    throw new AssistantException($"Invalid task ID '{id}'. Expected [a-zA-Z0-9_-].");
                target = _tasks.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
            }
            else
            {
                target = _tasks.FirstOrDefault(t => t.Status == SessionTaskStatus.Active);
            }

            if (target == null)
                throw new AssistantException(string.IsNullOrWhiteSpace(id)
                    ? "No active task to finish."
                    : $"Unknown task ID '{id}'.");

            target.Status = SessionTaskStatus.Finished;
            return target.Id;
        }
    }

    public void MarkFinishedIfStillActive(string id)
    {
        lock (_lock)
        {
            var target = _tasks.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
            if (target is { Status: SessionTaskStatus.Active })
                target.Status = SessionTaskStatus.Finished;
        }
    }

    public string FormatSummaryLine()
    {
        lock (_lock)
        {
            var active = _tasks.FirstOrDefault(t => t.Status == SessionTaskStatus.Active);
            var queued = _tasks.Where(t => t.Status == SessionTaskStatus.Queued).ToList();
            if (active == null && queued.Count == 0)
                return string.Empty;

            var parts = new List<string>(2);
            if (active != null)
                parts.Add($"active={active.Id} (\"{active.Title}\")");
            if (queued.Count > 0)
                parts.Add("queued=[" + string.Join(", ", queued.Select(q => $"{q.Id} (\"{q.Title}\")")) + "]");
            return string.Join("; ", parts);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _tasks.Clear();
            _nextSeq = 0;
        }
    }

    private void TrimHistoryLocked()
    {
        // Bound closed history while never dropping active or queued items.
        while (_tasks.Count > 40)
        {
            int idx = _tasks.FindIndex(t => t.Status is SessionTaskStatus.Finished or SessionTaskStatus.Dismissed);
            if (idx < 0) break;
            _tasks.RemoveAt(idx);
        }
    }

    private static string NormalizeTitle(string title)
    {
        string clean = (title ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length == 0) return "untitled";
        return clean.Length <= 64 ? clean : clean[..64] + "…";
    }
}
