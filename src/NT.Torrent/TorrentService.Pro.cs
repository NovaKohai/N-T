using System.Net;
using MonoTorrent;
using MonoTorrent.BEncoding;
using MonoTorrent.Client;
using MonoTorrent.PiecePicking;
using MtTorrent = MonoTorrent.Torrent;

namespace NT.Torrent;

public sealed partial class TorrentService
{
    void AttachManagerHandlers(Entry entry)
    {
        entry.Handler = (_, args) =>
        {
            if (args.NewState == TorrentState.Seeding && args.OldState == TorrentState.Downloading)
            {
                ScheduleReconcileQueue();
            }
            RaiseChanged();
        };
        entry.PeerConnectedHandler = (_, args) =>
        {
            var host = args.Peer.Uri?.Host.Trim('[', ']');
            if (IPAddress.TryParse(host, out var ip) && _peerFilter.IsBlocked(ip))
            {
                _peerTracker.DisconnectBlocked(ip);
                return;
            }
            _peerTracker.BindTorrent(args.Peer.Uri, entry.Id, entry.DownGate, entry.UpGate);
            RaiseChanged();
        };
        entry.PeerDisconnectedHandler = (_, args) =>
        {
            _peerTracker.UnbindTorrent(args.Peer.Uri, entry.Id);
            RaiseChanged();
        };
        entry.Manager.TorrentStateChanged += entry.Handler;
        entry.Manager.PeerConnected += entry.PeerConnectedHandler;
        entry.Manager.PeerDisconnected += entry.PeerDisconnectedHandler;
    }

    void DetachManagerHandlers(Entry entry)
    {
        if (entry.Handler is not null) entry.Manager.TorrentStateChanged -= entry.Handler;
        if (entry.PeerConnectedHandler is not null) entry.Manager.PeerConnected -= entry.PeerConnectedHandler;
        if (entry.PeerDisconnectedHandler is not null) entry.Manager.PeerDisconnected -= entry.PeerDisconnectedHandler;
    }

    // ------------------------------------------------------------------ Queue Management

    public Task ForceStartAsync(string id) => Control(id, async e =>
    {
        e.Paused = false;
        e.PausedByQueue = false;
        e.ForceStarted = true;
        e.Error = null;
        await StartEntryAsync(e);
        await ReconcileQueueLockedAsync();
    });

    public Task MoveQueueAsync(string id, int delta) => Control(id, async e =>
    {
        var ordered = Entries().OrderBy(x => x.QueueOrder).ThenBy(x => x.AddedUtc).ToList();
        int idx = ordered.FindIndex(x => x.Id == id);
        if (idx < 0) return;
        int dest = Math.Clamp(idx + delta, 0, ordered.Count - 1);
        if (dest == idx) return;

        ordered.RemoveAt(idx);
        ordered.Insert(dest, e);
        for (int i = 0; i < ordered.Count; i++) ordered[i].QueueOrder = i;

        await ReconcileQueueLockedAsync();
    });

    public Task MoveToTopAsync(string id) => MoveQueueAsync(id, -1_000_000);
    public Task MoveToBottomAsync(string id) => MoveQueueAsync(id, 1_000_000);

