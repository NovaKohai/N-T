using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace NT.Core;

public sealed partial class DownloadManager
{
    private const int HeadBytes = 1024;
    private static readonly TimeSpan NameProbeTimeout = TimeSpan.FromSeconds(8);

    private static string? RawHeader(HttpResponseMessage response, string name) =>
        response.Content.Headers.TryGetValues(name, out var values) || response.Headers.TryGetValues(name, out values) ? values.FirstOrDefault() : null;

    private static NameProbeResult Describe(HttpResponseMessage response, byte[] head)
    {
        long? length = response.Content.Headers.ContentRange?.Length ?? response.Content.Headers.ContentLength;
        return new NameProbeResult(response.RequestMessage?.RequestUri?.AbsoluteUri ?? "", RawHeader(response, "Content-Disposition"), RawHeader(response, "Content-Type"), length, head, (int)response.StatusCode);
    }

    private static byte[] ReadHead(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[64]; var read = stream.Read(buffer, 0, buffer.Length);
            return buffer[..read];
        }
        catch (IOException) { return Array.Empty<byte>(); }
        catch (UnauthorizedAccessException) { return Array.Empty<byte>(); }
    }

    /// <summary>Quick look at a link before it is downloaded: HEAD, ranged GET, plain GET fallback, host API/page enrichment.
    /// Redirects are followed, proxy/referer/cookie are honoured, 8 s overall. Null when no metadata could be retrieved.</summary>
    public async Task<NameProbeResult?> ProbeNameAsync(DownloadRequest request, CancellationToken cancellation = default)
    {
        ValidateRequest(request);
        if (IsYoutubeUrl(request.Url) || (!string.IsNullOrWhiteSpace(request.Referer) && IsYoutubeUrl(request.Referer)))
        {
            return new NameProbeResult(request.Url, null, "video/mp4", null, Array.Empty<byte>(), 200);
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(NameProbeTimeout);
        var uri = new Uri(request.Url);
        NameProbeResult? head = null;
        int lastHttpStatus = 0;
        string? inlineHtmlSample = null;
        try
        {
            using var message = ProbeMessage(HttpMethod.Head, request);
            using var response = await SendAsync(message, limit.Token).ConfigureAwait(false);
            lastHttpStatus = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                head = Describe(response, Array.Empty<byte>());
                if (IsHls(head, request.Url))
                {
                    var hlsProbe = await ProbeHlsSizeAsync(request, head, limit.Token).ConfigureAwait(false);
                    if (hlsProbe != null) return hlsProbe;
                }
                if (HasConfirmedFileName(uri, head)) return head;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !cancellation.IsCancellationRequested)) { }

        NameProbeResult? best = head;
        foreach (bool useRange in new[] { true, false })
        {
            try
            {
                using var message = ProbeMessage(HttpMethod.Get, request);
                if (useRange) message.Headers.Range = new RangeHeaderValue(0, HeadBytes - 1);
                using var response = await SendAsync(message, limit.Token).ConfigureAwait(false);
                lastHttpStatus = (int)response.StatusCode;
                if (response.IsSuccessStatusCode)
                {
                    string? ctHeader = RawHeader(response, "Content-Type");
                    bool isHtml = ctHeader?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true ||
                                  ctHeader?.Contains("application/xhtml+xml", StringComparison.OrdinalIgnoreCase) == true;
                    int readCap = isHtml ? 16384 : HeadBytes;
                    var bytes = await ReadBoundedHeadAsync(response, readCap, limit.Token).ConfigureAwait(false);
                    var headSlice = bytes.Length > HeadBytes ? bytes[..HeadBytes] : bytes;
                    var described = Describe(response, headSlice);
                    if (isHtml && bytes.Length > 0) inlineHtmlSample = System.Text.Encoding.UTF8.GetString(bytes);
                    if (IsHls(described, request.Url))
                    {
                        var hlsProbe = await ProbeHlsSizeAsync(request, described, limit.Token).ConfigureAwait(false);
                        if (hlsProbe != null) return hlsProbe;
                    }
                    best = head is not null && described.Length is null ? described with { Length = head.Length } : described;
                    if (!isHtml || HasConfirmedFileName(uri, best))
                    {
                        // Binary download or explicit Content-Disposition confirmed.
                        if (HasConfirmedFileName(uri, best) || !HostLinkResolver.CanResolve(uri))
                            return best;
                    }
                    break;
                }
                if (useRange && lastHttpStatus is 400 or 403 or 405 or 416 or 501)
                    continue; // Retry GET without Range header for range-hostile servers/APIs.
                break;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !cancellation.IsCancellationRequested))
            {
                if (useRange) continue;
                break;
            }
        }

        // Fallback 1: Consult supported hoster/platform APIs (Civitai, GoFile, Pixeldrain, MediaFire, DataNodes, etc.) when direct HTTP couldn't settle a real filename.
        if (HostLinkResolver.CanResolve(uri))
        {
            try
            {
                var hostProbe = await HostLinkResolver.ProbeAsync(request.Url, client, limit.Token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(hostProbe.FileName))
                {
                    var sanitizedHostName = DownloadFileNames.Sanitize(hostProbe.FileName).Replace("\"", "");
                    string cd = $"attachment; filename=\"{sanitizedHostName}\"";
                    return new NameProbeResult(
                        hostProbe.DirectUrl ?? best?.FinalUrl ?? request.Url,
                        cd,
                        best?.ContentType,
                        hostProbe.SizeBytes ?? best?.Length,
                        best?.Head ?? Array.Empty<byte>(),
                        best?.Status is > 0 ? best.Status : 200);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !cancellation.IsCancellationRequested) { }
        }

        // Fallback 2: Universal HTML title / meta / attribute / Referer enrichment when link is guarded (401/403/HTML) and URL itself is numeric/generic/extensionless.
        string? suggested = ExtractHtmlTitleOrFileName(inlineHtmlSample, requireExtension: false);
        if (string.IsNullOrWhiteSpace(suggested) &&
            !string.IsNullOrWhiteSpace(request.Referer) &&
            Uri.TryCreate(request.Referer, UriKind.Absolute, out var refUri) &&
            !string.Equals(refUri.AbsoluteUri, uri.AbsoluteUri, StringComparison.OrdinalIgnoreCase) &&
            refUri.AbsolutePath.Trim('/').Length > 0 &&
            (best is null || !HasConfirmedFileName(uri, best)))
        {
            suggested = await TryExtractFromRefererAsync(refUri, request.Cookie, limit.Token).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(suggested))
        {
            if (best is not null)
                return best with { SuggestedName = suggested };
            return new NameProbeResult(request.Url, null, null, null, Array.Empty<byte>(), lastHttpStatus, SuggestedName: suggested);
        }

        return best;
    }

    private static bool HasConfirmedFileName(Uri uri, NameProbeResult probe)
    {
        if (FileNameResolver.FromContentDisposition(probe.ContentDisposition) is not null)
            return true;
        var resolved = FileNameResolver.Resolve(uri, null, null, probe);
        if (!resolved.HasExtension || resolved.Source == NameSource.Fallback)
            return false;
        bool isHtml = probe.ContentType?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true;
        return !isHtml;
    }

    private static async Task<byte[]> ReadBoundedHeadAsync(HttpResponseMessage response, int maxBytes, CancellationToken ct)
    {
        var buffer = new byte[maxBytes];
        int total = 0;
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        while (total < maxBytes)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, maxBytes - total), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }
        return total == buffer.Length ? buffer : buffer[..total];
    }

    private async Task<string?> TryExtractFromRefererAsync(Uri refererUri, string? cookie, CancellationToken ct)
    {
        try
        {
            if (SsrfHttpGuard.IsAllowedRemoteUri(refererUri, allowLoopbackForTesting: false))
            {
                using var shortCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                shortCts.CancelAfter(TimeSpan.FromMilliseconds(2500));
                using var msg = ProbeMessage(HttpMethod.Get, new DownloadRequest(refererUri.AbsoluteUri, Cookie: cookie));
                using var resp = await SendAsync(msg, shortCts.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode &&
                    (resp.Content.Headers.ContentType?.MediaType?.Contains("html", StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    var bytes = await ReadBoundedHeadAsync(resp, 32768, shortCts.Token).ConfigureAwait(false);
                    var html = System.Text.Encoding.UTF8.GetString(bytes);
                    if (ExtractHtmlTitleOrFileName(html, requireExtension: false) is { } fromHtml)
                        return fromHtml;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }

        return ExtractSlugFromUri(refererUri);
    }

    private static string? ExtractHtmlTitleOrFileName(string? html, bool requireExtension)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        if (HostResolverRegistry.ContainsAntiBotChallenge(html)) return null;

        // 1. Explicit downloadable filename hints in HTML/JSON attributes.
        foreach (var pattern in new[]
        {
            @"(?:data-filename|data-scan-file|download)\s*=\s*[""']([^""'<>]{3,180})[""']",
            @"""(?:fileName|filename|originalFilename)""\s*:\s*""([^""<>]{3,180})"""
        })
        {
            var m = Regex.Match(html, pattern, RegexOptions.IgnoreCase);
            if (m.Success && FileNameResolver.CleanName(WebUtility.HtmlDecode(m.Groups[1].Value)) is { } cand &&
                FileNameResolver.HasUsefulExtension(cand) && !FileNameResolver.LooksRandom(Path.GetFileNameWithoutExtension(cand)))
            {
                return cand;
            }
        }
        if (requireExtension) return null;

        // 2. OpenGraph / <title> fallback for human-readable release name.
        foreach (var pattern in new[]
        {
            @"<meta\s+property=[""']og:title[""']\s+content=[""']([^""']{2,180})[""']",
            @"<meta\s+content=[""']([^""']{2,180})[""']\s+property=[""']og:title[""']",
            @"<title>\s*([^<]{2,180}?)\s*</title>"
        })
        {
            var m = Regex.Match(html, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (!m.Success) continue;
            string raw = Regex.Replace(WebUtility.HtmlDecode(m.Groups[1].Value), @"\s+", " ").Trim();
            foreach (var sep in new[] { " | ", " - ", " — ", " :: " })
            {
                int idx = raw.LastIndexOf(sep, StringComparison.Ordinal);
                if (idx >= 4) raw = raw[..idx].Trim();
            }
            if (raw.Length < 3 || IsGenericPageTitle(raw)) continue;
            if (FileNameResolver.CleanName(raw) is { } clean && !FileNameResolver.LooksRandom(Path.GetFileNameWithoutExtension(clean)))
                return clean;
        }
        return null;
    }

    private static bool IsGenericPageTitle(string title) =>
        title.Contains("Just a moment", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("Attention Required", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("Access Denied", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("Forbidden", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("Not Found", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("Sign in", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("Log in", StringComparison.OrdinalIgnoreCase) ||
        title.Equals("Login", StringComparison.OrdinalIgnoreCase) ||
        title.Equals("Download", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractSlugFromUri(Uri uri)
    {
        var segs = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = segs.Length - 1; i >= 0; i--)
        {
            string decoded = Uri.UnescapeDataString(segs[i]).Trim();
            if (decoded.Length < 4 || FileNameResolver.LooksRandom(Path.GetFileNameWithoutExtension(decoded))) continue;
            if (decoded.Equals("models", StringComparison.OrdinalIgnoreCase) ||
                decoded.Equals("model-versions", StringComparison.OrdinalIgnoreCase) ||
                decoded.Equals("download", StringComparison.OrdinalIgnoreCase) ||
                decoded.Equals("downloads", StringComparison.OrdinalIgnoreCase) ||
                decoded.Equals("files", StringComparison.OrdinalIgnoreCase) ||
                decoded.Equals("releases", StringComparison.OrdinalIgnoreCase))
                continue;
            return FileNameResolver.CleanName(decoded);
        }
        return null;
    }

    private static bool IsHls(NameProbeResult? probe, string url)
    {
        if (url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)) return true;
        if (probe?.ContentType != null &&
            (probe.ContentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ||
             probe.ContentType.Contains("vnd.apple.mpegurl", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    private async Task<NameProbeResult?> ProbeHlsSizeAsync(DownloadRequest request, NameProbeResult? baseProbe, CancellationToken token)
    {
        try
        {
            using var m3u8Req = ProbeMessage(HttpMethod.Get, request);
            using var m3u8Resp = await SendAsync(m3u8Req, token).ConfigureAwait(false);
            if (!m3u8Resp.IsSuccessStatusCode) return baseProbe;
            var m3u8Content = await m3u8Resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            var playlistUri = m3u8Resp.RequestMessage?.RequestUri ?? new Uri(request.Url);

            long bestBandwidth = 0;
            if (m3u8Content.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                var lines = m3u8Content.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
                string? bestVariantUri = null;
                for (int i = 0; i < lines.Length; i++)
                {
                    var line = lines[i].Trim();
                    if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
                    {
                        var bwMatch = Regex.Match(line, @"BANDWIDTH=(\d+)", RegexOptions.IgnoreCase);
                        long bw = bwMatch.Success && long.TryParse(bwMatch.Groups[1].Value, out var b) ? b : 0;
                        for (int j = i + 1; j < lines.Length; j++)
                        {
                            var next = lines[j].Trim();
                            if (string.IsNullOrEmpty(next) || next.StartsWith("#")) continue;
                            if (bw > bestBandwidth || bestVariantUri == null)
                            {
                                bestBandwidth = bw;
                                bestVariantUri = next;
                            }
                            break;
                        }
                    }
                }

                if (bestVariantUri != null)
                {
                    var variantFullUri = MergeHlsUri(playlistUri, bestVariantUri);
                    using var variantReq = ProbeMessage(HttpMethod.Get, request with { Url = variantFullUri.AbsoluteUri });
                    using var variantResp = await SendAsync(variantReq, token).ConfigureAwait(false);
                    if (variantResp.IsSuccessStatusCode)
                    {
                        m3u8Content = await variantResp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                        playlistUri = variantResp.RequestMessage?.RequestUri != null ? MergeHlsUri(playlistUri, variantResp.RequestMessage.RequestUri.AbsoluteUri) : variantFullUri;
                    }
                }
            }

            var pLines = m3u8Content.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
            double totalDuration = 0;
            string? firstSegmentUrl = null;
            double firstSegmentDur = 0;

            for (int i = 0; i < pLines.Length; i++)
            {
                var line = pLines[i].Trim();
                if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
                {
                    var durStr = line.Substring(8).Split(',')[0].Trim();
                    if (double.TryParse(durStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double dur))
                    {
                        totalDuration += dur;
                        if (firstSegmentUrl == null)
                        {
                            firstSegmentDur = dur;
                            for (int j = i + 1; j < pLines.Length; j++)
                            {
                                var next = pLines[j].Trim();
                                if (string.IsNullOrEmpty(next) || next.StartsWith("#")) continue;
                                var segUri = MergeHlsUri(playlistUri, next);
                                firstSegmentUrl = segUri.AbsoluteUri;
                                break;
                            }
                        }
                    }
                }
            }

            if (totalDuration <= 0) return baseProbe;

            long estimatedSize = 0;
            if (bestBandwidth > 0)
            {
                estimatedSize = (long)(totalDuration * (bestBandwidth / 8.0));
            }
            else if (!string.IsNullOrEmpty(firstSegmentUrl) && firstSegmentDur > 0)
            {
                try
                {
                    using var segReq = ProbeMessage(HttpMethod.Head, request with { Url = firstSegmentUrl });
                    using var segResp = await SendAsync(segReq, token).ConfigureAwait(false);
                    long? segLen = segResp.Content.Headers.ContentLength;
                    if (segLen is > 0)
                    {
                        var segRate = segLen.Value / firstSegmentDur;
                        estimatedSize = (long)(totalDuration * segRate);
                    }
                }
                catch { }
            }

            if (estimatedSize <= 0)
            {
                estimatedSize = (long)(totalDuration * 187_500); // 1.5 Mbps
            }

            return new NameProbeResult(
                playlistUri.AbsoluteUri,
                baseProbe?.ContentDisposition,
                "video/mp4",
                estimatedSize,
                baseProbe?.Head ?? Array.Empty<byte>(),
                200
            );
        }
        catch
        {
            return baseProbe;
        }
    }

    private static HttpRequestMessage ProbeMessage(HttpMethod method, DownloadRequest request)
    {
        var message = new HttpRequestMessage(method, request.Url);
        if (!IsHls(null, request.Url))
        {
            message.Headers.AcceptEncoding.ParseAdd("identity");
        }
        else
        {
            message.Headers.TryAddWithoutValidation("Accept", "*/*");
            message.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
            message.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
            message.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
        }
        message.Headers.TryAddWithoutValidation("User-Agent", DefaultBrowserUserAgent);
        message.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        if (!message.Headers.Contains("Accept"))
            message.Headers.TryAddWithoutValidation("Accept", "*/*");
        if (request.Referer != null && Uri.TryCreate(request.Referer, UriKind.Absolute, out var refUri))
        {
            message.Headers.Referrer = refUri;
            if (IsHls(null, request.Url))
                message.Headers.TryAddWithoutValidation("Origin", refUri.GetLeftPart(UriPartial.Authority));
        }
        else if (IsHls(null, request.Url) && Uri.TryCreate(request.Url, UriKind.Absolute, out var rootUri))
        {
            message.Headers.Referrer = new Uri(rootUri.GetLeftPart(UriPartial.Authority) + "/");
            message.Headers.TryAddWithoutValidation("Origin", rootUri.GetLeftPart(UriPartial.Authority));
        }
        if (request.Cookie != null) message.Headers.Add("Cookie", request.Cookie);
        return message;
    }

    /// <summary>Gives an auto-named job its real name (server answer and/or file signature). Never touches a name the user chose.</summary>
    private void SettleName(Work w, NameProbeResult? probe, byte[]? head)
    {
        lock (gate)
        {
            if (!w.Request.AutoName || w.Removed || disposed) return;
            var uri = new Uri(w.Request.Url);
            ResolvedName resolved;
            if (probe is null)
            {
                // File-signature pass: keep the name chosen when the transfer started, only add a missing extension.
                var current = w.Job.FileName;
                var extension = head is { Length: > 0 } ? FileNameResolver.ExtensionFromBytes(head) : null;
                w.Request = w.Request with { AutoName = false };
                if (extension is null || FileNameResolver.HasUsefulExtension(current)) return;
                resolved = new ResolvedName(DownloadFileNames.Sanitize(current.TrimEnd('.') + extension), NameSource.Url, true);
            }
            else
            {
                resolved = FileNameResolver.Resolve(uri, null, null, probe);
                if (resolved.Source == NameSource.Fallback &&
                    !FileNameResolver.LooksRandom(Path.GetFileNameWithoutExtension(w.Job.FileName)) &&
                    !w.Job.FileName.Contains("-download.", StringComparison.OrdinalIgnoreCase))
                {
                    var ext = FileNameResolver.ExtensionForMime(probe.ContentType)
                              ?? (probe.Head is { Length: > 0 } ? FileNameResolver.ExtensionFromBytes(probe.Head) : null)
                              ?? (FileNameResolver.HasUsefulExtension(resolved.Name) ? Path.GetExtension(resolved.Name) : "");
                    string stem = Path.GetFileNameWithoutExtension(w.Job.FileName);
                    resolved = new ResolvedName(DownloadFileNames.Sanitize(stem + ext), NameSource.Url, FileNameResolver.HasUsefulExtension(stem + ext));
                }
            }
            var name = AvailableName(resolved.Name, w, w.Request.TargetDirectory is null ? null : Path.GetDirectoryName(w.Job.FilePath));
            if (name != w.Job.FileName)
            {
                var oldDirectory = Path.GetDirectoryName(w.Job.FilePath) ?? downloads;
                var autoDirectory = Path.GetFullPath(pathResolver?.Invoke(w.Job.FileName) ?? downloads);
                // The category folder follows the final extension unless the job was moved somewhere else on purpose.
                var directory = w.Request.TargetDirectory is not null ? oldDirectory : Path.GetFullPath(oldDirectory).TrimEnd(Path.DirectorySeparatorChar).Equals(autoDirectory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                    ? pathResolver?.Invoke(name) ?? downloads : oldDirectory;
                w.Job.FileName = name; w.Job.FilePath = Path.Combine(directory, name);
            }
            if (probe is not null && resolved.HasExtension) w.Request = w.Request with { AutoName = false };
            try { SaveLocked(); } catch (Exception ex) { LastPersistenceError = ex.Message; }
        }
        Notify();
    }
}
