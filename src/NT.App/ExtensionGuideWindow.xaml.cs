using System.IO;
using System.Windows;

namespace NT.App;

public partial class ExtensionGuideWindow : Window
{
    private int _step = 1;

    public ExtensionGuideWindow()
    {
        InitializeComponent();
        PathBox.Text = ResolveExtensionPath();
        UpdateStep();
    }

    private static string ResolveExtensionPath()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "extension", "unpacked"),
            Path.Combine(baseDir, "extension"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "extension"))
        ];
        foreach (var c in candidates)
        {
            if (Directory.Exists(c) && File.Exists(Path.Combine(c, "manifest.json")))
                return c;
        }
        return Path.Combine(baseDir, "extension", "unpacked");
    }

    private void UpdateStep()
    {
        StepBadge.Text = $"Step {_step} of 4";
        BackButton.IsEnabled = _step > 1;
        NextButton.Content = _step < 4 ? "_Next →" : "_Finish";

        switch (_step)
        {
            case 1:
                StepTitle.Text = "1. Copy the Extension Folder Path";
                StepBody.Text =
                    "Click 'Copy Path' below to copy the unpacked N&T extension folder to your clipboard.\n\n" +
                    "Then open your browser's extensions page:\n" +
                    "• Chrome: chrome://extensions\n" +
                    "• Edge: edge://extensions\n" +
                    "• Brave: brave://extensions\n" +
                    "• Firefox: about:debugging#/runtime/this-firefox";
                break;
            case 2:
                StepTitle.Text = "2. Enable Developer Mode";
                StepBody.Text =
                    "In Chromium browsers (Chrome, Edge, Brave):\n\n" +
                    "• Turn ON the 'Developer mode' toggle (top-right in Chrome/Brave, left sidebar or top-right in Edge).\n\n" +
                    "In Mozilla Firefox:\n" +
                    "• Click 'This Firefox' in the left sidebar (no extra toggle needed).";
                break;
            case 3:
                StepTitle.Text = "3. Load the Unpacked Extension";
                StepBody.Text =
                    "• Chromium: Click 'Load unpacked', press Ctrl+V in the folder bar to paste the copied path, press Enter, and click 'Select Folder'.\n\n" +
                    "• Firefox: Click 'Load Temporary Add-on...', paste the path, and select manifest.json.";
                break;
            case 4:
                StepTitle.Text = "4. Pin & Verify Connection";
                StepBody.Text =
                    "1. Click the Extensions (puzzle) icon in your browser toolbar.\n" +
                    "2. Pin 'N&T Integration' so it stays visible.\n" +
                    "3. Click the N&T icon and press 'Test connection' to confirm it communicates with the desktop app.";
                break;
        }
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(PathBox.Text);
            CopyPathButton.Content = "Copied!";
        }
        catch { }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_step > 1)
        {
            _step--;
            UpdateStep();
        }
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_step < 4)
        {
            _step++;
            UpdateStep();
        }
        else
        {
            Close();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
