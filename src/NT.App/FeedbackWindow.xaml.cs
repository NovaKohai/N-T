using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace NT.App;

public partial class FeedbackWindow : Window
{
    private readonly AppSettings _settings;
    private readonly string _diagnosticsText;
    private byte[]? _screenshotBytes;
    private bool _sending;

    public FeedbackWindow(AppSettings? settings = null, Exception? primaryError = null, byte[]? initialScreenshotPng = null)
    {
        _settings = settings ?? (Application.Current as App)?.Settings ?? new AppSettings();
        _diagnosticsText = ErrorHandler.BuildDiagnosticsSummary(primaryError);
        _screenshotBytes = initialScreenshotPng ?? ErrorHandler.CaptureBestEffortPng(Application.Current?.MainWindow);

        InitializeComponent();

        DiagnosticsBox.Text = _diagnosticsText;
        if (primaryError is not null)
        {
            DescriptionBox.Text = $"Error occurred: {ErrorHandler.SanitizeText(primaryError.Message)}\n\nSteps to reproduce:\n";
        }
        RefreshPreview();
        Loaded += (_, _) => DescriptionBox.Focus();
    }

    public byte[]? ScreenshotBytes => _screenshotBytes;

    private string SelectedCategory => (CategoryCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Bug / Error";

    private void RefreshPreview()
    {
        bool showImage = IncludeScreenshotCheck.IsChecked == true && _screenshotBytes is { Length: > 0 };
        ScreenshotPreview.Source = showImage ? ErrorHandler.PngToBitmapSource(_screenshotBytes) : null;
        ScreenshotPreview.Visibility = showImage ? Visibility.Visible : Visibility.Collapsed;
        NoScreenshotLabel.Visibility = showImage ? Visibility.Collapsed : Visibility.Visible;
        CopyScreenshotButton.IsEnabled = _screenshotBytes is { Length: > 0 };
    }

    private void ScreenshotToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (IsInitialized) RefreshPreview();
    }

    private void DiagnosticsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        DiagnosticsBox.Visibility = IncludeDiagnosticsCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RetakeWindow_Click(object sender, RoutedEventArgs e)
    {
        await ErrorHandler.GuardAsync("FeedbackRetakeWindow", async () =>
        {
            Hide();
            await Task.Delay(180);
            _screenshotBytes = ErrorHandler.CaptureWindowPng(Owner) ?? ErrorHandler.CaptureBestEffortPng();
            IncludeScreenshotCheck.IsChecked = _screenshotBytes is not null;
            Show();
            Activate();
            RefreshPreview();
            StatusText.Text = _screenshotBytes is not null ? "Captured app window screenshot." : "Could not capture app window.";
        }, msg => { Show(); StatusText.Text = msg; });
    }

    private async void CaptureScreen_Click(object sender, RoutedEventArgs e)
    {
        await ErrorHandler.GuardAsync("FeedbackCaptureScreen", async () =>
        {
            Hide();
            await Task.Delay(220);
            _screenshotBytes = ErrorHandler.CaptureScreenPng();
            IncludeScreenshotCheck.IsChecked = _screenshotBytes is not null;
            Show();
            Activate();
            RefreshPreview();
            StatusText.Text = _screenshotBytes is not null ? "Captured full screen screenshot." : "Screen capture unavailable.";
        }, msg => { Show(); StatusText.Text = msg; });
    }

    private void AttachImage_Click(object sender, RoutedEventArgs e)
    {
        ErrorHandler.Guard("FeedbackAttachImage", () =>
        {
            var dlg = new OpenFileDialog
            {
                Title = "Choose bug screenshot",
                Filter = "Images (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg|All files (*.*)|*.*",
                CheckFileExists = true
            };
            if (dlg.ShowDialog(this) != true) return;
            var bytes = FeedbackService.LoadAndNormalizeImageFile(dlg.FileName);
            if (bytes is null)
            {
                StatusText.Text = "Image could not be loaded or exceeds the 4 MB limit.";
                return;
            }
            _screenshotBytes = bytes;
            IncludeScreenshotCheck.IsChecked = true;
            RefreshPreview();
            StatusText.Text = $"Attached {Path.GetFileName(dlg.FileName)} ({bytes.Length / 1024} KB).";
        }, msg => StatusText.Text = msg);
    }

    private void CopyScreenshot_Click(object sender, RoutedEventArgs e)
    {
        if (CopyScreenshotToClipboard())
            StatusText.Text = "Screenshot copied to clipboard — press Ctrl+V in WhatsApp chat to paste it.";
        else
            StatusText.Text = "No screenshot available to copy.";
    }

