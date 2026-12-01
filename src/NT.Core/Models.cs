namespace NT.Core;

/// <summary>Thrown when the destination volume does not have sufficient free disk space to store or assemble the file.</summary>
public sealed class DiskSpaceException(string message) : IOException(message);

/// <summary>TargetDirectory (optional): the exact folder to save into, chosen by the user; null = the engine's own folder (category rules). It is created if
/// missing, must be writable, and is kept for the job's lifetime (also across restarts and name refinement).
/// FileName null or AutoName true = NeoDM may still refine the name from the server (Content-Disposition, redirects, Content-Type, file signature); an explicit name is kept as is.</summary>
public record DownloadRequest(
    string Url,
    string? FileName = null,
    string? Referer = null,
    string? Cookie = null,
    bool AutoName = false,
    string? TargetDirectory = null,
    string? ExpectedHash = null,
    string? HashAlgorithm = null,
    string? Quality = null,
    string? PackageId = null,
    string? PackageName = null,
    IReadOnlyList<string>? MirrorUrls = null,
    string? ArchivePassword = null,
    string? OriginalHostUrl = null,
    string? QueueId = null);

/// <summary>A detached snapshot. Poll Jobs again for fresh progress.</summary>
public sealed class DownloadJob
{
    public string Id { get; internal set; } = "";
    public string Url { get; internal set; } = "";
    public string FileName { get; internal set; } = "";
    public string FilePath { get; internal set; } = "";
    public string? Referer { get; internal set; }
    /// <summary>When the job was added; null for jobs saved before this was recorded.</summary>
    public DateTimeOffset? AddedAt { get; internal set; }
    public string Status { get; internal set; } = "Queued";
    public long TotalBytes { get; internal set; }
    public long DownloadedBytes { get; internal set; }
    public double SpeedBytesPerSecond { get; internal set; }
    public double Progress => Status == "Completed" ? 100 : TotalBytes <= 0 ? 0 : Math.Clamp(100.0 * DownloadedBytes / TotalBytes, 0, 100);
    public string? Error { get; internal set; }
    public DateTimeOffset? ScheduledAt { get; internal set; }
    public TimeSpan? RemainingTime { get; internal set; }
    public bool? ResumeSupported { get; internal set; }
    public bool IsAssembling { get; internal set; }
    public double AssemblyProgress { get; internal set; }
    public int ActiveConnectionCount { get; internal set; }
    public int ConnectionLimit { get; internal set; }
    /// <summary>The per-download speed limit in bytes per second; null = unlimited.</summary>
    public long? SpeedLimitBytesPerSecond { get; internal set; }
    public string? ExpectedHash { get; internal set; }
    public string? HashAlgorithm { get; internal set; }
    public bool? ChecksumVerified { get; internal set; }
    public string? PackageId { get; internal set; }
    public string? PackageName { get; internal set; }
    public string? QueueId { get; internal set; }
    public IReadOnlyList<string>? MirrorUrls { get; internal set; }
    public int ActiveMirrorIndex { get; internal set; }
    public DateTimeOffset? CooldownUntil { get; internal set; }
    public string? StatusDetail { get; internal set; }
    public IReadOnlyList<DownloadSegmentSnapshot> Segments { get; internal set; } = Array.Empty<DownloadSegmentSnapshot>();
    internal DownloadJob Snapshot() => (DownloadJob)MemberwiseClone();
}

/// <summary>Detached byte-range telemetry; Length includes bytes already downloaded.</summary>
public sealed record DownloadSegmentSnapshot(long Start, long Length, long DownloadedBytes, bool IsActive);

internal static class SnapshotTime
{
    public static TimeSpan? Remaining(DownloadJob job)
    {
        if (job.Status == "Completed") return TimeSpan.Zero;
        if (job.Status != "Downloading" || job.TotalBytes <= 0 || job.SpeedBytesPerSecond <= 0) return null;
        var seconds = Math.Max(0, job.TotalBytes - job.DownloadedBytes) / job.SpeedBytesPerSecond;
        return double.IsFinite(seconds) ? TimeSpan.FromSeconds(Math.Min(seconds, TimeSpan.MaxValue.TotalSeconds - 1)) : null;
    }
}

