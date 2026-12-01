using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using NT.Torrent;

namespace NT.App;

public partial class TorrentCreateWindow : Window
{
    private readonly Func<CreateTorrentOptions, IProgress<double>?, CancellationToken, Task>? _creator;
    private CancellationTokenSource? _cts;

    public string? CreatedTorrentPath { get; private set; }
    public string? SeedSaveDirectory { get; private set; }
    public bool StartSeedingRequested { get; private set; }

    public TorrentCreateWindow(Func<CreateTorrentOptions, IProgress<double>?, CancellationToken, Task>? creator = null)
    {
        _creator = creator;
        InitializeComponent();
        PieceSizeBox.ItemsSource = new[]
        {
            new ComboBoxItem { Content = "Automatic (recommended)", Tag = 0 },
            new ComboBoxItem { Content = "32 KiB", Tag = 32 * 1024 },
            new ComboBoxItem { Content = "64 KiB", Tag = 64 * 1024 },
            new ComboBoxItem { Content = "128 KiB", Tag = 128 * 1024 },
            new ComboBoxItem { Content = "256 KiB", Tag = 256 * 1024 },
            new ComboBoxItem { Content = "512 KiB", Tag = 512 * 1024 },
            new ComboBoxItem { Content = "1 MiB", Tag = 1024 * 1024 },
            new ComboBoxItem { Content = "2 MiB", Tag = 2 * 1024 * 1024 },
            new ComboBoxItem { Content = "4 MiB", Tag = 4 * 1024 * 1024 },
        };
        PieceSizeBox.SelectedIndex = 0;
        Closed += (_, _) => _cts?.Cancel();
    }

    private void PickFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Choose file to share", CheckFileExists = true };
        if (dlg.ShowDialog(this) == true) ApplySource(dlg.FileName);
    }

    private void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose folder to share" };
        if (dlg.ShowDialog(this) == true) ApplySource(dlg.FolderName);
    }

    private void ApplySource(string path)
    {
        SourceBox.Text = path;
        if (string.IsNullOrWhiteSpace(OutputBox.Text))
        {
            string clean = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            OutputBox.Text = clean + ".torrent";
        }
    }

    private void PickOutput_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Save .torrent file",
            Filter = "Torrent files (*.torrent)|*.torrent",
            DefaultExt = ".torrent"
        };
        if (!string.IsNullOrWhiteSpace(OutputBox.Text))
            dlg.FileName = Path.GetFileName(OutputBox.Text);
        if (dlg.ShowDialog(this) == true) OutputBox.Text = dlg.FileName;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        Close();
    }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        string src = SourceBox.Text.Trim();
        string dst = OutputBox.Text.Trim();
        if (string.IsNullOrEmpty(src) || (!File.Exists(src) && !Directory.Exists(src)))
        {
            ErrorText.Text = "Choose an existing source file or folder.";
            return;
        }
        if (string.IsNullOrEmpty(dst) || !Path.IsPathFullyQualified(dst))
        {
            ErrorText.Text = "Choose a complete output .torrent path.";
            return;
        }

        int pieceLen = (PieceSizeBox.SelectedItem as ComboBoxItem)?.Tag is int p ? p : 0;
        var trackers = TrackersBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var webSeeds = WebSeedsBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var opts = new CreateTorrentOptions(
            SourcePath: src,
            OutputTorrentPath: dst,
            Trackers: trackers,
            PieceLengthBytes: pieceLen,
            IsPrivate: PrivateCheck.IsChecked == true,
            Comment: CommentBox.Text,
            CreatedBy: "N&T",
            WebSeeds: webSeeds,
            CreateHybrid: HybridCheck.IsChecked == true);

        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        CreateButton.IsEnabled = false;
        HashProgress.Value = 0;
        HashProgress.Visibility = Visibility.Visible;
        StatusText.Text = "Hashing pieces…";

        try
        {
            var progress = new Progress<double>(pct =>
            {
                HashProgress.Value = Math.Clamp(pct, 0, 100);
                StatusText.Text = $"Hashing pieces… {pct:0}%";
            });
            var run = _creator ?? TorrentService.CreateTorrentAsync;
            await run(opts, progress, cts.Token);

            CreatedTorrentPath = dst;
            SeedSaveDirectory = Directory.Exists(src) ? Path.GetDirectoryName(src.TrimEnd(Path.DirectorySeparatorChar)) : Path.GetDirectoryName(src);
            StartSeedingRequested = StartSeedingCheck.IsChecked == true;
            try { DialogResult = true; } catch (InvalidOperationException) { }
            Close();
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Torrent creation cancelled.";
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
            StatusText.Text = "";
        }
        finally
        {
            CreateButton.IsEnabled = true;
            HashProgress.Visibility = Visibility.Collapsed;
        }
    }
}
