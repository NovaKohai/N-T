using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using NT.Core;

namespace NT.App;

public sealed class LinkGrabberPackageHeader : INotifyPropertyChanged
{
    public string PackageId { get; }
    private string _packageName;
    private bool _allSelected = true;
    private string _summary = "";

    public LinkGrabberPackageHeader(string packageId, string packageName)
    {
        PackageId = packageId;
        _packageName = packageName;
    }

    public string PackageName
    {
        get => _packageName;
        set { if (_packageName != value) { _packageName = value; PropertyChanged?.Invoke(this, new(nameof(PackageName))); } }
    }

    public bool AllSelected
    {
        get => _allSelected;
        set { if (_allSelected != value) { _allSelected = value; PropertyChanged?.Invoke(this, new(nameof(AllSelected))); } }
    }

    public string Summary
    {
        get => _summary;
        set { if (_summary != value) { _summary = value; PropertyChanged?.Invoke(this, new(nameof(Summary))); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public override string ToString() => PackageName;
}

public sealed class LinkGrabberRow : INotifyPropertyChanged
{
    private bool _selected;
    private bool _isDuplicateInQueue;
    public LinkGrabberEntry Model { get; }
    public LinkGrabberPackageHeader GroupHeader { get; }

    public LinkGrabberRow(LinkGrabberEntry model, LinkGrabberPackageHeader groupHeader, bool isDuplicateInQueue = false)
    {
        Model = model;
        GroupHeader = groupHeader;
        _selected = model.Selected;
        _isDuplicateInQueue = isDuplicateInQueue;
    }

    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            Model.Selected = value;
            PropertyChanged?.Invoke(this, new(nameof(Selected)));
        }
    }

    public bool IsDuplicateInQueue
    {
        get => _isDuplicateInQueue;
        set { if (_isDuplicateInQueue != value) { _isDuplicateInQueue = value; NotifyDisplayChanged(); } }
    }

    public string FileName => Model.FileName;
    public string PackageName => GroupHeader.PackageName;
    public string FileTypeKey => Model.IsMagnet ? "Torrent" : CategoryHelper.GetCategory(Model.FileName).ToString();
    public string FileTypeText => Model.IsMagnet ? "Torrent" : FileTypeKey == "Compressed" ? "Archive" : FileTypeKey;
    public string SizeText => Model.SizeBytes is > 0 ? DownloadRow.FormatBytes(Model.SizeBytes.Value) : "Unknown";
    public string ProviderText => Model.MirrorUrls.Count > 0 ? $"{Model.ProviderName} (+{Model.MirrorUrls.Count})" : Model.ProviderName;
    public string ErrorText => IsDuplicateInQueue && string.IsNullOrWhiteSpace(Model.Error) ? "Already in download queue." : (Model.Error ?? "");
    public string ToolTipText => string.IsNullOrWhiteSpace(ErrorText) ? Model.OriginalUrl : $"{Model.OriginalUrl}\n{ErrorText}";
    public string AvailabilityToolTip => !string.IsNullOrWhiteSpace(ErrorText)
        ? ErrorText
        : Model.Status is LinkStatus.Unknown or LinkStatus.NeedsVerification
            ? "Unchecked: remote server prevented availability probing. The link is kept selected and ready to queue."
            : StatusText;

    public Brush SizeBrush => (Brush?)Application.Current?.TryFindResource(Model.SizeBytes is > 0 ? "InkBrush" : "MutedBrush") ?? Brushes.Gray;

    public string StatusGlyph => Model.Status switch
    {
        LinkStatus.Online => IsDuplicateInQueue ? "●" : "✓",
        LinkStatus.Offline => "✗",
        LinkStatus.Cooldown => "⏱",
        LinkStatus.NeedsDebrid => "!",
        _ => "?"
    };

    public string StatusText => IsDuplicateInQueue && Model.Status == LinkStatus.Online
        ? "In Queue"
        : Model.Status switch
        {
            LinkStatus.Online => "Online",
            LinkStatus.Offline => "Offline",
            LinkStatus.Cooldown => Model.RetryAfter is { } r ? $"Cooldown ({Math.Ceiling(r.TotalSeconds):0}s)" : "Cooldown",
            LinkStatus.NeedsDebrid => "Needs Debrid",
            LinkStatus.Unknown or LinkStatus.NeedsVerification => "Unchecked",
            _ => "Unchecked"
        };

    public Brush StatusBrush
    {
        get
        {
            string key = Model.Status switch
            {
                LinkStatus.Online => IsDuplicateInQueue ? "InfoBrush" : "SuccessBrush",
                LinkStatus.Offline => "ErrorBrush",
                LinkStatus.Cooldown or LinkStatus.NeedsDebrid => "WarningBrush",
                _ => "MutedBrush"
            };
            return (Brush?)Application.Current?.TryFindResource(key) ?? Brushes.Gray;
        }
    }

    public void NotifyDisplayChanged() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class LinkGrabberWindow : Window
{
    private readonly DownloadManager _manager;
    private readonly ITorrentFeature? _torrents;
    private readonly AppSettings _settings;
    private readonly ObservableCollection<LinkGrabberRow> _rows = [];
    private readonly Dictionary<string, (string? Password, string? Folder)> _packageMeta = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _queuedUrls;
    private ICollectionView? _view;
    private CancellationTokenSource? _probeCts;
    private double _autoFileWidth = double.NaN;
    private double _autoPackageWidth = double.NaN;

    public LinkGrabberWindow(
        DownloadManager manager,
        ITorrentFeature? torrents,
        AppSettings settings,
        string? initialInput = null)
    {
        _manager = manager;
        _torrents = torrents;
        _settings = settings;
        _queuedUrls = manager.Jobs.Select(j => j.Url).Concat(manager.Jobs.Select(j => j.Referer ?? "")).Where(u => u.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        InitializeComponent();
        QueueCombo.Items.Add(new ComboBoxItem { Content = "Main queue (waiting)", Tag = DownloadManager.MainQueueId });
        foreach (var q in manager.Queues.Where(q => q.Id != DownloadManager.MainQueueId))
            QueueCombo.Items.Add(new ComboBoxItem { Content = q.Name, Tag = q.Id });
        QueueCombo.Items.Add(new ComboBoxItem { Content = "Paused (no queue)", Tag = "" });
        QueueCombo.SelectedIndex = 0;

        DestinationBox.Text = settings.DownloadDirectory;
        AutoExtractCheck.IsChecked = settings.AutoExtractZip;
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(LinkGrabberRow.GroupHeader)));
        _view.Filter = MatchesFilter;
        EntryList.ItemsSource = _view;
        EntryList.SizeChanged += (_, _) => FitColumns();
        Loaded += (_, _) => FitColumns();
        RefreshHostFilterChoices();

        Closed += (_, _) => _probeCts?.Cancel();
        DataObject.AddPastingHandler(InputBox, OnInputBoxPasting);

        if (!string.IsNullOrWhiteSpace(initialInput))
        {
            InputBox.Text = initialInput;
            Loaded += (_, _) => _ = RunAnalysisAsync(initialInput);
        }
    }

    public IReadOnlyList<LinkGrabberRow> Rows => _rows;
    public int AddedCount { get; private set; }

    private void OnInputBoxPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (TryExtractUrlsFromDataObject(e.DataObject) is { } extracted)
        {
            e.CancelCommand();
            InputBox.Text = extracted;
            _ = RunAnalysisAsync(extracted);
        }
    }