public sealed class DownloadOptions
{
    public int MaxConcurrentDownloads { get; init; } = 3;
    public bool StrictSequential { get; init; } = false;
    public int MaxSegments { get; init; } = 4;
    public bool EnableDynamicSegmentation { get; init; } = true;
    public long MinimumSegmentSize { get; init; } = 256 * 1024;
    public int RetryCount { get; init; } = 3;
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Global aggregate speed limit in bytes per second across all concurrent downloads; null = unlimited.</summary>
    public long? GlobalSpeedLimit { get; init; }
    /// <summary>Optional proxy for all HTTP(S) transfers; null or disabled means a direct connection.</summary>
    public ProxyOptions? Proxy { get; init; }
    internal void Validate()
    {
        if (MaxConcurrentDownloads is < 1 or > 16 || MaxSegments is < 1 or > 32 ||
            MinimumSegmentSize < 65536 || RetryCount is < 0 or > 8 ||
            RequestTimeout < TimeSpan.FromMilliseconds(100) || RequestTimeout > TimeSpan.FromMinutes(5) ||
            GlobalSpeedLimit is <= 0)
            throw new ArgumentOutOfRangeException(nameof(DownloadOptions));
        Proxy?.Validate();
    }
}

public static class DownloadFileNames
{
    public static string Sanitize(string? value)
    {
        value ??= "download.bin";
        var chars = value.Select(c => c < 32 || c == 127 || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray();
        var name = new string(chars).Trim(' ', '.');
        if (name.Length == 0) name = "download.bin";
        var stem = name.Split('.')[0].TrimEnd(' ');
        if (new[] { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" }.Contains(stem, StringComparer.OrdinalIgnoreCase) ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
            stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && "123456789¹²³".Contains(stem[3])))
            name = "_" + name;
        if (name.Length > 180)
        {
            var extension = Path.GetExtension(name);
            if (extension.Length > 20) extension = "";
            name = name[..(180 - extension.Length)] + extension;
        }
        name = name.TrimEnd(' ', '.');
        return name.Length == 0 ? "download.bin" : name;
    }
}

public enum FileDeleteOutcome { NotRequested, Deleted, Missing, Failed }

/// <summary>Result of removing a job; <c>Problem</c> explains a failed file deletion (the job is removed regardless).</summary>
public sealed record RemoveResult(bool JobRemoved, FileDeleteOutcome File, string? Problem);

public sealed record HlsManifestCheckpoint(
    string PlaylistUrl,
    bool IsFmp4,
    string? MapUri,
    List<HlsSegmentEntry> Segments,
    DateTimeOffset SavedAtUtc);

public sealed record HlsSegmentEntry(
    int Index,
    string Url,
    double Duration,
    string? MapUri,
    string ChunkFile);

public enum QueueScheduleKind { None, OneTime, Weekly }

/// <summary>Schedule rule attached to a named download queue.</summary>
public sealed record DownloadQueueSchedule(
    QueueScheduleKind Kind = QueueScheduleKind.None,
    TimeSpan StartTime = default,
    DateTimeOffset? OneTimeDateUtc = null,
    int DaysMask = 0x7F,
    bool StopAtEnabled = false,
    TimeSpan StopTime = default)
{
    public static readonly DownloadQueueSchedule Empty = new();
}

/// <summary>Immutable snapshot of a download queue and its ordered job IDs.</summary>
public sealed record DownloadQueueSnapshot(
    string Id,
    string Name,
    bool IsBuiltIn,
    bool IsRunning,
    int MaxConcurrentDownloads,
    DownloadQueueSchedule Schedule,
    string CompletionActionName,
    bool CompletionForce,
    IReadOnlyList<string> JobIds);

/// <summary>Mutable configuration applied to a queue via <see cref="DownloadManager.ConfigureQueue"/>.</summary>
public sealed record DownloadQueueSettings(
    string Name,
    int MaxConcurrentDownloads,
    DownloadQueueSchedule Schedule,
    string CompletionActionName = "None",
    bool CompletionForce = false);
