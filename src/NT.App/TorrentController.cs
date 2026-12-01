using System.IO;
using NT.Torrent;

namespace NT.App;

/// <summary>What the file-selection dialog hands back; everything the controller needs to add a torrent.</summary>
public sealed record TorrentAddSelection(string? MagnetUri, byte[]? TorrentData, string Name, string SaveDirectory,
    IReadOnlyList<int>? SelectedFileIndexes, int TotalFileCount, bool StartNow, bool IsSequential = false);

/// <summary>Chooses the default save folder: the torrent-specific folder if set, else the same category rules as HTTP downloads.</summary>
public static class TorrentSavePlanner
{
    public static string DefaultFolder(AppSettings settings, IReadOnlyList<(string Path, long Length)> files)
    {
        if (!string.IsNullOrWhiteSpace(settings.TorrentDownloadDirectory)) return settings.TorrentDownloadDirectory;
        if (files.Count == 0) return settings.DownloadDirectory;
        var largest = files.OrderByDescending(f => f.Length).First();
        return CategoryHelper.GetDownloadPath(Path.GetFileName(largest.Path.Replace('/', Path.DirectorySeparatorChar)), settings);
    }
}

/// <summary>
/// Owns the lazily created <see cref="TorrentService"/>: no engine, no listening socket until the user has torrents
/// (saved ones at startup, or the first add). Disposing stops every torrent and writes fast-resume data.
/// </summary>
public sealed class TorrentController : IDisposable
{
    private readonly string _stateDirectory;
    private readonly Func<AppSettings, TorrentServiceOptions> _options;
    private readonly AppSettings _settings;
    private readonly object _lock = new();
    private Task<TorrentService>? _starting;
    private TorrentService? _service;
    private bool _disposed;
    private HashSet<string> _restored = new();
    public event Action? Changed;
    public string? StartError { get; private set; }
    /// <summary>Torrents that existed when the engine started: history for 'when downloads finish', not completions.</summary>
    public IReadOnlySet<string> RestoredIds => _restored;
    public TorrentService? Service => _service;
    public bool IsStarted => _service is not null;

    public TorrentController(string stateDirectory, AppSettings settings, Func<AppSettings, TorrentServiceOptions>? options = null)
    { _stateDirectory = stateDirectory; _settings = settings; _options = options ?? ToOptions; }

    public static bool HasSavedTorrents(string stateDirectory) => File.Exists(Path.Combine(stateDirectory, "torrents.json"));

    public static TorrentServiceOptions ToOptions(AppSettings s)
    {
        var proxy = s.BuildProxy();
        var peerProxy = proxy is not null && s.ProxyForPeers ? proxy : null;
        var trackerProxy = proxy is not null && s.ProxyForTrackers ? proxy : null;
        return new()
        {
            ListenPort = s.TorrentListenPort, EnablePex = s.TorrentEnablePex,
            // DHT and local discovery are UDP/multicast and cannot go through the proxy: off while peers are proxied, so the real address is not exposed.
            EnableDht = s.TorrentEnableDht && peerProxy is null, EnableLsd = s.TorrentEnableLsd && peerProxy is null,
            EnablePortForwarding = s.TorrentEnablePortForwarding && peerProxy is null,
            Encryption = s.TorrentEncryption switch { TorrentEncryptionMode.Required => TorrentEncryption.Required, TorrentEncryptionMode.Disabled => TorrentEncryption.Disabled, _ => TorrentEncryption.Enabled },
            MaxConnections = s.TorrentMaxConnections,
            MaxDownloadRate = KiBToBytes(s.TorrentMaxDownloadKiB), MaxUploadRate = KiBToBytes(s.TorrentMaxUploadKiB),
            PeerProxy = peerProxy, TrackerProxy = trackerProxy,
            MaxActiveDownloads = s.TorrentMaxActiveDownloads,
            MaxActiveSeeds = s.TorrentMaxActiveSeeds,
            BindInterfaceIp = string.IsNullOrWhiteSpace(s.TorrentBindInterfaceIp) ? null : s.TorrentBindInterfaceIp.Trim(),
            BlocklistPath = string.IsNullOrWhiteSpace(s.TorrentBlocklistPath) ? null : s.TorrentBlocklistPath.Trim(),
            DiskCacheMegabytes = s.TorrentDiskCacheMiB
        };
    }
    private static int KiBToBytes(int kib) => (int)Math.Min(int.MaxValue, Math.Max(0L, kib) * 1024L);