    private static string? TryExtractUrlsFromDataObject(IDataObject? data)
    {
        if (data is null) return null;
        if (data.GetDataPresent(DataFormats.Html))
        {
            var html = data.GetData(DataFormats.Html) as string;
            if (!string.IsNullOrWhiteSpace(html))
            {
                int startFrag = html.IndexOf("<!--StartFragment-->", StringComparison.OrdinalIgnoreCase);
                int endFrag = html.IndexOf("<!--EndFragment-->", StringComparison.OrdinalIgnoreCase);
                string fragment;
                if (startFrag >= 0)
                {
                    int bodyStart = startFrag + "<!--StartFragment-->".Length;
                    fragment = endFrag > bodyStart ? html[bodyStart..endFrag] : html[bodyStart..];
                }
                else
                {
                    int htmlTag = html.IndexOf("<html", StringComparison.OrdinalIgnoreCase);
                    fragment = htmlTag >= 0 ? html[htmlTag..] : html;
                }
                var urls = LinkGrabberService.ExtractUrlsFromText(fragment);
                if (urls.Count > 0) return string.Join(Environment.NewLine, urls);
            }
        }
        return null;
    }

    private void PasteClipboard_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var data = Clipboard.GetDataObject();
            if (TryExtractUrlsFromDataObject(data) is { } htmlUrls)
            {
                InputBox.Text = htmlUrls;
                _ = RunAnalysisAsync(htmlUrls);
                return;
            }
            if (Clipboard.ContainsText())
            {
                InputBox.Text = Clipboard.GetText();
                _ = RunAnalysisAsync(InputBox.Text);
            }
        }
        catch { }
    }

    private async void DeepScan_Click(object sender, RoutedEventArgs e)
    {
        var pageUrls = LinkGrabberService.ExtractUrlsFromText(InputBox.Text)
            .Where(u => u.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !HostLinkResolver.CanResolve(u))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();
        if (pageUrls.Count == 0)
        {
            StatusBanner.Text = "Paste a webpage URL (not a direct hoster) first to scan.";
            return;
        }

        _probeCts?.Cancel();
        var cts = _probeCts = new CancellationTokenSource();
        DeepScanButton.IsEnabled = AnalyseButton.IsEnabled = false;
        ProbeBar.Visibility = Visibility.Visible;
        StatusBanner.Text = $"Scanning {pageUrls.Count} webpage(s) for download links…";
        try
        {
            var proxy = _settings.ProxyForDownloads ? _settings.BuildProxy() : null;
            var found = new List<string>();
            foreach (var p in pageUrls)
            {
                var crawled = await LinkGrabberService.CrawlWebpageLinksAsync(p, proxy, ct: cts.Token);
                found.AddRange(crawled);
            }
            var distinct = found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (distinct.Count == 0)
            {
                StatusBanner.Text = "No hoster, archive, or magnet links found on page(s).";
                return;
            }
            InputBox.Text = string.Join(Environment.NewLine, distinct);
            await RunAnalysisAsync(InputBox.Text);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { StatusBanner.Text = "Webpage scan failed: " + ex.Message; }
        finally
        {
            DeepScanButton.IsEnabled = AnalyseButton.IsEnabled = true;
            ProbeBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void ImportContainer_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import link container",
            Filter = "Supported Containers (*.metalink;*.meta4;*.crawljob)|*.metalink;*.meta4;*.crawljob|All files (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var fi = new FileInfo(dlg.FileName);
            if (fi.Length > LinkGrabberService.MaxContainerBytes)
            {
                MessageBox.Show(this, "Container file exceeds the 10 MB safety limit.", "Import Container", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            string text = await File.ReadAllTextAsync(dlg.FileName);
            var ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
            if (ext is ".metalink" or ".meta4")
            {
                var ml = LinkGrabberService.ParseMetalinkXml(text);
                var urls = ml.Select(x => x.Url).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                InputBox.Text = string.Join(Environment.NewLine, urls);
                await RunAnalysisAsync(InputBox.Text);
            }
            else if (ext == ".crawljob")
            {
                var cj = LinkGrabberService.ParseCrawljob(text);
                foreach (var item in cj)
                {
                    if (!string.IsNullOrWhiteSpace(item.PackageName))
                        _packageMeta[item.PackageName] = (item.ArchivePassword, item.DownloadFolder);
                    if (!string.IsNullOrWhiteSpace(item.ArchivePassword) && string.IsNullOrEmpty(ArchivePasswordBox.Password))
                        ArchivePasswordBox.Password = item.ArchivePassword;
                }
                var urls = cj.Select(x => x.Url).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                InputBox.Text = string.Join(Environment.NewLine, urls);
                await RunAnalysisAsync(InputBox.Text);
            }
            else
            {
                InputBox.Text = text;
                await RunAnalysisAsync(text);
            }
        }
        catch (Exception ex)
        {
            StatusBanner.Text = "Import failed: " + ex.Message;
        }
    }

    private void Analyse_Click(object sender, RoutedEventArgs e) => _ = RunAnalysisAsync(InputBox.Text);

    public async Task RunAnalysisAsync(string rawText, Func<string, CancellationToken, Task<HostProbeResult>>? customProber = null)
    {
        _probeCts?.Cancel();
        var cts = _probeCts = new CancellationTokenSource();

        var urls = LinkGrabberService.ExtractUrlsFromText(rawText);
        if (urls.Count == 0)
        {
            StatusBanner.Text = "No valid HTTP(S) or magnet links detected.";
            return;
        }

        AnalyseButton.IsEnabled = DeepScanButton.IsEnabled = false;
        ProbeBar.Visibility = Visibility.Visible;
        StatusBanner.Text = $"Probing {urls.Count} link{(urls.Count == 1 ? "" : "s")}…";
        try
        {
            var creds = _settings.GetDebridCredentials();
            var proxy = _settings.ProxyForDownloads ? _settings.BuildProxy() : null;
            var packages = await LinkGrabberService.ProbeAndGroupAsync(
                urls,
                debridCredentials: creds,
                proxy: proxy,
                customProber: customProber,
                allowLoopbackForTesting: customProber is not null,
                maxConcurrency: 4,
                ct: cts.Token);

            if (cts.IsCancellationRequested) return;
            PopulatePackages(packages);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusBanner.Text = "Link probe failed: " + ex.Message;
        }
        finally
        {
            AnalyseButton.IsEnabled = DeepScanButton.IsEnabled = true;
            ProbeBar.Visibility = Visibility.Collapsed;
        }
    }

    internal void PopulatePackages(IReadOnlyList<LinkGrabberPackage> packages)
    {
        _rows.Clear();
        foreach (var pkg in packages)
        {
            var header = new LinkGrabberPackageHeader(pkg.PackageId, pkg.Name);
            foreach (var entry in pkg.Entries)
            {
                bool isDup = _queuedUrls.Contains(entry.OriginalUrl) || _queuedUrls.Contains(entry.ResolvedUrl);
                _rows.Add(new LinkGrabberRow(entry, header, isDup));
            }
        }
        RefreshHostFilterChoices();
        RefreshSummaries();
    }

    private void RefreshHostFilterChoices()
    {
        if (HostFilterCombo is null) return;
        string? prev = (HostFilterCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        var hosts = _rows.Select(r => r.Model.ProviderName).Where(h => !string.IsNullOrWhiteSpace(h)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(h => h).ToList();
        HostFilterCombo.Items.Clear();
        HostFilterCombo.Items.Add(new ComboBoxItem { Content = "All hosts", Tag = "all" });
        foreach (var h in hosts)
            HostFilterCombo.Items.Add(new ComboBoxItem { Content = h, Tag = h });
        int idx = prev is not null ? hosts.FindIndex(h => h.Equals(prev, StringComparison.OrdinalIgnoreCase)) + 1 : 0;
        HostFilterCombo.SelectedIndex = Math.Clamp(idx, 0, HostFilterCombo.Items.Count - 1);
    }

    private bool MatchesFilter(object obj)
    {
        if (obj is not LinkGrabberRow row) return false;
        string q = FilterBox?.Text.Trim() ?? "";
        if (q.Length > 0 &&
            !row.FileName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
            !row.PackageName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
            !row.Model.OriginalUrl.Contains(q, StringComparison.OrdinalIgnoreCase) &&
            !row.Model.ProviderName.Contains(q, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string typeTag = (TypeFilterCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        if (typeTag != "all" && !row.FileTypeKey.Equals(typeTag, StringComparison.OrdinalIgnoreCase))
            return false;

        string statusTag = (StatusFilterCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        bool statusOk = statusTag switch
        {
            "online" => row.Model.Status == LinkStatus.Online,
            "unchecked" => row.Model.Status is LinkStatus.Unknown or LinkStatus.NeedsVerification,
            "debrid" => row.Model.Status is LinkStatus.Cooldown or LinkStatus.NeedsDebrid,
            "offline" => row.Model.Status == LinkStatus.Offline,
            "duplicate" => row.IsDuplicateInQueue,
            _ => true
        };
        if (!statusOk) return false;

        string hostTag = (HostFilterCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        if (hostTag != "all" && !row.Model.ProviderName.Equals(hostTag, StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    private void FitColumns()
    {
        if (EntryList.ActualWidth <= 0 || FileNameCol is null || PackageCol is null) return;
        double fixedWidth = CheckCol.Width + TypeCol.Width + SizeCol.Width + HostCol.Width + AvailabilityCol.Width;
        double available = Math.Max(360, Math.Floor(EntryList.ActualWidth - fixedWidth - 36));
        bool fileAuto = double.IsNaN(_autoFileWidth) || Math.Abs(FileNameCol.Width - _autoFileWidth) <= 1.0;
        bool pkgAuto = double.IsNaN(_autoPackageWidth) || Math.Abs(PackageCol.Width - _autoPackageWidth) <= 1.0;
        if (fileAuto && pkgAuto)
        {
            double fileTarget = Math.Max(220, Math.Floor(available * 0.62));
            double pkgTarget = Math.Max(140, available - fileTarget);
            FileNameCol.Width = _autoFileWidth = fileTarget;
            PackageCol.Width = _autoPackageWidth = pkgTarget;
        }
        else if (fileAuto)
        {
            FileNameCol.Width = _autoFileWidth = Math.Max(200, available - PackageCol.Width);
        }
        else if (pkgAuto)
        {
            PackageCol.Width = _autoPackageWidth = Math.Max(130, available - FileNameCol.Width);
        }
    }

    private void Filter_Changed(object sender, EventArgs e)
    {
        if (!IsInitialized || _view is null) return;
        _view.Refresh();
    }

    private void RefreshSummaries()
    {
        foreach (var grp in _rows.GroupBy(r => r.GroupHeader))
        {
            int total = grp.Count();
            int sel = grp.Count(r => r.Selected);
            long knownBytes = grp.Where(r => r.Selected && r.Model.SizeBytes is > 0).Sum(r => r.Model.SizeBytes!.Value);
            grp.Key.AllSelected = sel > 0 && sel == total;
            grp.Key.Summary = knownBytes > 0
                ? $"{sel}/{total} selected · {DownloadRow.FormatBytes(knownBytes)}"
                : $"{sel}/{total} selected";
        }

        int online = _rows.Count(r => r.Model.Status == LinkStatus.Online);
        int uncheckedCount = _rows.Count(r => r.Model.Status is LinkStatus.Unknown or LinkStatus.NeedsVerification);
        int debrid = _rows.Count(r => r.Model.Status is LinkStatus.Cooldown or LinkStatus.NeedsDebrid);
        int offline = _rows.Count(r => r.Model.Status == LinkStatus.Offline);
        int selectedCount = _rows.Count(r => r.Selected);
        long selectedBytes = _rows.Where(r => r.Selected && r.Model.SizeBytes is > 0).Sum(r => r.Model.SizeBytes!.Value);
        int dups = _rows.Count(r => r.IsDuplicateInQueue);

        StartSelectedButton.IsEnabled = selectedCount > 0;
        AddPausedButton.IsEnabled = selectedCount > 0;

        if (_rows.Count == 0)
        {
            StatusBanner.Text = "Ready";
        }
        else
        {
            var parts = new List<string> { $"{_rows.Count} {(_rows.Count == 1 ? "file" : "files")}" };
            if (online > 0) parts.Add($"{online} online");
            if (uncheckedCount > 0) parts.Add($"{uncheckedCount} unchecked");
            if (debrid > 0) parts.Add($"{debrid} wait/debrid");
            if (offline > 0) parts.Add($"{offline} offline");
            if (selectedBytes > 0) parts.Add(DownloadRow.FormatBytes(selectedBytes));
            parts.Add($"{selectedCount} selected");
            StatusBanner.Text = string.Join(" · ", parts);
        }

        QueueDupHint.Text = dups > 0 ? $"{dups} link(s) already in download queue." : "";

        var missingWarnings = LinkGrabberService.DetectMissingArchiveParts(_rows.Select(r => r.FileName));
        if (missingWarnings.Count > 0)
        {
            WarningBanner.Text = "⚠ " + string.Join(" · ", missingWarnings.Take(2));
            WarningBanner.Visibility = Visibility.Visible;
        }
        else
        {
            WarningBanner.Visibility = Visibility.Collapsed;
        }
        _view?.Refresh();
    }

    private void CleanNames_Click(object sender, RoutedEventArgs e)
    {
        if (_rows.Count == 0) return;
        foreach (var row in _rows)
        {
            row.Model.FileName = LinkGrabberService.CleanDisplayName(row.Model.FileName, keepExtension: !row.Model.IsMagnet);
            row.GroupHeader.PackageName = LinkGrabberService.CleanDisplayName(row.GroupHeader.PackageName, keepExtension: false);
            row.Model.PackageName = row.GroupHeader.PackageName;
            row.NotifyDisplayChanged();
        }
        RefreshSummaries();
    }

    private void GroupCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { Tag: LinkGrabberPackageHeader hdr } cb)
        {
            bool target = cb.IsChecked == true;
            foreach (var row in _rows.Where(r => ReferenceEquals(r.GroupHeader, hdr)))
                row.Selected = target;
            RefreshSummaries();
        }
    }

    private void RowSelection_Changed(object sender, RoutedEventArgs e) => RefreshSummaries();

    private void SelectOnline_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.Selected = r.Model.Status is not (LinkStatus.Offline or LinkStatus.Cooldown);
        RefreshSummaries();
    }

    private void ClearOffline_Click(object sender, RoutedEventArgs e)
    {
        for (int i = _rows.Count - 1; i >= 0; i--)
        {
            if (_rows[i].Model.Status == LinkStatus.Offline) _rows.RemoveAt(i);
        }
        RefreshHostFilterChoices();
        RefreshSummaries();
    }

    private static void OpenUrlExternal(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is ("http" or "https"))
        {
            try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); } catch { }
        }
    }

    private List<LinkGrabberRow> SelectedEntryRows() => EntryList.SelectedItems.OfType<LinkGrabberRow>().ToList();

    private void CtxCheckSelected_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in SelectedEntryRows()) r.Selected = true;
        RefreshSummaries();
    }

    private void CtxUncheckSelected_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in SelectedEntryRows()) r.Selected = false;
        RefreshSummaries();
    }

    private void CtxInvertChecks_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.Selected = !r.Selected;
        RefreshSummaries();
    }

    private void CtxSelectSameHost_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedEntryRows().FirstOrDefault() is not { } first) return;
        foreach (var r in _rows.Where(x => x.Model.ProviderName.Equals(first.Model.ProviderName, StringComparison.OrdinalIgnoreCase)))
            r.Selected = true;
        RefreshSummaries();
    }

    private async void CtxReprobeSelected_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedEntryRows();
        if (sel.Count == 0) return;
        var urls = string.Join(Environment.NewLine, sel.Select(s => s.Model.OriginalUrl).Distinct(StringComparer.OrdinalIgnoreCase));
        await RunAnalysisAsync(urls);
    }

    private void CtxOpenSelectedBrowser_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in SelectedEntryRows().Take(10))
            OpenUrlExternal(r.Model.OriginalUrl);
    }

    private void CtxCopyUrls_Click(object sender, RoutedEventArgs e)
    {
        var urls = SelectedEntryRows().Select(r => r.Model.OriginalUrl).ToList();
        if (urls.Count == 0) return;
        try { Clipboard.SetText(string.Join(Environment.NewLine, urls)); StatusBanner.Text = $"Copied {urls.Count} URL(s)."; } catch { }
    }

    private void CtxRenameFile_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedEntryRows().FirstOrDefault() is not { } first) return;
        var prompt = new TextPromptWindow("Rename file", "File name:", first.Model.FileName, s => string.IsNullOrWhiteSpace(s) ? "File name cannot be empty." : null) { Owner = this };
        if (prompt.ShowDialog() != true) return;
        first.Model.FileName = DownloadFileNames.Sanitize(prompt.Value.Trim());
        first.NotifyDisplayChanged();
        RefreshSummaries();
    }

    private void CtxRenamePackage_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedEntryRows().FirstOrDefault() is not { } first) return;
        var prompt = new TextPromptWindow("Rename package", "Package name:", first.GroupHeader.PackageName, s => string.IsNullOrWhiteSpace(s) ? "Package name cannot be empty." : null) { Owner = this };
        if (prompt.ShowDialog() != true) return;
        string clean = prompt.Value.Trim();
        first.GroupHeader.PackageName = clean;
        foreach (var r in _rows.Where(x => ReferenceEquals(x.GroupHeader, first.GroupHeader)))
        {
            r.Model.PackageName = clean;
            r.NotifyDisplayChanged();
        }
        RefreshSummaries();
    }

    private void CtxRemoveSelected_Click(object sender, RoutedEventArgs e) => RemoveSelectedRows();

    private void EntryList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete) { e.Handled = true; RemoveSelectedRows(); }
    }

    private void RemoveSelectedRows()
    {
        var sel = SelectedEntryRows();
        if (sel.Count == 0) return;
        foreach (var r in sel) _rows.Remove(r);
        RefreshHostFilterChoices();
        RefreshSummaries();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Choose destination folder", Multiselect = false };
        if (Directory.Exists(DestinationBox.Text)) picker.InitialDirectory = DestinationBox.Text;
        if (picker.ShowDialog(this) == true) DestinationBox.Text = picker.FolderName;
    }

    private void StartSelected_Click(object sender, RoutedEventArgs e) => _ = CommitSelectedAsync(startImmediately: true);
    private void AddPaused_Click(object sender, RoutedEventArgs e) => _ = CommitSelectedAsync(startImmediately: false);
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private async Task CommitSelectedAsync(bool startImmediately)
    {
        var selected = _rows.Where(r => r.Selected).ToList();
        if (selected.Count == 0) return;

        string targetDir = DestinationBox.Text.Trim();
        if (!Path.IsPathFullyQualified(targetDir))
        {
            MessageBox.Show(this, "Choose a complete save folder path.", "LinkGrabber", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        targetDir = Path.GetFullPath(targetDir);
        Directory.CreateDirectory(targetDir);

        bool autoExtractChoice = AutoExtractCheck.IsChecked == true;
        if (autoExtractChoice != _settings.AutoExtractZip)
        {
            _settings.AutoExtractZip = autoExtractChoice;
            _settings.Save(App.StateDirectory);
        }

        string enteredPw = ArchivePasswordBox.Password;
        if (!string.IsNullOrEmpty(enteredPw) && SavePasswordCheck.IsChecked == true)
        {
            var merged = _settings.GetArchivePasswords().Append(enteredPw).Distinct(StringComparer.Ordinal).ToList();
            _settings.SetArchivePasswords(merged);
            _settings.Save(App.StateDirectory);
        }
        else if (!string.IsNullOrEmpty(enteredPw))
        {
            var existing = _settings.GetArchivePasswords().ToList();
            if (!existing.Contains(enteredPw, StringComparer.Ordinal))
            {
                existing.Insert(0, enteredPw);
                _settings.SetArchivePasswords(existing);
            }
        }

        bool usePkgSubfolder = SubfolderByPackageCheck.IsChecked == true;

        StartSelectedButton.IsEnabled = AddPausedButton.IsEnabled = false;
        int added = 0;
        var errors = new List<string>();
        foreach (var row in selected)
        {
            try
            {
                if (row.Model.IsMagnet)
                {
                    if (_torrents is not null && _torrents.IsAvailable)
                    {
                        var (ok, msg) = await _torrents.ImportMagnetAsync(row.Model.OriginalUrl, TimeSpan.FromSeconds(45));
                        if (ok) added++;
                        else errors.Add($"{row.FileName}: {msg}");
                    }
                    else
                    {
                        errors.Add($"{row.FileName}: Torrent engine unavailable.");
                    }
                    continue;
                }

                string destForPkg = targetDir;
                if (usePkgSubfolder && !string.IsNullOrWhiteSpace(row.PackageName))
                {
                    string safeFolder = DownloadFileNames.Sanitize(row.PackageName);
                    string candidateSub = Path.GetFullPath(Path.Combine(targetDir, safeFolder));
                    if (candidateSub.StartsWith(targetDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        destForPkg = candidateSub;
                }

                string? pkgPw = !string.IsNullOrEmpty(enteredPw) ? enteredPw : null;
                if (_packageMeta.TryGetValue(row.PackageName, out var meta))
                {
                    if (!string.IsNullOrWhiteSpace(meta.Folder) && Path.IsPathFullyQualified(meta.Folder))
                        destForPkg = meta.Folder;
                    pkgPw ??= meta.Password;
                }

                string url = !string.IsNullOrWhiteSpace(row.Model.ResolvedUrl) ? row.Model.ResolvedUrl : row.Model.OriginalUrl;

                string? selectedQueueId = !startImmediately && QueueCombo.SelectedItem is ComboBoxItem qc && qc.Tag is string qTag && !string.IsNullOrWhiteSpace(qTag)
                    ? qTag
                    : null;

                Directory.CreateDirectory(destForPkg);
                var req = new DownloadRequest(
                    Url: url,
                    FileName: row.FileName,
                    Referer: row.Model.OriginalUrl,
                    Cookie: row.Model.ExtraHeaders is not null && row.Model.ExtraHeaders.TryGetValue("Cookie", out var ck) ? ck : null,
                    TargetDirectory: destForPkg,
                    PackageId: row.GroupHeader.PackageId,
                    PackageName: row.PackageName,
                    MirrorUrls: row.Model.MirrorUrls.Count > 0 ? [.. row.Model.MirrorUrls] : null,
                    ArchivePassword: pkgPw,
                    OriginalHostUrl: row.Model.OriginalUrl,
                    QueueId: selectedQueueId);

                if (startImmediately) await _manager.AddAsync(req);
                else if (selectedQueueId is not null) await _manager.AddAsync(req);
                else await _manager.AddPausedAsync(req);
                added++;
            }
            catch (Exception ex)
            {
                errors.Add($"{row.FileName}: {ex.Message}");
            }
        }

        AddedCount = added;
        if (errors.Count > 0)
        {
            MessageBox.Show(this, $"Added {added} item(s). {errors.Count} failed:\n" + string.Join("\n", errors.Take(6)), "LinkGrabber", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        try { DialogResult = added > 0; } catch (InvalidOperationException) { }
        Close();
    }
}
