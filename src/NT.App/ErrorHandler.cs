using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NT.App;

public sealed record ErrorRecord(
    DateTimeOffset TimestampUtc,
    string Source,
    string ExceptionType,
    string Message,
    string SanitizedDetails);

/// <summary>
/// Centralized application error logger, privacy sanitizer, screenshot capturer, and event-handler guard.
/// Never opens modal popups when <see cref="InteractiveUiEnabled"/> is false (headless test runs).
/// </summary>
public static class ErrorHandler
{
    public const string ErrorLogFileName = "nt-errors.log";
    private const long MaxLogBytes = 512 * 1024;
    private const int MaxRecentEntries = 25;

    private static readonly object LogLock = new();
    private static readonly ConcurrentQueue<ErrorRecord> Recent = new();
    private static int _modalActive;

    private static readonly Regex UrlCredentialRegex = new(
        @"(https?://)([^/\s:@]+:[^/\s@]*@)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex SecretQueryRegex = new(
        @"([?&](?:token|key|api_key|apikey|secret|auth|sig|signature|password|pass|cookie|session|access_token)=)[^&\s""']+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    /// <summary>Set to true by <see cref="App.OnStartup"/> so real interactive desktop sessions can show crash-report prompts while tests never hang.</summary>
    public static bool InteractiveUiEnabled { get; set; }

    /// <summary>Optional test/diagnostic hook invoked whenever an unexpected UI error is caught.</summary>
    public static event Action<string, Exception, byte[]?>? UnexpectedErrorObserved;

    public static string LogFilePath => Path.Combine(App.StateDirectory, ErrorLogFileName);

    public static void Record(string source, Exception ex, string? context = null)
    {
        if (ex is null) return;
        string sanitizedFull = SanitizeText(ex.ToString());
        string sanitizedMsg = SanitizeText(ex.Message);
        var rec = new ErrorRecord(DateTimeOffset.UtcNow, source, ex.GetType().FullName ?? "Exception", sanitizedMsg, sanitizedFull);
        Recent.Enqueue(rec);
        while (Recent.Count > MaxRecentEntries && Recent.TryDequeue(out _)) { }

        if (!InteractiveUiEnabled && App.StateDirectory.Contains("Local\\N&T", StringComparison.OrdinalIgnoreCase))
        {
            // Keep headless tests running against default AppDomain isolated from production logs.
            return;
        }

        WriteLogEntry(rec, context);
    }

    public static void RecordToPath(string logPath, string source, Exception ex, string? context = null)
    {
        if (ex is null) return;
        var rec = new ErrorRecord(
            DateTimeOffset.UtcNow,
            source,
            ex.GetType().FullName ?? "Exception",
            SanitizeText(ex.Message),
            SanitizeText(ex.ToString()));
        WriteLogFile(logPath, rec, context);
    }

    private static void WriteLogEntry(ErrorRecord rec, string? context)
        => WriteLogFile(LogFilePath, rec, context);

    private static void WriteLogFile(string path, ErrorRecord rec, string? context)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            lock (LogLock)
            {
                if (File.Exists(path) && new FileInfo(path).Length > MaxLogBytes)
                {
                    string bak = path + ".bak";
                    File.Move(path, bak, overwrite: true);
                }
                string ctx = string.IsNullOrWhiteSpace(context) ? "" : $" ({SanitizeText(context)})";
                string line = $"[{rec.TimestampUtc:yyyy-MM-dd HH:mm:ss} UTC] [{rec.Source}]{ctx} {rec.ExceptionType}: {rec.SanitizedDetails}\n\n";
                File.AppendAllText(path, line);
            }
        }
        catch { }
    }

    public static IReadOnlyList<ErrorRecord> GetRecentErrors() => Recent.ToArray();

    public static void ClearRecentForTesting()
    {
        while (Recent.TryDequeue(out _)) { }
    }

    public static string SanitizeText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string result = text;
        try
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(profile))
            {
                result = result.Replace(profile, "<USER>", StringComparison.OrdinalIgnoreCase);
            }
            string user = Environment.UserName;
            if (!string.IsNullOrWhiteSpace(user) && user.Length >= 2)
            {
                result = Regex.Replace(
                    result,
                    $@"([\\/])({Regex.Escape(user)})([\\/])",
                    "$1<USER>$3",
                    RegexOptions.IgnoreCase,
                    TimeSpan.FromMilliseconds(200));
            }
            result = UrlCredentialRegex.Replace(result, "$1***:***@");
            result = SecretQueryRegex.Replace(result, "$1***");
        }
        catch { }
        return result;
    }

    public static string BuildDiagnosticsSummary(Exception? primary = null)
    {
        var lines = new List<string>
        {
            $"App: N&T {AboutInfo.Version}",
            $"OS: {Environment.OSVersion.VersionString} ({RuntimeInformation.OSArchitecture})",
            $"Runtime: .NET {Environment.Version}"
        };

        if (primary is not null)
        {
            lines.Add("");
            lines.Add($"Primary Error: {primary.GetType().Name}: {SanitizeText(primary.Message)}");
            var traceLines = SanitizeText(primary.ToString()).Split('\n').Take(14);
            lines.AddRange(traceLines.Select(l => l.TrimEnd('\r')));
        }

        var tail = Recent.Reverse().Take(5).ToList();
        if (tail.Count > 0)
        {
            lines.Add("");
            lines.Add("Recent Error Breadcrumbs:");
            foreach (var r in tail)
            {
                lines.Add($"- [{r.TimestampUtc:HH:mm:ss}Z] [{r.Source}] {r.ExceptionType}: {r.Message}");
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    public static void Guard(string source, Action action, Action<string>? onNotice = null)
    {
        try
        {
            action();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Record(source, ex);
            onNotice?.Invoke(FriendlyMessage(ex));
        }
    }

    public static async Task GuardAsync(string source, Func<Task> action, Action<string>? onNotice = null)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Record(source, ex);
            onNotice?.Invoke(FriendlyMessage(ex));
        }
    }

    public static string FriendlyMessage(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Access denied. Check folder permissions and try again.",
        DirectoryNotFoundException or FileNotFoundException => "The target file or folder could not be found.",
        IOException io when io.Message.Length > 0 => io.Message,
        TimeoutException => "The operation timed out. Please try again.",
        _ => string.IsNullOrWhiteSpace(ex.Message) ? "An unexpected error occurred." : ex.Message
    };

    /// <summary>Captures PNG bytes of an active WPF window safely without external dependencies.</summary>
    public static byte[]? CaptureWindowPng(Window? window, int maxWidth = 1440)
    {
        try
        {
            if (window is null || !window.IsLoaded || window.ActualWidth <= 4 || window.ActualHeight <= 4)
                return null;

            var source = PresentationSource.FromVisual(window);
            double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
            int pxW = Math.Max(1, (int)Math.Round(window.ActualWidth * dpiX));
            int pxH = Math.Max(1, (int)Math.Round(window.ActualHeight * dpiY));

            var rtb = new RenderTargetBitmap(pxW, pxH, 96.0 * dpiX, 96.0 * dpiY, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var brush = new VisualBrush(window) { Stretch = Stretch.None };
                dc.DrawRectangle(brush, null, new Rect(new Point(0, 0), new Size(window.ActualWidth, window.ActualHeight)));
            }
            rtb.Render(dv);
            return EncodePng(rtb, maxWidth);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Captures the primary display / virtual screen using Win32 BitBlt and encodes as a compact PNG.</summary>
    public static byte[]? CaptureScreenPng(int maxWidth = 1440)
    {
        IntPtr hScreenDc = IntPtr.Zero;
        IntPtr hMemDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr hOld = IntPtr.Zero;
        try
        {
            int left = GetSystemMetrics(76);   // SM_XVIRTUALSCREEN
            int top = GetSystemMetrics(77);    // SM_YVIRTUALSCREEN
            int width = GetSystemMetrics(78);  // SM_CXVIRTUALSCREEN
            int height = GetSystemMetrics(79); // SM_CYVIRTUALSCREEN
            if (width <= 0 || height <= 0)
            {
                left = 0; top = 0;
                width = Math.Max(1, (int)SystemParameters.PrimaryScreenWidth);
                height = Math.Max(1, (int)SystemParameters.PrimaryScreenHeight);
            }

            hScreenDc = GetDC(IntPtr.Zero);
            if (hScreenDc == IntPtr.Zero) return null;
            hMemDc = CreateCompatibleDC(hScreenDc);
            if (hMemDc == IntPtr.Zero) return null;
            hBitmap = CreateCompatibleBitmap(hScreenDc, width, height);
            if (hBitmap == IntPtr.Zero) return null;

            hOld = SelectObject(hMemDc, hBitmap);
            if (!BitBlt(hMemDc, 0, 0, width, height, hScreenDc, left, top, 0x00CC0020 /* SRCCOPY */))
                return null;

            var src = Imaging.CreateBitmapSourceFromHBitmap(hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            return EncodePng(src, maxWidth);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hOld != IntPtr.Zero && hMemDc != IntPtr.Zero) SelectObject(hMemDc, hOld);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (hMemDc != IntPtr.Zero) DeleteDC(hMemDc);
            if (hScreenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hScreenDc);
        }
    }

    public static byte[]? CaptureBestEffortPng(Window? preferredWindow = null, int maxWidth = 1440)
    {
        if (preferredWindow is { IsVisible: true } && CaptureWindowPng(preferredWindow, maxWidth) is { } winPng)
            return winPng;
        if (Application.Current is { } app)
        {
            var active = app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible && w is not FeedbackWindow)
                      ?? (app.MainWindow is { IsVisible: true } mw ? mw : null);
            if (CaptureWindowPng(active, maxWidth) is { } activePng)
                return activePng;
        }
        return CaptureScreenPng(maxWidth);
    }

    public static BitmapImage? PngToBitmapSource(byte[]? pngBytes)
    {
        if (pngBytes is null || pngBytes.Length == 0) return null;
        try
        {
            using var ms = new MemoryStream(pngBytes, writable: false);
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = ms;
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch
        {
            return null;
        }
    }

    public static void HandleUiUnhandledException(Exception ex)
    {
        var activeWin = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible)
                     ?? Application.Current?.MainWindow;
        byte[]? screenshot = CaptureBestEffortPng(activeWin);
        Record("DispatcherUnhandledException", ex);
        UnexpectedErrorObserved?.Invoke("DispatcherUnhandledException", ex, screenshot);

        if (!InteractiveUiEnabled) return;
        if (Interlocked.CompareExchange(ref _modalActive, 1, 0) != 0) return;
        try
        {
            var owner = activeWin is { IsVisible: true } ? activeWin : null;
            var res = owner is not null
                ? MessageBox.Show(
                    owner,
                    $"An unexpected error occurred in N&T:\n\n{SanitizeText(ex.Message)}\n\nWould you like to send a bug report with the screenshot to support?",
                    "N&T Error",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.Yes)
                : MessageBox.Show(
                    $"An unexpected error occurred in N&T:\n\n{SanitizeText(ex.Message)}\n\nWould you like to send a bug report with the screenshot to support?",
                    "N&T Error",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.Yes);

            if (res == MessageBoxResult.Yes)
            {
                var settings = (Application.Current as App)?.Settings ?? new AppSettings();
                var dlg = new FeedbackWindow(settings, ex, screenshot)
                {
                    Owner = owner is { IsLoaded: true } ? owner : null
                };
                dlg.ShowDialog();
            }
        }
        catch (Exception modalEx)
        {
            Record("CrashDialog", modalEx);
        }
        finally
        {
            Interlocked.Exchange(ref _modalActive, 0);
        }
    }

    private static byte[] EncodePng(BitmapSource source, int maxWidth)
    {
        BitmapSource output = source;
        if (maxWidth > 0 && source.PixelWidth > maxWidth)
        {
            double scale = (double)maxWidth / source.PixelWidth;
            output = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(output));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight, IntPtr hdcSrc, int nXSrc, int nYSrc, int dwRop);
}
