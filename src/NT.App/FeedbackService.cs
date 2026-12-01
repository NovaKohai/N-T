using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NT.Core;

namespace NT.App;

public sealed record FeedbackSubmissionResult(
    bool DeliveredDirectly,
    bool FallbackRecommended,
    string? ErrorCode,
    string Message);

/// <summary>
/// Submits user bug reports / feedback + screenshots directly to the N&amp;T Worker WhatsApp relay
/// (<c>/api/feedback</c> -> WhatsApp <c>+20 1020516561</c>), and provides clean local PNG saving
/// + <c>https://wa.me/201020516561</c> fallback link generation when offline or unconfigured.
/// </summary>
public static class FeedbackService
{
    public const string SupportWhatsAppNumber = "201020516561";
    public const string SupportWhatsAppDisplay = "01020516561 (+20 1020516561)";
    public const int MaxScreenshotBytes = 4 * 1024 * 1024;
    public const int MaxMessageLength = 2000;

    public static string ResolveEndpoint(AppSettings? settings, string? overrideEndpoint = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideEndpoint) &&
            Uri.TryCreate(overrideEndpoint.Trim(), UriKind.Absolute, out var custom) &&
            custom.Scheme is ("http" or "https"))
        {
            return custom.AbsoluteUri;
        }

        string baseUrl = settings is not null &&
                         !string.IsNullOrWhiteSpace(settings.UpdateEndpoint) &&
                         Uri.TryCreate(settings.UpdateEndpoint.Trim(), UriKind.Absolute, out var ep) &&
                         ep.Scheme == Uri.UriSchemeHttps &&
                         UpdateChecker.IsTrustedUrl(ep, ep.Host)
            ? $"{ep.Scheme}://{ep.Authority}"
            : UpdateChecker.DefaultCloudflareApiBase;

        return baseUrl.TrimEnd('/') + "/api/feedback";
    }

    public static Uri BuildWhatsAppFallbackUri(
        string category,
        string message,
        string? diagnostics,
        string targetNumber = SupportWhatsAppNumber)
    {
        string digits = new string((targetNumber ?? SupportWhatsAppNumber).Where(char.IsDigit).ToArray());
        if (string.IsNullOrEmpty(digits)) digits = SupportWhatsAppNumber;

        var sb = new StringBuilder();
        sb.Append($"N&T {AboutInfo.Version} - [{category}]\n\n");
        sb.Append(message.Trim());
        if (!string.IsNullOrWhiteSpace(diagnostics))
        {
            string compact = ErrorHandler.SanitizeText(diagnostics.Trim());
            if (compact.Length > 750) compact = compact[..750] + "…";
            sb.Append("\n\n---\n");
            sb.Append(compact);
        }

        string payload = sb.ToString();
        if (payload.Length > 1500) payload = payload[..1500] + "…";
        return new Uri($"https://wa.me/{digits}?text={Uri.EscapeDataString(payload)}");
    }

    public static string? SaveScreenshotLocally(byte[]? pngBytes, string stateDirectory)
    {
        if (pngBytes is null || pngBytes.Length == 0) return null;
        try
        {
            string folder = Path.Combine(stateDirectory, "feedback");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, $"nt-bug-{DateTime.UtcNow:yyyyMMdd-HHmmss}.png");
            File.WriteAllBytes(path, pngBytes);
            return path;
        }
        catch (Exception ex)
        {
            ErrorHandler.Record("FeedbackSaveScreenshot", ex);
            return null;
        }
    }

    /// <summary>Loads an arbitrary user image file and scales/converts it cleanly to PNG under <see cref="MaxScreenshotBytes"/>.</summary>
    public static byte[]? LoadAndNormalizeImageFile(string filePath)
    {
        var fi = new FileInfo(filePath);
        if (!fi.Exists || fi.Length == 0 || fi.Length > 20 * 1024 * 1024) return null;

        byte[] raw = File.ReadAllBytes(filePath);
        using var ms = new MemoryStream(raw, writable: false);
        var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count == 0) return null;
        BitmapSource frame = decoder.Frames[0];

        foreach (int widthCap in new[] { 1440, 1024, 800, 640 })
        {
            BitmapSource scaled = frame.PixelWidth > widthCap
                ? new TransformedBitmap(frame, new ScaleTransform((double)widthCap / frame.PixelWidth, (double)widthCap / frame.PixelWidth))
                : frame;

            var pngEnc = new PngBitmapEncoder();
            pngEnc.Frames.Add(BitmapFrame.Create(scaled));
            using var outStream = new MemoryStream();
            pngEnc.Save(outStream);
            byte[] encoded = outStream.ToArray();
            if (encoded.Length <= MaxScreenshotBytes) return encoded;
        }

        // Last resort JPEG if high-entropy photo exceeded PNG size cap
        BitmapSource compact = frame.PixelWidth > 1280
            ? new TransformedBitmap(frame, new ScaleTransform(1280.0 / frame.PixelWidth, 1280.0 / frame.PixelWidth))
            : frame;
        var jpgEnc = new JpegBitmapEncoder { QualityLevel = 82 };
        jpgEnc.Frames.Add(BitmapFrame.Create(compact));
        using var jpgMs = new MemoryStream();
        jpgEnc.Save(jpgMs);
        byte[] jpg = jpgMs.ToArray();
        return jpg.Length <= MaxScreenshotBytes ? jpg : null;
    }

    public static async Task<FeedbackSubmissionResult> SubmitDirectAsync(
        string category,
        string message,
        string? diagnostics,
        byte[]? screenshotBytes,
        AppSettings? settings = null,
        string? endpointOverride = null,
        HttpMessageHandler? handler = null,
        CancellationToken ct = default)
    {
        string cleanMsg = (message ?? "").Trim();
        if (cleanMsg.Length == 0 && string.IsNullOrWhiteSpace(diagnostics))
        {
            return new FeedbackSubmissionResult(false, false, "empty_report", "Describe the issue before sending.");
        }
        if (cleanMsg.Length > MaxMessageLength) cleanMsg = cleanMsg[..MaxMessageLength];

        if (screenshotBytes is { Length: > MaxScreenshotBytes })
        {
            return new FeedbackSubmissionResult(false, true, "screenshot_too_large", "Screenshot exceeds the 4 MB limit.");
        }

        string endpoint = ResolveEndpoint(settings, endpointOverride);
        string mime = screenshotBytes is { Length: >= 2 } && screenshotBytes[0] == 0xFF && screenshotBytes[1] == 0xD8
            ? "image/jpeg"
            : "image/png";

        var payload = new
        {
            to = SupportWhatsAppNumber,
            category = string.IsNullOrWhiteSpace(category) ? "Bug" : category.Trim(),
            message = ErrorHandler.SanitizeText(cleanMsg),
            errorSummary = ErrorHandler.SanitizeText(diagnostics),
            appVersion = AboutInfo.Version,
            osVersion = $"{Environment.OSVersion.VersionString} ({RuntimeInformation.OSArchitecture})",
            screenshotMime = screenshotBytes is { Length: > 0 } ? mime : null,
            screenshotBase64 = screenshotBytes is { Length: > 0 } ? Convert.ToBase64String(screenshotBytes) : null
        };

        try
        {
            var effectiveHandler = handler ?? SsrfHttpGuard.CreateHandler(
                settings is { ProxyForDownloads: true } ? settings.BuildProxy() : null,
                allowLoopbackForTesting: false,
                connectTimeout: TimeSpan.FromSeconds(15));
            using var client = new HttpClient(effectiveHandler, disposeHandler: handler is null)
            {
                Timeout = TimeSpan.FromSeconds(25)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"N&T/{AboutInfo.Version}");
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            string json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await client.PostAsync(endpoint, content, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            bool ok = false;
            string? errCode = null;
            string? serverMsg = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("ok", out var okEl)) ok = okEl.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("error", out var errEl)) errCode = errEl.GetString();
                if (root.TryGetProperty("message", out var msgEl)) serverMsg = msgEl.GetString();
            }
            catch { }

            if (resp.IsSuccessStatusCode && ok)
            {
                return new FeedbackSubmissionResult(
                    DeliveredDirectly: true,
                    FallbackRecommended: false,
                    ErrorCode: null,
                    Message: serverMsg ?? $"Feedback & screenshot sent directly to WhatsApp {SupportWhatsAppDisplay}.");
            }

            if ((int)resp.StatusCode == 503 || errCode == "feedback_not_configured")
            {
                return new FeedbackSubmissionResult(
                    DeliveredDirectly: false,
                    FallbackRecommended: true,
                    ErrorCode: "feedback_not_configured",
                    Message: "Direct cloud WhatsApp relay is not configured on the server yet.");
            }

            if ((int)resp.StatusCode == 429)
            {
                return new FeedbackSubmissionResult(
                    DeliveredDirectly: false,
                    FallbackRecommended: true,
                    ErrorCode: "rate_limited",
                    Message: "Too many reports sent recently; you can still send directly via WhatsApp Web.");
            }

            return new FeedbackSubmissionResult(
                DeliveredDirectly: false,
                FallbackRecommended: true,
                ErrorCode: errCode ?? $"http_{(int)resp.StatusCode}",
                Message: serverMsg ?? $"Server returned HTTP {(int)resp.StatusCode}.");
        }
        catch (OperationCanceledException)
        {
            return new FeedbackSubmissionResult(false, true, "canceled", "Submission canceled or timed out.");
        }
        catch (Exception ex)
        {
            ErrorHandler.Record("FeedbackSubmit", ex);
            return new FeedbackSubmissionResult(
                DeliveredDirectly: false,
                FallbackRecommended: true,
                ErrorCode: "network_error",
                Message: "Could not reach feedback server (" + ErrorHandler.SanitizeText(ex.Message) + ").");
        }
    }
}
