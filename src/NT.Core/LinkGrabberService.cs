using System.Text.RegularExpressions;
using System.Xml;

namespace NT.Core;

public sealed class LinkGrabberEntry
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string OriginalUrl { get; set; } = "";
    public string ResolvedUrl { get; set; } = "";
    public string FileName { get; set; } = "";
    public long? SizeBytes { get; set; }
    public LinkStatus Status { get; set; } = LinkStatus.Unknown;
    public string ProviderName { get; set; } = "";
    public string PackageId { get; set; } = "";
    public string PackageName { get; set; } = "Downloads";
    public List<string> MirrorUrls { get; } = [];
    public string? Error { get; set; }
    public TimeSpan? RetryAfter { get; set; }
    public bool IsMagnet { get; set; }
    public bool Selected { get; set; } = true;
    public IReadOnlyDictionary<string, string>? ExtraHeaders { get; set; }
}

public sealed class LinkGrabberPackage
{
    public string PackageId { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Package";
    public string? SaveDirectory { get; set; }
    public string? ArchivePassword { get; set; }
    public bool AutoExtract { get; set; } = true;
    public List<LinkGrabberEntry> Entries { get; } = [];
}

/// <summary>
/// Extracts downloadable URLs, Metalink documents, and .crawljob blocks, probes online availability,
/// pairs backup mirrors by matching name/size, and groups split volumes into Packages.
/// </summary>
public static class LinkGrabberService
{
    public const int MaxContainerBytes = 10 * 1024 * 1024;
    private static readonly Regex UrlExtractRegex = new(@"(?:https?://[^\s""'<>]+|magnet:\?[^\s""'<>]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MultiPartRegex = new(@"(?:\.part\d+\.rar|\.r\d{2,3}|\.7z\.\d{3}|\.zip\.\d{3}|\.z\d{2}|(?:\.tar\.(?:gz|bz2|xz))|_(?:part|p)\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Extracts valid HTTP(S), magnet, and expanded pattern links from text or HTML.</summary>
    public static List<string> ExtractUrlsFromText(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();

        void AddCandidate(string candidate)
        {
            string trimmed = candidate.Trim().TrimEnd('.', ',', ';');
            while (trimmed.EndsWith(')') && trimmed.Count(c => c == ')') > trimmed.Count(c => c == '('))
                trimmed = trimmed[..^1].TrimEnd('.', ',', ';');
            while (trimmed.EndsWith(']') && trimmed.Count(c => c == ']') > trimmed.Count(c => c == '['))
                trimmed = trimmed[..^1].TrimEnd('.', ',', ';');
            if (string.IsNullOrEmpty(trimmed)) return;
            if (trimmed.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
            {
                if (DownloadableLinkDetector.TryDetect(trimmed, out var mag, out _) && seen.Add(mag))
                    result.Add(mag);
                return;
            }
            if (UrlPatternExpander.HasPattern(trimmed))
            {
                try
                {
                    foreach (var exp in UrlPatternExpander.Expand(trimmed, 1000))
                    {
                        if (Uri.TryCreate(exp, UriKind.Absolute, out var eu) && eu.Scheme is ("http" or "https") && seen.Add(eu.AbsoluteUri))
                            result.Add(eu.AbsoluteUri);
                    }
                    return;
                }
                catch { }
            }
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme is ("http" or "https") && seen.Add(uri.AbsoluteUri))
            {
                result.Add(uri.AbsoluteUri);
            }
        }

        // First scan explicit line-by-line (handles patterns and crawljob text= lines)
        foreach (var line in rawInput.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith("text=", StringComparison.OrdinalIgnoreCase))
                t = t[5..].Trim();
            if ((t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
                UrlPatternExpander.HasPattern(t))
            {
                AddCandidate(t);
            }
        }

        foreach (Match m in UrlExtractRegex.Matches(rawInput))
        {
            AddCandidate(m.Value);
        }
        return result;
    }

    /// <summary>Parses a .metalink / .meta4 XML document safely (prohibiting DTD/XXE and bounding document characters).</summary>
    public static List<(string Url, string? FileName, long? SizeBytes)> ParseMetalinkXml(string xmlContent)
    {
        if (string.IsNullOrWhiteSpace(xmlContent)) return [];
        if (xmlContent.Length > MaxContainerBytes) throw new InvalidDataException("Metalink file exceeds 10 MB safety limit.");

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 4_000_000,
            IgnoreComments = true,
            IgnoreWhitespace = true
        };

        var items = new List<(string, string?, long?)>();
        using var sr = new StringReader(xmlContent);
        using var reader = XmlReader.Create(sr, settings);

        string? currentFile = null;
        long? currentSize = null;
        string? currentElement = null;

        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                currentElement = reader.LocalName;
                if (currentElement.Equals("file", StringComparison.OrdinalIgnoreCase))
                {
                    currentFile = reader.GetAttribute("name");
                    currentSize = null;
                }
            }
            else if (reader.NodeType == XmlNodeType.Text)
            {
                if (string.Equals(currentElement, "size", StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(reader.Value.Trim(), out var sz))
                {
                    currentSize = sz;
                }
                else if (string.Equals(currentElement, "url", StringComparison.OrdinalIgnoreCase))
                {
                    var u = reader.Value.Trim();
                    if (Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme is ("http" or "https"))
                        items.Add((uri.AbsoluteUri, currentFile, currentSize));
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement &&
                     reader.LocalName.Equals("file", StringComparison.OrdinalIgnoreCase))
            {
                currentFile = null;
                currentSize = null;
            }
        }
        return items;
    }

    /// <summary>Parses multi-line .crawljob container text safely (<= 10 MB).</summary>
    public static List<(string Url, string? PackageName, string? DownloadFolder, string? ArchivePassword)> ParseCrawljob(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        if (text.Length > MaxContainerBytes) throw new InvalidDataException("Crawljob file exceeds 10 MB safety limit.");

        var items = new List<(string, string?, string?, string?)>();
        string? curUrl = null, curPkg = null, curDir = null, curPw = null;

        void Flush()
        {
            if (!string.IsNullOrWhiteSpace(curUrl) &&
                Uri.TryCreate(curUrl.Trim(), UriKind.Absolute, out var u) && u.Scheme is ("http" or "https"))
            {
                items.Add((u.AbsoluteUri, curPkg, curDir, curPw));
            }
            curUrl = null; curPkg = null; curDir = null; curPw = null;
        }

        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
            {
                if (line.Length == 0 && curUrl is not null) Flush();
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var k = line[..eq].Trim().ToLowerInvariant();
            var v = line[(eq + 1)..].Trim();
            switch (k)
            {
                case "text": curUrl = v; break;
                case "packagename": curPkg = v; break;
                case "downloadfolder": curDir = v; break;
                case "extractpasswords":
                case "password": curPw = v; break;
            }
        }
        if (curUrl is not null) Flush();
        return items;
    }

    /// <summary>Derives a clean shared Package name stem for multi-volume archives (.part1.rar, .7z.001, etc.).</summary>
    public static string ComputePackageStem(string? fileName, string? fallbackPackageName = null)
    {
        if (!string.IsNullOrWhiteSpace(fallbackPackageName))
            return fallbackPackageName.Trim();

        if (string.IsNullOrWhiteSpace(fileName))
            return "Downloads";

        string name = DownloadFileNames.Sanitize(fileName);
        string stripped = MultiPartRegex.Replace(name, "");
        if (stripped.Length == name.Length)
        {
            stripped = Path.GetFileNameWithoutExtension(name);
        }
        return string.IsNullOrWhiteSpace(stripped) ? "Downloads" : stripped.Trim('.', ' ', '-', '_');
    }

    /// <summary>
    /// Probes extracted URLs concurrently, unlocks via Debrid when configured, pairs mirror candidates,
    /// and returns structured Packages ordered for LinkGrabber display.
    /// </summary>
    public static async Task<IReadOnlyList<LinkGrabberPackage>> ProbeAndGroupAsync(
        IEnumerable<string> urls,
        IReadOnlyList<DebridCredential>? debridCredentials = null,
        ProxyOptions? proxy = null,
        Func<string, CancellationToken, Task<HostProbeResult>>? customProber = null,
        bool allowLoopbackForTesting = false,
        int maxConcurrency = 4,
        IProgress<LinkGrabberEntry>? progress = null,
        CancellationToken ct = default)
    {
        var list = urls.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        using var ownHttp = customProber is null
            ? new HttpClient(SsrfHttpGuard.CreateHandler(proxy, allowLoopbackForTesting, TimeSpan.FromSeconds(15)), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(25) }
            : null;
        using var sem = new SemaphoreSlim(Math.Clamp(maxConcurrency, 1, 8));

        var rawEntries = new List<LinkGrabberEntry>();
        var sync = new object();

        var tasks = list.Select(async url =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
                {
                    var magEntry = new LinkGrabberEntry
                    {
                        OriginalUrl = url,
                        ResolvedUrl = url,
                        FileName = ExtractMagnetName(url) ?? "Magnet Torrent",
                        Status = LinkStatus.Online,
                        ProviderName = "BitTorrent",
                        PackageName = "Torrents",
                        IsMagnet = true
                    };
                    lock (sync) rawEntries.Add(magEntry);
                    progress?.Report(magEntry);
                    return;
                }

                HostProbeResult probe;
                if (customProber is not null)
                {
                    probe = await customProber(url, ct).ConfigureAwait(false);
                }
                else
                {
                    probe = await ProbeSingleAsync(url, ownHttp!, debridCredentials, allowLoopbackForTesting, ct).ConfigureAwait(false);
                }

                if (probe.FolderChildren is { Count: > 0 } children)
                {
                    foreach (var child in children)
                    {
                        var childEntry = BuildEntry(child, probe.PackageHint);
                        lock (sync) rawEntries.Add(childEntry);
                        progress?.Report(childEntry);
                    }
                }
                else
                {
                    var entry = BuildEntry(probe, probe.PackageHint);
                    lock (sync) rawEntries.Add(entry);
                    progress?.Report(entry);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var errEntry = new LinkGrabberEntry
                {
                    OriginalUrl = url,
                    ResolvedUrl = url,
                    FileName = FileNameResolver.Resolve(new Uri(url), null, null, null).Name,
                    Status = LinkStatus.Unknown,
                    ProviderName = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "",
                    Error = ex.Message,
                    PackageName = "Downloads"
                };
                lock (sync) rawEntries.Add(errEntry);
                progress?.Report(errEntry);
            }
            finally
            {
                sem.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return BuildPackages(rawEntries);
    }

    private static async Task<HostProbeResult> ProbeSingleAsync(
        string url,
        HttpClient http,
        IReadOnlyList<DebridCredential>? credentials,
        bool allowLoopback,
        CancellationToken ct)
    {
        var uri = new Uri(url);
        HostProbeResult probe;

        if (HostLinkResolver.CanResolve(uri))
        {
            probe = await HostLinkResolver.ProbeAsync(url, http, ct, allowLoopbackForTesting: allowLoopback).ConfigureAwait(false);
            if ((probe.Status is LinkStatus.NeedsDebrid or LinkStatus.Cooldown or LinkStatus.NeedsVerification or LinkStatus.Unknown ||
                 (probe.Status == LinkStatus.Online && string.IsNullOrWhiteSpace(probe.DirectUrl))) &&
                credentials is { Count: > 0 })
            {
                var unlocked = await DebridClient.TryUnlockAnyAsync(url, credentials, http, allowLoopbackForTesting: allowLoopback, ct: ct).ConfigureAwait(false);
                if (unlocked.Success && !string.IsNullOrWhiteSpace(unlocked.DirectUrl))
                {
                    probe = new HostProbeResult(
                        url,
                        LinkStatus.Online,
                        unlocked.DirectUrl,
                        unlocked.FileName ?? probe.FileName,
                        unlocked.SizeBytes ?? probe.SizeBytes,
                        $"{probe.ProviderName} ({unlocked.Provider})");
                }
            }
            return probe;
        }

        // Direct HTTP(S) probe with ranged-GET fallback (for HEAD-hostile servers) and Debrid unlock
        var resp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, uri, u => HostResolverRegistry.BrowserGet(u, method: HttpMethod.Head), allowLoopback, ct).ConfigureAwait(false);
        try
        {
            if ((int)resp.StatusCode is 405 or 501 or 403)
            {
                resp.Dispose();
                resp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, uri, u =>
                {
                    var req = HostResolverRegistry.BrowserGet(u);
                    req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                    return req;
                }, allowLoopback, ct).ConfigureAwait(false);
            }

            if (resp.IsSuccessStatusCode)
            {
                long? totalLen = resp.Content.Headers.ContentRange?.Length ?? resp.Content.Headers.ContentLength;
                var nameProbe = new NameProbeResult(
                    resp.RequestMessage?.RequestUri?.AbsoluteUri ?? url,
                    resp.Content.Headers.ContentDisposition?.FileNameStar ?? resp.Content.Headers.ContentDisposition?.FileName,
                    resp.Content.Headers.ContentType?.MediaType,
                    totalLen,
                    Array.Empty<byte>(),
                    (int)resp.StatusCode);
                var resolved = FileNameResolver.Resolve(uri, null, null, nameProbe);
                return new HostProbeResult(url, LinkStatus.Online, nameProbe.FinalUrl, resolved.Name, totalLen, uri.Host);
            }

            if (credentials is { Count: > 0 })
            {
                var unlocked = await DebridClient.TryUnlockAnyAsync(url, credentials, http, allowLoopbackForTesting: allowLoopback, ct: ct).ConfigureAwait(false);
                if (unlocked.Success && !string.IsNullOrWhiteSpace(unlocked.DirectUrl))
                {
                    return new HostProbeResult(url, LinkStatus.Online, unlocked.DirectUrl, unlocked.FileName, unlocked.SizeBytes, $"{uri.Host} ({unlocked.Provider})");
                }
            }

            var classified = HostResolverRegistry.CheckChallengeOrHttpError(resp, "", url, uri.Host, FileNameResolver.Resolve(uri, null, null, null).Name);
            if (classified is not null) return classified;

            return new HostProbeResult(url, LinkStatus.Unknown, url, FileNameResolver.Resolve(uri, null, null, null).Name, null, uri.Host, Error: $"HTTP {(int)resp.StatusCode}");
        }
        finally
        {
            resp.Dispose();
        }
    }

    private static LinkGrabberEntry BuildEntry(HostProbeResult probe, string? packageHint)
    {
        string name = !string.IsNullOrWhiteSpace(probe.FileName)
            ? DownloadFileNames.Sanitize(probe.FileName)
            : (Uri.TryCreate(probe.DirectUrl ?? probe.OriginalUrl, UriKind.Absolute, out var u)
                ? FileNameResolver.Resolve(u, null, null, null).Name
                : "download.bin");
        return new LinkGrabberEntry
        {
            OriginalUrl = probe.OriginalUrl,
            ResolvedUrl = probe.DirectUrl ?? probe.OriginalUrl,
            FileName = name,
            SizeBytes = probe.SizeBytes,
            Status = probe.Status,
            ProviderName = string.IsNullOrWhiteSpace(probe.ProviderName) && Uri.TryCreate(probe.OriginalUrl, UriKind.Absolute, out var pu) ? pu.Host : probe.ProviderName,
            RetryAfter = probe.RetryAfter,
            Error = probe.Error,
            Selected = probe.Status != LinkStatus.Offline && probe.Status != LinkStatus.Cooldown,
            PackageName = ComputePackageStem(name, packageHint),
            ExtraHeaders = probe.ExtraHeaders
        };
    }

    /// <summary>Merges identical files across distinct hosters as backup mirrors and groups entries into packages.</summary>
    public static List<LinkGrabberPackage> BuildPackages(IEnumerable<LinkGrabberEntry> entries)
    {
        var consolidated = new List<LinkGrabberEntry>();
        var mirrorBuckets = new Dictionary<string, LinkGrabberEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in entries)
        {
            string fname = e.FileName ?? "";
            string ext = Path.GetExtension(fname);
            bool canMatchWithoutSize = e.SizeBytes is null or <= 0
                && !e.IsMagnet
                && fname.Length > 0
                && !fname.Equals("download.bin", StringComparison.OrdinalIgnoreCase)
                && (MultiPartRegex.IsMatch(fname) || ext is ".rar" or ".zip" or ".7z" or ".iso" or ".mkv" or ".mp4");

            if ((e.SizeBytes is > 0 && !e.IsMagnet && fname.Length > 0) || canMatchWithoutSize)
            {
                string key = e.SizeBytes is > 0
                    ? $"{fname.ToLowerInvariant()}|{e.SizeBytes.Value}"
                    : $"{fname.ToLowerInvariant()}|?";
                if (mirrorBuckets.TryGetValue(key, out var primary))
                {
                    if (primary.Status != LinkStatus.Online && e.Status == LinkStatus.Online)
                    {
                        string? oldPrimary = !string.IsNullOrWhiteSpace(primary.ResolvedUrl) ? primary.ResolvedUrl : primary.OriginalUrl;
                        if (primary.Status != LinkStatus.Offline &&
                            !string.IsNullOrWhiteSpace(oldPrimary) &&
                            !oldPrimary.Equals(e.ResolvedUrl, StringComparison.OrdinalIgnoreCase) &&
                            !primary.MirrorUrls.Contains(oldPrimary, StringComparer.OrdinalIgnoreCase))
                        {
                            primary.MirrorUrls.Add(oldPrimary);
                        }
                        primary.OriginalUrl = e.OriginalUrl;
                        primary.ResolvedUrl = e.ResolvedUrl;
                        primary.Status = e.Status;
                        primary.ProviderName = e.ProviderName;
                        primary.RetryAfter = e.RetryAfter;
                        primary.Error = e.Error;
                        primary.ExtraHeaders = e.ExtraHeaders;
                        primary.Selected = e.Selected;
                        continue;
                    }

                    string candidate = !string.IsNullOrWhiteSpace(e.ResolvedUrl) ? e.ResolvedUrl : e.OriginalUrl;
                    if (e.Status != LinkStatus.Offline &&
                        !string.IsNullOrWhiteSpace(candidate) &&
                        !candidate.Equals(primary.ResolvedUrl, StringComparison.OrdinalIgnoreCase) &&
                        !candidate.Equals(primary.OriginalUrl, StringComparison.OrdinalIgnoreCase) &&
                        !primary.MirrorUrls.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                    {
                        primary.MirrorUrls.Add(candidate);
                    }
                    continue;
                }
                mirrorBuckets[key] = e;
            }
            consolidated.Add(e);
        }

        var packages = new Dictionary<string, LinkGrabberPackage>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in consolidated)
        {
            string pkgKey = string.IsNullOrWhiteSpace(e.PackageName) ? "Downloads" : e.PackageName;
            if (!packages.TryGetValue(pkgKey, out var pkg))
            {
                pkg = new LinkGrabberPackage { Name = pkgKey };
                packages[pkgKey] = pkg;
            }
            e.GetType(); // PackageId kept synchronized below
            pkg.Entries.Add(e);
        }

        var ordered = packages.Values.ToList();
        foreach (var pkg in ordered)
        {
            foreach (var cur in pkg.Entries)
            {
                cur.PackageId = pkg.PackageId;
                cur.PackageName = pkg.Name;
            }
        }
        return ordered;
    }

