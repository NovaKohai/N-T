using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using NT.Torrent;

namespace NT.App;

public sealed class TorrentFileRow : INotifyPropertyChanged
{
    public int Index { get; }
    public string Path { get; private set; } = "";
    public string Size { get; private set; } = "";
    public double Progress { get; private set; }
    public string Percent => $"{Progress:0}%";
    public string Priority { get; private set; } = "";
    public TorrentFileRow(TorrentFileJob file) { Index = file.Index; Update(file); }
    public void Update(TorrentFileJob file)
    {
        Path = file.Path; Size = DownloadRow.FormatBytes(file.Length); Progress = file.Selected ? Math.Clamp(file.Progress, 0, 100) : 0;
        Priority = file.Priority == FilePriority.Skip ? "Skipped" : file.Priority.ToString();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class TrackerRow : INotifyPropertyChanged
{
    public string Url { get; private set; } = "";
    public string Status { get; private set; } = "";
    public string UpdateInterval { get; private set; } = "";
    public string MinInterval { get; private set; } = "";
    public string TimeSinceLastAnnounce { get; private set; } = "";
    public int Tier { get; private set; }
    public TrackerRow(TorrentTrackerInfo t) => Update(t);
    public void Update(TorrentTrackerInfo t)
    {
        Url = t.Url;
        Status = !string.IsNullOrEmpty(t.Failure) ? $"Error: {t.Failure}" : !string.IsNullOrEmpty(t.Warning) ? $"Warning: {t.Warning}" : t.Status;
        UpdateInterval = t.UpdateInterval > TimeSpan.Zero ? $"{t.UpdateInterval.TotalMinutes:0}m" : "-";
        MinInterval = t.MinUpdateInterval > TimeSpan.Zero ? $"{t.MinUpdateInterval.TotalMinutes:0}m" : "-";
        TimeSinceLastAnnounce = t.TimeSinceLastAnnounce < TimeSpan.FromDays(1) && t.TimeSinceLastAnnounce >= TimeSpan.Zero
            ? (t.TimeSinceLastAnnounce.TotalMinutes < 1 ? $"{t.TimeSinceLastAnnounce.Seconds:0}s ago" : $"{t.TimeSinceLastAnnounce.TotalMinutes:0}m ago")
            : "-";
        Tier = t.Tier;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class PeerRow : INotifyPropertyChanged
{
    public string Endpoint { get; private set; } = "";
    public string Client { get; private set; } = "";
    public string DownloadSpeed { get; private set; } = "";
    public string UploadSpeed { get; private set; } = "";
    public double Progress { get; private set; }
    public string Percent => $"{Progress:0}%";
    public string Encryption { get; private set; } = "";
    public string Direction { get; private set; } = "";
    public PeerRow(TorrentPeerInfo p) => Update(p);
    public void Update(TorrentPeerInfo p)
    {
        Endpoint = p.Endpoint;
        Client = p.Client;
        DownloadSpeed = p.DownloadSpeed > 0 ? $"{DownloadRow.FormatBytes(p.DownloadSpeed)}/s" : "-";
        UploadSpeed = p.UploadSpeed > 0 ? $"{DownloadRow.FormatBytes(p.UploadSpeed)}/s" : "-";
        Progress = Math.Clamp(p.Progress, 0, 100);
        Encryption = p.IsEncrypted ? "Encrypted" : "Plain";
        Direction = string.IsNullOrEmpty(p.Direction) ? "-" : p.Direction;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Modeless live view of one torrent: peers, seeds, speeds, ratio and per-file progress.</summary>
public partial class TorrentDetailsWindow : Window
{
    private readonly TorrentController _torrents;
    private readonly string _id;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _cooldownTimer;
    private readonly ObservableCollection<TorrentFileRow> _files = new();
    private readonly ObservableCollection<TrackerRow> _trackers = new();
    private readonly ObservableCollection<PeerRow> _peers = new();
    private DateTimeOffset? _cooldownUntil;

    public TorrentDetailsWindow(TorrentController torrents, string torrentId)
    {
        _torrents = torrents; _id = torrentId;
        InitializeComponent();
        FileList.ItemsSource = _files;
        TrackerList.ItemsSource = _trackers;
        PeerList.ItemsSource = _peers;

        var last = _torrents.GetLastReannounced(_id);
        if (last.HasValue && DateTimeOffset.UtcNow - last.Value < TorrentService.DefaultReannounceCooldown)
        {
            _cooldownUntil = last.Value + TorrentService.DefaultReannounceCooldown;
        }

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => Refresh(), Dispatcher);
        _cooldownTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => UpdateCooldownUi(), Dispatcher);
        Closed += (_, _) => { _timer.Stop(); _cooldownTimer.Stop(); };
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; Close(); } };
        UpdateCooldownUi();
        Refresh();
    }
    public void Refresh()
    {
        var job = _torrents.List().FirstOrDefault(j => j.Id == _id);
        if (job is null)
        {
            Notice.Text = "This torrent was removed. Closing this window has no effect on other downloads.";
            PauseButton.IsEnabled = false; _timer.Stop(); _cooldownTimer.Stop(); return;
        }
        var row = new DownloadRow(job);
        Title = $"{row.Percent} · {job.Name} · Torrent details";
        NameText.Text = job.Name; PathText.Text = row.FilePath; HashText.Text = $"Hash: {job.Id}"; StatusText.Text = job.State;
        SizeText.Text = $"{row.Downloaded} / {row.Size}";
        DownText.Text = $"{DownloadRow.FormatBytes(job.DownloadSpeed)}/s"; UpText.Text = $"{DownloadRow.FormatBytes(job.UploadSpeed)}/s";
        SeedsText.Text = job.Seeds.ToString(); PeersText.Text = job.Peers.ToString(); ConnectionsText.Text = job.Connections.ToString();
        RatioText.Text = job.Ratio.ToString("0.00");
        SmoothProgressBar.SetSmoothValue(Bar, row.Progress); PercentText.Text = row.Percent; ErrorText.Text = job.Error ?? "";
        PauseButton.Content = row.CanResume ? (job.State == "Completed" ? "Start seeding" : "Resume") : "Pause";
        PauseButton.IsEnabled = row.CanPause || row.CanResume;
        SequentialCheck.IsChecked = job.IsSequential;
        RecheckButton.IsEnabled = !string.Equals(job.State, "Checking", StringComparison.OrdinalIgnoreCase);
        PieceMap.CompletionBuckets = job.PieceCompletionBuckets ?? [];
        PieceMap.AvailabilityBuckets = job.PieceAvailabilityBuckets ?? [];
        var metaParts = new List<string>();
        if (job.PieceCount > 0) metaParts.Add($"{job.PieceCount} pieces ({DownloadRow.FormatBytes(job.PieceLength)})");
        if (!string.IsNullOrWhiteSpace(job.Category)) metaParts.Add($"Category: {job.Category}");
        if (job.SeedRatioLimit > 0) metaParts.Add($"Ratio cap: {job.SeedRatioLimit:0.##}");
        if (job.MaxDownloadRate > 0) metaParts.Add($"↓ Cap: {DownloadRow.FormatBytes(job.MaxDownloadRate)}/s");
        MetaSummaryText.Text = metaParts.Count > 0 ? string.Join(" · ", metaParts) : (job.IsPrivate ? "Private torrent" : "");
        if (_files.Count != job.Files.Count) { _files.Clear(); foreach (var f in job.Files) _files.Add(new TorrentFileRow(f)); }
        else for (int i = 0; i < _files.Count; i++) _files[i].Update(job.Files[i]);
        var trackers = _torrents.GetTrackers(_id);
        if (_trackers.Count != trackers.Count) { _trackers.Clear(); foreach (var t in trackers) _trackers.Add(new TrackerRow(t)); }
        else for (int i = 0; i < _trackers.Count; i++) _trackers[i].Update(trackers[i]);
        if (string.IsNullOrEmpty(TrackerStatusText.Text) || TrackerStatusText.Text.StartsWith("Last updated", StringComparison.OrdinalIgnoreCase))
        {
            var lastAnnounce = _torrents.GetLastReannounced(_id);
            if (lastAnnounce.HasValue)
            {
                var ago = DateTimeOffset.UtcNow - lastAnnounce.Value;
                TrackerStatusText.Text = ago.TotalMinutes < 1 ? "Last updated moments ago." : $"Last updated {ago.TotalMinutes:0}m ago.";
            }
        }
        _ = UpdatePeersAsync();
    }
    private void UpdateCooldownUi()
    {
        if (_cooldownUntil.HasValue && DateTimeOffset.UtcNow < _cooldownUntil.Value)
        {
            var remaining = _cooldownUntil.Value - DateTimeOffset.UtcNow;
            int secs = Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds));
            ReannounceButton.IsEnabled = false;
            ReannounceButton.Content = $"Update trackers ({secs}s)";
        }
        else
        {
            _cooldownUntil = null;
            ReannounceButton.IsEnabled = true;
            ReannounceButton.Content = "Update trackers";
        }
    }
    private async void Reannounce_Click(object sender, RoutedEventArgs e)
    {
        if (_cooldownUntil.HasValue && DateTimeOffset.UtcNow < _cooldownUntil.Value) return;

        ReannounceButton.IsEnabled = false;
        TrackerStatusText.Text = "Updating trackers...";
        try
        {
            var result = await _torrents.ReannounceAsync(_id);
            if (result.Success)
            {
                _cooldownUntil = DateTimeOffset.UtcNow.Add(result.CooldownRemaining ?? TorrentService.DefaultReannounceCooldown);
                TrackerStatusText.Text = $"Requested announce for {result.EligibleTrackers} tracker(s).";
            }
            else if (result.CooldownRemaining.HasValue)
            {
                _cooldownUntil = DateTimeOffset.UtcNow.Add(result.CooldownRemaining.Value);
                TrackerStatusText.Text = result.Message ?? "Please wait before updating trackers again.";
            }
            else
            {
                TrackerStatusText.Text = result.Message ?? "Could not announce to trackers.";
            }
        }
        catch (Exception ex)
        {
            TrackerStatusText.Text = "Update failed: " + ex.Message;
        }
        finally
        {
            UpdateCooldownUi();
            Refresh();
        }
    }
    private async Task UpdatePeersAsync()
    {
        try
        {
            var peers = await _torrents.GetPeersAsync(_id);
            if (_peers.Count != peers.Count) { _peers.Clear(); foreach (var p in peers) _peers.Add(new PeerRow(p)); }
            else for (int i = 0; i < _peers.Count; i++) _peers[i].Update(peers[i]);
        }
        catch { }
    }
    private async void AddTracker_Click(object sender, RoutedEventArgs e)
    {
        var prompt = new TextPromptWindow("Add tracker", "Enter the tracker announce URL (http, https, udp):", "",
            url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme is "http" or "https" or "udp") ? null : "Please enter a valid HTTP, HTTPS, or UDP tracker URL.") { Owner = this };
        if (prompt.ShowDialog() == true && Uri.TryCreate(prompt.Value, UriKind.Absolute, out var newUri))
        {
            try
            {
                await _torrents.AddTrackerAsync(_id, newUri);
                Refresh();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Could not add tracker", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
    private void CopyMagnet_Click(object sender, RoutedEventArgs e)
    {
        var job = _torrents.List().FirstOrDefault(j => j.Id == _id);
        if (job is null) return;
        try
        {
            Clipboard.SetText(TorrentController.MagnetFor(job));
            Notice.Text = "Magnet link copied to clipboard.";
        }
        catch (Exception)
        {
            Notice.Text = "Could not copy to clipboard.";
        }
    }

    private void FileList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (System.Windows.Controls.ItemsControl.ContainerFromElement(FileList, e.OriginalSource as DependencyObject) is not System.Windows.Controls.ListViewItem) return;
        FileOpen_Click(sender, e);
    }

    private void FileList_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter && FileList.SelectedItem is not null)
        {
            e.Handled = true;
            FileOpen_Click(sender, e);
        }
    }

    private async void Pause_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var job = _torrents.List().FirstOrDefault(j => j.Id == _id);
            if (job is null) { Refresh(); return; }
            var row = new DownloadRow(job);
            if (row.CanResume) await _torrents.ResumeAsync(_id); else if (row.CanPause) await _torrents.PauseAsync(_id);
            Refresh();
        }
        catch (Exception) { Notice.Text = "Could not change the torrent. Check the queue and try again."; }
    }
    private async void Sequential_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool next = SequentialCheck.IsChecked == true;
            await _torrents.SetSequentialAsync(_id, next);
            Refresh();
        }
        catch (Exception ex) { ErrorText.Text = ex.Message; }
    }
    private void Hide_Click(object sender, RoutedEventArgs e) => Close();

    private async void Recheck_Click(object sender, RoutedEventArgs e)
    {
        RecheckButton.IsEnabled = false;
        Notice.Text = "Starting full hash recheck…";
        try
        {
            await _torrents.RecheckAsync(_id);
            Notice.Text = "Hash recheck finished.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Force recheck", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            RecheckButton.IsEnabled = true;
            Refresh();
        }
    }

    private async void MoveStorage_Click(object sender, RoutedEventArgs e)
    {
        var job = _torrents.List().FirstOrDefault(j => j.Id == _id);
        if (job is null) return;
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Move torrent storage folder", Multiselect = false };
        if (System.IO.Directory.Exists(job.SavePath)) picker.InitialDirectory = job.SavePath;
        if (picker.ShowDialog(this) != true) return;
        MoveStorageButton.IsEnabled = false;
        Notice.Text = "Moving files to new folder…";
        try
        {
            await _torrents.MoveStorageAsync(_id, picker.FolderName);
            Notice.Text = "Moved storage to: " + picker.FolderName;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Move storage", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            MoveStorageButton.IsEnabled = true;
            Refresh();
        }
    }

    private async void RemoveTracker_Click(object sender, RoutedEventArgs e)
    {
        if (TrackerList.SelectedItem is not TrackerRow row) return;
        try
        {
            bool removed = await _torrents.RemoveTrackerAsync(_id, row.Url);
            Notice.Text = removed ? $"Removed tracker {row.Url}." : "Tracker could not be removed.";
            Refresh();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Remove tracker", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BanPeer_Click(object sender, RoutedEventArgs e)
    {
        if (PeerList.SelectedItem is not PeerRow row) return;
        string endpoint = row.Endpoint;
        int colon = endpoint.LastIndexOf(':');
        string host = endpoint.Contains("://") && Uri.TryCreate(endpoint, UriKind.Absolute, out var u)
            ? u.Host.Trim('[', ']')
            : (colon > 0 ? endpoint[..colon].Trim('[', ']') : endpoint);
        try
        {
            await _torrents.BanPeerAsync(host);
            Notice.Text = $"Banned peer IP {host} for this session and future starts.";
            await UpdatePeersAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Ban peer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void FilePriorityHigh_Click(object sender, RoutedEventArgs e) => await SetSelectedFilesPriorityAsync(FilePriority.High);
    private async void FilePriorityNormal_Click(object sender, RoutedEventArgs e) => await SetSelectedFilesPriorityAsync(FilePriority.Normal);
    private async void FilePriorityLow_Click(object sender, RoutedEventArgs e) => await SetSelectedFilesPriorityAsync(FilePriority.Low);
    private async void FilePrioritySkip_Click(object sender, RoutedEventArgs e) => await SetSelectedFilesPriorityAsync(FilePriority.Skip);

    public async Task SetSelectedFilesPriorityAsync(FilePriority priority)
    {
        var selected = FileList.SelectedItems.OfType<TorrentFileRow>().ToList();
        if (selected.Count == 0 && FileList.SelectedItem is TorrentFileRow single) selected.Add(single);
        if (selected.Count == 0) return;
        try
        {
            var indexes = selected.Select(r => r.Index).ToList();
            await _torrents.SetFilesPriorityAsync(_id, indexes, priority);
            Refresh();
        }
        catch (Exception ex)
        {
            ErrorText.Text = "Could not change priority: " + ex.Message;
        }
    }

    private void FileOpen_Click(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is not TorrentFileRow row) return;
        var job = _torrents.List().FirstOrDefault(j => j.Id == _id);
        if (job is null) return;
        var fileJob = row.Index < job.Files.Count ? job.Files[row.Index] : null;
        if (fileJob is not null && fileJob.Progress < 100.0)
        {
            ErrorText.Text = $"File has not finished downloading yet ({fileJob.Progress:0}% complete).";
            return;
        }
        var fullPath = fileJob?.FullPath ?? System.IO.Path.Combine(job.SavePath, row.Path);
        if (System.IO.File.Exists(fullPath))
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = fullPath, UseShellExecute = true }); }
            catch (Exception ex) { ErrorText.Text = "Could not open file: " + ex.Message; }
        }
        else
        {
            ErrorText.Text = "File has not been fully downloaded yet.";
        }
    }

    private void FileOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is not TorrentFileRow row) return;
        var job = _torrents.List().FirstOrDefault(j => j.Id == _id);
        if (job is null) return;
        var fullPath = row.Index < job.Files.Count ? job.Files[row.Index].FullPath : System.IO.Path.Combine(job.SavePath, row.Path);
        var dir = System.IO.Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir)) dir = job.SavePath;
        if (System.IO.Directory.Exists(dir))
        {
            try
            {
                if (System.IO.File.Exists(fullPath))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{fullPath}\"", UseShellExecute = true });
                else
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = dir, UseShellExecute = true });
            }
            catch (Exception ex) { ErrorText.Text = "Could not open folder: " + ex.Message; }
        }
    }
}
