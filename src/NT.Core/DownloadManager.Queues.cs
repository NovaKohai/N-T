using System.Diagnostics;
using System.Text.Json;

namespace NT.Core;

public sealed partial class DownloadManager
{
    public const string MainQueueId = "main";

    private readonly string queuesPath;
    private readonly List<QueueEntry> queues = new();
    public event Action<string>? QueueCompleted;

    public IReadOnlyList<DownloadQueueSnapshot> Queues
    {
        get { lock (gate) return queues.Select(SnapshotQueueLocked).ToArray(); }
    }

    private sealed class QueueEntry
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public bool IsBuiltIn { get; set; }
        public bool IsRunning { get; set; }
        public bool CompletedThisRun { get; set; }
        public int MaxConcurrentDownloads { get; set; } = 1;
        public DownloadQueueSchedule Schedule { get; set; } = DownloadQueueSchedule.Empty;
        public string CompletionActionName { get; set; } = "None";
        public bool CompletionForce { get; set; }
        public List<string> JobIds { get; set; } = new();
        public long LastStartMinuteKey { get; set; } = -1;
        public long LastStopMinuteKey { get; set; } = -1;
    }

    private sealed class SavedQueueRecord
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public bool IsBuiltIn { get; set; }
        public int MaxConcurrentDownloads { get; set; } = 1;
        public DownloadQueueSchedule? Schedule { get; set; }
        public string? CompletionActionName { get; set; }
        public bool CompletionForce { get; set; }
        public List<string>? JobIds { get; set; }
    }

    private static DownloadQueueSnapshot SnapshotQueueLocked(QueueEntry q) => new(
        q.Id,
        q.Name,
        q.IsBuiltIn,
        q.IsRunning,
        q.MaxConcurrentDownloads,
        q.Schedule,
        q.CompletionActionName,
        q.CompletionForce,
        q.JobIds.ToArray());

    private QueueEntry FindQueueLocked(string queueId) =>
        queues.FirstOrDefault(q => string.Equals(q.Id, queueId, StringComparison.Ordinal))
        ?? throw new KeyNotFoundException("Download queue was not found.");

    private QueueEntry? TryFindQueueLocked(string? queueId) =>
        string.IsNullOrWhiteSpace(queueId)
            ? null
            : queues.FirstOrDefault(q => string.Equals(q.Id, queueId.Trim(), StringComparison.Ordinal));

    private static string ValidateQueueName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0 || trimmed.Length > 60)
            throw new ArgumentException("Queue name must be between 1 and 60 characters.", nameof(name));
        return trimmed;
    }

    private static DownloadQueueSchedule NormalizeSchedule(DownloadQueueSchedule? s)
    {
        s ??= DownloadQueueSchedule.Empty;
        if (s.StartTime < TimeSpan.Zero || s.StartTime >= TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(s.StartTime), "Start time must be within 00:00 to 23:59.");
        if (s.StopTime < TimeSpan.Zero || s.StopTime >= TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(s.StopTime), "Stop time must be within 00:00 to 23:59.");
        int days = s.DaysMask & 0x7F;
        if (s.Kind == QueueScheduleKind.Weekly && days == 0)
            throw new ArgumentException("Select at least one day of the week for weekly scheduling.");
        return s with { DaysMask = days == 0 ? 0x7F : days };
    }

    public DownloadQueueSnapshot CreateQueue(string name, int maxConcurrentDownloads = 1)
    {
        var cleanName = ValidateQueueName(name);
        if (maxConcurrentDownloads is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentDownloads), "Concurrent downloads must be between 1 and 16.");

        DownloadQueueSnapshot snap;
        lock (gate)
        {
            ThrowIfDisposed();
            if (queues.Any(q => string.Equals(q.Name, cleanName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("A queue with that name already exists.");
            var entry = new QueueEntry
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Name = cleanName,
                IsBuiltIn = false,
                MaxConcurrentDownloads = maxConcurrentDownloads
            };
            queues.Add(entry);
            SaveQueuesLocked();
            snap = SnapshotQueueLocked(entry);
        }
        Notify();
        return snap;
    }

    public void RenameQueue(string queueId, string newName)
    {
        var cleanName = ValidateQueueName(newName);
        lock (gate)
        {
            ThrowIfDisposed();
            var q = FindQueueLocked(queueId);
            if (q.IsBuiltIn) throw new InvalidOperationException("Built-in queues cannot be renamed.");
            if (queues.Any(other => other != q && string.Equals(other.Name, cleanName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("A queue with that name already exists.");
            q.Name = cleanName;
            SaveQueuesLocked();
        }
        Notify();
    }

    public void DeleteQueue(string queueId)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            var q = FindQueueLocked(queueId);
            if (q.IsBuiltIn) throw new InvalidOperationException("The main download queue cannot be deleted.");
            foreach (var jobId in q.JobIds.ToArray())
            {
                var w = jobs.FirstOrDefault(x => x.Job.Id == jobId);
                if (w is null) continue;
                w.Job.QueueId = null;
                if (w.Job.Status == "Downloading" || w.Job.Status == "Queued")
                {
                    w.Job.Status = "Paused";
                    w.Job.SpeedBytesPerSecond = 0;
                    w.Cancellation?.Cancel();
                }
            }
            queues.Remove(q);
            SaveAllLocked();
        }
        Notify();
    }

    public DownloadQueueSnapshot ConfigureQueue(string queueId, DownloadQueueSettings settings)
    {
        var cleanName = ValidateQueueName(settings.Name);
        if (settings.MaxConcurrentDownloads is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(settings.MaxConcurrentDownloads), "Concurrent downloads must be between 1 and 16.");
        var normSchedule = NormalizeSchedule(settings.Schedule);
        var actionName = string.IsNullOrWhiteSpace(settings.CompletionActionName) ? "None" : settings.CompletionActionName.Trim();

        DownloadQueueSnapshot snap;
        lock (gate)
        {
            ThrowIfDisposed();
            var q = FindQueueLocked(queueId);
            if (!q.IsBuiltIn && !string.Equals(q.Name, cleanName, StringComparison.OrdinalIgnoreCase))
            {
                if (queues.Any(other => other != q && string.Equals(other.Name, cleanName, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("A queue with that name already exists.");
                q.Name = cleanName;
            }
            q.MaxConcurrentDownloads = settings.MaxConcurrentDownloads;
            q.Schedule = normSchedule;
            q.CompletionActionName = actionName;
            q.CompletionForce = settings.CompletionForce;
            q.LastStartMinuteKey = -1;
            q.LastStopMinuteKey = -1;
            SaveQueuesLocked();
            snap = SnapshotQueueLocked(q);
        }
        Notify();
        Tick(null);
        return snap;
    }

    public void AssignToQueue(string jobId, string? queueId)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            var w = Find(jobId);
            QueueEntry? target = null;
            if (!string.IsNullOrWhiteSpace(queueId))
                target = FindQueueLocked(queueId.Trim());

            if (string.Equals(w.Job.QueueId, target?.Id, StringComparison.Ordinal)) return;

            if (w.Job.QueueId is { } oldQId && TryFindQueueLocked(oldQId) is { } oldQ)
                oldQ.JobIds.Remove(w.Job.Id);

            w.Job.QueueId = target?.Id;
            if (target is not null)
            {
                if (!target.JobIds.Contains(w.Job.Id)) target.JobIds.Add(w.Job.Id);
                if (w.Job.Status is "Downloading" or "Connecting" or "Queued")
                {
                    if (!target.IsRunning)
                    {
                        w.Job.Status = "Paused";
                        w.Job.SpeedBytesPerSecond = 0;
                        w.Cancellation?.Cancel();
                    }
                }
                else if (w.Job.Status == "Paused" && target.IsRunning)
                {
                    w.Job.Error = null;
                    w.Job.Status = w.Job.ScheduledAt > DateTimeOffset.UtcNow ? "Scheduled" : "Queued";
                }
            }
            SaveAllLocked();
        }
        Notify();
        Tick(null);
    }

    public bool MoveJobInQueue(string queueId, string jobId, int delta)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            var q = FindQueueLocked(queueId);
            int index = q.JobIds.IndexOf(jobId);
            if (index < 0) return false;
            int target = Math.Clamp(index + delta, 0, q.JobIds.Count - 1);
            if (target == index) return false;
            q.JobIds.RemoveAt(index);
            q.JobIds.Insert(target, jobId);
            SaveQueuesLocked();
        }
        Notify();
        Tick(null);
        return true;
    }

    public bool MoveJobInQueueTo(string queueId, string jobId, int targetIndex)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            var q = FindQueueLocked(queueId);
            int index = q.JobIds.IndexOf(jobId);
            if (index < 0) return false;
            int clamped = Math.Clamp(targetIndex, 0, q.JobIds.Count - 1);
            if (clamped == index) return false;
            q.JobIds.RemoveAt(index);
            q.JobIds.Insert(clamped, jobId);
            SaveQueuesLocked();
        }
        Notify();
        Tick(null);
        return true;
    }

    public int StartQueue(string queueId)
    {
        int eligible = 0;
        lock (gate)
        {
            ThrowIfDisposed();
            var q = FindQueueLocked(queueId);
            var now = DateTimeOffset.UtcNow;
            bool changedJobs = false;
            foreach (var jobId in q.JobIds)
            {
                var w = jobs.FirstOrDefault(x => x.Job.Id == jobId);
                if (w is null) continue;
                if (w.Job.Status == "Paused")
                {
                    w.Job.Error = null;
                    w.Job.Status = w.Job.ScheduledAt > now ? "Scheduled" : "Queued";
                    changedJobs = true;
                    eligible++;
                }
                else if (w.Job.Status is "Queued" or "Downloading" or "Connecting" || (w.Job.Status == "Scheduled" && w.Job.ScheduledAt <= now))
                {
                    eligible++;
                }
            }
            q.IsRunning = eligible > 0;
            q.CompletedThisRun = false;
            if (changedJobs) SaveLocked();
            SaveQueuesLocked();
        }
        Notify();
        Tick(null);
        return eligible;
    }

    public int StopQueue(string queueId)
    {
        int stopped = 0;
        lock (gate)
        {
            ThrowIfDisposed();
            var q = FindQueueLocked(queueId);
            q.IsRunning = false;
            q.CompletedThisRun = false;
            bool changedJobs = false;
            foreach (var jobId in q.JobIds)
            {
                var w = jobs.FirstOrDefault(x => x.Job.Id == jobId);
                if (w is null) continue;
                if (w.Job.Status is "Downloading" or "Connecting" or "Queued")
                {
                    w.Job.Status = "Paused";
                    w.Job.SpeedBytesPerSecond = 0;
                    w.Cancellation?.Cancel();
                    changedJobs = true;
                    stopped++;
                }
            }
            if (changedJobs) SaveLocked();
            SaveQueuesLocked();
        }
        Notify();
        return stopped;
    }

    private void StartQueueForScheduleLocked(QueueEntry q, DateTimeOffset now)
    {
        int eligible = 0;
        foreach (var jobId in q.JobIds)
        {
            var w = jobs.FirstOrDefault(x => x.Job.Id == jobId);
            if (w is null) continue;
            if (w.Job.Status == "Paused")
            {
                w.Job.Error = null;
                w.Job.Status = w.Job.ScheduledAt > now ? "Scheduled" : "Queued";
                eligible++;
            }
            else if (w.Job.Status is "Queued" or "Downloading" or "Connecting" || (w.Job.Status == "Scheduled" && w.Job.ScheduledAt <= now))
            {
                eligible++;
            }
        }
        if (eligible > 0)
        {
            q.IsRunning = true;
            q.CompletedThisRun = false;
        }
    }

    private void StopQueueForScheduleLocked(QueueEntry q)
    {
        q.IsRunning = false;
        q.CompletedThisRun = false;
        foreach (var jobId in q.JobIds)
        {
            var w = jobs.FirstOrDefault(x => x.Job.Id == jobId);
            if (w is null) continue;
            if (w.Job.Status is "Downloading" or "Connecting" or "Queued")
            {
                w.Job.Status = "Paused";
                w.Job.SpeedBytesPerSecond = 0;
                w.Cancellation?.Cancel();
            }
        }
    }

    private static long LocalMinuteKey(DateTimeOffset local) =>
        (((local.Year * 100L + local.Month) * 100L + local.Day) * 100L + local.Hour) * 100L + local.Minute;

    private bool EvaluateQueueSchedulesLocked(DateTimeOffset now)
    {
        bool changed = false;
        var localNow = now.ToLocalTime();
        long minuteKey = LocalMinuteKey(localNow);

        foreach (var q in queues)
        {
            var sched = q.Schedule;
            if (sched.StopAtEnabled && q.IsRunning && q.LastStopMinuteKey != minuteKey)
            {
                var stopToday = new DateTimeOffset(localNow.Date + sched.StopTime, localNow.Offset);
                var sinceStop = localNow - stopToday;
                if (sinceStop >= TimeSpan.Zero && sinceStop < TimeSpan.FromMinutes(2))
                {
                    q.LastStopMinuteKey = minuteKey;
                    StopQueueForScheduleLocked(q);
                    changed = true;
                    continue;
                }
            }

            if (sched.Kind == QueueScheduleKind.OneTime && sched.OneTimeDateUtc is { } oneUtc && q.LastStartMinuteKey != minuteKey)
            {
                var since = now - oneUtc;
                if (since >= TimeSpan.Zero && since < TimeSpan.FromMinutes(5))
                {
                    q.LastStartMinuteKey = minuteKey;
                    q.Schedule = sched with { Kind = QueueScheduleKind.None };
                    StartQueueForScheduleLocked(q, now);
                    changed = true;
                }
            }
            else if (sched.Kind == QueueScheduleKind.Weekly && q.LastStartMinuteKey != minuteKey)
            {
                int dayBit = 1 << (int)localNow.DayOfWeek;
                if ((sched.DaysMask & dayBit) != 0)
                {
                    var startToday = new DateTimeOffset(localNow.Date + sched.StartTime, localNow.Offset);
                    var since = localNow - startToday;
                    if (since >= TimeSpan.Zero && since < TimeSpan.FromMinutes(2))
                    {
                        q.LastStartMinuteKey = minuteKey;
                        StartQueueForScheduleLocked(q, now);
                        changed = true;
                    }
                }
            }
        }

        return changed;
    }

    private bool LaunchQueueJobsLocked(DateTimeOffset now, out List<string>? completedQueueIds)
    {
        bool notify = false;
        completedQueueIds = null;

        foreach (var q in queues)
        {
            if (!q.IsRunning) continue;

            int qActive = activeJobs.Count(w => string.Equals(w.Job.QueueId, q.Id, StringComparison.Ordinal));
            int limit = options.StrictSequential ? 1 : q.MaxConcurrentDownloads;
            bool hasPending = false;

            foreach (var jobId in q.JobIds)
            {
                var w = jobs.FirstOrDefault(x => x.Job.Id == jobId);
                if (w is null) continue;
                bool due = w.Job.Status == "Queued" || (w.Job.Status == "Scheduled" && w.Job.ScheduledAt <= now);
                if (!due) continue;
                hasPending = true;
                if (w.Runner != null || qActive >= limit) continue;

                LaunchWorkLocked(w);
                qActive++;
                notify = true;
            }

            if (qActive == 0 && !hasPending)
            {
                q.IsRunning = false;
                if (q.CompletedThisRun)
                {
                    q.CompletedThisRun = false;
                    (completedQueueIds ??= new()).Add(q.Id);
                }
                notify = true;
            }
        }

        return notify;
    }

    private void NotifyQueueCompleted(List<string>? queueIds)
    {
        if (queueIds is null || queueIds.Count == 0) return;
        var handlers = QueueCompleted;
        if (handlers is null) return;
        foreach (var qid in queueIds)
        {
            var id = qid;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                foreach (Action<string> handler in handlers.GetInvocationList())
                {
                    try { handler(id); } catch { }
                }
            });
        }
    }

    private void SaveAllLocked()
    {
        SaveLocked();
        SaveQueuesLocked();
    }

    private void SaveQueuesLocked()
    {
        var records = queues.Select(q => new SavedQueueRecord
        {
            Id = q.Id,
            Name = q.Name,
            IsBuiltIn = q.IsBuiltIn,
            MaxConcurrentDownloads = q.MaxConcurrentDownloads,
            Schedule = q.Schedule,
            CompletionActionName = q.CompletionActionName,
            CompletionForce = q.CompletionForce,
            JobIds = q.JobIds.ToList()
        }).ToArray();

        var temporary = queuesPath + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, records, JsonOptions);
                file.Flush(true);
            }
            File.Move(temporary, queuesPath, true);
        }
        catch
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            throw;
        }
    }

    private void RestoreQueuesLocked()
    {
        queues.Clear();
        if (File.Exists(queuesPath))
        {
            SavedQueueRecord[] records;
            try
            {
                records = JsonSerializer.Deserialize<SavedQueueRecord[]>(File.ReadAllText(queuesPath))
                    ?? throw new JsonException("Empty queues.");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("queues.json is corrupt; preserve or repair it before reopening.", ex);
            }

            foreach (var r in records)
            {
                if (string.IsNullOrWhiteSpace(r.Id) || queues.Any(q => string.Equals(q.Id, r.Id, StringComparison.Ordinal)))
                    throw new InvalidDataException("Invalid saved download queue entry.");
                var maxConc = r.MaxConcurrentDownloads is >= 1 and <= 16 ? r.MaxConcurrentDownloads : 1;
                var name = string.IsNullOrWhiteSpace(r.Name) ? r.Id : r.Name.Trim();
                var schedule = r.Schedule ?? DownloadQueueSchedule.Empty;
                var validJobIds = (r.JobIds ?? [])
                    .Where(id => jobs.Any(w => w.Job.Id == id))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                queues.Add(new QueueEntry
                {
                    Id = r.Id.Trim(),
                    Name = name,
                    IsBuiltIn = r.IsBuiltIn || r.Id == MainQueueId,
                    IsRunning = false,
                    MaxConcurrentDownloads = maxConc,
                    Schedule = schedule,
                    CompletionActionName = string.IsNullOrWhiteSpace(r.CompletionActionName) ? "None" : r.CompletionActionName,
                    CompletionForce = r.CompletionForce,
                    JobIds = validJobIds
                });
            }
        }

        if (!queues.Any(q => string.Equals(q.Id, MainQueueId, StringComparison.Ordinal)))
        {
            queues.Insert(0, new QueueEntry
            {
                Id = MainQueueId,
                Name = "Main download queue",
                IsBuiltIn = true,
                MaxConcurrentDownloads = 1
            });
        }

        foreach (var w in jobs)
        {
            if (w.Job.QueueId is not { } qid) continue;
            var q = TryFindQueueLocked(qid);
            if (q is null) w.Job.QueueId = null;
            else if (!q.JobIds.Contains(w.Job.Id)) q.JobIds.Add(w.Job.Id);
        }
    }
}