    private static string? ExtractMagnetName(string magnet)
    {
        var m = Regex.Match(magnet, @"(?:^|[?&])dn=([^&]+)", RegexOptions.IgnoreCase);
        return m.Success ? Uri.UnescapeDataString(m.Groups[1].Value.Replace('+', ' ')) : null;
    }

    /// <summary>
    /// Crawls a single HTML page (SSRF-safe, bounded read, non-recursive) and extracts hoster,
    /// magnet, .torrent, archive, media, and installer download links from it.
    /// </summary>
    public static async Task<IReadOnlyList<string>> CrawlWebpageLinksAsync(
        string webpageUrl,
        ProxyOptions? proxy = null,
        bool allowLoopbackForTesting = false,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(webpageUrl?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return [];
        if (!SsrfHttpGuard.IsAllowedRemoteUri(uri, allowLoopbackForTesting))
            return [];

        using var http = new HttpClient(SsrfHttpGuard.CreateHandler(proxy, allowLoopbackForTesting, TimeSpan.FromSeconds(15)), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        using var resp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, uri, u => HostResolverRegistry.BrowserGet(u), allowLoopbackForTesting, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return [];

        string mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
        if (!mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) &&
            !mediaType.Contains("text/", StringComparison.OrdinalIgnoreCase))
        {
            return [resp.RequestMessage?.RequestUri?.AbsoluteUri ?? uri.AbsoluteUri];
        }

        string html = await SsrfHttpGuard.ReadBoundedStringAsync(resp, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
        var raw = ExtractUrlsFromText(html);
        var filtered = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in raw)
        {
            if (candidate.Equals(uri.AbsoluteUri, StringComparison.OrdinalIgnoreCase)) continue;
            if (candidate.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
            {
                if (seen.Add(candidate)) filtered.Add(candidate);
                continue;
            }
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var cu)) continue;
            string p = cu.AbsolutePath;
            bool isAssetNoise = p.EndsWith(".css", StringComparison.OrdinalIgnoreCase)
                             || p.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                             || p.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)
                             || p.EndsWith(".ico", StringComparison.OrdinalIgnoreCase)
                             || p.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase);
            if (isAssetNoise) continue;

