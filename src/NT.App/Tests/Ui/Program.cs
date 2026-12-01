using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NT.App;
using NT.Core;

// App's constructor queues OnStartup on the dispatcher; the real one takes the machine-wide singleton mutex and either
// shuts down (a live NeoDM owns it) or starts the production manager/pipe against the user's real state. Tests must do neither.
internal sealed class TestApp : NT.App.App
{
    public TestApp()
    {
        // App.InitializeComponent only loads for the exact generated type, so mirror App.xaml's dictionaries explicitly.
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/NT;component/Themes/Light.xaml") });
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/NT;component/Themes/Controls.xaml") });
    }
    protected override void OnStartup(StartupEventArgs e) { }
}

internal static class UiTests
{
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL: " + name);
        Console.WriteLine("PASS: " + name);
    }
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start(); Dispatcher.PushFrame(frame);
    }
    private static IEnumerable<DependencyObject> Children(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i); yield return child;
            foreach (var item in Children(child)) yield return item;
        }
    }
    [STAThread]
    public static int Main()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "hermes", "cache", "scratch", "NDM-UiTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        _ = System.IO.Packaging.PackUriHelper.UriSchemePack; var app = new TestApp();
        using var manager = new DownloadManager(Path.Combine(root, "files"), Path.Combine(root, "state"));
        var settings = new AppSettings { DownloadDirectory = Path.Combine(root, "files") };
        var window = new MainWindow(manager, settings, () => { }, enableTray: false) { ShowInTaskbar = false };
        try
        {
            window.Show(); Pump();
            Check(((SolidColorBrush)window.Background).Color == (Color)ColorConverter.ConvertFromString("#F3F4F6"), "Light window token applied to derived WPF window");
            Check(window.Rows.Count == 0 && ((StackPanel)window.FindName("EmptyState")).Visibility == Visibility.Visible, "Genuine empty queue shown");
            Check(((Button)window.FindName("EmptyAddUrlButton")) != null && ((Button)window.FindName("EmptyPasteButton")) != null, "Empty state action buttons exist");
            Check(((Border)window.FindName("WindowDropOverlay")) != null && ((Border)window.FindName("WindowDropOverlay")).Visibility == Visibility.Collapsed, "Window drop overlay is present and initially collapsed");
            Check(CategoryHelper.GetCategory("movie.mp4") == CategoryHelper.Category.Video, "Video category maps correctly");
            Check(CategoryHelper.GetCategory("song.mp3") == CategoryHelper.Category.Music, "Music category maps correctly");
            Check(CategoryHelper.GetCategory("archive.zip") == CategoryHelper.Category.Compressed, "Compressed category maps correctly");
            Check(CategoryHelper.GetCategory("setup.exe") == CategoryHelper.Category.Programs, "Programs category maps correctly");
            Check(CategoryHelper.GetCategory("doc.pdf") == CategoryHelper.Category.Documents, "Documents category maps correctly");
            Check(CategoryHelper.GetCategory("data.xyz") == CategoryHelper.Category.General, "General category maps correctly");
            var diskLabel = (TextBlock)window.FindName("DiskSpaceLabel");
            Check(diskLabel != null && !string.IsNullOrEmpty(diskLabel.Text) && diskLabel.Text.StartsWith("Free on "), "Main window status bar shows free disk space: " + diskLabel?.Text);
            app.ApplyTheme("Dark"); Pump();
            Check(((SolidColorBrush)window.Background).Color == (Color)ColorConverter.ConvertFromString("#171B1E"), "Dark token updates live");
            Check(((SolidColorBrush)((TextBox)window.FindName("Search")).Foreground).Color == (Color)ColorConverter.ConvertFromString("#F3F5F6"), "Dark input foreground updates live");
            var dialog = new AddDownloadWindow("invalid") { Owner = window };
            dialog.Show(); Pump();
            Check(((SolidColorBrush)dialog.Background).Color == ((SolidColorBrush)window.Background).Color, "Modal inherits dark palette");
            var accept = Children(dialog).OfType<Button>().Single(button => Equals(button.Content, "Add download"));
            accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!string.IsNullOrWhiteSpace(((TextBlock)dialog.FindName("ValidationError")).Text), "Invalid add URL shows inline error");
            Check(dialog.Request is null, "Invalid add never reaches engine");
            var acceptText = Children(accept).OfType<TextBlock>().First();
            Check(((SolidColorBrush)acceptText.Foreground).Color == ((SolidColorBrush)app.FindResource("OnAccentBrush")).Color, "Primary button label without an access key uses the on-accent colour, not body ink");
            var urlBox = (TextBox)dialog.FindName("UrlInput");
            Check(urlBox.ActualHeight >= 34 && urlBox.ActualHeight <= 40, $"Text inputs are one comfortable line tall, padding is not applied twice ({urlBox.ActualHeight:0})");
            var more = (Expander)dialog.FindName("MoreOptions");
            Check(!more.IsExpanded && !((TextBox)dialog.FindName("ScheduleInput")).IsVisible, "Add download opens with only the link and file name; schedule, limit and checksum sit under More options");
            more.IsExpanded = true; dialog.UpdateLayout();
            Check(((TextBox)dialog.FindName("ScheduleInput")).IsVisible && ((TextBox)dialog.FindName("SpeedInput")).IsVisible, "More options reveals the optional fields");
            dialog.Close();
            var job = manager.AddAsync(new DownloadRequest("http://127.0.0.1:1/ui-real-job.bin")).GetAwaiter().GetResult();
            manager.Pause(job.Id); Pump();
            Check(window.Rows.Count == 1 && window.Rows[0].Status == "Paused", "Timer polls real detached job snapshot");
            string Badge(string tag) => ((TextBlock)((DockPanel)((ListBox)window.FindName("Navigation")).Items.OfType<ListBoxItem>().Single(i => Equals(i.Tag, tag)).Content).Children[0]).Text;
            Check(Badge("All") == "1" && Badge("Paused") == "1" && Badge("Completed") == "" && Badge("Failed") == "", "Status filters show how many downloads they hold; empty filters show no number");
            var second = manager.AddAsync(new DownloadRequest("http://127.0.0.1:1/ui-second-job.bin")).GetAwaiter().GetResult();
            manager.Pause(second.Id); Pump();
            var queue = (ListView)window.FindName("DownloadList");
            queue.SelectAll(); Pump();
            Check(queue.SelectedItems.Count == 2 && ((Button)window.FindName("ResumeButton")).IsEnabled && !((Button)window.FindName("StopButton")).IsEnabled && ((TextBlock)window.FindName("DetailName")).Text == "2 downloads selected", "With several rows selected, Resume is offered for all of them and the strip says how many are selected");
            ((Button)window.FindName("ResumeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
            Check(manager.Jobs.All(j => j.Status != "Paused") && ((TextBlock)window.FindName("Notice")).Text == "2 downloads resumed.", "Resume acts on every selected download, not only the first");
            manager.Remove(second.Id); manager.Pause(job.Id); queue.SelectedItems.Clear(); Pump();
            var list = (ListBox)window.FindName("DownloadList");
            list.SelectedIndex = 0; Pump();
            Check(Equals(((Button)window.FindName("PauseButton")).Content, "Resume") && ((Button)window.FindName("PauseButton")).IsEnabled, "Paused selection exposes Resume");
            Check(!((Button)window.FindName("OpenButton")).IsEnabled, "Incomplete download cannot open");
            ((TextBox)window.FindName("Search")).Text = "does-not-match"; Pump();
            Check(list.Items.Count == 0, "Search filters queue");
            ((TextBox)window.FindName("Search")).Clear();
            ((ListBox)window.FindName("Navigation")).SelectedIndex = 3; Pump();
            Check(list.Items.Count == 0, "Completed filter excludes paused job");
            ((ListBox)window.FindName("Navigation")).SelectedIndex = 2; Pump();
            Check(list.Items.Count == 1, "Paused filter shows paused job");
            var progressWin = new DownloadProgressWindow(manager, job.Id) { Owner = window, ShowInTaskbar = false };
            progressWin.Show(); Pump();
            var refreshBtn = (Button)progressWin.FindName("RefreshUrlButton");
            var openBrowserBtn = (Button)progressWin.FindName("OpenBrowserButton");
            Check(refreshBtn != null && refreshBtn.Visibility == Visibility.Visible, "Download progress window exposes Refresh address for paused job");
            Check(openBrowserBtn != null && openBrowserBtn.Visibility == Visibility.Visible, "Download progress window exposes Open in browser recovery button");
            progressWin.Close();
            var preferences = new SettingsWindow(settings) { Owner = window };
            preferences.Show(); Pump();
            Check(((SolidColorBrush)preferences.Background).Color == ((SolidColorBrush)window.Background).Color, "Settings inherits dark palette");
            Check(((TextBox)preferences.FindName("Destination")).Text == settings.DownloadDirectory, "Settings binds destination");
            Check(preferences.FindName("EnableCategoryFolders") != null, "Settings window has category folders checkbox");
            Check(preferences.FindName("CategoryGrid") != null, "Settings window has category grid");
            Check(preferences.FindName("ProgramsFolder") != null, "Settings window has Programs folder field");
            Check(preferences.FindName("CompressedFolder") != null, "Settings window has Compressed folder field");
            Check(preferences.FindName("MusicFolder") != null, "Settings window has Music folder field");
            Check(preferences.FindName("VideoFolder") != null, "Settings window has Video folder field");
            Check(preferences.FindName("DocumentsFolder") != null, "Settings window has Documents folder field");
            preferences.Close();
            app.ApplyTheme("Light"); Pump();
            Check(((SolidColorBrush)window.Background).Color == (Color)ColorConverter.ConvertFromString("#F3F4F6"), "Light theme can be restored");
            TorrentAddTests(Pump);
            TorrentDetailsTests(Pump);
            Phase2Tests(Pump);
            SidebarTests();
            ProUiTests(Pump);
            Console.WriteLine("ALL WPF UI TESTS PASSED");
            return 0;
        }
        finally { window.Close(); Console.WriteLine("Isolated UI test state: " + root); }
    }

    private static void Toggle(CheckBox box)
    {
        // Same code path as a real click: the automation toggle provider calls ToggleButton.OnToggle.
        var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(box);
        ((System.Windows.Automation.Provider.IToggleProvider)peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Toggle)!).Toggle();
    }
    private static CheckBox Box(Window w, string name) =>
        Children(w).OfType<CheckBox>().First(c => c.DataContext is TorrentFileNode n && n.Name == name);

    private static void TorrentAddTests(Action pump)
    {
        var meta = new NT.Torrent.TorrentMetadata("id", "Pack", 600, new[]
        {
            new NT.Torrent.TorrentMetadataFile("Pack/a/x.bin", 100), new NT.Torrent.TorrentMetadataFile("Pack/a/y.bin", 200), new NT.Torrent.TorrentMetadataFile("Pack/z.bin", 300),
        });
        var win = new TorrentAddWindow(new AppSettings { DownloadDirectory = Path.GetTempPath() }, "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567",
            null, (_, _, _) => Task.FromResult(meta)) { ShowInTaskbar = false };
        try
        {
            win.Show(); pump();
            var tree = (TreeView)win.FindName("FileTree"); var summary = (TextBlock)win.FindName("SelectionText"); var start = (Button)win.FindName("StartButton");
            var roots = (IReadOnlyList<TorrentFileNode>)tree.ItemsSource;
            var pack = roots[0]; var a = pack.Children.First(c => c.Name == "a"); var x = a.Children[0]; var y = a.Children[1]; var z = pack.Children.First(c => c.Name == "z.bin");
            Check(summary.Text.StartsWith("3 of 3 files") && start.IsEnabled, "Torrent add: all files start checked");
            Toggle(Box(win, "x.bin")); pump();
            Check(x.IsChecked == false && Box(win, "x.bin").IsChecked == false, "Torrent add: clicking a checked file unchecks it (single click)");
            Check(a.IsChecked == null && pack.IsChecked == null, "Torrent add: parent folders become mixed");
            Check(summary.Text.StartsWith("2 of 3 files") && summary.Text.Contains("500 B"), "Torrent add: summary updates after single toggle: " + summary.Text);
            Toggle(Box(win, "x.bin")); pump();
            Check(x.IsChecked == true && a.IsChecked == true && pack.IsChecked == true && summary.Text.StartsWith("3 of 3"), "Torrent add: clicking an unchecked file checks it again");
            Toggle(Box(win, "a")); pump();
            Check(a.IsChecked == false && x.IsChecked == false && y.IsChecked == false && z.IsChecked == true && pack.IsChecked == null && summary.Text.StartsWith("1 of 3"), "Torrent add: unchecking a folder unchecks its children");
            Toggle(Box(win, "a")); pump();
            Check(a.IsChecked == true && x.IsChecked == true && y.IsChecked == true && summary.Text.StartsWith("3 of 3"), "Torrent add: checking a folder checks its children");
            Toggle(Box(win, "x.bin")); Toggle(Box(win, "a")); pump();
            Check(a.IsChecked == true && x.IsChecked == true && y.IsChecked == true, "Torrent add: clicking a mixed folder selects everything in it");
            Toggle(Box(win, "Pack")); pump();
            Check(pack.IsChecked == false && TorrentFileTree.SelectedIndexes(roots).Count == 0 && summary.Text.StartsWith("0 of 3 files") && summary.Text.Contains("0 B"), "Torrent add: root folder unchecks everything: " + summary.Text);
            Toggle(Box(win, "z.bin")); pump();
            Check(TorrentFileTree.SelectedIndexes(roots).SequenceEqual(new[] { 2 }) && pack.IsChecked == null && summary.Text.StartsWith("1 of 3"), "Torrent add: single file can be ticked from none");
            var selectNone = Children(win).OfType<Button>().First(b => Equals(b.Content, "Select _none")); var selectAll = Children(win).OfType<Button>().First(b => Equals(b.Content, "Select _all"));
            selectAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); pump();
            Check(summary.Text.StartsWith("3 of 3") && Box(win, "x.bin").IsChecked == true, "Torrent add: Select all");
            selectNone.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); pump();
            Check(summary.Text.StartsWith("0 of 3") && Box(win, "z.bin").IsChecked == false, "Torrent add: Select none");
            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); pump();
            Check(win.Selection is null && ((TextBlock)win.FindName("ErrorText")).Text.Contains("at least one"), "Torrent add: Start with nothing selected is refused");
        }
        finally { win.Close(); }
    }

    private static void ProUiTests(Action pump)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ndm-proui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            using var lgManager = new DownloadManager(Path.Combine(temp, "lg-files"), Path.Combine(temp, "lg-state"));
            var lgSettings = new AppSettings { DownloadDirectory = Path.Combine(temp, "lg-files") };
            var lgWin = new LinkGrabberWindow(lgManager, null, lgSettings)
            {
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                Left = -10000,
                Top = -10000
            };
            try
            {
                lgWin.Show();
                pump();
                var probeTask = lgWin.RunAnalysisAsync(
                    "https://gofile.io/d/demo123\nhttps://example.org/pack.part1.rar\nhttps://example.org/dead.bin",
                    (url, _) =>
                    {
                        if (url.Contains("gofile", StringComparison.OrdinalIgnoreCase))
                            return Task.FromResult(new HostProbeResult(url, LinkStatus.Online, url, "pack.part2.rar", 1024, "GoFile"));
                        if (url.Contains("dead", StringComparison.OrdinalIgnoreCase))
                            return Task.FromResult(new HostProbeResult(url, LinkStatus.Offline, Error: "File removed"));
                        return Task.FromResult(new HostProbeResult(url, LinkStatus.Online, url, "pack.part1.rar", 2048, "Direct"));
                    });
                while (!probeTask.IsCompleted) pump();
                probeTask.GetAwaiter().GetResult();
                pump();
                Check(lgWin.Rows.Count == 3, "LinkGrabberWindow lists all 3 probed entries");
                Check(lgWin.Rows.Count(r => r.Model.Status == LinkStatus.Online) == 2 && lgWin.Rows.Count(r => r.Model.Status == LinkStatus.Offline) == 1, "LinkGrabberWindow shows Online and Offline statuses");
                ((Button)lgWin.FindName("ClearOfflineButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                pump();
                Check(lgWin.Rows.Count == 2 && lgWin.Rows.All(r => r.Selected && r.Model.Status == LinkStatus.Online), "LinkGrabberWindow Clear Offline keeps selected online entries");
                Check(lgWin.FindName("FilterBox") is TextBox && lgWin.FindName("TypeFilterCombo") is ComboBox && lgWin.FindName("StatusFilterCombo") is ComboBox && lgWin.FindName("HostFilterCombo") is ComboBox && lgWin.FindName("DeepScanButton") is Button && lgWin.FindName("SubfolderByPackageCheck") is CheckBox, "LinkGrabberWindow exposes JD2-style quick filters, Deep Scan, and package subfolder options");
                var filterBox = (TextBox)lgWin.FindName("FilterBox");
                filterBox.Text = "part2"; pump();
                Check(((ListView)lgWin.FindName("EntryList")).Items.Count == 1, "LinkGrabberWindow quick filter narrows visible items cleanly");
                filterBox.Text = ""; pump();
                ((Button)lgWin.FindName("AddPausedButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (lgWin.IsVisible && DateTime.UtcNow < deadline) pump();
                Check(lgWin.AddedCount == 2 && lgManager.Jobs.Count == 2, "LinkGrabberWindow queued 2 paused downloads into DownloadManager");
            }
            finally { if (lgWin.IsVisible) lgWin.Close(); }

            using var lgManager27 = new DownloadManager(Path.Combine(temp, "lg27-files"), Path.Combine(temp, "lg27-state"));
            var lgWin27 = new LinkGrabberWindow(lgManager27, null, lgSettings)
            {
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                Width = 1600,
                Left = -10000,
                Top = -10000
            };
            try
            {
                lgWin27.Show();
                pump();
                var urls27 = string.Join("\n", Enumerable.Range(1, 27).Select(i => $"https://fuckingfast.co/id{i:D4}#Clive_Barkers_Hellraiser_Revival_--_fitgirl-repacks.site_--_.part{i:D2}.rar"));
                var probe27 = lgWin27.RunAnalysisAsync(urls27, (url, _) =>
                {
                    int idx = url.IndexOf('#');
                    string fname = idx > 0 ? url[(idx + 1)..] : "file.rar";
                    var st = url.Contains("id0001") ? LinkStatus.NeedsVerification : LinkStatus.Unknown;
                    return Task.FromResult(new HostProbeResult(url, st, FileName: fname, ProviderName: "fuckingfast.co", Error: "Availability unchecked behind host protection."));
                });
                while (!probe27.IsCompleted) pump();
                probe27.GetAwaiter().GetResult();
                pump();
                Check(lgWin27.Rows.Count == 27 && lgWin27.Rows.All(r => r.Selected && r.StatusText == "Unchecked" && r.StatusGlyph == "?"), "LinkGrabber treats 27 hoster links as checked JD2-style Unchecked without Verify in Browser");
                Check(lgWin27.FindName("OpenBrowserButton") is null, "Legacy Open Verification in Browser button removed");
                var statusBanner = (TextBlock)lgWin27.FindName("StatusBanner");
                Check(statusBanner.Text.Contains("27 unchecked") && !statusBanner.Text.Contains("verify/debrid"), "StatusBanner shows clean unchecked count without verify/debrid text");
                var pkgCol = (GridViewColumn)lgWin27.FindName("PackageCol");
                var fileCol = (GridViewColumn)lgWin27.FindName("FileNameCol");
                Check(pkgCol.Width >= 250 && fileCol.Width >= 450, $"LinkGrabber columns expand cleanly on wide window (file={fileCol.Width}, pkg={pkgCol.Width})");
                ((Button)lgWin27.FindName("AddPausedButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var deadline27 = DateTime.UtcNow.AddSeconds(10);
                while (lgWin27.IsVisible && DateTime.UtcNow < deadline27) pump();
                Check(lgWin27.AddedCount == 27 && lgManager27.Jobs.Count == 27, "LinkGrabberWindow queued all 27 Unchecked hoster links cleanly with zero blocking errors");
            }
            finally { if (lgWin27.IsVisible) lgWin27.Close(); }

            var srcFile = Path.Combine(temp, "sample-seed.bin");
            File.WriteAllBytes(srcFile, new byte[4096]);
            var outTorrent = Path.Combine(temp, "sample-seed.torrent");
            var createWin = new TorrentCreateWindow((_, _, _) => Task.CompletedTask)
            {
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                Left = -10000,
                Top = -10000
            };
            try
            {
                createWin.Show();
                pump();
                ((Button)createWin.FindName("CreateButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                pump();
                Check(!string.IsNullOrEmpty(((TextBlock)createWin.FindName("ErrorText")).Text), "TorrentCreateWindow validates missing source path");
                ((TextBox)createWin.FindName("SourceBox")).Text = srcFile;
                ((TextBox)createWin.FindName("OutputBox")).Text = outTorrent;
                ((TextBox)createWin.FindName("TrackersBox")).Text = "https://tracker.example.org/announce";
                ((Button)createWin.FindName("CreateButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var cDeadline = DateTime.UtcNow.AddSeconds(10);
                while (createWin.IsVisible && DateTime.UtcNow < cDeadline) pump();
                Check(createWin.CreatedTorrentPath == outTorrent, "TorrentCreateWindow completed creation callback");
            }
            finally { if (createWin.IsVisible) createWin.Close(); }

            var rssSvc = new NT.Torrent.TorrentRssService(Path.Combine(temp, "rss-ui.json"));
            var rssWin = new TorrentRssWindow(rssSvc)
            {
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                Left = -10000,
                Top = -10000
            };
            try
            {
                rssWin.Show();
                pump();
                ((TextBox)rssWin.FindName("FeedNameBox")).Text = "Bad";
                ((TextBox)rssWin.FindName("FeedUrlBox")).Text = "ftp://invalid.example.org/rss.xml";
                ((Button)rssWin.FindName("AddFeedButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                pump();
                Check(((ListView)rssWin.FindName("FeedList")).Items.Count == 0 && !string.IsNullOrWhiteSpace(((TextBlock)rssWin.FindName("StatusText")).Text), "TorrentRssWindow rejects non-HTTP(S) feed URLs");
                ((TextBox)rssWin.FindName("FeedNameBox")).Text = "Distro Releases";
                ((TextBox)rssWin.FindName("FeedUrlBox")).Text = "https://releases.example.org/rss.xml";
                ((Button)rssWin.FindName("AddFeedButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                pump();
                Check(((ListView)rssWin.FindName("FeedList")).Items.Count == 1, "TorrentRssWindow adds valid RSS feed");
                ((TextBox)rssWin.FindName("RuleNameBox")).Text = "Ubuntu";
                ((TextBox)rssWin.FindName("IncludeRegexBox")).Text = @"Ubuntu.*24\.04";
                ((Button)rssWin.FindName("AddRuleButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                pump();
                Check(((ListView)rssWin.FindName("RuleList")).Items.Count == 1, "TorrentRssWindow saves NonBacktracking RSS rule");
            }
            finally { if (rssWin.IsVisible) rssWin.Close(); }

            // ErrorHandler privacy sanitization, guard, rotating log, screenshot capture, and FeedbackService + FeedbackWindow
            string profilePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string dirty = $"Error at {profilePath}\\secret.txt loading https://bob:hunter2@host.example/dl?token=secret123&part=1";
            string sanitized = ErrorHandler.SanitizeText(dirty);
            Check(!sanitized.Contains("hunter2") && !sanitized.Contains("secret123") && sanitized.Contains("<USER>") && sanitized.Contains("***:***@"), "ErrorHandler.SanitizeText strips user profile path, credentials, and secret tokens");

            string testLog = Path.Combine(temp, "nt-errors.log");
            ErrorHandler.ClearRecentForTesting();
            ErrorHandler.RecordToPath(testLog, "UiTest", new InvalidOperationException("simulated failure with ?key=abc999"));
            Check(File.Exists(testLog) && File.ReadAllText(testLog).Contains("InvalidOperationException") && !File.ReadAllText(testLog).Contains("abc999"), "ErrorHandler.RecordToPath writes sanitized exception log");

            string? guardedNotice = null;
            ErrorHandler.GuardAsync("TestGuard", () => Task.FromException(new TimeoutException("test timeout")), msg => guardedNotice = msg).GetAwaiter().GetResult();
            Check(guardedNotice is not null && guardedNotice.Contains("timed out", StringComparison.OrdinalIgnoreCase), "ErrorHandler.GuardAsync catches async failures and supplies friendly notice");

            var waUri = FeedbackService.BuildWhatsAppFallbackUri("Bug / Error", "LinkGrabber issue", "Stack line 1");
            Check(waUri.AbsoluteUri.StartsWith("https://wa.me/201020516561?text=", StringComparison.OrdinalIgnoreCase), "FeedbackService targets WhatsApp 201020516561");

            var png1x1 = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            var okResp = FeedbackService.SubmitDirectAsync("Bug / Error", "Crash report", "Diag info", png1x1,
                handler: new FeedbackStubHandler(System.Net.HttpStatusCode.OK, "{\"ok\":true,\"delivered\":true}")).GetAwaiter().GetResult();
            Check(okResp.DeliveredDirectly, "FeedbackService succeeds on Worker 200 ok JSON");

            var fb503 = FeedbackService.SubmitDirectAsync("Bug / Error", "Crash report", "Diag info", png1x1,
                handler: new FeedbackStubHandler(System.Net.HttpStatusCode.ServiceUnavailable, "{\"ok\":false,\"configured\":false,\"error\":\"feedback_not_configured\"}")).GetAwaiter().GetResult();
            Check(!fb503.DeliveredDirectly && fb503.FallbackRecommended && fb503.ErrorCode == "feedback_not_configured", "FeedbackService falls back gracefully on 503 unconfigured Worker");

            var fbWin = new FeedbackWindow(new AppSettings { DownloadDirectory = temp }, new InvalidOperationException("sample ui error"), png1x1)
            {
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                Left = -10000,
                Top = -10000
            };
            try
            {
                fbWin.Show();
                pump();
                byte[]? shot = ErrorHandler.CaptureWindowPng(fbWin);
                Check(shot is { Length: > 200 } && shot[0] == 0x89 && shot[1] == 0x50, "ErrorHandler.CaptureWindowPng captures valid PNG bytes");
                Check(fbWin.FindName("ScreenshotPreview") is Image img && img.Visibility == Visibility.Visible && fbWin.FindName("SendButton") is Button && fbWin.FindName("OpenWhatsAppButton") is Button, "FeedbackWindow displays screenshot preview and WhatsApp send actions");
            }
            finally { if (fbWin.IsVisible) fbWin.Close(); }
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    private static void TorrentDetailsTests(Action pump)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ndm-details-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var controller = new TorrentController(temp, new AppSettings { DownloadDirectory = temp });
            var win = new TorrentDetailsWindow(controller, "non-existent") { ShowInTaskbar = false };
            win.Show(); pump();
            var list = (ListView)win.FindName("FileList");
            Check(list != null, "Torrent details window has FileList");
            var menu = list!.ContextMenu;
            Check(menu != null, "Torrent details FileList has context menu");
            Check(menu!.Items.OfType<MenuItem>().Any(m => m.Header?.ToString()?.Contains("High") == true), "Torrent details context menu has High priority");
            Check(menu.Items.OfType<MenuItem>().Any(m => m.Header?.ToString()?.Contains("Skip") == true), "Torrent details context menu has Skip priority");
            var openItem = menu.Items.OfType<MenuItem>().First(m => m.Header?.ToString()?.Contains("Open file") == true);
            Check(openItem != null, "Torrent details context menu has Open file");
            openItem!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); pump();
            Check(((TextBlock)win.FindName("ErrorText")).Text.Length == 0, "Open file with nothing selected is a safe no-op");
            var tabs = (TabControl)win.FindName("DetailsTabs");
            Check(tabs != null, "Torrent details window has DetailsTabs");
            var trackersList = (ListView)win.FindName("TrackerList");
            Check(trackersList != null, "Torrent details window has TrackerList");
            var peersList = (ListView)win.FindName("PeerList");
            Check(peersList != null, "Torrent details window has PeerList");
            var addTrackerBtn = (Button)win.FindName("AddTrackerButton");
            Check(addTrackerBtn != null, "Torrent details window has AddTrackerButton");
            var copyMagBtn = (Button)win.FindName("CopyMagnetButton");
            Check(copyMagBtn != null, "Torrent details window has CopyMagnetButton");
            var hashTxt = (TextBlock)win.FindName("HashText");
            Check(hashTxt != null, "Torrent details window has HashText");
            Check(win.FindName("MetaSummaryText") is TextBlock, "Torrent details window has MetaSummaryText");
            Check(win.FindName("RecheckButton") is Button, "Torrent details window has RecheckButton");
            Check(win.FindName("MoveStorageButton") is Button, "Torrent details window has MoveStorageButton");
            Check(win.FindName("RemoveTrackerButton") is Button, "Torrent details window has RemoveTrackerButton");
            var pieceMap = win.FindName("PieceMap") as PieceMapControl;
            Check(pieceMap != null, "Torrent details window has PieceMapControl");
            if (pieceMap is not null)
            {
                pieceMap.CompletionBuckets = new[] { 0, 50, 100 };
                pieceMap.AvailabilityBuckets = new[] { 3, 2, 1 };
                win.UpdateLayout();
                Check(pieceMap.ActualHeight >= 20, "PieceMapControl renders with positive height");
            }
            win.Close();
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    private static void SidebarTests()
    {
        DownloadRow R(string status, bool torrent) { var r = (DownloadRow)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(DownloadRow));
            typeof(DownloadRow).GetProperty("Status")!.SetValue(r, status); typeof(DownloadRow).GetProperty("IsTorrent")!.SetValue(r, torrent); return r; }
        Check(MainWindow.FilterMatches("All", R("Paused", false)) && !MainWindow.FilterMatches("All", R("Seeding", true)), "Sidebar: All downloads excludes torrents");
        Check(MainWindow.FilterMatches("Downloading", R("Connecting", false)) && !MainWindow.FilterMatches("Downloading", R("Downloading", true)), "Sidebar: Downloading excludes torrents");
        Check(MainWindow.FilterMatches("T:All", R("Paused", true)) && MainWindow.FilterMatches("T:All", R("Failed", true)) && !MainWindow.FilterMatches("T:All", R("Paused", false)), "Sidebar: All torrents shows only torrents of any status");
        Check(MainWindow.FilterMatches("T:Downloading", R("Downloading", true)) && MainWindow.FilterMatches("T:Seeding", R("Seeding", true)) && MainWindow.FilterMatches("T:Completed", R("Completed", true)) && !MainWindow.FilterMatches("T:Seeding", R("Downloading", true)), "Sidebar: torrent sub-filters");
        var settings = new AppSettings();
        Check(settings.EnableCategoryFolders && settings.SettingsSchema == AppSettings.CurrentSchema, "Category folders default on for new settings");
        string dir = Path.Combine(Path.GetTempPath(), "ndm-schema-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{\"EnableCategoryFolders\": false}");
            var old = AppSettings.Load(dir);
            Check(old.EnableCategoryFolders && old.SettingsSchema == AppSettings.CurrentSchema, "Old settings.json with persisted false migrates to true once");
            old.EnableCategoryFolders = false; old.Save(dir);
            Check(!AppSettings.Load(dir).EnableCategoryFolders, "Explicit opt-out after migration is respected");
        }
        finally { Directory.Delete(dir, true); }

        // Schema 5: ExtensionGuideShown starts false for new installs; resets to false on upgrade from schema < 5
        Check(!new AppSettings().ExtensionGuideShown, "ExtensionGuideShown defaults to false for a fresh settings object");
        string schemaDir = Path.Combine(Path.GetTempPath(), "ndm-schema5-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(schemaDir);
        try
        {
            // Simulate an existing user on schema 4 (no ExtensionGuideShown field)
            File.WriteAllText(Path.Combine(schemaDir, "settings.json"), "{\"SettingsSchema\": 4}");
            var schema4 = AppSettings.Load(schemaDir);
            Check(!schema4.ExtensionGuideShown && schema4.SettingsSchema == AppSettings.CurrentSchema, "Schema 4 -> 5 migration resets ExtensionGuideShown to false");
            // After explicitly setting it, it must round-trip
            schema4.ExtensionGuideShown = true; schema4.Save(schemaDir);
            Check(AppSettings.Load(schemaDir).ExtensionGuideShown, "ExtensionGuideShown=true round-trips through save/load");
        }
        finally { Directory.Delete(schemaDir, true); }
    }

    private static void Phase2Tests(Action pump)
    {
        var widget = new MiniWidgetWindow(
            () => { },
            s => Task.CompletedTask,
            (x, y) => { },
            100, 200
        ) { ShowInTaskbar = false };
        try
        {
            widget.Show(); pump();
            Check(widget.Left == 100 && widget.Top == 200, "Mini widget respects initial position");
            widget.UpdateTelemetry(1024 * 1024 * 5, 2);
            Check(widget.CurrentSpeedText.Contains("5 MB/s"), "Mini widget displays formatted speed: " + widget.CurrentSpeedText);
            Check(widget.CurrentActiveCountText == "2 active", "Mini widget displays active count: " + widget.CurrentActiveCountText);
            widget.AnimateClose(); pump();
            Check(!Application.Current.Windows.OfType<MiniWidgetWindow>().Any(w => ReferenceEquals(w, widget) && w.IsLoaded), "Mini widget AnimateClose disposes/unloads window cleanly");
        }
        finally { if (widget.IsLoaded) widget.Close(); }

        var indBar = new ProgressBar { IsIndeterminate = true, Width = 200 };
        var hostWin = new Window { Content = indBar, Width = 240, Height = 60, ShowInTaskbar = false, WindowStyle = WindowStyle.None, Left = -10000, Top = -10000 };
        try
        {
            hostWin.Show();
            hostWin.UpdateLayout();
            var indTrack = indBar.Template?.FindName("IndeterminateBar", indBar) as UIElement;
            Check(indBar.Template is not null && indTrack is not null && indTrack.Visibility == Visibility.Visible, "ProgressBar template defines IsIndeterminate trigger");
        }
        finally { hostWin.Close(); }

        var cw = new CountdownWindow(CompletionActionKind.Sleep, 5) { ShowInTaskbar = false };
        Check(cw.Background is not null, "CountdownWindow inherits themed Window style");
        cw.Close();

        string dummyFile = Path.Combine(Path.GetTempPath(), "test-toast-" + Guid.NewGuid().ToString("N") + ".zip");
        File.WriteAllBytes(dummyFile, new byte[16]);
        try
        {
            var balloon = new DownloadToastBalloon("test-toast.zip", dummyFile);
            var fnText = (TextBlock)balloon.FindName("FileNameText");
            Check(fnText != null && fnText.Text == "test-toast.zip", "Toast balloon binds filename");
            var openBtn = (Button)balloon.FindName("OpenButton");
            Check(openBtn != null && openBtn.IsEnabled, "Toast balloon Open button is enabled for existing file");
            var folderBtn = (Button)balloon.FindName("FolderButton");
            Check(folderBtn != null && folderBtn.IsEnabled, "Toast balloon Folder button is enabled");
            var closeBtn = (Button)balloon.FindName("CloseButton");
            Check(closeBtn != null, "Toast balloon has Close/Dismiss button");
        }
        finally
        {
            try { File.Delete(dummyFile); } catch { }
        }

        bool InSchedule(int hour, int start, int end) =>
            start <= end ? (hour >= start && hour < end) : (hour >= start || hour < end);

        Check(InSchedule(9, 9, 17) && InSchedule(12, 9, 17) && InSchedule(16, 9, 17), "Schedule: inside same-day window");
        Check(!InSchedule(8, 9, 17) && !InSchedule(17, 9, 17) && !InSchedule(23, 9, 17), "Schedule: outside same-day window");
        Check(InSchedule(22, 22, 6) && InSchedule(23, 22, 6) && InSchedule(0, 22, 6) && InSchedule(5, 22, 6), "Schedule: inside overnight window");
        Check(!InSchedule(6, 22, 6) && !InSchedule(12, 22, 6) && !InSchedule(21, 22, 6), "Schedule: outside overnight window");

        // MP3 capture & add-download quality sync tests
        var dlRoot = Path.Combine(Path.GetTempPath(), "ndm-mp3ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dlRoot);
        try
        {
            var settings = new AppSettings { DownloadDirectory = dlRoot, EnableCategoryFolders = true };
            var captureDlg = new DownloadOptionsDialog(
                "https://www.youtube.com/watch?v=abc123#quality=mp3",
                "Sample Track.mp4",
                "https://www.youtube.com/",
                null,
                dlRoot,
                "video/mp4",
                _ => Task.FromResult<NameProbeResult?>(new NameProbeResult("https://www.youtube.com/watch?v=abc123", null, "text/html; charset=utf-8", 4096, Array.Empty<byte>(), 200)),
                fn => CategoryHelper.GetDownloadPath(fn, settings));
            try
            {
                captureDlg.ShowInTaskbar = false;
                captureDlg.WindowStyle = WindowStyle.None;
                captureDlg.Left = -10000;
                captureDlg.Top = -10000;
                captureDlg.Show();
                pump();
                captureDlg.ProbeTask.GetAwaiter().GetResult();
                pump();
                Check(captureDlg.FileNameText == "Sample Track.mp3", "Capture dialog keeps .mp3 extension on #quality=mp3 even after HTML probe: " + captureDlg.FileNameText);
                Check(captureDlg.Category == "Music", "Capture dialog routes MP3 capture to Music category: " + captureDlg.Category);
                var qCombo = (ComboBox)captureDlg.FindName("QualityCombo");
                Check((qCombo.SelectedItem as ComboBoxItem)?.Tag as string == "mp3", "Capture dialog pre-selects MP3 quality");
                qCombo.SelectedIndex = 2; // 720p
                pump();
                Check(captureDlg.FileNameText == "Sample Track.mp4" && captureDlg.Category == "Video", "Switching Capture dialog quality back to video updates extension & category");
            }
            finally { captureDlg.Close(); }

            var addWin = new AddDownloadWindow(
                "https://www.youtube.com/watch?v=abc123#quality=mp3",
                null,
                null,
                dlRoot,
                fn => CategoryHelper.GetDownloadPath(fn, settings))
            {
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                Left = -10000,
                Top = -10000
            };
            try
            {
                addWin.Show();
                pump();
                var nameBox = (TextBox)addWin.FindName("NameInput");
                var pathBox = (TextBox)addWin.FindName("PathInput");
                var addQ = (ComboBox)addWin.FindName("QualityCombo");
                Check((addQ.SelectedItem as ComboBoxItem)?.Tag as string == "mp3", "AddDownloadWindow pre-selects MP3 quality from #quality=mp3");
                Check(nameBox.Text == "audio.mp3" && pathBox.Text.EndsWith("Music", StringComparison.OrdinalIgnoreCase), "AddDownloadWindow resolves audio.mp3 and Music folder");
            }
            finally { addWin.Close(); }

            var probeAddWin = new AddDownloadWindow(
                "https://any-site.example/api/download/models/3491567?fileId=3401206",
                null,
                null,
                dlRoot,
                fn => CategoryHelper.GetDownloadPath(fn, settings),
                (url, _) => Task.FromResult<NameProbeResult?>(new NameProbeResult(url, "attachment; filename=\"Verified_Model.safetensors\"", "application/octet-stream", 4096, Array.Empty<byte>(), 200)))
            {
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                Left = -10000,
                Top = -10000
            };
            try
            {
                probeAddWin.Show();
                var probeWait = DateTime.UtcNow.AddSeconds(3);
                var pNameBox = (TextBox)probeAddWin.FindName("NameInput");
                while (pNameBox.Text != "Verified_Model.safetensors" && DateTime.UtcNow < probeWait) pump();
                Check(pNameBox.Text == "Verified_Model.safetensors", "AddDownloadWindow resolves accurate filename instead of bare numeric URL ID");
            }
            finally { probeAddWin.Close(); }

            var qRoot = Path.Combine(dlRoot, "queue-ui");
            using var qMgr = new DownloadManager(Path.Combine(qRoot, "files"), Path.Combine(qRoot, "state"));
            var qSettings = new AppSettings { DownloadDirectory = Path.Combine(qRoot, "files") };
            var qMain = new MainWindow(qMgr, qSettings, () => { }, enableTray: false) { ShowInTaskbar = false, WindowStyle = WindowStyle.None, Left = -10000, Top = -10000 };
            try
            {
                qMain.Show();
                pump();
                var nav = (ListBox)qMain.FindName("Navigation");
                Check(nav.Items.OfType<ListBoxItem>().Any(i => Equals(i.Tag, "Q:" + DownloadManager.MainQueueId)), "Sidebar exposes separate QUEUES list with Main download queue");
                Check(qMain.FindName("QueuesButton") is Button qb && qb.IsEnabled && qMain.FindName("SchedulerMenu") is MenuItem sm && sm.IsEnabled, "Queues toolbar button and Tasks -> Queues & Scheduler menu item are always enabled");

                var qAdd = new AddDownloadWindow("http://127.0.0.1:1/queued-a.bin", availableQueues: qMgr.Queues, defaultQueueId: DownloadManager.MainQueueId)
                {
                    ShowInTaskbar = false, WindowStyle = WindowStyle.None, Left = -10000, Top = -10000
                };
                try
                {
                    qAdd.Show();
                    pump();
                    Check((qAdd.FindName("QueueCombo") as ComboBox)?.SelectedIndex == 0 && qAdd.SelectedQueueId == DownloadManager.MainQueueId, "AddDownloadWindow defaults target queue to Main download queue");
                    var laterBtn = (Button)qAdd.FindName("DownloadLaterButton");
                    laterBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var waitAdd = DateTime.UtcNow.AddSeconds(3);
                    while (qAdd.IsVisible && DateTime.UtcNow < waitAdd) pump();
                    Check(!qAdd.StartImmediately && qAdd.Request?.QueueId == DownloadManager.MainQueueId, "Add to queue marks StartImmediately=false and attaches QueueId=main");
                    var queuedJob = qAdd.AddToAsync(qMgr).GetAwaiter().GetResult();
                    pump();
                    Check(qMgr.Jobs.Single(j => j.Id == queuedJob.Id).Status == "Paused" && !qMgr.Queues.Single(x => x.Id == DownloadManager.MainQueueId).IsRunning, "Add to queue holds download waiting while Main download queue is stopped");
                }
                finally { if (qAdd.IsVisible) qAdd.Close(); }

                var directJob = qMgr.AddAsync(new DownloadRequest("http://127.0.0.1:1/direct-only.bin")).GetAwaiter().GetResult();
                qMgr.Pause(directJob.Id);
                var dlList = (ListView)qMain.FindName("DownloadList");
                var qNavItem = nav.Items.OfType<ListBoxItem>().Single(i => Equals(i.Tag, "Q:" + DownloadManager.MainQueueId));
                nav.SelectedItem = qNavItem;
                var qWait = DateTime.UtcNow.AddSeconds(3);
                while (dlList.Items.Count != 1 && DateTime.UtcNow < qWait) pump();
                Check(dlList.Items.Count == 1 && ((DownloadRow)dlList.Items[0]).QueueId == DownloadManager.MainQueueId, "Selecting queue in sidebar filters strictly to items in that queue");

                var customQ = qMgr.CreateQueue("Night Batch", 2);
                var q2Job = qMgr.AddAsync(new DownloadRequest("http://127.0.0.1:1/queued-b.bin", QueueId: DownloadManager.MainQueueId)).GetAwaiter().GetResult();
                qMgr.MoveJobInQueue(DownloadManager.MainQueueId, q2Job.Id, -1);
                var qOrderWait = DateTime.UtcNow.AddSeconds(3);
                while ((dlList.Items.Count < 2 || ((DownloadRow)dlList.Items[0]).Id != q2Job.Id) && DateTime.UtcNow < qOrderWait) pump();
                Check(dlList.Items.Count == 2 && ((DownloadRow)dlList.Items[0]).Id == q2Job.Id, "Queue view renders items strictly in queue execution order");

                var schedWin = new SchedulerWindow(qMgr, customQ.Id) { Owner = qMain, ShowInTaskbar = false, WindowStyle = WindowStyle.None, Left = -10000, Top = -10000 };
                try
                {
                    schedWin.Show();
                    pump();
                    Check(((ListBox)schedWin.FindName("QueueList")).Items.Count == 2, "SchedulerWindow lists Main and custom queues");
                    ((CheckBox)schedWin.FindName("StartAtCheck")).IsChecked = true;
                    ((RadioButton)schedWin.FindName("WeeklyRadio")).IsChecked = true;
                    ((TextBox)schedWin.FindName("StartTimeBox")).Text = "02:30";
                    ((CheckBox)schedWin.FindName("StopAtCheck")).IsChecked = true;
                    ((TextBox)schedWin.FindName("StopTimeBox")).Text = "07:00";
                    ((ComboBox)schedWin.FindName("CompletionCombo")).SelectedIndex = 1;
                    ((Button)schedWin.FindName("ApplyScheduleBtn")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    pump();
                    var updatedQ = qMgr.Queues.Single(x => x.Id == customQ.Id);
                    Check(updatedQ.Schedule.Kind == QueueScheduleKind.Weekly && updatedQ.Schedule.StartTime == new TimeSpan(2, 30, 0) && updatedQ.Schedule.StopAtEnabled && updatedQ.CompletionActionName == "PlaySound", "SchedulerWindow persists weekly schedule, stop time, and completion action");
                }
                finally { schedWin.Close(); }
                qMgr.DeleteQueue(customQ.Id);
            }
            finally { qMain.Close(); }
        }
        finally
        {
            try { Directory.Delete(dlRoot, true); } catch { }
        }
    }

    private sealed class FeedbackStubHandler(System.Net.HttpStatusCode status, string json) : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new System.Net.Http.HttpResponseMessage(status)
            {
                Content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
            return Task.FromResult(resp);
        }
    }
}
