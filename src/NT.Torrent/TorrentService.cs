using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using MonoTorrent;
using MonoTorrent.BEncoding;
using MonoTorrent.Client;
using MonoTorrent.Connections;
using MonoTorrent.Connections.Peer;
using MonoTorrent.Connections.Tracker;
using MonoTorrent.PiecePicking;
using MonoTorrent.Trackers;
using MtTorrent = MonoTorrent.Torrent;

namespace NT.Torrent;

/// <summary>
/// NeoDM BitTorrent service: thin, validated wrapper over the MIT-licensed MonoTorrent engine.
/// Torrents are added (and magnets resolved) only after their names and paths pass validation, and no
/// file is ever written outside the torrent's save directory. All public members are thread-safe.
/// </summary>
public sealed partial class TorrentService : IAsyncDisposable, IDisposable
{
    sealed class Entry
    {
        public required string Id;
        public required TorrentManager Manager;
        public required string SavePath;
        public bool Paused;
        public bool PausedByQueue;
        public bool ForceStarted;
        public string? Error;
        public long[] CachedFileDownloaded = [];
        public bool IsSequential;
        public int QueueOrder;
        public DateTimeOffset AddedUtc = DateTimeOffset.UtcNow;
        public int MaxDownloadRate;
        public int MaxUploadRate;
        public readonly RateGate DownGate = new();
        public readonly RateGate UpGate = new();
        public long BaseUploaded;
        public long BaseDownloaded;
        public double SeedRatioLimit;
        public string Category = "";
        public List<string> Tags = [];
        public List<string> WebSeeds = [];
        public volatile bool Rechecking;
        public double? RecheckProgress;
        public int[]? CachedAvailabilityBuckets;
        public EventHandler<TorrentStateChangedEventArgs>? Handler;
        public EventHandler<PeerConnectedEventArgs>? PeerConnectedHandler;
        public EventHandler<PeerDisconnectedEventArgs>? PeerDisconnectedHandler;
        public DateTimeOffset? LastReannounced;
    }

    readonly TorrentStateStore _store;
    readonly ClientEngine _engine;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly RateGate _downGate = new(), _upGate = new();
    readonly PeerConnectionTracker _peerTracker = new();
    readonly PeerFilterSet _peerFilter = new();
    readonly CancellationTokenSource _disposeCts = new();
    readonly List<Task> _backgroundTasks = [];
    readonly object _lock = new();
    readonly Dictionary<string, Entry> _entries = new();
    readonly Timer _timer;
    TorrentServiceOptions _options;
    int _nextQueueOrder;
    long _lastAvailPollTick;
    int _reconciling;
    int _disposed;

    public static readonly TimeSpan DefaultMetadataTimeout = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan DefaultReannounceCooldown = TimeSpan.FromSeconds(30);

    /// <summary>Largest accepted .torrent file in bytes.</summary>
    public long MaxTorrentFileBytes { get; set; } = TorrentValidator.DefaultMaxTorrentFileBytes;

    /// <summary>Problems met while restoring persisted state (skipped entries, corrupt state file).</summary>
    public IReadOnlyList<string> RestoreWarnings { get; private set; } = [];

    /// <summary>Raised (on a thread-pool thread) after any change: state, progress tick, add/remove, settings.</summary>
    public event EventHandler? Changed;

    TorrentService(string stateDir, TorrentServiceOptions options)
    {
        _store = new TorrentStateStore(stateDir);
        _options = options;
        _store.EnsureDirs();

        if (!string.IsNullOrWhiteSpace(options.BlocklistPath))
        {
            try { _peerFilter.SetStaticBlocklist(IpBlocklist.LoadFromFile(options.BlocklistPath)); }
            catch { _peerFilter.SetStaticBlocklist(IpBlocklist.Empty); }
        }

        var b = new EngineSettingsBuilder
        {
            CacheDirectory = _store.CacheDir,
            AutoSaveLoadFastResume = true,
            AutoSaveLoadDhtCache = options.EnableDht,
            AutoSaveLoadMagnetLinkMetadata = true,
            DiskCacheBytes = (int)Math.Min(int.MaxValue, (long)options.DiskCacheMegabytes * 1024 * 1024),
            UsePartialFiles = options.UsePartialFiles,
        };
        ApplyEngine(b, options);
        _downGate.SetRate(options.MaxDownloadRate);
        _upGate.SetRate(options.MaxUploadRate);
        _engine = new ClientEngine(b.ToSettings(), CreateFactories());
        _timer = new Timer(_ => Tick(), null, 1000, 1000);
    }

