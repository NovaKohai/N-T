using System.Net;

namespace NT.Torrent;

/// <summary>Per-file download priority. <see cref="Skip"/> means the file is not downloaded.</summary>
public enum FilePriority { Skip = 0, Low = 1, Normal = 2, High = 3 }

public enum TorrentEncryption
{
    /// <summary>Only plain-text peer connections.</summary>
    Disabled,
    /// <summary>Prefer encrypted connections but accept plain-text peers.</summary>
    Enabled,
    /// <summary>Encrypted connections only.</summary>
    Required
}

/// <summary>Engine-wide settings. Rates are bytes per second, 0 = unlimited.</summary>
public sealed class TorrentServiceOptions
{
    public int ListenPort { get; set; } = 6881;
    public IPAddress ListenAddress { get; set; } = IPAddress.Any;
    public bool EnableDht { get; set; } = true;
    public bool EnablePex { get; set; } = true;
    public bool EnableLsd { get; set; } = true;
    /// <summary>UPnP / NAT-PMP port mapping.</summary>
    public bool EnablePortForwarding { get; set; } = true;
    public TorrentEncryption Encryption { get; set; } = TorrentEncryption.Enabled;
    public int MaxDownloadRate { get; set; }
    public int MaxUploadRate { get; set; }
    public int MaxConnections { get; set; } = 150;
    /// <summary>Route outgoing peer connections (TCP) through this proxy. Incoming connections, DHT, LSD and uTP are not proxied.</summary>
    public NT.Core.ProxyOptions? PeerProxy { get; set; }
    /// <summary>Route HTTP/HTTPS tracker announces and web seeds through this proxy. UDP trackers cannot be proxied and are skipped while it is set.</summary>
    public NT.Core.ProxyOptions? TrackerProxy { get; set; }
    /// <summary>Maximum active downloading torrents (0 = unlimited).</summary>
    public int MaxActiveDownloads { get; set; } = 3;
    /// <summary>Maximum active seeding torrents (0 = unlimited).</summary>
    public int MaxActiveSeeds { get; set; } = 3;
    /// <summary>Optional local interface IP address to bind outgoing and incoming torrent traffic.</summary>
    public string? BindInterfaceIp { get; set; }
    /// <summary>Optional path to a CIDR or PeerGuardian .p2p/.txt peer IP blocklist.</summary>
    public string? BlocklistPath { get; set; }
    /// <summary>Engine disk cache size in MiB (0 = disabled).</summary>
    public int DiskCacheMegabytes { get; set; } = 32;
    /// <summary>Use MonoTorrent .!mt partial file suffix while downloading.</summary>
    public bool UsePartialFiles { get; set; } = true;

    public TorrentServiceOptions Clone() => (TorrentServiceOptions)MemberwiseClone();

    public void Validate()
    {
        if (ListenPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(ListenPort), "Port must be 1-65535.");
        if (ListenAddress is null) throw new ArgumentNullException(nameof(ListenAddress));
        if (MaxDownloadRate < 0) throw new ArgumentOutOfRangeException(nameof(MaxDownloadRate));
        if (MaxUploadRate < 0) throw new ArgumentOutOfRangeException(nameof(MaxUploadRate));
        if (MaxConnections is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(MaxConnections), "Connections must be 1-10000.");
        if (MaxConnections is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(MaxConnections), "Connections must be 1-10000.");
        if (MaxActiveDownloads is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(MaxActiveDownloads), "MaxActiveDownloads must be 0-100.");
        if (MaxActiveSeeds is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(MaxActiveSeeds), "MaxActiveSeeds must be 0-100.");
        if (DiskCacheMegabytes is < 0 or > 512) throw new ArgumentOutOfRangeException(nameof(DiskCacheMegabytes), "DiskCacheMegabytes must be 0-512.");
        if (!string.IsNullOrWhiteSpace(BindInterfaceIp) && !IPAddress.TryParse(BindInterfaceIp.Trim(), out _))
            throw new ArgumentException("BindInterfaceIp must be a valid IPv4 or IPv6 address.", nameof(BindInterfaceIp));
        PeerProxy?.Validate(); TrackerProxy?.Validate();
    }
}

public sealed record TorrentFileJob(
    int Index,
    string Path,
    long Length,
    long DownloadedBytes,
    double Progress,
    FilePriority Priority,
    string FullPath)
{
    public bool Selected => Priority != FilePriority.Skip;
}

/// <summary>Immutable snapshot of one torrent. <c>State</c> uses NeoDM status names
/// (Queued, Downloading, Paused, Completed, Failed) plus Checking and Seeding.</summary>
public sealed record TorrentJob(
    string Id,
    string Name,
    string SavePath,
    long TotalBytes,
    long SelectedBytes,
    long DownloadedBytes,
    double Progress,
    long DownloadSpeed,
    long UploadSpeed,
    int Seeds,
    int Peers,
    int Connections,
    double Ratio,
    string State,
    string? Error,
    IReadOnlyList<TorrentFileJob> Files,
    bool IsSequential = false,
    int QueuePosition = 0,
    bool IsForceStarted = false,
    int MaxDownloadRate = 0,
    int MaxUploadRate = 0,
    long UploadedTotal = 0,
    long DownloadedTotal = 0,
    double SeedRatioLimit = 0,
    string Category = "",
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<int>? PieceCompletionBuckets = null,
    IReadOnlyList<int>? PieceAvailabilityBuckets = null,
    int PieceCount = 0,
    long PieceLength = 0,
    string Comment = "",
    string CreatedBy = "",
    bool IsPrivate = false,
    IReadOnlyList<string>? WebSeeds = null,
    DateTimeOffset? AddedUtc = null);

public sealed record TorrentMetadataFile(string Path, long Length);

/// <summary>Result of resolving a magnet link without adding it.</summary>
public sealed record TorrentMetadata(string Id, string Name, long TotalBytes, IReadOnlyList<TorrentMetadataFile> Files, byte[]? TorrentBytes = null);

/// <summary>Input was rejected (bad magnet, oversize or unsafe torrent, bad path).</summary>
public sealed record TorrentTrackerInfo(
    string Url,
    string Status,
    string Warning,
    string Failure,
    TimeSpan UpdateInterval,
    int Tier,
    TimeSpan MinUpdateInterval = default,
    TimeSpan TimeSinceLastAnnounce = default);

/// <summary>Outcome of requesting a manual reannounce across a torrent's tracker tiers.</summary>
public sealed record TorrentReannounceResult(
    bool Success,
    int EligibleTrackers,
    TimeSpan? CooldownRemaining,
    DateTimeOffset? LastAnnounced,
    string? Message = null);

public sealed record TorrentPeerInfo(
    string Endpoint,
    string Client,
    long DownloadSpeed,
    long UploadSpeed,
    double Progress,
    bool IsSeeder,
    bool IsEncrypted,
    string Direction = "",
    bool IsChoked = false,
    bool AmChoking = false,
    bool IsInterested = false,
    bool AmInterested = false,
    long DownloadedBytes = 0,
    long UploadedBytes = 0);

public sealed record CreateTorrentOptions(
    string SourcePath,
    string OutputTorrentPath,
    IReadOnlyList<string>? Trackers = null,
    int PieceLengthBytes = 0,
    bool IsPrivate = false,
    string? Comment = null,
    string? CreatedBy = "N&T",
    IReadOnlyList<string>? WebSeeds = null,
    bool CreateHybrid = false);

public sealed class TorrentRejectedException(string message) : ArgumentException(message);