            if (HostLinkResolver.CanResolve(cu) || DownloadableLinkDetector.TryDetect(candidate, out _, out _))
            {
                if (seen.Add(candidate)) filtered.Add(candidate);
            }
        }
        return filtered;
    }

    /// <summary>Detects missing volume numbers across grouped multi-part archives.</summary>
    public static List<string> DetectMissingArchiveParts(IEnumerable<string> fileNames)
    {
        var partGroups = new Dictionary<string, SortedSet<int>>(StringComparer.OrdinalIgnoreCase);
        var partRx = new Regex(@"^(?<stem>.+?)\.(?:part(?<num>\d+)\.rar|r(?<num>\d{2,3})|7z\.(?<num>\d{3})|zip\.(?<num>\d{3})|z(?<num>\d{2}))$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        foreach (var raw in fileNames)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var m = partRx.Match(raw.Trim());
            if (!m.Success || !int.TryParse(m.Groups["num"].Value, out int num)) continue;
            string stem = m.Groups["stem"].Value.Trim('.', ' ', '-', '_');
            if (!partGroups.TryGetValue(stem, out var set))
                partGroups[stem] = set = new SortedSet<int>();
            set.Add(num);
        }

        var warnings = new List<string>();
        foreach (var (stem, nums) in partGroups)
        {
            if (nums.Count < 2) continue;
            int start = nums.Min == 0 ? 0 : 1;
            int end = nums.Max;
            if (end - start > 500) continue;
            var missing = new List<int>();
            for (int i = start; i <= end; i++)
                if (!nums.Contains(i)) missing.Add(i);
            if (missing.Count > 0)
            {
                string list = string.Join(", ", missing.Take(5)) + (missing.Count > 5 ? "…" : "");
                warnings.Add($"{stem}: missing part(s) {list}");
            }
        }
        return warnings;
    }

    /// <summary>Cleans underscores and noisy separators while keeping the file/archive extension intact.</summary>
    public static string CleanDisplayName(string rawName, bool keepExtension = true)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "Downloads";
        string ext = "";
        if (keepExtension)
        {
            var mp = MultiPartRegex.Match(rawName);
            ext = mp.Success ? mp.Value : Path.GetExtension(rawName);
        }
        string body = keepExtension && ext.Length > 0 ? rawName[..^ext.Length] : rawName;
        body = Uri.UnescapeDataString(body).Replace('_', ' ');
        body = Regex.Replace(body, @"\s{2,}", " ").Trim(' ', '-', '.', '_');
        if (string.IsNullOrWhiteSpace(body)) body = "Downloads";
        return keepExtension && ext.Length > 0 ? $"{body}{ext}" : body;
    }
}