    /// <summary>Creates the service and restores persisted torrents (all restored paused).</summary>
    public static async Task<TorrentService> CreateAsync(string stateDir, TorrentServiceOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(stateDir)) throw new ArgumentException("State directory is required.", nameof(stateDir));
        var o = (options ?? new TorrentServiceOptions()).Clone();
        o.Validate();
        var svc = new TorrentService(Path.GetFullPath(stateDir), o);
        try { await svc.RestoreAsync(); }
        catch { await svc.DisposeAsync(); throw; }
        return svc;
    }

    bool AllowLoopbackTargets
    {
        get
        {
            lock (_lock)
                return _options.ListenAddress.Equals(IPAddress.Loopback) || _options.ListenAddress.Equals(IPAddress.IPv6Loopback);
        }
    }

    IPAddress? GetBindAddress()
    {
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(_options.BindInterfaceIp) &&
                IPAddress.TryParse(_options.BindInterfaceIp.Trim(), out var ip))
            {
                return ip;
            }
            return null;
        }
    }

    /// <summary>Peer connections (outgoing and accepted) pass through global + per-torrent RateGates and IP filters.</summary>
    Factories CreateFactories()
    {
        var f = Factories.Default;
        IPeerConnection Wrap(IPeerConnection c) => new ThrottledPeerConnection(c, _downGate, _upGate, _peerTracker);
        IPeerConnection Peer(Uri u) => PeerProxy is { IsEnabled: true } proxy
            ? new ProxiedPeerConnection(u, proxy, _peerFilter)
            : Factories.Default.CreatePeerConnection(u)!;
        return f.WithPeerConnectionCreator("ipv4", u => Wrap(Peer(u)))
                .WithPeerConnectionCreator("ipv6", u => Wrap(Peer(u)))
                .WithPeerConnectionListenerCreator(ep => new ThrottledListener(Factories.Default.CreatePeerConnectionListener(ep), _downGate, _upGate, _peerTracker, _peerFilter))
                .WithSocketConnectorCreator(() => new BoundSocketConnector(GetBindAddress, _peerFilter))
                .WithHttpClientCreator(af => TrackerHttp.Create(TrackerProxy, af, GetBindAddress(), AllowLoopbackTargets))
                .WithTrackerCreator("http", u => HttpTracker(u))
                .WithTrackerCreator("https", u => HttpTracker(u))
                .WithTrackerCreator("udp", u => TrackerProxy is { IsEnabled: true } ? new BlockedTracker(u) : Factories.Default.CreateTracker(u)!);
    }

    ITracker HttpTracker(Uri uri)
    {
        HttpClient Client(AddressFamily family) => TrackerHttp.Create(TrackerProxy, family, GetBindAddress(), AllowLoopbackTargets);
        return new Tracker(new HttpTrackerConnection(uri, Client, AddressFamily.InterNetwork), new HttpTrackerConnection(uri, Client, AddressFamily.InterNetworkV6));
    }

    /// <summary>Proxy currently applied to outgoing peer connections (null = direct).</summary>
    public NT.Core.ProxyOptions? PeerProxy { get { lock (_lock) return _options.PeerProxy; } }
    /// <summary>Proxy currently applied to HTTP/HTTPS tracker traffic (null = direct).</summary>
    public NT.Core.ProxyOptions? TrackerProxy { get { lock (_lock) return _options.TrackerProxy; } }

    static void ApplyEngine(EngineSettingsBuilder b, TorrentServiceOptions o)
    {
        var listenIp = IPAddress.TryParse(o.BindInterfaceIp?.Trim(), out var bindIp) ? bindIp : o.ListenAddress;
        string familyKey = listenIp.AddressFamily == AddressFamily.InterNetworkV6 ? "ipv6" : "ipv4";
        b.ListenEndPoints = new Dictionary<string, IPEndPoint> { [familyKey] = new IPEndPoint(listenIp, o.ListenPort) };
        b.DhtEndPoint = o.EnableDht ? new IPEndPoint(listenIp, o.ListenPort) : null;
        b.AllowLocalPeerDiscovery = o.EnableLsd;
        b.AllowPortForwarding = o.EnablePortForwarding;
        b.AutoSaveLoadDhtCache = o.EnableDht;
        b.DiskCacheBytes = (int)Math.Min(int.MaxValue, (long)o.DiskCacheMegabytes * 1024 * 1024);
        b.UsePartialFiles = o.UsePartialFiles;
        b.MaximumConnections = o.MaxConnections;
        b.AllowedEncryption = o.Encryption switch
        {
            TorrentEncryption.Disabled => [EncryptionType.PlainText],
            TorrentEncryption.Required => [EncryptionType.RC4Header, EncryptionType.RC4Full],
            _ => [EncryptionType.RC4Header, EncryptionType.RC4Full, EncryptionType.PlainText],
        };
    }

    static TorrentSettings TorrentSettingsFor(TorrentServiceOptions o, TorrentSettings? basis = null) =>
        new TorrentSettingsBuilder(basis ?? new TorrentSettingsBuilder().ToSettings())
        {
            AllowDht = o.EnableDht,
            AllowPeerExchange = o.EnablePex,
            MaximumConnections = o.MaxConnections,
        }.ToSettings();

    async Task ApplyTorrentSettingsAsync()
    {
        foreach (var e in Entries())
            await e.Manager.UpdateSettingsAsync(TorrentSettingsFor(_options, e.Manager.Settings));
    }

    /// <summary>Global limits currently enforced on all peer traffic (bytes/s, 0 = unlimited).</summary>
    public (long Download, long Upload) EffectiveRateLimits => (_downGate.Rate, _upGate.Rate);

    // ------------------------------------------------------------------ options

    public TorrentServiceOptions Options { get { lock (_lock) return _options.Clone(); } }

    /// <summary>Applies a validated change to engine settings and reloads queue/blocklist limits immediately.</summary>
    public async Task UpdateOptionsAsync(Action<TorrentServiceOptions> change)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(change);
        await _gate.WaitAsync();
        try
        {
            ThrowIfDisposed();
            var o = Options; change(o); o.Validate();
            bool blocklistChanged = !string.Equals(o.BlocklistPath, _options.BlocklistPath, StringComparison.OrdinalIgnoreCase);

            var b = new EngineSettingsBuilder(_engine.Settings);
            ApplyEngine(b, o);
            await _engine.UpdateSettingsAsync(b.ToSettings());
            lock (_lock) _options = o;
            _downGate.SetRate(o.MaxDownloadRate);
            _upGate.SetRate(o.MaxUploadRate);

            if (blocklistChanged)
            {
                var bl = !string.IsNullOrWhiteSpace(o.BlocklistPath)
                    ? IpBlocklist.LoadFromFile(o.BlocklistPath)
                    : IpBlocklist.Empty;
                _peerFilter.SetStaticBlocklist(bl);
                foreach (var banned in _peerFilter.BannedAddresses)
                    _peerTracker.DisconnectBlocked(banned);
            }

            await ApplyTorrentSettingsAsync();
            await ReconcileQueueLockedAsync();
        }
        finally { _gate.Release(); }
        RaiseChanged();
    }

    public Task SetRateLimitsAsync(int maxDownloadBytesPerSecond, int maxUploadBytesPerSecond) =>
        UpdateOptionsAsync(o => { o.MaxDownloadRate = maxDownloadBytesPerSecond; o.MaxUploadRate = maxUploadBytesPerSecond; });
    public Task SetMaxConnectionsAsync(int max) => UpdateOptionsAsync(o => o.MaxConnections = max);
    public Task SetListenPortAsync(int port) => UpdateOptionsAsync(o => o.ListenPort = port);
    public Task SetDiscoveryAsync(bool dht, bool pex, bool lsd) =>
        UpdateOptionsAsync(o => { o.EnableDht = dht; o.EnablePex = pex; o.EnableLsd = lsd; });
    public Task SetEncryptionAsync(TorrentEncryption mode) => UpdateOptionsAsync(o => o.Encryption = mode);

    /// <summary>Effective engine limits as MonoTorrent sees them (for diagnostics/tests).</summary>
    public (int Connections, int Port, bool Dht, bool Lsd) EngineSettingsView()
    {
        var s = _engine.Settings;
        return (s.MaximumConnections,
            s.ListenEndPoints.Values.FirstOrDefault()?.Port ?? 0, s.DhtEndPoint is not null, s.AllowLocalPeerDiscovery);
    }

    // ------------------------------------------------------------------ add

    public async Task<TorrentMetadata> FetchMetadataAsync(string magnetUri, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var magnet = TorrentValidator.ParseMagnet(magnetUri);
        var (t, bytes) = await ResolveMagnetAsync(magnet, timeout ?? DefaultMetadataTimeout, ct);
        return new TorrentMetadata(HashOf(t.InfoHashes), t.Name, t.Size,
            t.Files.Select(f => new TorrentMetadataFile(f.Path, f.Length)).ToList(), bytes);
    }

    public async Task<TorrentJob> AddMagnetAsync(string magnetUri, string saveDir, TimeSpan? metadataTimeout = null,
        bool start = true, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var magnet = TorrentValidator.ParseMagnet(magnetUri);
        var webSeeds = TorrentValidator.ParseMagnetWebSeeds(magnetUri, AllowLoopbackTargets);
        var dir = TorrentValidator.NormalizeSaveDir(saveDir);
        var (torrent, file) = await ResolveMagnetAsync(magnet, metadataTimeout ?? DefaultMetadataTimeout, ct);
        if (webSeeds.Count > 0)
        {
            (torrent, file) = InjectWebSeeds(file, webSeeds);
        }
        return await AddAsync(torrent, file, dir, start, null, null);
    }

    public async Task<TorrentJob> AddTorrentFileAsync(string path, string saveDir, bool start = true, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(path)) throw new TorrentRejectedException("Torrent path is empty.");
        FileInfo fi;
        try { fi = new FileInfo(path); } catch (Exception ex) { throw new TorrentRejectedException("Invalid torrent path: " + ex.Message); }
        if (!fi.Exists) throw new FileNotFoundException("Torrent file not found.", path);
        if (fi.Length > MaxTorrentFileBytes) throw new TorrentRejectedException($"Torrent file is larger than {MaxTorrentFileBytes} bytes.");
        return await AddTorrentFileAsync(await File.ReadAllBytesAsync(path, ct), saveDir, start, ct);
    }

    public async Task<TorrentJob> AddTorrentFileAsync(byte[] data, string saveDir, bool start = true, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(data);
        var dir = TorrentValidator.NormalizeSaveDir(saveDir);
        var torrent = TorrentValidator.LoadTorrent(data, MaxTorrentFileBytes);
        return await AddAsync(torrent, data, dir, start, null, null);
    }

    (MtTorrent Torrent, byte[] Bytes) InjectWebSeeds(byte[] torrentBytes, IReadOnlyList<Uri> webSeeds)
    {
        var root = BEncodedValue.Decode<BEncodedDictionary>(torrentBytes);
        BEncodedList urlList;
        if (root.TryGetValue("url-list", out var raw) && raw is BEncodedList existing) urlList = existing;
        else { urlList = new BEncodedList(); root["url-list"] = urlList; }

        var existingSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in urlList)
            if (item is BEncodedString s) existingSet.Add(s.Text);

        foreach (var ws in webSeeds)
            if (existingSet.Add(ws.AbsoluteUri))
                urlList.Add((BEncodedString)ws.AbsoluteUri);

        var updated = root.Encode();
        return (TorrentValidator.LoadTorrent(updated, MaxTorrentFileBytes), updated);
    }

    async Task<(MtTorrent, byte[])> ResolveMagnetAsync(MagnetLink magnet, TimeSpan timeout, CancellationToken ct)
    {
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var fetch = _engine.DownloadMetadataAsync(magnet, cts.Token);
        ReadOnlyMemory<byte> meta;
        try { meta = await fetch; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Magnet metadata not received within {timeout.TotalSeconds:0} s.");
        }
        finally { cts.Cancel(); }

        BEncodedDictionary root;
        try
        {
            var decoded = BEncodedValue.Decode<BEncodedDictionary>(meta.Span);
            if (decoded.ContainsKey("info")) root = decoded;
            else root = new BEncodedDictionary { ["info"] = decoded };
        }
        catch (Exception ex) { throw new TorrentRejectedException("Magnet metadata is malformed: " + ex.Message); }
        if (magnet.AnnounceUrls.Count > 0)
        {
            if (!root.ContainsKey("announce")) root["announce"] = (BEncodedString)magnet.AnnounceUrls[0];
            BEncodedList announceList;
            if (root.TryGetValue("announce-list", out var raw) && raw is BEncodedList existing) announceList = existing;
            else { announceList = new BEncodedList(); root["announce-list"] = announceList; }
            var existingUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tv in announceList) if (tv is BEncodedList tl) foreach (var u in tl) if (u is BEncodedString bs) existingUrls.Add(bs.Text);
            var newTier = new BEncodedList();
            foreach (var u in magnet.AnnounceUrls) if (existingUrls.Add(u)) newTier.Add((BEncodedString)u);
            if (newTier.Count > 0) announceList.Add(newTier);
        }
        else if (!root.ContainsKey("announce") && root.TryGetValue("announce-list", out var al) && al is BEncodedList alList && alList.Count > 0 && alList[0] is BEncodedList firstTier && firstTier.Count > 0 && firstTier[0] is BEncodedString firstTracker)
        {
            root["announce"] = firstTracker;
        }
        var bytes = root.Encode();
        var torrent = TorrentValidator.LoadTorrent(bytes, MaxTorrentFileBytes);
        if (torrent.InfoHashes.V1OrV2 != magnet.InfoHashes.V1OrV2)
            throw new TorrentRejectedException("Received metadata does not match the magnet's info hash.");
        return (torrent, bytes);
    }

    async Task<TorrentJob> AddAsync(MtTorrent torrent, byte[] fileBytes, string saveDir, bool start, int[]? priorities, long[]? cached)
    {
        await _gate.WaitAsync();
        try
        {
            ThrowIfDisposed();
            var id = HashOf(torrent.InfoHashes);
            lock (_lock) if (_entries.ContainsKey(id)) throw new InvalidOperationException("Torrent is already added: " + id);
            var job = await AddLockedAsync(torrent, fileBytes, saveDir, start, priorities, cached, persistTorrent: true);
            SaveState();
            RaiseChanged();
            return job;
        }
        finally { _gate.Release(); }
    }

    async Task<TorrentJob> AddLockedAsync(MtTorrent torrent, byte[] fileBytes, string saveDir, bool start,
        int[]? priorities, long[]? cached, bool persistTorrent, SavedTorrent? savedMeta = null)
    {
        var id = HashOf(torrent.InfoHashes);
        Directory.CreateDirectory(saveDir);
        var manager = await _engine.AddAsync(torrent, saveDir, TorrentSettingsFor(_options));
        try
        {
            TorrentValidator.EnsureInside(saveDir, manager);
            if (persistTorrent)
            {
                long required = 0;
                for (int i = 0; i < manager.Files.Count; i++)
                {
                    if (priorities is null || priorities[i] != (int)FilePriority.Skip)
                        required += manager.Files[i].Length;
                }
                long alreadyDone = cached?.Sum() ?? 0;
                long needed = Math.Max(0, required - alreadyDone);
                TorrentValidator.EnsureDiskSpace(saveDir, needed);
            }
        }
        catch { await _engine.RemoveAsync(manager, RemoveMode.KeepAllData); throw; }

        if (persistTorrent) _store.WriteTorrent(id, fileBytes);

        int assignedOrder;
        lock (_lock) assignedOrder = savedMeta?.QueueOrder ?? _nextQueueOrder++;
        if (savedMeta is not null && savedMeta.QueueOrder >= _nextQueueOrder)
            _nextQueueOrder = savedMeta.QueueOrder + 1;

        var seeds = torrent.HttpSeeds?.Select(u => u.AbsoluteUri).ToList() ?? [];
        if (savedMeta?.WebSeeds is { Count: > 0 })
        {
            foreach (var ws in savedMeta.WebSeeds)
                if (!seeds.Contains(ws, StringComparer.OrdinalIgnoreCase)) seeds.Add(ws);
        }

        var entry = new Entry
        {
            Id = id,
            Manager = manager,
            SavePath = saveDir,
            Paused = !start,
            PausedByQueue = savedMeta?.PausedByQueue ?? false,
            ForceStarted = savedMeta?.ForceStarted ?? false,
            IsSequential = savedMeta?.IsSequential ?? false,
            QueueOrder = assignedOrder,
            AddedUtc = savedMeta?.AddedUtc ?? DateTimeOffset.UtcNow,
            MaxDownloadRate = savedMeta?.MaxDownloadRate ?? 0,
            MaxUploadRate = savedMeta?.MaxUploadRate ?? 0,
            BaseUploaded = savedMeta?.CumulativeUploaded ?? 0,
            BaseDownloaded = savedMeta?.CumulativeDownloaded ?? 0,
            SeedRatioLimit = savedMeta?.SeedRatioLimit ?? 0,
            Category = savedMeta?.Category ?? "",
            Tags = savedMeta?.Tags is { Count: > 0 } ? [.. savedMeta.Tags] : [],
            WebSeeds = seeds
        };
        entry.DownGate.SetRate(entry.MaxDownloadRate);
        entry.UpGate.SetRate(entry.MaxUploadRate);

        if (entry.IsSequential) await manager.ChangePickerAsync(new StreamingPieceRequester());
        if (cached is not null && cached.Length == manager.Files.Count) entry.CachedFileDownloaded = cached;
        if (priorities is not null && priorities.Length == manager.Files.Count)
            for (int i = 0; i < priorities.Length; i++)
                if (priorities[i] != (int)FilePriority.Normal)
                    await manager.SetFilePriorityAsync(manager.Files[i], ToMono((FilePriority)priorities[i]));

        AttachManagerHandlers(entry);
        lock (_lock) _entries[id] = entry;
        if (start)
        {
            await StartEntryAsync(entry);
            await ReconcileQueueLockedAsync();
        }
        return Snapshot(entry);
    }

    // ------------------------------------------------------------------ queries

    public IReadOnlyList<TorrentJob> List()
    {
        ThrowIfDisposed();
        return Entries().OrderBy(e => e.QueueOrder).ThenBy(e => e.Manager.Name, StringComparer.OrdinalIgnoreCase).Select(Snapshot).ToList();
    }

    public TorrentJob? Get(string id)
    {
        ThrowIfDisposed();
        Entry? e; lock (_lock) _entries.TryGetValue(id ?? "", out e);
        return e is null ? null : Snapshot(e);
    }

    // ------------------------------------------------------------------ control

    public Task PauseAsync(string id) => Control(id, async e =>
    {
        e.Paused = true;
        e.PausedByQueue = false;
        e.ForceStarted = false;
        await e.Manager.StopAsync(TimeSpan.FromSeconds(10));
        await ReconcileQueueLockedAsync();
    });

    public Task ResumeAsync(string id) => Control(id, async e =>
    {
        e.Paused = false;
        e.PausedByQueue = false;
        e.Error = null;
        await StartEntryAsync(e);
        await ReconcileQueueLockedAsync();
    });

    public async Task RemoveAsync(string id, bool deleteFiles) => await RemoveDetailedAsync(id, deleteFiles);

    public async Task<(int Deleted, int Failed)> RemoveDetailedAsync(string id, bool deleteFiles)
    {
        (int Deleted, int Failed) report = (0, 0);
        ThrowIfDisposed();
        await _gate.WaitAsync();
        try
        {
            ThrowIfDisposed();
            var e = Require(id);
            var m = e.Manager;
            DetachManagerHandlers(e);
            try { await m.StopAsync(TimeSpan.FromSeconds(10)); } catch { }
            var paths = m.Files.SelectMany(f => new[] { f.FullPath, f.DownloadCompleteFullPath, f.DownloadIncompleteFullPath })
                .Where(p => !string.IsNullOrEmpty(p)).Distinct().ToList();
            await _engine.RemoveAsync(m, RemoveMode.CacheDataOnly);
            lock (_lock) _entries.Remove(id);
            try { File.Delete(_store.TorrentPath(id)); } catch { }
            if (deleteFiles) report = DeleteFiles(e.SavePath, paths);
            await ReconcileQueueLockedAsync();
            SaveState();
        }
        finally { _gate.Release(); }
        RaiseChanged();
        return report;
    }

    public Task SetFilePriorityAsync(string id, int fileIndex, FilePriority priority) => Control(id, async e =>
    {
        if (!Enum.IsDefined(priority)) throw new ArgumentOutOfRangeException(nameof(priority));
        var files = e.Manager.Files;
        if (fileIndex < 0 || fileIndex >= files.Count) throw new ArgumentOutOfRangeException(nameof(fileIndex));
        await e.Manager.SetFilePriorityAsync(files[fileIndex], ToMono(priority));
    });

    public Task SkipFileAsync(string id, int fileIndex) => SetFilePriorityAsync(id, fileIndex, FilePriority.Skip);

    public Task SetFilesPriorityAsync(string id, IEnumerable<int> fileIndexes, FilePriority priority) => Control(id, async e =>
    {
        if (!Enum.IsDefined(priority)) throw new ArgumentOutOfRangeException(nameof(priority));
        var files = e.Manager.Files;
        var monoPriority = ToMono(priority);
        foreach (var fileIndex in fileIndexes)
        {
            if (fileIndex < 0 || fileIndex >= files.Count) throw new ArgumentOutOfRangeException(nameof(fileIndexes));
            await e.Manager.SetFilePriorityAsync(files[fileIndex], monoPriority);
        }
    });

    public Task SetSequentialAsync(string id, bool sequential) => Control(id, async e =>
    {
        if (e.IsSequential == sequential) return;
        e.IsSequential = sequential;
        bool wasRunning = e.Manager.State is not TorrentState.Stopped and not TorrentState.Paused;
        if (wasRunning)
        {
            await e.Manager.StopAsync(TimeSpan.FromSeconds(10));
        }
        if (sequential)
            await e.Manager.ChangePickerAsync(new StreamingPieceRequester());
        else
            await e.Manager.ChangePickerAsync(new StandardPieceRequester(new PieceRequesterSettings()));
        if (wasRunning && !e.Paused && !e.PausedByQueue)
        {
            await StartEntryAsync(e);
        }
    });

    public async Task<bool> AddPeerAsync(string id, IPEndPoint peer)
    {
        ThrowIfDisposed();
        var e = Require(id);
        if (_peerFilter.IsBlocked(peer.Address)) return false;
        string scheme = peer.AddressFamily == AddressFamily.InterNetworkV6 ? "ipv6" : "ipv4";
        string host = peer.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{peer.Address}]" : peer.Address.ToString();
        return await e.Manager.AddPeerAsync(new PeerInfo(new Uri($"{scheme}://{host}:{peer.Port}")));
    }

    public IReadOnlyList<TorrentTrackerInfo> GetTrackers(string id)
    {
        ThrowIfDisposed();
        var e = Require(id);
        var result = new List<TorrentTrackerInfo>();
        var tiers = e.Manager.TrackerManager?.Tiers;
        if (tiers is null) return result;

        for (int tierIndex = 0; tierIndex < tiers.Count; tierIndex++)
        {
            var tier = tiers[tierIndex];
            foreach (var tracker in tier.Trackers)
            {
                result.Add(new TorrentTrackerInfo(
                    tracker.Uri?.ToString() ?? "",
                    tracker.Status.ToString(),
                    tracker.WarningMessage ?? "",
                    tracker.FailureMessage ?? "",
                    tracker.UpdateInterval,
                    tierIndex,
                    tracker.MinUpdateInterval,
                    tracker.TimeSinceLastAnnounce
                ));
            }
        }
        return result;
    }

    public async Task<IReadOnlyList<TorrentPeerInfo>> GetPeersAsync(string id)
    {
        ThrowIfDisposed();
        var e = Require(id);
        var list = await e.Manager.GetPeersAsync();
        if (e.Manager.Torrent is { } t && t.PieceCount() > 0)
        {
            e.CachedAvailabilityBuckets = BuildPieceAvailabilityBuckets(t.PieceCount(), list);
        }
        var result = new List<TorrentPeerInfo>(list.Count);
        foreach (var peer in list)
        {
            result.Add(new TorrentPeerInfo(
                peer.Uri?.ToString() ?? "",
                peer.ClientApp.ToString(),
                peer.Monitor?.DownloadRate ?? 0,
                peer.Monitor?.UploadRate ?? 0,
                peer.BitField?.PercentComplete ?? 0,
                peer.IsSeeder,
                peer.EncryptionType != 0,
                peer.ConnectionDirection.ToString(),
                peer.IsChoking,
                peer.AmChoking,
                peer.IsInterested,
                peer.AmInterested,
                peer.Monitor?.DataBytesReceived ?? 0,
                peer.Monitor?.DataBytesSent ?? 0
            ));
        }
        return result;
    }

    public async Task<TorrentReannounceResult> ReannounceAsync(string id, bool force = false)
    {
        ThrowIfDisposed();
        var e = Require(id);
        if (e.Manager.TrackerManager is not { } tm)
        {
            return new TorrentReannounceResult(false, 0, null, null, "Tracker manager unavailable.");
        }

        var now = DateTimeOffset.UtcNow;
        if (!force && e.LastReannounced.HasValue)
        {
            var elapsed = now - e.LastReannounced.Value;
            if (elapsed < DefaultReannounceCooldown)
            {
                var remaining = DefaultReannounceCooldown - elapsed;
                return new TorrentReannounceResult(false, 0, remaining, e.LastReannounced, $"Cooldown active ({Math.Ceiling(remaining.TotalSeconds)}s remaining).");
            }
        }

        int eligibleCount = 0;
        if (tm.Tiers is { } tiers)
        {
            foreach (var tier in tiers)
            {
                foreach (var tracker in tier.Trackers)
                {
                    if (tracker.TimeSinceLastAnnounce >= tracker.MinUpdateInterval || tracker.TimeSinceLastAnnounce == TimeSpan.MaxValue)
                        eligibleCount++;
                }
            }
        }

        await tm.AnnounceAsync(CancellationToken.None);
        try { await tm.ScrapeAsync(CancellationToken.None); } catch { }

        e.LastReannounced = DateTimeOffset.UtcNow;
        RaiseChanged();

        return new TorrentReannounceResult(true, eligibleCount, null, e.LastReannounced, "Trackers updated successfully.");
    }

    public DateTimeOffset? GetLastReannounced(string id)
    {
        ThrowIfDisposed();
        return Require(id).LastReannounced;
    }

    public Task AddTrackerAsync(string id, Uri trackerUri) => AddTrackersAsync(id, [trackerUri.ToString()]);

    async Task Control(string id, Func<Entry, Task> action)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync();
        try
        {
            ThrowIfDisposed();
            await action(Require(id));
            SaveState();
        }
        finally { _gate.Release(); }
        RaiseChanged();
    }

    async Task StartEntryAsync(Entry e)
    {
        try
        {
            long required = 0, downloaded = 0;
            foreach (var f in e.Manager.Files)
            {
                if (f.Priority != Priority.DoNotDownload)
                {
                    required += f.Length;
                    downloaded += f.BitField.AllTrue ? f.Length : (long)(f.Length * f.BitField.PercentComplete / 100.0);
                }
            }
            long remaining = Math.Max(0, required - downloaded);
            TorrentValidator.EnsureDiskSpace(e.SavePath, remaining);
            await e.Manager.StartAsync();
        }
        catch (Exception ex) { e.Error = ex.Message; }
    }

    static (int Deleted, int Failed) DeleteFiles(string saveDir, IEnumerable<string> paths)
    {
        int deleted = 0, failed = 0;
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in paths)
        {
            if (!TorrentValidator.IsInside(saveDir, p)) continue;
            try { if (File.Exists(p)) { File.Delete(p); deleted++; } } catch { failed++; }
            for (var d = Path.GetDirectoryName(Path.GetFullPath(p)); d is not null && TorrentValidator.IsInside(saveDir, d); d = Path.GetDirectoryName(d))
                dirs.Add(d);
        }
        foreach (var d in dirs.OrderByDescending(x => x.Length))
            try { Directory.Delete(d, false); } catch { }
        return (deleted, failed);
    }

    // ------------------------------------------------------------------ snapshots

    Entry Require(string id)
    {
        lock (_lock) if (_entries.TryGetValue(id ?? "", out var e)) return e;
        throw new KeyNotFoundException("Unknown torrent: " + id);
    }

    List<Entry> Entries() { lock (_lock) return _entries.Values.ToList(); }

    static bool IsCompleteLocked(Entry e)
    {
        var files = e.Manager.Files;
        bool live = e.Manager.HashChecked;
        long selected = 0, selectedDone = 0;
        bool anySelected = false;
        for (int i = 0; i < files.Count; i++)
        {
            var f = files[i];
            if (f.Priority == Priority.DoNotDownload) continue;
            anySelected = true;
            long done = live
                ? (f.BitField.AllTrue ? f.Length : (long)(f.Length * f.BitField.PercentComplete / 100.0))
                : (i < e.CachedFileDownloaded.Length ? e.CachedFileDownloaded[i] : 0);
            selected += f.Length;
            selectedDone += done;
        }
        return files.Count > 0 && anySelected && (selected == 0 || selectedDone >= selected);
    }

    TorrentJob Snapshot(Entry e)
    {
        var m = e.Manager;
        var files = m.Files;
        bool live = m.HashChecked;
        var list = new List<TorrentFileJob>(files.Count);
        long total = 0, selected = 0, downloaded = 0, selectedDone = 0;
        for (int i = 0; i < files.Count; i++)
        {
            var f = files[i];
            long done = live
                ? (f.BitField.AllTrue ? f.Length : (long)(f.Length * f.BitField.PercentComplete / 100.0))
                : (i < e.CachedFileDownloaded.Length ? e.CachedFileDownloaded[i] : 0);
            var pr = FromMono(f.Priority);
            list.Add(new TorrentFileJob(i, f.Path, f.Length, done, f.Length == 0 ? 100 : done * 100.0 / f.Length, pr, f.FullPath));
            total += f.Length; downloaded += done;
            if (pr != FilePriority.Skip) { selected += f.Length; selectedDone += done; }
        }
        bool complete = list.Count > 0 && list.Any(f => f.Selected) && (selected == 0 || selectedDone >= selected);
        string? error = e.Error ?? m.Error?.Exception?.Message;
        string state;
        if (e.Rechecking) state = "Checking";
        else if (error != null || m.State == TorrentState.Error) state = "Failed";
        else if (e.PausedByQueue && !e.Paused) state = "Queued";
        else state = m.State switch
        {
            TorrentState.Hashing or TorrentState.HashingPaused or TorrentState.FetchingHashes => "Checking",
            TorrentState.Downloading => complete ? "Seeding" : "Downloading",
            TorrentState.Seeding => "Seeding",
            TorrentState.Starting or TorrentState.Metadata => "Queued",
            _ => complete ? "Completed" : "Paused",
        };
        bool active = state is "Downloading" or "Seeding" or "Checking" or "Queued";
        double progress = e.Rechecking && e.RecheckProgress.HasValue
            ? Math.Clamp(e.RecheckProgress.Value, 0, 100)
            : (selected == 0 ? 0 : Math.Min(100, selectedDone * 100.0 / selected));

        long totalUploaded = e.BaseUploaded + m.Monitor.DataBytesSent;
        long totalDownloaded = Math.Max(downloaded, e.BaseDownloaded + m.Monitor.DataBytesReceived);
        double ratio = (double)totalUploaded / Math.Max(1, downloaded > 0 ? downloaded : totalDownloaded);

        int pieceCount = m.Torrent?.PieceCount() ?? 0;
        long pieceLength = m.Torrent?.PieceLength ?? 0;
        var completionBuckets = BuildPieceCompletionBuckets(m, e);

        return new TorrentJob(
            e.Id, m.Name, e.SavePath, total, selected, downloaded,
            progress,
            active ? m.Monitor.DownloadRate : 0, active ? m.Monitor.UploadRate : 0,
            m.Peers.Seeds, m.Peers.Leechs, m.OpenConnections,
            ratio, state, error, list, e.IsSequential,
            e.QueueOrder, e.ForceStarted, e.MaxDownloadRate, e.MaxUploadRate,
            totalUploaded, totalDownloaded, e.SeedRatioLimit, e.Category, [.. e.Tags],
            completionBuckets, e.CachedAvailabilityBuckets ?? [],
            pieceCount, pieceLength,
            m.Torrent?.Comment ?? "", m.Torrent?.CreatedBy ?? "",
            m.TrackerManager?.Private ?? false, [.. e.WebSeeds], e.AddedUtc);
    }

    static string HashOf(InfoHashes h) => Convert.ToHexString(h.V1OrV2.Span).ToLowerInvariant();

    static Priority ToMono(FilePriority p) => p switch
    {
        FilePriority.Skip => Priority.DoNotDownload,
        FilePriority.Low => Priority.Low,
        FilePriority.High => Priority.High,
        _ => Priority.Normal,
    };

    static FilePriority FromMono(Priority p) => p switch
    {
        Priority.DoNotDownload => FilePriority.Skip,
        Priority.Lowest or Priority.Low => FilePriority.Low,
        Priority.High or Priority.Highest or Priority.Immediate => FilePriority.High,
        _ => FilePriority.Normal,
    };

    // ------------------------------------------------------------------ persistence

    void SaveState()
    {
        var st = new SavedState
        {
            BannedIps = _peerFilter.BannedAddresses.Select(ip => ip.ToString()).ToList()
        };
        foreach (var e in Entries().OrderBy(x => x.QueueOrder))
        {
            var s = Snapshot(e);
            if (e.Manager.HashChecked) e.CachedFileDownloaded = s.Files.Select(f => f.DownloadedBytes).ToArray();
            st.Torrents.Add(new SavedTorrent
            {
                Id = e.Id,
                SavePath = e.SavePath,
                TorrentFile = e.Id + ".torrent",
                Priorities = s.Files.Select(f => (int)f.Priority).ToArray(),
                FileDownloaded = e.CachedFileDownloaded.Length == s.Files.Count ? e.CachedFileDownloaded : s.Files.Select(f => f.DownloadedBytes).ToArray(),
                IsSequential = e.IsSequential,
                AddedUtc = e.AddedUtc,
                QueueOrder = e.QueueOrder,
                ForceStarted = e.ForceStarted,
                PausedByQueue = e.PausedByQueue,
                MaxDownloadRate = e.MaxDownloadRate,
                MaxUploadRate = e.MaxUploadRate,
                CumulativeUploaded = e.BaseUploaded + e.Manager.Monitor.DataBytesSent,
                CumulativeDownloaded = e.BaseDownloaded + e.Manager.Monitor.DataBytesReceived,
                SeedRatioLimit = e.SeedRatioLimit,
                Category = e.Category,
                Tags = [.. e.Tags],
                WebSeeds = [.. e.WebSeeds],
            });
        }
        _store.Save(st);
    }

    async Task RestoreAsync()
    {
        var warnings = new List<string>();
        var st = _store.Load(out var w);
        if (w is not null) warnings.Add(w);
        foreach (var ipStr in st.BannedIps)
        {
            if (IPAddress.TryParse(ipStr, out var bip)) _peerFilter.Ban(bip);
        }
        await _gate.WaitAsync();
        try
        {
            foreach (var s in st.Torrents)
            {
                try
                {
                    var file = _store.TorrentPath(s.Id);
                    var bytes = await File.ReadAllBytesAsync(file);
                    var torrent = TorrentValidator.LoadTorrent(bytes, MaxTorrentFileBytes);
                    if (HashOf(torrent.InfoHashes) != s.Id) throw new TorrentRejectedException("stored torrent does not match its id");
                    var dir = TorrentValidator.NormalizeSaveDir(s.SavePath);
                    await AddLockedAsync(torrent, bytes, dir, start: false, s.Priorities, s.FileDownloaded, persistTorrent: false, savedMeta: s);
                }
                catch (Exception ex)
                {
                    warnings.Add($"Skipped torrent {s.Id}: {ex.Message}");
                }
            }
        }
        finally { _gate.Release(); }
        RestoreWarnings = warnings;
    }

    // ------------------------------------------------------------------ events / lifetime

    void Tick()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            var entries = Entries();
            bool anyActive = entries.Any(e => e.Rechecking || e.Manager.State is TorrentState.Downloading or TorrentState.Seeding or TorrentState.Hashing or TorrentState.Starting);
            if (anyActive) RaiseChanged();

            // Check ratio limits & refresh availability roughly every 3s without blocking Timer
            long nowTick = Environment.TickCount64;
            bool pollAvail = nowTick - Interlocked.Read(ref _lastAvailPollTick) >= 3000;
            if (pollAvail) Interlocked.Exchange(ref _lastAvailPollTick, nowTick);

            foreach (var e in entries)
            {
                if (e.SeedRatioLimit > 0 && !e.Paused && !e.Rechecking && IsCompleteLocked(e))
                {
                    var snap = Snapshot(e);
                    if (snap.Ratio >= e.SeedRatioLimit)
                    {
                        TrackBackgroundTask(Task.Run(() => PauseAsync(e.Id)));
                    }
                }
                if (pollAvail && e.Manager.State is TorrentState.Downloading or TorrentState.Seeding)
                {
                    TrackBackgroundTask(RefreshPeerAvailabilityAsync(e));
                }
            }
        }
        catch { }
    }

    async Task RefreshPeerAvailabilityAsync(Entry e)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var t = e.Manager.Torrent;
            if (t is null || t.PieceCount() <= 0) return;
            var peers = await e.Manager.GetPeersAsync().ConfigureAwait(false);
            e.CachedAvailabilityBuckets = BuildPieceAvailabilityBuckets(t.PieceCount(), peers);
        }
        catch { }
    }

    void TrackBackgroundTask(Task t)
    {
        lock (_lock) _backgroundTasks.Add(t);
        t.ContinueWith(done =>
        {
            lock (_lock) _backgroundTasks.Remove(done);
        }, TaskScheduler.Default);
    }

    void RaiseChanged()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var h = Changed;
        if (h is null) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try { h(this, EventArgs.Empty); } catch { }
        });
    }

    void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>Stops all torrents (writing fast-resume data), waits for background tasks, saves state, and releases the engine.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _timer.DisposeAsync();
        try { _disposeCts.Cancel(); } catch { }

        Task[] pending;
        lock (_lock) pending = [.. _backgroundTasks];
        if (pending.Length > 0)
        {
            try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }

        await _gate.WaitAsync();
        try
        {
            foreach (var e in Entries())
            {
                DetachManagerHandlers(e);
                try { await e.Manager.StopAsync(TimeSpan.FromSeconds(10)); } catch { }
            }
            try { SaveState(); } catch { }
            try { _engine.Dispose(); } catch { }
        }
        finally { _gate.Release(); }
        _disposeCts.Dispose();
    }

    public void Dispose() => Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();
}