    private bool CopyScreenshotToClipboard()
    {
        if (_screenshotBytes is not { Length: > 0 }) return false;
        var bmp = ErrorHandler.PngToBitmapSource(_screenshotBytes);
        if (bmp is null) return false;
        try { Clipboard.SetImage(bmp); return true; }
        catch (Exception ex) { ErrorHandler.Record("FeedbackClipboard", ex); return false; }
    }

    private void OpenWhatsApp_Click(object sender, RoutedEventArgs e)
    {
        ErrorHandler.Guard("FeedbackOpenWhatsApp", () =>
        {
            bool copied = IncludeScreenshotCheck.IsChecked == true && CopyScreenshotToClipboard();
            string? savedPath = IncludeScreenshotCheck.IsChecked == true
                ? FeedbackService.SaveScreenshotLocally(_screenshotBytes, App.StateDirectory)
                : null;
            var uri = FeedbackService.BuildWhatsAppFallbackUri(
                SelectedCategory,
                DescriptionBox.Text,
                IncludeDiagnosticsCheck.IsChecked == true ? _diagnosticsText : null);
            UrlOpener.Open(uri.AbsoluteUri);
            StatusText.Text = copied
                ? $"Opened WhatsApp for {FeedbackService.SupportWhatsAppDisplay}. Screenshot copied to clipboard (press Ctrl+V in chat)."
                : savedPath is not null
                    ? $"Opened WhatsApp for {FeedbackService.SupportWhatsAppDisplay}. Screenshot saved to {savedPath}."
                    : $"Opened WhatsApp for {FeedbackService.SupportWhatsAppDisplay}.";
        }, msg => StatusText.Text = msg);
    }

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (_sending) return;
        string desc = DescriptionBox.Text.Trim();
        if (string.IsNullOrEmpty(desc) && IncludeDiagnosticsCheck.IsChecked != true)
        {
            StatusText.Text = "Please describe the bug or enable diagnostics before sending.";
            return;
        }

        _sending = true;
        SendButton.IsEnabled = OpenWhatsAppButton.IsEnabled = RetakeWindowButton.IsEnabled = CaptureScreenButton.IsEnabled = AttachImageButton.IsEnabled = false;
        SendProgress.Visibility = Visibility.Visible;
        StatusText.Text = "Sending report & screenshot to support WhatsApp…";

        try
        {
            byte[]? shot = IncludeScreenshotCheck.IsChecked == true ? _screenshotBytes : null;
            string? diag = IncludeDiagnosticsCheck.IsChecked == true ? _diagnosticsText : null;
            var result = await FeedbackService.SubmitDirectAsync(SelectedCategory, desc, diag, shot, _settings);

            if (result.DeliveredDirectly)
            {
                StatusText.Text = result.Message;
                MessageBox.Show(this, result.Message, "Feedback Sent", MessageBoxButton.OK, MessageBoxImage.Information);
                Close();
                return;
            }

            // Direct relay unavailable / unconfigured yet: copy screenshot to clipboard, save PNG, and open WhatsApp chat directly.
            bool copied = shot is { Length: > 0 } && CopyScreenshotToClipboard();
            string? savedPath = FeedbackService.SaveScreenshotLocally(shot, App.StateDirectory);
            var waUri = FeedbackService.BuildWhatsAppFallbackUri(SelectedCategory, desc.Length > 0 ? desc : "Bug report", diag);
            UrlOpener.Open(waUri.AbsoluteUri);

            StatusText.Text = copied
                ? $"{result.Message} Opened WhatsApp ({FeedbackService.SupportWhatsAppDisplay}) and copied screenshot to clipboard (press Ctrl+V to attach)."
                : savedPath is not null
                    ? $"{result.Message} Opened WhatsApp ({FeedbackService.SupportWhatsAppDisplay}); screenshot saved at {savedPath}."
                    : $"{result.Message} Opened WhatsApp ({FeedbackService.SupportWhatsAppDisplay}).";
        }
        catch (Exception ex)
        {
            ErrorHandler.Record("FeedbackSend", ex);
            StatusText.Text = "Could not send feedback: " + ErrorHandler.FriendlyMessage(ex);
        }
        finally
        {
            _sending = false;
            SendButton.IsEnabled = OpenWhatsAppButton.IsEnabled = RetakeWindowButton.IsEnabled = CaptureScreenButton.IsEnabled = AttachImageButton.IsEnabled = true;
            SendProgress.Visibility = Visibility.Collapsed;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
