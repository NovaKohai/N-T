using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using NT.Core;
using NT.Torrent;

namespace NT.App;

public partial class AddDownloadWindow : Window
{
    public DownloadRequest? Request { get; private set; }
    public DateTimeOffset? ScheduledAt { get; private set; }
    public long? SpeedLimit { get; private set; }
    public IReadOnlyList<DownloadRequest>? BatchRequests { get; private set; }
    /// <summary>Set instead of <see cref="Request"/> when the user entered a magnet link; the torrent file-selection dialog takes over.</summary>
    public string? MagnetUri { get; private set; }
    public bool StartImmediately { get; private set; } = true;
    public int? DesiredConcurrency { get; private set; }

    public string SelectedQueueId => (QueueCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? DownloadManager.MainQueueId;

    public async Task<IReadOnlyList<DownloadJob>> AddAllToAsync(DownloadManager manager, bool startPaused = false)
    {
        var requests = BatchRequests ?? (Request is not null ? [Request] : throw new InvalidOperationException("Validate the download first."));
        var results = new List<DownloadJob>();
        foreach (var req in requests)
        {
            var job = await manager.AddScheduledAsync(req, ScheduledAt, startPaused: startPaused || SpeedLimit.HasValue);
            if (SpeedLimit.HasValue)
            {
                try
                {
                    manager.SetSpeedLimit(job.Id, SpeedLimit);
                    if (!startPaused)
                    {
                        if (ScheduledAt.HasValue) manager.Schedule(job.Id, ScheduledAt.Value);
                        else if (req.QueueId is null) manager.Resume(job.Id);
                        else if (manager.Queues.FirstOrDefault(q => string.Equals(q.Id, req.QueueId, StringComparison.Ordinal)) is { IsRunning: true })
                            manager.StartQueue(req.QueueId);
                    }
                }
                catch
                {
                    manager.Pause(job.Id);
                    throw new InvalidOperationException("The job was saved but paused because its options could not be applied.");
                }
            }
            results.Add(manager.Jobs.First(j => j.Id == job.Id));
        }
        return results;
    }

    public async Task<DownloadJob> AddToAsync(DownloadManager manager, bool startPaused = false)
    {
        var all = await AddAllToAsync(manager, startPaused);
        return all[0];
    }

    private readonly IEnumerable<DownloadJob>? _existingJobs;
    private readonly string _defaultDownloadDirectory;
    private readonly Func<string, string>? _pathResolver;
    private readonly Func<string, CancellationToken, Task<NameProbeResult?>>? _probe;
    private CancellationTokenSource? _probeCts;
    private string? _autoSuggestedName;
    private bool _confirmedAutoName;
    private bool _pathEdited;
    private bool _nameEdited;
    private bool _qualityEdited;
    private bool _programmatic;
    private DownloadJob? _duplicateMatch;

    public AddDownloadWindow(
        string initialUrl,
        int? currentConcurrency = null,
        IEnumerable<DownloadJob>? existingJobs = null,
        string? defaultDownloadDirectory = null,
        Func<string, string>? pathResolver = null,
        Func<string, CancellationToken, Task<NameProbeResult?>>? probe = null,
        IEnumerable<DownloadQueueSnapshot>? availableQueues = null,
        string? defaultQueueId = null)
    {
        _existingJobs = existingJobs;
        _defaultDownloadDirectory = !string.IsNullOrWhiteSpace(defaultDownloadDirectory)
            ? defaultDownloadDirectory
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        _pathResolver = pathResolver;
        _probe = probe;
        InitializeComponent();
        PopulateQueues(availableQueues, defaultQueueId);
        UrlInput.Text = initialUrl;
        UpdateDefaultPath();
        if (currentConcurrency.HasValue)
        {
            foreach (ComboBoxItem item in ConcurrentInput.Items)
            {
                if (item.Tag as string == currentConcurrency.Value.ToString())
                {
                    ConcurrentInput.SelectedItem = item;
                    break;
                }
            }
        }
        CheckDuplicate(initialUrl);
        NameInput.TextChanged += (_, _) =>
        {
            if (!_programmatic)
            {
                _nameEdited = true;
                UpdateDefaultPath();
            }
        };
        PathInput.TextChanged += (_, _) =>
        {
            if (!_programmatic)
                _pathEdited = true;
        };
        Closed += (_, _) => _probeCts?.Cancel();
        UpdateMediaOptions();
        Loaded += (_, _) =>
        {
            UrlInput.Focus();
            UrlInput.SelectAll();
            ScheduleUrlProbe(UrlInput.Text.Trim(), delayMs: 10);
        };
    }

    private void ScheduleUrlProbe(string rawUrl, int delayMs = 220)
    {
        _probeCts?.Cancel();
        if (_probe is null || string.IsNullOrWhiteSpace(rawUrl) || UrlPatternExpander.HasPattern(rawUrl) || DownloadManager.IsYoutubeUrl(rawUrl))
            return;
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return;

        var cts = _probeCts = new CancellationTokenSource();
        _ = ProbeUrlDebouncedAsync(uri, delayMs, cts);
    }

    private async Task ProbeUrlDebouncedAsync(Uri uri, int delayMs, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(delayMs, cts.Token);
            var seen = await _probe!(uri.AbsoluteUri, cts.Token);
            if (cts.IsCancellationRequested || seen is null) return;

            var resolved = FileNameResolver.Resolve(uri, null, null, seen);
            bool usefulSuggestion = resolved.Source != NameSource.Fallback &&
                !FileNameResolver.LooksRandom(Path.GetFileNameWithoutExtension(resolved.Name));
            if (usefulSuggestion && !_nameEdited && (string.IsNullOrWhiteSpace(NameInput.Text) || string.Equals(NameInput.Text.Trim(), _autoSuggestedName, StringComparison.Ordinal)))
            {
                _programmatic = true;
                try
                {
                    NameInput.Text = resolved.Name;
                    _autoSuggestedName = resolved.Name;
                    _confirmedAutoName = seen.Status is >= 200 and < 300 &&
                        (FileNameResolver.FromContentDisposition(seen.ContentDisposition) is not null ||
                         (resolved.HasExtension && !(seen.ContentType?.Contains("text/html", StringComparison.OrdinalIgnoreCase) ?? false)));
                }
                finally { _programmatic = false; }
                UpdateDefaultPath();
            }

            if (PatternHint is not null && !cts.IsCancellationRequested)
            {
                var infoParts = new List<string>();
                if (usefulSuggestion) infoParts.Add($"Detected: {resolved.Name}");
                if (seen.Length is > 0) infoParts.Add(DownloadRow.FormatBytes(seen.Length.Value));
                if (infoParts.Count > 0)
                {
                    PatternHint.Text = string.Join(" · ", infoParts);
                    PatternHint.Visibility = Visibility.Visible;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    private void UpdateDefaultPath()
    {
        if (_pathEdited || PathInput is null) return;
        _programmatic = true;
        try
        {
            string candidateName = NameInput?.Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(candidateName) && !string.IsNullOrWhiteSpace(UrlInput?.Text))
            {
                try
                {
                    string rawUrl = UrlInput.Text.Trim();
                    if (rawUrl.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                        rawUrl.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
                    {
                        string qTag = QualityCombo?.SelectedItem is ComboBoxItem qi && qi.Tag is string qt
                            ? qt
                            : YtDlpFormatHelper.NormalizeQuality(null, rawUrl);
                        candidateName = qTag == YtDlpFormatHelper.QualityMp3 ? "audio.mp3"
                            : qTag == YtDlpFormatHelper.QualityM4a ? "audio.m4a"
                            : "video.mp4";
                    }
                    else
                    {
                        var uri = new Uri(rawUrl);
                        var prelim = FileNameResolver.Resolve(uri, null, null, null);
                        candidateName = prelim.Source == NameSource.Fallback ? "" : prelim.Name;
                    }
                }
                catch { }
            }
            string folder = _pathResolver is not null && !string.IsNullOrEmpty(candidateName)
                ? _pathResolver(candidateName)
                : _defaultDownloadDirectory;
            PathInput.Text = folder;
        }
        finally
        {
            _programmatic = false;
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        string initial = !string.IsNullOrWhiteSpace(PathInput.Text) && Directory.Exists(PathInput.Text.Trim())
            ? PathInput.Text.Trim()
            : _defaultDownloadDirectory;
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select download folder",
            InitialDirectory = initial
        };
        if (dialog.ShowDialog(this) == true)
        {
            PathInput.Text = dialog.FolderName;
            _pathEdited = true;
        }
    }

    private void CheckDuplicate(string url)
    {
        if (DuplicateCard is null) return;
        string trimmed = (url ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed) || _existingJobs is null)
        {
            _duplicateMatch = null;
            DuplicateCard.Visibility = Visibility.Collapsed;
            return;
        }

        var matches = _existingJobs.Where(j => !string.IsNullOrEmpty(j.Url) && string.Equals(j.Url.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)).ToList();
        var match = matches.FirstOrDefault(j => j.Status == "Completed") ?? matches.FirstOrDefault();
        _duplicateMatch = match;
        if (match is not null)
        {
            DuplicateCard.Visibility = Visibility.Visible;
            if (match.Status == "Completed")
            {
                DuplicateHeading.Text = "Already downloaded";
                var sizeStr = match.TotalBytes > 0 ? DownloadRow.FormatBytes(match.TotalBytes) : (match.DownloadedBytes > 0 ? DownloadRow.FormatBytes(match.DownloadedBytes) : "");
                var dateStr = match.AddedAt.HasValue ? match.AddedAt.Value.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "";
                DuplicateDetails.Text = $"You already downloaded this file: {match.FileName}" +
                    (string.IsNullOrEmpty(sizeStr) ? "" : $" ({sizeStr})") +
                    (string.IsNullOrEmpty(dateStr) ? "" : $" · Completed on {dateStr}") +
                    ". Proceeding will save a new duplicate copy.";
                DuplicateOpenFileBtn.Visibility = File.Exists(match.FilePath) ? Visibility.Visible : Visibility.Collapsed;
                DuplicateOpenFolderBtn.Visibility = File.Exists(match.FilePath) || (Path.GetDirectoryName(match.FilePath) is { } d && Directory.Exists(d)) ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                DuplicateHeading.Text = "Already in queue";
                DuplicateDetails.Text = $"This download is currently in your list ({match.Status} · {match.Progress:F0}%).";
                DuplicateOpenFileBtn.Visibility = Visibility.Collapsed;
                DuplicateOpenFolderBtn.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            DuplicateCard.Visibility = Visibility.Collapsed;
        }
    }

    private void DuplicateOpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (_duplicateMatch is { FilePath: var path } && File.Exists(path))
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch { }
        }
    }

    private void DuplicateOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_duplicateMatch is { FilePath: var path })
        {
            try
            {
                if (File.Exists(path))
                    Process.Start("explorer.exe", $"/select,\"{path}\"");
                else if (Path.GetDirectoryName(path) is { } dir && Directory.Exists(dir))
                    Process.Start("explorer.exe", $"\"{dir}\"");
            }
            catch { }
        }
    }

