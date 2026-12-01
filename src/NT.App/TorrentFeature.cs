using System.IO;
using System.Windows;
using Microsoft.Win32;
using NT.Core;
using NT.Torrent;

namespace NT.App;

/// <summary>Torrent support: wraps <see cref="TorrentController"/>
/// and owns the torrent dialogs, so <see cref="MainWindow"/> only talks to <see cref="ITorrentFeature"/>.</summary>
public sealed class TorrentFeature : ITorrentFeature
{
    private readonly TorrentController _controller;
    private readonly AppSettings _settings;
    private readonly HashSet<string> _known = new();
    private readonly HashSet<string> _wasDownloading = new();
    private readonly HashSet<string> _autoMovedCompleted = new();
    private readonly Dictionary<string, TorrentDetailsWindow> _windows = new();
    private MainWindow? _window;

    public TorrentFeature(TorrentController controller, AppSettings settings) { _controller = controller; _settings = settings; }
    public TorrentController Controller => _controller;
    public bool IsAvailable => true;
    public string UnavailableMessage => "";
    public void Attach(MainWindow window) => _window = window;
    private MainWindow Window => _window ?? throw new InvalidOperationException("Torrent support is not attached to a window.");

    public void CollectRowIds(ISet<string> ids) { foreach (var t in _controller.List()) ids.Add(DownloadRow.TorrentRowId(t.Id)); }

    public void SyncRows(IList<DownloadRow> rows, IDictionary<string, DownloadRow> lookup, ref bool filterChanged, ref bool sortChanged)
    {
        foreach (var torrent in _controller.List())
        {
            if (torrent.State == "Downloading") _wasDownloading.Add(torrent.Id);
            else if (torrent.State is "Seeding" or "Completed" &&
                     _settings.TorrentMoveCompleted &&
                     !string.IsNullOrWhiteSpace(_settings.TorrentCompletedDirectory) &&
                     _wasDownloading.Contains(torrent.Id) &&
                     _autoMovedCompleted.Add(torrent.Id))
            {
                try
                {
                    if (!string.Equals(Path.GetFullPath(torrent.SavePath), Path.GetFullPath(_settings.TorrentCompletedDirectory), StringComparison.OrdinalIgnoreCase))
                        _ = _controller.MoveStorageAsync(torrent.Id, _settings.TorrentCompletedDirectory);
                }
                catch { }
            }

            if (lookup.TryGetValue(DownloadRow.TorrentRowId(torrent.Id), out var row))
            {
                filterChanged |= row.Status != torrent.State || row.FileName != torrent.Name;
                sortChanged |= row.Update(torrent);
            }
            else rows.Insert(0, new DownloadRow(torrent));
        }
    }

    public IReadOnlyList<(QueueJob Job, bool RestoredHistory)> QueueSnapshot()
    {
        var result = new List<(QueueJob, bool)>();
        foreach (var t in _controller.List())
        {
            var status = t.State switch { "Downloading" or "Checking" or "Queued" => "Downloading", "Seeding" or "Completed" => "Completed", var other => other };
            var job = new QueueJob(DownloadRow.TorrentRowId(t.Id), status, null);
            result.Add((job, _known.Add(t.Id) && _controller.RestoredIds.Contains(t.Id)));
        }
        return result;
    }

    public Task<int> EnforceSeedLimitAsync() => _settings.TorrentStopSeedingAtRatio ? _controller.EnforceSeedLimitAsync() : Task.FromResult(0);
    public Task PauseAsync(DownloadRow row) => _controller.PauseAsync(row.TorrentId);
    public Task ResumeAsync(DownloadRow row) => _controller.ResumeAsync(row.TorrentId);
    private static string CleanId(string id) => id.StartsWith("bt:", StringComparison.OrdinalIgnoreCase) ? id[3..] : id;
    public Task<(int Deleted, int Failed)> RemoveAsync(string torrentId, bool deleteFiles) => _controller.RemoveAsync(CleanId(torrentId), deleteFiles);
    public IReadOnlyList<string> CompletedIds() => _controller.List().Where(t => t.State == "Completed").Select(t => t.Id).ToArray();
    public bool KnowsTorrent(string id) => _controller.List().Any(t => string.Equals(t.Id, CleanId(id), StringComparison.OrdinalIgnoreCase));
    public Task SetSequentialAsync(string torrentId, bool sequential) => _controller.SetSequentialAsync(CleanId(torrentId), sequential);
    public bool IsSequential(string torrentId) => _controller.List().FirstOrDefault(t => string.Equals(t.Id, CleanId(id: torrentId), StringComparison.OrdinalIgnoreCase))?.IsSequential ?? false;