    /// <summary>Single-flight start. A failure (e.g. port in use) is reported and the next call retries.</summary>
    public Task<TorrentService> EnsureAsync()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _starting ??= StartAsync();
        }
    }
    private async Task<TorrentService> StartAsync()
    {
        try
        {
            var service = await Task.Run(() => TorrentService.CreateAsync(_stateDirectory, _options(_settings)));
            _restored = service.List().Select(j => j.Id).ToHashSet();
            lock (_lock)
            {
                if (_disposed) { _ = service.DisposeAsync().AsTask(); throw new ObjectDisposedException(nameof(TorrentController)); }
                _service = service; StartError = null;
            }
            service.Changed += (_, _) => Changed?.Invoke();
            Changed?.Invoke();
            return service;
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            lock (_lock) { _starting = null; StartError = ex.Message; }
            throw;
        }
    }

    public IReadOnlyList<TorrentJob> List()
    {
        try { return _service?.List() ?? []; }
        catch (ObjectDisposedException) { return []; }
    }

    public async Task ApplySettingsAsync(AppSettings s)
    {
        if (_service is null) return; // The next start reads the saved settings.
        var o = _options(s);
        await _service.UpdateOptionsAsync(t =>
        {
            t.ListenPort = o.ListenPort; t.EnableDht = o.EnableDht; t.EnablePex = o.EnablePex; t.EnableLsd = o.EnableLsd;
            t.EnablePortForwarding = o.EnablePortForwarding; t.Encryption = o.Encryption; t.MaxConnections = o.MaxConnections;
            t.MaxDownloadRate = o.MaxDownloadRate; t.MaxUploadRate = o.MaxUploadRate;
            t.PeerProxy = o.PeerProxy; t.TrackerProxy = o.TrackerProxy;
            t.MaxActiveDownloads = o.MaxActiveDownloads; t.MaxActiveSeeds = o.MaxActiveSeeds;
            t.BindInterfaceIp = o.BindInterfaceIp; t.BlocklistPath = o.BlocklistPath;
            t.DiskCacheMegabytes = o.DiskCacheMegabytes;
        });
    }

    /// <summary>Adds without starting, applies the file selection (skipped files never download), then starts if requested.</summary>
    public async Task<TorrentJob> AddAsync(TorrentAddSelection selection, TimeSpan? metadataTimeout = null, CancellationToken ct = default)
    {
        var service = await EnsureAsync();
        TorrentJob job;
        if (selection.TorrentData is { } data) job = await service.AddTorrentFileAsync(data, selection.SaveDirectory, start: false, ct);
        else if (selection.MagnetUri is { } magnet) job = await service.AddMagnetAsync(magnet, selection.SaveDirectory, metadataTimeout, start: false, ct);
        else throw new ArgumentException("A magnet link or torrent data is required.", nameof(selection));
        try
        {
            if (selection.SelectedFileIndexes is { } indexes)
            {
                if (job.Files.Count != selection.TotalFileCount) throw new InvalidOperationException("The torrent's file list changed after it was previewed.");
                var keep = indexes.ToHashSet();
                var skipped = job.Files.Where(f => !keep.Contains(f.Index)).Select(f => f.Index).ToList(); if (skipped.Count > 0) await service.SetFilesPriorityAsync(job.Id, skipped, FilePriority.Skip);
            }
            if (selection.IsSequential) await service.SetSequentialAsync(job.Id, true);
            if (selection.StartNow) await service.ResumeAsync(job.Id);
        }
        catch { try { await service.RemoveAsync(job.Id, deleteFiles: false); } catch { } throw; }
        return service.Get(job.Id) ?? job;
    }

    public async Task PauseAsync(string id) => await (await EnsureAsync()).PauseAsync(id);
    public async Task ResumeAsync(string id) => await (await EnsureAsync()).ResumeAsync(id);
    public async Task SetSequentialAsync(string id, bool sequential) => await (await EnsureAsync()).SetSequentialAsync(id, sequential);
    public async Task SetFilePriorityAsync(string id, int fileIndex, FilePriority priority) => await (await EnsureAsync()).SetFilePriorityAsync(id, fileIndex, priority);
    public async Task SetFilesPriorityAsync(string id, IEnumerable<int> fileIndexes, FilePriority priority) => await (await EnsureAsync()).SetFilesPriorityAsync(id, fileIndexes, priority);
    public async Task<(int Deleted, int Failed)> RemoveAsync(string id, bool deleteFiles) => await (await EnsureAsync()).RemoveDetailedAsync(id, deleteFiles);
    public IReadOnlyList<TorrentTrackerInfo> GetTrackers(string id) => _service?.GetTrackers(id) ?? [];
    public async Task<IReadOnlyList<TorrentPeerInfo>> GetPeersAsync(string id) => _service is not null ? await _service.GetPeersAsync(id) : [];
    public async Task<TorrentReannounceResult> ReannounceAsync(string id, bool force = false)
    {
        var service = await EnsureAsync();
        return await service.ReannounceAsync(id, force);
    }
    public DateTimeOffset? GetLastReannounced(string id) => _service?.GetLastReannounced(id);
    private TorrentRssService? _rss;
    public TorrentRssService Rss => _rss ??= new TorrentRssService(_stateDirectory);
    public async Task ForceStartAsync(string id) => await (await EnsureAsync()).ForceStartAsync(id);
    public async Task MoveQueueAsync(string id, int delta) => await (await EnsureAsync()).MoveQueueAsync(id, delta);
    public async Task RecheckAsync(string id) => await (await EnsureAsync()).RecheckAsync(id);
    public async Task MoveStorageAsync(string id, string newSaveDir) => await (await EnsureAsync()).MoveStorageAsync(id, newSaveDir);
    public async Task SetTorrentRateLimitsAsync(string id, int maxDownBps, int maxUpBps) => await (await EnsureAsync()).SetTorrentRateLimitsAsync(id, maxDownBps, maxUpBps);
    public async Task SetSeedRatioLimitAsync(string id, double maxRatio) => await (await EnsureAsync()).SetSeedRatioLimitAsync(id, maxRatio);
    public async Task SetCategoryAndTagsAsync(string id, string? category, IEnumerable<string>? tags) => await (await EnsureAsync()).SetCategoryAndTagsAsync(id, category, tags);
    public async Task<bool> RemoveTrackerAsync(string id, string trackerUrl) => _service is not null && await _service.RemoveTrackerAsync(id, trackerUrl);
    public async Task BanPeerAsync(string ip) => await (await EnsureAsync()).BanPeerAsync(ip);
    public async Task<bool> UnbanPeerAsync(string ip) => _service is not null && await _service.UnbanPeerAsync(ip);
    public IReadOnlyList<string> GetBannedPeers() => _service?.GetBannedPeers() ?? [];
    public async Task AddTrackerAsync(string id, Uri trackerUri)
    {
        if (_service is not null) await _service.AddTrackerAsync(id, trackerUri);
    }

    /// <summary>With 'stop seeding at ratio' enabled, pauses seeding torrents whose ratio reached the limit. Returns how many were stopped.</summary>
    public async Task<int> EnforceSeedLimitAsync()
    {
        if (_service is null || !_settings.TorrentStopSeedingAtRatio) return 0;
        int stopped = 0;
        foreach (var job in List().Where(j => j.State == "Seeding" && j.Ratio >= _settings.TorrentSeedRatioLimit))
        {
            try { await _service.PauseAsync(job.Id); stopped++; } catch (Exception ex) when (ex is KeyNotFoundException or ObjectDisposedException or InvalidOperationException) { }
        }
        return stopped;
    }

    /// <summary>Magnet from the stored identity (info hash + name). Tracker lists are not kept in the snapshot.</summary>
    public static string MagnetFor(TorrentJob job) => "magnet:?xt=urn:btih:" + job.Id + "&dn=" + Uri.EscapeDataString(job.Name);

    public void Dispose()
    {
        TorrentService? service;
        lock (_lock) { if (_disposed) return; _disposed = true; service = _service; }
        // Stops every torrent (fast-resume written) and saves the list; blocks the exit path on purpose so state is durable.
        try { service?.Dispose(); } catch { }
    }
}