    /// <summary>The dialog opens compact; opening "More options" gives the extra fields room (within the screen) instead of a tiny scroll area.</summary>
    private void MoreOptions_Expanded(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || WindowState != WindowState.Normal) return;
        double available = SystemParameters.WorkArea.Height - 40;
        if (Height < 640) Height = Math.Min(640, available);
        if (Top + Height > SystemParameters.WorkArea.Bottom) Top = Math.Max(SystemParameters.WorkArea.Top, SystemParameters.WorkArea.Bottom - Height);
    }

    private void UrlInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateDefaultPath();
        UpdateMediaOptions();
        if (PatternHint is null) return;
        string text = UrlInput.Text.Trim();
        if (UrlPatternExpander.HasPattern(text))
        {
            try
            {
                var expanded = UrlPatternExpander.Expand(text);
                PatternHint.Text = $"Batch pattern detected: {expanded.Count} downloads will be created.";
                PatternHint.Visibility = Visibility.Visible;
                return;
            }
            catch (Exception ex)
            {
                PatternHint.Text = ex.Message;
                PatternHint.Visibility = Visibility.Visible;
                return;
            }
        }
        if (HostLinkResolver.CanResolve(text))
        {
            PatternHint.Text = "Supported hoster/platform link detected — resolving accurate file name and download metadata…";
            PatternHint.Visibility = Visibility.Visible;
            ScheduleUrlProbe(text);
            CheckDuplicate(text);
            return;
        }
        PatternHint.Visibility = Visibility.Collapsed;
        CheckDuplicate(text);
        ScheduleUrlProbe(text);
    }

    private void QualityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || UrlInput is null) return;
        if (!_programmatic) _qualityEdited = true;
        string rawUrl = UrlInput?.Text?.Trim() ?? "";
        bool isYt = DownloadManager.IsYoutubeUrl(rawUrl);
        UpdateFfmpegWarning(isYt);

        if (isYt && !_nameEdited && NameInput is not null && QualityCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            _programmatic = true;
            try
            {
                if (tag == "mp3") NameInput.Text = "audio.mp3";
                else if (tag == "m4a") NameInput.Text = "audio.m4a";
                else NameInput.Text = "video.mp4";
            }
            finally
            {
                _programmatic = false;
            }
            UpdateDefaultPath();
        }
    }

    private void UpdateMediaOptions()
    {
        string rawUrl = UrlInput?.Text?.Trim() ?? "";
        bool isYt = DownloadManager.IsYoutubeUrl(rawUrl);
        if (MediaOptionsPanel is not null)
        {
            MediaOptionsPanel.Visibility = isYt ? Visibility.Visible : Visibility.Collapsed;
        }
        if (isYt && !_qualityEdited && QualityCombo is not null)
        {
            string urlQuality = YtDlpFormatHelper.NormalizeQuality(null, rawUrl);
            _programmatic = true;
            try
            {
                foreach (ComboBoxItem item in QualityCombo.Items)
                {
                    if (string.Equals(item.Tag as string, urlQuality, StringComparison.OrdinalIgnoreCase))
                    {
                        QualityCombo.SelectedItem = item;
                        break;
                    }
                }
            }
            finally { _programmatic = false; }
        }
        UpdateFfmpegWarning(isYt);
        if (isYt && !_nameEdited && NameInput is not null)
        {
            _programmatic = true;
            try
            {
                string tag = QualityCombo?.SelectedItem is ComboBoxItem item && item.Tag is string t ? t : "best";
                NameInput.Text = tag == "mp3" ? "audio.mp3" : tag == "m4a" ? "audio.m4a" : "video.mp4";
            }
            finally
            {
                _programmatic = false;
            }
        }
    }

    private void UpdateFfmpegWarning(bool isYt)
    {
        if (FfmpegWarningCard is null) return;
        if (!isYt)
        {
            FfmpegWarningCard.Visibility = Visibility.Collapsed;
            return;
        }

        string tag = QualityCombo?.SelectedItem is ComboBoxItem item && item.Tag is string t ? t : "best";
        var opts = YtDlpFormatHelper.GetFormatOptions(tag, null);
        bool hasFfmpeg = !string.IsNullOrEmpty(DownloadManager.FindFfmpeg());

        bool show = opts.RequiresFfmpeg && !hasFfmpeg;
        FfmpegWarningCard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show && FfmpegWarningDetails is not null)
        {
            if (opts.IsExtractAudioMp3)
                FfmpegWarningDetails.Text = "FFmpeg is needed to convert YouTube audio to MP3. Without it, select Audio (.m4a) to download without transcoding, or install FFmpeg.";
            else
                FfmpegWarningDetails.Text = "FFmpeg is needed to merge separate 1080p/4K streams. Without it, select 720p or install FFmpeg.";
        }
    }

    private void PopulateQueues(IEnumerable<DownloadQueueSnapshot>? availableQueues, string? defaultQueueId)
    {
        var items = (availableQueues ?? [new DownloadQueueSnapshot(DownloadManager.MainQueueId, "Main download queue", true, false, 1, DownloadQueueSchedule.Empty, "None", false, [])]).ToList();
        string targetId = string.IsNullOrWhiteSpace(defaultQueueId) ? DownloadManager.MainQueueId : defaultQueueId;
        int selectedIdx = 0;
        for (int i = 0; i < items.Count; i++)
        {
            QueueCombo.Items.Add(new ComboBoxItem { Content = items[i].Name, Tag = items[i].Id });
            if (string.Equals(items[i].Id, targetId, StringComparison.Ordinal)) selectedIdx = i;
        }
        if (QueueCombo.Items.Count > 0) QueueCombo.SelectedIndex = selectedIdx;
    }

    private async void DownloadLater_Click(object sender, RoutedEventArgs e)
    {
        StartImmediately = false;
        await ProcessAcceptAsync();
    }

    private async void Accept_Click(object sender, RoutedEventArgs e)
    {
        StartImmediately = true;
        await ProcessAcceptAsync();
    }

    /// <summary>Closes with success. A window shown modelessly has no DialogResult to set.</summary>
    private void Finish() { try { DialogResult = true; } catch (InvalidOperationException) { Close(); } }

    private async Task ProcessAcceptAsync()
    {
        bool inOptions = false; // true while the fields under "More options" are being read, so their errors open that section
        try
        {
            if (ConcurrentInput.SelectedItem is ComboBoxItem concItem && int.TryParse(concItem.Tag as string, out var conc))
                DesiredConcurrency = conc;

            string url = UrlInput.Text.Trim();
            if (_duplicateMatch?.Status == "Completed" && File.Exists(_duplicateMatch.FilePath) && _existingJobs != null)
            {
                var confirm = MessageBox.Show(this,
                    $"This file was already downloaded and is saved on your computer:\n\n{_duplicateMatch.FileName}\nSaved at: {_duplicateMatch.FilePath}\n\nDo you want to download a new copy anyway?",
                    "Duplicate download",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question,
                    MessageBoxResult.No);
                if (confirm != MessageBoxResult.Yes) return;
            }

            if (url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
            {
                TorrentValidator.ParseMagnet(url);
                MagnetUri = url;
                Request = null;
                Finish();
                return;
            }

            string? selectedQuality = null;
            if (DownloadManager.IsYoutubeUrl(url) && QualityCombo?.SelectedItem is ComboBoxItem qItem && qItem.Tag is string qTag)
            {
                selectedQuality = qTag;
            }

            if (UrlPatternExpander.HasPattern(url))
            {
                var expanded = UrlPatternExpander.Expand(url);
                if (expanded.Count > 1)
                {
                    foreach (var u in expanded) NativeBridge.ValidateUrl(u);
                    string customName = NameInput.Text.Trim();
                    if (customName.Length > 0)
                        throw new FormatException("Custom file name cannot be used with a batch URL pattern; names are resolved per URL.");
                    inOptions = true;
                    ScheduledAt = ScheduleEnabled.IsChecked == true ? DownloadDialogValidation.ParseSchedule(ScheduleInput.Text) : null;
                    SpeedLimit = DownloadDialogValidation.ParseSpeed(SpeedInput.Text);
                    inOptions = false;
                    string batchSave = PathInput.Text.Trim();
                    if (string.IsNullOrWhiteSpace(batchSave))
                        throw new FormatException("Save location cannot be empty.");
                    if (!Path.IsPathFullyQualified(batchSave))
                        throw new FormatException("Save location must be a full path.");
                    try { batchSave = DownloadManager.EnsureWritableFolder(batchSave); }
                    catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
                    {
                        throw new FormatException("The save folder cannot be used: " + ex.Message);
                    }
                    string? qId = StartImmediately ? null : SelectedQueueId;
                    BatchRequests = expanded.Select(u => new DownloadRequest(u, TargetDirectory: _pathEdited ? batchSave : null, Quality: selectedQuality, QueueId: qId)).ToList();
                    Request = BatchRequests[0];
                    Finish();
                    return;
                }
            }

            NativeBridge.ValidateUrl(url);

            string? hostResolvedName = null;
            if (HostLinkResolver.CanResolve(url))
            {
                ValidationError.Text = "Resolving host link…";
                if (AcceptButton is not null) AcceptButton.IsEnabled = false;
                if (DownloadLaterButton is not null) DownloadLaterButton.IsEnabled = false;
                try
                {
                    var probeResult = await HostLinkResolver.ProbeAsync(url).ConfigureAwait(true);
                    if (probeResult.Status == LinkStatus.Offline)
                        throw new FormatException(probeResult.Error ?? "This file was not found on the host.");
                    if (probeResult.Status == LinkStatus.Online && !string.IsNullOrWhiteSpace(probeResult.DirectUrl))
                        url = probeResult.DirectUrl;
                    if (!string.IsNullOrWhiteSpace(probeResult.FileName))
                        hostResolvedName = probeResult.FileName;
                }
                finally
                {
                    if (AcceptButton is not null) AcceptButton.IsEnabled = true;
                    if (DownloadLaterButton is not null) DownloadLaterButton.IsEnabled = true;
                }
            }

            string name = NameInput.Text.Trim();
            if (name.Length == 0 && !string.IsNullOrWhiteSpace(hostResolvedName))
                name = DownloadFileNames.Sanitize(hostResolvedName);
            if (name.Length > 0 && (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or ".." || name.EndsWith('.') || name.EndsWith(' ')))
                throw new FormatException("Use a file name without folder paths or invalid characters.");
            string savePath = PathInput.Text.Trim();
            if (string.IsNullOrWhiteSpace(savePath))
                throw new FormatException("Save location cannot be empty.");
            if (!Path.IsPathFullyQualified(savePath))
                throw new FormatException("Save location must be a full path.");
            try { savePath = DownloadManager.EnsureWritableFolder(savePath); }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                throw new FormatException("The save folder cannot be used: " + ex.Message);
            }
            inOptions = true;
            ScheduledAt = ScheduleEnabled.IsChecked == true ? DownloadDialogValidation.ParseSchedule(ScheduleInput.Text) : null;
            SpeedLimit = DownloadDialogValidation.ParseSpeed(SpeedInput.Text);
            inOptions = false;
            string? expectedHash = ChecksumInput is not null && !string.IsNullOrWhiteSpace(ChecksumInput.Text) ? ChecksumInput.Text.Trim() : null;
            string? hashAlgo = ChecksumAlgo?.SelectedItem is ComboBoxItem algoItem && algoItem.Tag is string a ? a : "SHA256";
            bool autoName = name.Length == 0 || (!_nameEdited && string.Equals(name, _autoSuggestedName, StringComparison.Ordinal) && !_confirmedAutoName);
            Request = new DownloadRequest(url, name.Length == 0 ? null : name, AutoName: autoName, ExpectedHash: expectedHash, HashAlgorithm: hashAlgo, TargetDirectory: _pathEdited ? savePath : null, Quality: selectedQuality, QueueId: StartImmediately ? null : SelectedQueueId);
            Finish();
        }
        catch (TorrentRejectedException ex) { ValidationError.Text = ex.Message; UpdateLayout(); ValidationError.BringIntoView(); }
        catch (FormatException ex) { ValidationError.Text = ex.Message; if (inOptions) MoreOptions.IsExpanded = true; UpdateLayout(); ValidationError.BringIntoView(); }
        catch (Exception ex) { ValidationError.Text = "This link could not be added: " + ex.Message; UpdateLayout(); ValidationError.BringIntoView(); }
    }
}