    public Task ForceStartAsync(string torrentId) => _controller.ForceStartAsync(CleanId(torrentId));
    public Task RecheckAsync(string torrentId) => _controller.RecheckAsync(CleanId(torrentId));
    public Task MoveStorageAsync(string torrentId, string newSaveDirectory) => _controller.MoveStorageAsync(CleanId(torrentId), newSaveDirectory);
    public Task MoveQueueAsync(string torrentId, int delta) => _controller.MoveQueueAsync(CleanId(torrentId), delta);
    public Task SetRateLimitsAsync(string torrentId, int maxDownBytesPerSecond, int maxUpBytesPerSecond) => _controller.SetTorrentRateLimitsAsync(CleanId(torrentId), maxDownBytesPerSecond, maxUpBytesPerSecond);
    public Task SetSeedRatioLimitAsync(string torrentId, double maxRatio) => _controller.SetSeedRatioLimitAsync(CleanId(torrentId), maxRatio);
    public Task SetCategoryAndTagsAsync(string torrentId, string? category, IEnumerable<string>? tags) => _controller.SetCategoryAndTagsAsync(CleanId(torrentId), category, tags);

    public void ShowCreateTorrent()
    {
        var win = new TorrentCreateWindow { Owner = Window };
        if (win.ShowDialog() == true && win.StartSeedingRequested && !string.IsNullOrWhiteSpace(win.CreatedTorrentPath))
        {
            _ = AddCreatedTorrentForSeedingAsync(win.CreatedTorrentPath, win.SeedSaveDirectory);
        }
    }

    private async Task AddCreatedTorrentForSeedingAsync(string torrentPath, string? saveDir)
    {
        try
        {
            var data = await File.ReadAllBytesAsync(torrentPath);
            string dir = !string.IsNullOrWhiteSpace(saveDir) ? saveDir : (_settings.TorrentDownloadDirectory.Length > 0 ? _settings.TorrentDownloadDirectory : _settings.DownloadDirectory);
            var job = await _controller.AddAsync(new TorrentAddSelection(null, data, Path.GetFileNameWithoutExtension(torrentPath), dir, null, 0, true), TimeSpan.FromSeconds(45));
            Window.ShowAndSelect(DownloadRow.TorrentRowId(job.Id));
            Window.SetNotice($"Seeding created torrent: {job.Name}");
        }
        catch (Exception ex) { Window.SetNotice("Created .torrent saved; could not start seeding: " + ex.Message); }
    }