    void ScheduleReconcileQueue()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.Exchange(ref _reconciling, 1) != 0) return;
        TrackBackgroundTask(Task.Run(async () =>
        {
            try
            {
                await _gate.WaitAsync(_disposeCts.Token);
                try
                {
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        await ReconcileQueueLockedAsync();
                        SaveState();
                    }
                }
                finally { _gate.Release(); }
                RaiseChanged();
            }
            catch { }
            finally { Interlocked.Exchange(ref _reconciling, 0); }
        }));
    }

    async Task ReconcileQueueLockedAsync()
    {
        var opts = Options;
        var ordered = Entries().OrderBy(x => x.QueueOrder).ThenBy(x => x.AddedUtc).ToList();
        for (int i = 0; i < ordered.Count; i++) ordered[i].QueueOrder = i;

        int maxDl = opts.MaxActiveDownloads;
        int maxSeed = opts.MaxActiveSeeds;

        if (maxDl > 0)
        {
            var dlCandidates = ordered.Where(e => !e.Paused && !e.Rechecking && e.Error is null && !IsCompleteLocked(e)).ToList();
            int used = dlCandidates.Count(e => e.ForceStarted);
            foreach (var e in dlCandidates)
            {
                if (e.ForceStarted) continue;
                bool wantActive = used < maxDl;
                if (wantActive)
                {
                    used++;
                    if (e.PausedByQueue || e.Manager.State is TorrentState.Stopped or TorrentState.Paused)
                    {
                        e.PausedByQueue = false;
                        await StartEntryAsync(e);
                    }
                }
                else
                {
                    if (!e.PausedByQueue || e.Manager.State is not (TorrentState.Stopped or TorrentState.Paused))
                    {
                        e.PausedByQueue = true;
                        if (e.Manager.State is not (TorrentState.Stopped or TorrentState.Paused))
                            await e.Manager.StopAsync(TimeSpan.FromSeconds(5));
                    }
                }
            }
        }

        if (maxSeed > 0)
        {
            var seedCandidates = ordered.Where(e => !e.Paused && !e.Rechecking && e.Error is null && IsCompleteLocked(e)).ToList();
            int used = seedCandidates.Count(e => e.ForceStarted);
            foreach (var e in seedCandidates)
            {
                if (e.ForceStarted) continue;
                bool wantActive = used < maxSeed;
                if (wantActive)
                {
                    used++;
                    if (e.PausedByQueue)
                    {
                        e.PausedByQueue = false;
                        await StartEntryAsync(e);
                    }
                }
                else
                {
                    if (!e.PausedByQueue || e.Manager.State is not (TorrentState.Stopped or TorrentState.Paused))
                    {
                        e.PausedByQueue = true;
                        if (e.Manager.State is not (TorrentState.Stopped or TorrentState.Paused))
                            await e.Manager.StopAsync(TimeSpan.FromSeconds(5));
                    }
                }
            }
        }
    }

    // ------------------------------------------------------------------ Pro Controls

    public Task SetTorrentRateLimitsAsync(string id, int maxDownloadBytesPerSecond, int maxUploadBytesPerSecond) =>
        Control(id, e =>
        {
            if (maxDownloadBytesPerSecond < 0) throw new ArgumentOutOfRangeException(nameof(maxDownloadBytesPerSecond));
            if (maxUploadBytesPerSecond < 0) throw new ArgumentOutOfRangeException(nameof(maxUploadBytesPerSecond));
            e.MaxDownloadRate = maxDownloadBytesPerSecond;
            e.MaxUploadRate = maxUploadBytesPerSecond;
            e.DownGate.SetRate(maxDownloadBytesPerSecond);
            e.UpGate.SetRate(maxUploadBytesPerSecond);
            return Task.CompletedTask;
        });

    public Task SetSeedRatioLimitAsync(string id, double maxRatio) => Control(id, async e =>
    {
        if (double.IsNaN(maxRatio) || double.IsInfinity(maxRatio) || maxRatio < 0)
            throw new ArgumentOutOfRangeException(nameof(maxRatio));
        e.SeedRatioLimit = maxRatio;
        if (maxRatio > 0 && IsCompleteLocked(e) && !e.Paused)
        {
            var snap = Snapshot(e);
            if (snap.Ratio >= maxRatio)
            {
                e.Paused = true;
                e.ForceStarted = false;
                await e.Manager.StopAsync(TimeSpan.FromSeconds(10));
            }
        }
    });

    public Task SetCategoryAndTagsAsync(string id, string? category, IEnumerable<string>? tags) => Control(id, e =>
    {
        e.Category = category?.Trim() ?? "";
        e.Tags = tags is null
            ? []
            : tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return Task.CompletedTask;
    });

    /// <summary>Stops and hash-checks all pieces off the service lock (never starving UI or sibling torrents), then resumes unless user-paused.</summary>
    public async Task RecheckAsync(string id)
    {
        ThrowIfDisposed();
        TorrentManager manager;
        Entry entry;
        bool autoStart;
        await _gate.WaitAsync();
        try
        {
            ThrowIfDisposed();
            entry = Require(id);
            if (entry.Rechecking) return;
            entry.Rechecking = true;
            entry.RecheckProgress = 0;
            entry.Error = null;
            manager = entry.Manager;
            autoStart = !entry.Paused && !entry.PausedByQueue;
            if (manager.State is not TorrentState.Stopped)
            {
                await manager.StopAsync(TimeSpan.FromSeconds(10));
            }
        }
        finally { _gate.Release(); }
        RaiseChanged();

        void OnPieceHashed(object? _, PieceHashedEventArgs __)
        {
            entry.RecheckProgress = manager.Progress;
            RaiseChanged();
        }

        manager.PieceHashed += OnPieceHashed;
        var checkTask = Task.Run(async () =>
        {
            try
            {
                await manager.HashCheckAsync(autoStart: autoStart).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                entry.Error = "Hash check failed: " + ex.Message;
            }
            finally
            {
                manager.PieceHashed -= OnPieceHashed;
                try
                {
                    await _gate.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
                    try
                    {
                        entry.Rechecking = false;
                        entry.RecheckProgress = null;
                        if (Volatile.Read(ref _disposed) == 0)
                        {
                            await ReconcileQueueLockedAsync().ConfigureAwait(false);
                            SaveState();
                        }
                    }
                    finally { _gate.Release(); }
                }
                catch { entry.Rechecking = false; entry.RecheckProgress = null; }
                RaiseChanged();
            }
        });
        TrackBackgroundTask(checkTask);
        await checkTask.ConfigureAwait(false);
    }

    /// <summary>Safely moves a torrent's storage directory (even across volumes), preserving priority, partial files, and cumulative ratio.</summary>
    public async Task MoveStorageAsync(string id, string newSaveDir)
    {
        ThrowIfDisposed();
        string destDir = TorrentValidator.NormalizeSaveDir(newSaveDir);

        await _gate.WaitAsync();
        try
        {
            ThrowIfDisposed();
            var e = Require(id);
            if (e.Rechecking) throw new InvalidOperationException("Cannot move storage while hash checking.");
            if (string.Equals(e.SavePath, destDir, StringComparison.OrdinalIgnoreCase)) return;

            var m = e.Manager;
            var oldDir = e.SavePath;
            bool wasActive = !e.Paused && !e.PausedByQueue && m.State is not (TorrentState.Stopped or TorrentState.Paused);
            var priorities = m.Files.Select(f => f.Priority).ToArray();
            var torrent = m.Torrent ?? TorrentValidator.LoadTorrent(await File.ReadAllBytesAsync(_store.TorrentPath(id)), MaxTorrentFileBytes);

            DetachManagerHandlers(e);
            if (m.State is not TorrentState.Stopped)
            {
                await m.StopAsync(TimeSpan.FromSeconds(10));
            }
            e.BaseUploaded += m.Monitor.DataBytesSent;
            e.BaseDownloaded += m.Monitor.DataBytesReceived;

            var fileMoves = new List<(string Src, string Dst)>();
            long neededBytes = 0;
            foreach (var f in m.Files)
            {
                foreach (var src in new[] { f.FullPath, f.DownloadCompleteFullPath, f.DownloadIncompleteFullPath }.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrEmpty(src) || !File.Exists(src) || !TorrentValidator.IsInside(oldDir, src)) continue;
                    string rel = Path.GetRelativePath(oldDir, src);
                    string dst = Path.GetFullPath(Path.Combine(destDir, rel));
                    if (!TorrentValidator.IsInside(destDir, dst))
                        throw new TorrentRejectedException($"Moved file escapes destination directory: {dst}");
                    if (!string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
                    {
                        fileMoves.Add((src, dst));
                        neededBytes += new FileInfo(src).Length;
                    }
                }
            }

            if (!string.Equals(Path.GetPathRoot(oldDir), Path.GetPathRoot(destDir), StringComparison.OrdinalIgnoreCase))
            {
                TorrentValidator.EnsureDiskSpace(destDir, neededBytes);
            }

            Directory.CreateDirectory(destDir);
            await _engine.RemoveAsync(m, RemoveMode.KeepAllData);

            var movedDone = new List<(string Src, string Dst)>();
            try
            {
                foreach (var (src, dst) in fileMoves)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    MoveFileCrossVolumeSafe(src, dst);
                    movedDone.Add((src, dst));
                }
            }
            catch
            {
                // Rollback moved files on failure
                foreach (var (src, dst) in Enumerable.Reverse(movedDone))
                {
                    try { if (File.Exists(dst) && !File.Exists(src)) MoveFileCrossVolumeSafe(dst, src); } catch { }
                }
                var restored = await _engine.AddAsync(torrent, oldDir, TorrentSettingsFor(_options));
                e.Manager = restored;
                AttachManagerHandlers(e);
                throw;
            }

            // Cleanup empty old containing directory if inside oldDir
            foreach (var (src, _) in movedDone)
            {
                for (var d = Path.GetDirectoryName(src); d is not null && TorrentValidator.IsInside(oldDir, d); d = Path.GetDirectoryName(d))
                {
                    try { Directory.Delete(d, false); } catch { break; }
                }
            }

            var newManager = await _engine.AddAsync(torrent, destDir, TorrentSettingsFor(_options));
            TorrentValidator.EnsureInside(destDir, newManager);
            for (int i = 0; i < priorities.Length && i < newManager.Files.Count; i++)
            {
                if (priorities[i] != Priority.Normal)
                    await newManager.SetFilePriorityAsync(newManager.Files[i], priorities[i]);
            }
            if (e.IsSequential) await newManager.ChangePickerAsync(new StreamingPieceRequester());

            e.Manager = newManager;
            e.SavePath = destDir;
            AttachManagerHandlers(e);
            if (wasActive) await StartEntryAsync(e);
            await ReconcileQueueLockedAsync();
            SaveState();
        }
        finally { _gate.Release(); }
        RaiseChanged();
    }

    static void MoveFileCrossVolumeSafe(string src, string dst)
    {
        if (string.Equals(Path.GetPathRoot(src), Path.GetPathRoot(dst), StringComparison.OrdinalIgnoreCase))
        {
            File.Move(src, dst, overwrite: true);
        }
        else
        {
            File.Copy(src, dst, overwrite: true);
            File.Delete(src);
        }
    }

    // ------------------------------------------------------------------ Trackers, Bans & Creator

    public async Task AddTrackersAsync(string id, IEnumerable<string> trackerUrls)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(trackerUrls);
        var e = Require(id);
        var tm = e.Manager.TrackerManager ?? throw new InvalidOperationException("Tracker manager unavailable.");
        if (tm.Private) throw new InvalidOperationException("Trackers cannot be added to a private torrent.");

        var added = new List<string>();
        foreach (var raw in trackerUrls)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "udp"))
                throw new TorrentRejectedException($"Unsupported tracker URI '{raw}'. Only http/https/udp schemes are allowed.");
            await tm.AddTrackerAsync(uri);
            added.Add(uri.ToString());
        }

        if (added.Count == 0) return;
        try
        {
            var torrentPath = _store.TorrentPath(id);
            if (File.Exists(torrentPath))
            {
                var dict = BEncodedValue.Decode<BEncodedDictionary>(await File.ReadAllBytesAsync(torrentPath));
                if (!dict.ContainsKey("announce")) dict["announce"] = (BEncodedString)added[0];
                BEncodedList announceList;
                if (dict.TryGetValue("announce-list", out var raw) && raw is BEncodedList existing) announceList = existing;
                else { announceList = new BEncodedList(); dict["announce-list"] = announceList; }

                var existingUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var tv in announceList) if (tv is BEncodedList tl) foreach (var u in tl) if (u is BEncodedString bs) existingUrls.Add(bs.Text);
                foreach (var url in added)
                {
                    if (existingUrls.Add(url)) announceList.Add(new BEncodedList { (BEncodedString)url });
                }
                _store.WriteTorrent(id, dict.Encode());
            }
        }
        catch { }
        RaiseChanged();
    }

    public async Task<bool> RemoveTrackerAsync(string id, string trackerUrl)
    {
        ThrowIfDisposed();
        var e = Require(id);
        var tm = e.Manager.TrackerManager ?? throw new InvalidOperationException("Tracker manager unavailable.");
        if (tm.Private) throw new InvalidOperationException("Trackers cannot be removed from a private torrent.");

        MonoTorrent.Trackers.ITracker? match = null;
        foreach (var tier in tm.Tiers)
        {
            foreach (var tr in tier.Trackers)
            {
                if (string.Equals(tr.Uri?.ToString(), trackerUrl.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    match = tr;
                    break;
                }
            }
            if (match is not null) break;
        }
        if (match is null) return false;

        bool removed = await tm.RemoveTrackerAsync(match);
        if (removed)
        {
            try
            {
                var torrentPath = _store.TorrentPath(id);
                if (File.Exists(torrentPath))
                {
                    var dict = BEncodedValue.Decode<BEncodedDictionary>(await File.ReadAllBytesAsync(torrentPath));
                    if (dict.TryGetValue("announce-list", out var raw) && raw is BEncodedList al)
                    {
                        var rebuilt = new BEncodedList();
                        foreach (var tv in al)
                        {
                            if (tv is not BEncodedList tl) continue;
                            var tier = new BEncodedList();
                            foreach (var u in tl)
                            {
                                if (u is BEncodedString bs && !bs.Text.Equals(trackerUrl.Trim(), StringComparison.OrdinalIgnoreCase))
                                    tier.Add(bs);
                            }
                            if (tier.Count > 0) rebuilt.Add(tier);
                        }
                        dict["announce-list"] = rebuilt;
                    }
                    if (dict.TryGetValue("announce", out var ann) && ann is BEncodedString abs && abs.Text.Equals(trackerUrl.Trim(), StringComparison.OrdinalIgnoreCase))
                        dict.Remove("announce");
                    _store.WriteTorrent(id, dict.Encode());
                }
            }
            catch { }
            RaiseChanged();
        }
        return removed;
    }

    public async Task BanPeerAsync(string ipAddress)
    {
        ThrowIfDisposed();
        if (!IPAddress.TryParse(ipAddress.Trim('[', ']', ' '), out var ip))
            throw new TorrentRejectedException($"Invalid peer IP address: '{ipAddress}'.");

        _peerFilter.Ban(ip);
        _peerTracker.DisconnectBlocked(ip);

        await _gate.WaitAsync();
        try { SaveState(); }
        finally { _gate.Release(); }
        RaiseChanged();
    }

    public async Task<bool> UnbanPeerAsync(string ipAddress)
    {
        ThrowIfDisposed();
        if (!IPAddress.TryParse(ipAddress.Trim('[', ']', ' '), out var ip)) return false;
        bool removed = _peerFilter.Unban(ip);
        if (removed)
        {
            await _gate.WaitAsync();
            try { SaveState(); }
            finally { _gate.Release(); }
            RaiseChanged();
        }
        return removed;
    }

    public IReadOnlyList<string> GetBannedPeers() =>
        _peerFilter.BannedAddresses.Select(ip => ip.ToString()).OrderBy(s => s, StringComparer.Ordinal).ToList();

    public Task<int> ReloadBlocklistAsync(string? path) =>
        UpdateOptionsAsync(o => o.BlocklistPath = string.IsNullOrWhiteSpace(path) ? null : path.Trim())
            .ContinueWith(_ => _peerFilter.RuleCount, TaskScheduler.Default);

    /// <summary>Creates a signed .torrent file from a file or directory using MonoTorrent.TorrentCreator.</summary>
    public static async Task CreateTorrentAsync(CreateTorrentOptions opts, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(opts);
        if (string.IsNullOrWhiteSpace(opts.SourcePath) || (!File.Exists(opts.SourcePath) && !Directory.Exists(opts.SourcePath)))
            throw new FileNotFoundException("Torrent source path does not exist.", opts.SourcePath);
        if (string.IsNullOrWhiteSpace(opts.OutputTorrentPath))
            throw new ArgumentException("Output .torrent path is required.", nameof(opts));

        var type = opts.CreateHybrid ? TorrentType.V1V2Hybrid : TorrentType.V1Only;
        var creator = new TorrentCreator(type)
        {
            Private = opts.IsPrivate,
            Comment = opts.Comment?.Trim() ?? "",
            CreatedBy = string.IsNullOrWhiteSpace(opts.CreatedBy) ? "N&T" : opts.CreatedBy.Trim()
        };

        if (opts.PieceLengthBytes > 0)
        {
            if (opts.PieceLengthBytes < 16384 || opts.PieceLengthBytes > 16 * 1024 * 1024 ||
                (opts.PieceLengthBytes & (opts.PieceLengthBytes - 1)) != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(opts), "Piece length must be a power of 2 between 16 KiB and 16 MiB.");
            }
            creator.PieceLength = opts.PieceLengthBytes;
        }

        if (opts.Trackers is { Count: > 0 })
        {
            var validTrackers = new List<string>();
            foreach (var tr in opts.Trackers)
            {
                if (string.IsNullOrWhiteSpace(tr)) continue;
                if (!Uri.TryCreate(tr.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https" or "udp"))
                    throw new TorrentRejectedException($"Invalid tracker URI '{tr}'.");
                validTrackers.Add(u.ToString());
            }
            if (validTrackers.Count > 0)
            {
                creator.Announce = validTrackers[0];
                foreach (var tr in validTrackers) creator.Announces.Add([tr]);
            }
        }

        if (opts.WebSeeds is { Count: > 0 })
        {
            foreach (var ws in opts.WebSeeds)
            {
                if (string.IsNullOrWhiteSpace(ws)) continue;
                if (!Uri.TryCreate(ws.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
                    throw new TorrentRejectedException($"Invalid WebSeed URI '{ws}'.");
                creator.GetrightHttpSeeds.Add(u.AbsoluteUri);
            }
        }

        if (progress is not null)
        {
            creator.Hashed += (_, args) => progress.Report(args.OverallCompletion);
        }

        string? outParent = Path.GetDirectoryName(Path.GetFullPath(opts.OutputTorrentPath));
        if (!string.IsNullOrEmpty(outParent)) Directory.CreateDirectory(outParent);

        var source = new TorrentFileSource(opts.SourcePath);
        await creator.CreateAsync(source, opts.OutputTorrentPath, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ Piece Maps

    static int[] BuildPieceCompletionBuckets(TorrentManager m, Entry e, int maxBuckets = 200)
    {
        if (!m.HashChecked || m.Torrent is null) return [];
        var bf = m.Bitfield;
        int count = bf.Length;
        if (count <= 0) return [];

        int bucketCount = Math.Min(count, maxBuckets);
        var buckets = new int[bucketCount];
        for (int b = 0; b < bucketCount; b++)
        {
            int start = (int)((long)b * count / bucketCount);
            int end = Math.Max(start + 1, (int)((long)(b + 1) * count / bucketCount));
            int have = 0;
            for (int i = start; i < end && i < count; i++)
                if (bf[i]) have++;
            buckets[b] = (int)Math.Round(have * 100.0 / Math.Max(1, end - start));
        }
        return buckets;
    }

    static int[] BuildPieceAvailabilityBuckets(int pieceCount, IReadOnlyList<PeerId> peers, int maxBuckets = 200)
    {
        if (pieceCount <= 0 || peers.Count == 0) return [];
        int bucketCount = Math.Min(pieceCount, maxBuckets);
        var buckets = new int[bucketCount];
        for (int b = 0; b < bucketCount; b++)
        {
            int start = (int)((long)b * pieceCount / bucketCount);
            int end = Math.Max(start + 1, (int)((long)(b + 1) * pieceCount / bucketCount));
            int maxAvail = 0;
            for (int p = start; p < end && p < pieceCount; p++)
            {
                int avail = 0;
                for (int pi = 0; pi < peers.Count; pi++)
                {
                    var pbf = peers[pi].BitField;
                    if (pbf is not null && p < pbf.Length && pbf[p]) avail++;
                }
                if (avail > maxAvail) maxAvail = avail;
            }
            buckets[b] = maxAvail;
        }
        return buckets;
    }
}