    public void ShowRssFeeds()
    {
        var win = new TorrentRssWindow(
            _controller.Rss,
            () => _settings.ProxyForTrackers ? _settings.BuildProxy() : null,
            async (url, paused) =>
            {
                string dir = _settings.TorrentDownloadDirectory.Length > 0 ? _settings.TorrentDownloadDirectory : _settings.DownloadDirectory;
                if (url.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
                {
                    await _controller.AddAsync(new TorrentAddSelection(url, null, "RSS Torrent", dir, null, 0, !paused), TimeSpan.FromSeconds(45));
                }
                else if (Uri.TryCreate(url, UriKind.Absolute, out var rUri))
                {
                    using var http = new System.Net.Http.HttpClient(SsrfHttpGuard.CreateHandler(_settings.ProxyForTrackers ? _settings.BuildProxy() : null));
                    using var resp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, rUri, u => new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, u));
                    resp.EnsureSuccessStatusCode();
                    var bytes = await SsrfHttpGuard.ReadBoundedBytesAsync(resp, (int)TorrentValidator.DefaultMaxTorrentFileBytes);
                    var torrent = TorrentValidator.LoadTorrent(bytes);
                    await _controller.AddAsync(new TorrentAddSelection(null, bytes, torrent.Name, dir, null, torrent.Files.Count, !paused), TimeSpan.FromSeconds(45));
                }
                Window.RefreshNow();
            })
        { Owner = Window };
        win.ShowDialog();
    }

    private static bool Eligible(string state, bool resume) => resume ? state == "Paused" : state is "Downloading" or "Queued" or "Checking" or "Seeding";
    public async Task<(int Changed, int Skipped, int Failed)> ChangeAllAsync(bool resume)
    {
        int changed = 0, skipped = 0, failed = 0;
        foreach (var id in _controller.List().Where(t => Eligible(t.State, resume)).Select(t => t.Id).ToArray())
        {
            try
            {
                var current = _controller.List().FirstOrDefault(t => t.Id == id);
                if (current is null || !Eligible(current.State, resume)) { skipped++; continue; }
                if (resume) await _controller.ResumeAsync(id); else await _controller.PauseAsync(id);
                changed++;
            }
            catch (Exception) { failed++; }
        }
        return (changed, skipped, failed);
    }

    public Task AddMagnetFromAddDialogAsync(string magnet) => ShowMagnetDialogAsync(magnet);

    private async Task ShowMagnetDialogAsync(string magnet)
    {
        var window = Window;
        try { TorrentValidator.ParseMagnet(magnet); }
        catch (TorrentRejectedException ex) { MessageBox.Show(window, ex.Message, "Magnet link not accepted", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        await FinishAddAsync(new TorrentAddWindow(_settings, magnet, null, async (m, t, ct) => await (await _controller.EnsureAsync()).FetchMetadataAsync(m, t, ct)) { Owner = window });
    }

    public async Task AddMagnetAsync(string magnet)
    {
        var window = Window;
        try { TorrentValidator.ParseMagnet(magnet); }
        catch (TorrentRejectedException ex) { window.BringToFront(); MessageBox.Show(window, ex.Message, "Magnet link not accepted", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        await FinishAddAsync(new TorrentAddWindow(_settings, magnet, null, async (m, t, ct) => await (await _controller.EnsureAsync()).FetchMetadataAsync(m, t, ct)) { Owner = window });
    }

    public async Task AddTorrentPathAsync(string path)
    {
        var window = Window;
        window.BringToFront();
        byte[] data;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) throw new FileNotFoundException();
            if (info.Length > TorrentValidator.DefaultMaxTorrentFileBytes) throw new TorrentRejectedException("Torrent file is larger than 8 MiB.");
            data = await File.ReadAllBytesAsync(path);
        }
        catch (TorrentRejectedException ex) { MessageBox.Show(window, ex.Message, "Torrent file not accepted", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { MessageBox.Show(window, "The torrent file could not be read.", "Torrent file not accepted", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        await FinishAddAsync(new TorrentAddWindow(_settings, null, data, null) { Owner = window });
    }

    public async Task PickTorrentFileAsync()
    {
        var picker = new OpenFileDialog { Title = "Choose a torrent file", Filter = "Torrent files (*.torrent)|*.torrent|All files (*.*)|*.*", CheckFileExists = true };
        if (picker.ShowDialog(Window) == true) await Window.AddTorrentPathAsync(picker.FileName);
    }

    private async Task FinishAddAsync(TorrentAddWindow dialog)
    {
        var window = Window;
        if (dialog.ShowDialog() != true || dialog.Selection is not { } selection) return;
        window.SetNotice("Adding torrent…");
        try
        {
            var job = await _controller.AddAsync(selection, TimeSpan.FromSeconds(90));
            window.ShowAndSelect(DownloadRow.TorrentRowId(job.Id));
            window.SetNotice(selection.StartNow ? "Torrent added and started." : "Torrent added paused.");
        }
        catch (InvalidOperationException) { window.RefreshNow(); window.SetNotice("That torrent is already in your list."); MessageBox.Show(window, "That torrent is already in your list.", "Torrent not added", MessageBoxButton.OK, MessageBoxImage.Information); }
        catch (TorrentRejectedException ex) { window.RefreshNow(); window.SetNotice("Torrent not added."); MessageBox.Show(window, ex.Message, "Torrent not added", MessageBoxButton.OK, MessageBoxImage.Warning); }
        catch (TimeoutException) { window.RefreshNow(); window.SetNotice("Torrent not added: metadata timed out."); MessageBox.Show(window, "The torrent's metadata did not arrive in time. Try again.", "Torrent not added", MessageBoxButton.OK, MessageBoxImage.Warning); }
        catch (Exception) { window.RefreshNow(); window.SetNotice("Torrent not added."); MessageBox.Show(window, "The torrent could not be added. Check the save folder and the torrent engine settings (Options > Torrents).", "Torrent not added", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    public void ShowDetails(DownloadRow row)
    {
        if (_windows.TryGetValue(row.TorrentId, out var existing)) { existing.Activate(); return; }
        var window = new TorrentDetailsWindow(_controller, row.TorrentId) { Owner = Window };
        _windows[row.TorrentId] = window;
        window.Closed += (_, _) => _windows.Remove(row.TorrentId);
        window.Show();
    }

    public async Task ApplySettingsAsync(AppSettings settings)
    {
        try { await _controller.ApplySettingsAsync(settings); }
        catch (Exception) { Window.SetNotice("Torrent network settings were saved but could not be applied now (is the port in use?). Restart N&T to retry."); }
    }

    public string? ValidateMagnet(string magnet, out string id)
    {
        id = "";
        try { id = Convert.ToHexString(TorrentValidator.ParseMagnet(magnet).InfoHashes.V1OrV2.Span); return null; }
        catch (TorrentRejectedException ex) { return ex.Message; }
    }

    public async Task<(bool Ok, string Message)> ImportMagnetAsync(string magnet, TimeSpan timeout)
    {
        string folder = _settings.TorrentDownloadDirectory.Length > 0 ? _settings.TorrentDownloadDirectory : _settings.DownloadDirectory;
        try { await _controller.AddAsync(new TorrentAddSelection(magnet, null, "", folder, null, 0, true), timeout); return (true, "added to queue (all files)."); }
        catch (TimeoutException) { return (false, "not saved. No metadata arrived in time, so try this line again."); }
        catch (InvalidOperationException) { return (false, "duplicate. Already in the queue, so it was skipped."); }
        catch (Exception) { return (false, "not saved. Check the destination and try this line again."); }
    }

    public void Dispose() => _controller.Dispose();
}
