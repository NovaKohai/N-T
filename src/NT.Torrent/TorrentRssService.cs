using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using NT.Core;

namespace NT.Torrent;

public sealed class RssFeedSubscription
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public int CheckIntervalMinutes { get; set; } = 30;
    public DateTimeOffset? LastCheckedUtc { get; set; }
    public string? LastError { get; set; }
    public List<string> SeenIds { get; set; } = [];
}

public sealed class RssRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string? FeedId { get; set; }
    public string IncludeRegex { get; set; } = "";
    public string ExcludeRegex { get; set; } = "";
    public string? SaveDirectory { get; set; }
    public string Category { get; set; } = "";
    public bool AddPaused { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed record RssFeedItem(
    string Id,
    string Title,
    string DownloadUrl,
    long? SizeBytes,
    DateTimeOffset? PublishedUtc,
    bool IsMagnet,
    bool AlreadySeen);

public sealed record RssPollResult(
    string FeedId,
    IReadOnlyList<RssFeedItem> Items,
    IReadOnlyList<(RssFeedItem Item, RssRule Rule)> MatchedForAutoAdd,
    string? Error = null);

internal sealed class RssStoreData
{
    public int Version { get; set; } = 1;
    public List<RssFeedSubscription> Feeds { get; set; } = [];
    public List<RssRule> Rules { get; set; } = [];
}

/// <summary>
/// Manages BitTorrent RSS / Atom feed subscriptions, ReDoS-safe NonBacktracking auto-download rules,
/// and SSRF-hardened XML parsing without DTD/XXE expansion.
/// </summary>
public sealed class TorrentRssService
{
    public const int MaxFeedBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _storePath;
    private readonly object _lock = new();
    private RssStoreData _data;

    public TorrentRssService(string stateDirectory)
    {
        Directory.CreateDirectory(stateDirectory);
        _storePath = Path.Combine(stateDirectory, "rss.json");
        _data = Load();
    }

    public IReadOnlyList<RssFeedSubscription> Feeds
    {
        get { lock (_lock) return _data.Feeds.Select(CloneFeed).ToList(); }
    }

    public IReadOnlyList<RssRule> Rules
    {
        get { lock (_lock) return _data.Rules.Select(CloneRule).ToList(); }
    }

    public RssFeedSubscription AddOrUpdateFeed(RssFeedSubscription feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        if (!Uri.TryCreate(feed.Url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new TorrentRejectedException("RSS feed URL must be a valid HTTP or HTTPS address.");

        feed.Url = uri.AbsoluteUri;
        feed.Name = string.IsNullOrWhiteSpace(feed.Name) ? uri.Host : feed.Name.Trim();
        feed.CheckIntervalMinutes = Math.Clamp(feed.CheckIntervalMinutes, 1, 1440);

        lock (_lock)
        {
            var idx = _data.Feeds.FindIndex(f => f.Id == feed.Id);
            var copy = CloneFeed(feed);
            if (idx >= 0) _data.Feeds[idx] = copy;
            else _data.Feeds.Add(copy);
            SaveLocked();
            return CloneFeed(copy);
        }
    }

    public bool RemoveFeed(string feedId)
    {
        lock (_lock)
        {
            int removed = _data.Feeds.RemoveAll(f => f.Id == feedId);
            if (removed > 0) SaveLocked();
            return removed > 0;
        }
    }

    public RssRule AddOrUpdateRule(RssRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (!string.IsNullOrWhiteSpace(rule.IncludeRegex))
            ValidateRegex(rule.IncludeRegex, "Include filter");
        if (!string.IsNullOrWhiteSpace(rule.ExcludeRegex))
            ValidateRegex(rule.ExcludeRegex, "Exclude filter");

        rule.Name = string.IsNullOrWhiteSpace(rule.Name) ? "Rule" : rule.Name.Trim();
        lock (_lock)
        {
            var idx = _data.Rules.FindIndex(r => r.Id == rule.Id);
            var copy = CloneRule(rule);
            if (idx >= 0) _data.Rules[idx] = copy;
            else _data.Rules.Add(copy);
            SaveLocked();
            return CloneRule(copy);
        }
    }

    public bool RemoveRule(string ruleId)
    {
        lock (_lock)
        {
            int removed = _data.Rules.RemoveAll(r => r.Id == ruleId);
            if (removed > 0) SaveLocked();
            return removed > 0;
        }
    }

    public async Task<RssPollResult> PollFeedAsync(
        string feedId,
        ProxyOptions? proxy = null,
        HttpClient? httpClient = null,
        bool allowLoopbackForTesting = false,
        CancellationToken ct = default)
    {
        RssFeedSubscription? feed;
        List<RssRule> activeRules;
        lock (_lock)
        {
            feed = _data.Feeds.FirstOrDefault(f => f.Id == feedId);
            if (feed is null) throw new KeyNotFoundException($"RSS feed '{feedId}' not found.");
            feed = CloneFeed(feed);
            activeRules = _data.Rules.Where(r => r.Enabled && (string.IsNullOrWhiteSpace(r.FeedId) || r.FeedId == feedId)).Select(CloneRule).ToList();
        }

        if (!Uri.TryCreate(feed.Url, UriKind.Absolute, out var uri) || !SsrfHttpGuard.IsAllowedRemoteUri(uri, allowLoopbackForTesting))
            return RecordError(feedId, "Blocked or invalid RSS feed URI.");

        using var owned = httpClient is null
            ? new HttpClient(SsrfHttpGuard.CreateHandler(proxy, allowLoopbackForTesting, TimeSpan.FromSeconds(15)), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(25) }
            : null;
        var http = httpClient ?? owned!;

        try
        {
            using var resp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(
                http,
                uri,
                u =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, u);
                    req.Headers.TryAddWithoutValidation("User-Agent", "NT-DownloadManager/1.5");
                    return req;
                },
                allowLoopbackForTesting,
                ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var xml = await SsrfHttpGuard.ReadBoundedStringAsync(resp, MaxFeedBytes, ct).ConfigureAwait(false);
            var parsed = ParseFeedXml(xml);

            var seen = new HashSet<string>(feed.SeenIds, StringComparer.OrdinalIgnoreCase);
            var items = new List<RssFeedItem>(parsed.Count);
            var matched = new List<(RssFeedItem, RssRule)>();
            var newIds = new List<string>();

            foreach (var p in parsed)
            {
                bool already = seen.Contains(p.Id);
                var item = p with { AlreadySeen = already };
                items.Add(item);

                if (!already)
                {
                    foreach (var rule in activeRules)
                    {
                        if (MatchesRule(item.Title, rule))
                        {
                            matched.Add((item, rule));
                            newIds.Add(item.Id);
                            seen.Add(item.Id);
                            break;
                        }
                    }
                }
            }

            lock (_lock)
            {
                var target = _data.Feeds.FirstOrDefault(f => f.Id == feedId);
                if (target is not null)
                {
                    target.LastCheckedUtc = DateTimeOffset.UtcNow;
                    target.LastError = null;
                    foreach (var id in newIds)
                    {
                        if (!target.SeenIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                            target.SeenIds.Add(id);
                    }
                    if (target.SeenIds.Count > 2000)
                        target.SeenIds.RemoveRange(0, target.SeenIds.Count - 2000);
                    SaveLocked();
                }
            }

            return new RssPollResult(feedId, items, matched);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return RecordError(feedId, ex.Message);
        }
    }

    public static bool MatchesRule(string title, RssRule rule)
    {
        if (!string.IsNullOrWhiteSpace(rule.ExcludeRegex))
        {
            var exRe = new Regex(rule.ExcludeRegex, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));
            if (exRe.IsMatch(title)) return false;
        }
        if (!string.IsNullOrWhiteSpace(rule.IncludeRegex))
        {
            var inRe = new Regex(rule.IncludeRegex, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));
            return inRe.IsMatch(title);
        }
        return true;
    }

    public static List<RssFeedItem> ParseFeedXml(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return [];
        if (xml.Length > MaxFeedBytes) throw new InvalidDataException("RSS XML exceeds 4 MB safety limit.");

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 4_000_000,
            IgnoreComments = true,
            IgnoreWhitespace = true
        };

        var list = new List<RssFeedItem>();
        using var sr = new StringReader(xml);
        using var reader = XmlReader.Create(sr, settings);

        bool inItem = false;
        string? title = null, link = null, enclosure = null, guid = null, curEl = null;
        long? size = null;
        DateTimeOffset? pub = null;

        void Flush()
        {
            string? url = !string.IsNullOrWhiteSpace(enclosure) ? enclosure : link;
            if (!string.IsNullOrWhiteSpace(url))
            {
                url = url.Trim();
                bool isMag = url.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase);
                bool isHttp = Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is ("http" or "https");
                if (isMag || isHttp)
                {
                    string id = !string.IsNullOrWhiteSpace(guid) ? guid.Trim() : url;
                    string cleanTitle = string.IsNullOrWhiteSpace(title) ? id : title.Trim();
                    list.Add(new RssFeedItem(id, cleanTitle, url, size, pub, isMag, AlreadySeen: false));
                }
            }
            inItem = false;
            title = link = enclosure = guid = null;
            size = null;
            pub = null;
        }

        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                string name = reader.LocalName.ToLowerInvariant();
                if (name is "item" or "entry")
                {
                    inItem = true;
                    title = link = enclosure = guid = null;
                    size = null;
                    pub = null;
                    curEl = null;
                    continue;
                }
                if (!inItem) continue;
                curEl = name;
                if (name == "enclosure")
                {
                    var u = reader.GetAttribute("url");
                    if (!string.IsNullOrWhiteSpace(u)) enclosure = u;
                    if (long.TryParse(reader.GetAttribute("length"), out var l) && l > 0) size = l;
                }
                else if (name == "link")
                {
                    var href = reader.GetAttribute("href");
                    var rel = reader.GetAttribute("rel");
                    if (!string.IsNullOrWhiteSpace(href))
                    {
                        if (string.Equals(rel, "enclosure", StringComparison.OrdinalIgnoreCase)) enclosure = href;
                        else link ??= href;
                    }
                    if (long.TryParse(reader.GetAttribute("length"), out var l) && l > 0) size ??= l;
                }
            }
            else if (reader.NodeType == XmlNodeType.Text || reader.NodeType == XmlNodeType.CDATA)
            {
                if (!inItem || curEl is null) continue;
                string val = reader.Value;
                switch (curEl)
                {
                    case "title": title = (title ?? "") + val; break;
                    case "link": if (string.IsNullOrWhiteSpace(link)) link = val.Trim(); break;
                    case "guid":
                    case "id": guid = (guid ?? "") + val; break;
                    case "pubdate":
                    case "updated":
                        if (DateTimeOffset.TryParse(val.Trim(), out var dt)) pub = dt;
                        break;
                    case "contentlength":
                        if (long.TryParse(val.Trim(), out var cl) && cl > 0) size ??= cl;
                        break;
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                string name = reader.LocalName.ToLowerInvariant();
                if (name is "item" or "entry" && inItem) Flush();
                else if (name == curEl) curEl = null;
            }
        }
        return list;
    }

    public static void ValidateRegex(string pattern, string label)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"{label} is not a valid regex: {ex.Message}", ex);
        }
        catch (NotSupportedException ex)
        {
            throw new ArgumentException($"{label} uses a pattern construct not supported by non-backtracking safety mode: {ex.Message}", ex);
        }
    }

    private RssPollResult RecordError(string feedId, string err)
    {
        lock (_lock)
        {
            var f = _data.Feeds.FirstOrDefault(x => x.Id == feedId);
            if (f is not null)
            {
                f.LastCheckedUtc = DateTimeOffset.UtcNow;
                f.LastError = err;
                SaveLocked();
            }
        }
        return new RssPollResult(feedId, [], [], err);
    }

    private RssStoreData Load()
    {
        if (!File.Exists(_storePath)) return new RssStoreData();
        try
        {
            var json = File.ReadAllText(_storePath);
            return JsonSerializer.Deserialize<RssStoreData>(json) ?? new RssStoreData();
        }
        catch
        {
            return new RssStoreData();
        }
    }

    private void SaveLocked()
    {
        var tmp = _storePath + ".tmp";
        var json = JsonSerializer.Serialize(_data, JsonOpts);
        File.WriteAllText(tmp, json);
        if (File.Exists(_storePath))
            File.Replace(tmp, _storePath, null);
        else
            File.Move(tmp, _storePath);
    }

    private static RssFeedSubscription CloneFeed(RssFeedSubscription f) => new()
    {
        Id = f.Id,
        Name = f.Name,
        Url = f.Url,
        Enabled = f.Enabled,
        CheckIntervalMinutes = f.CheckIntervalMinutes,
        LastCheckedUtc = f.LastCheckedUtc,
        LastError = f.LastError,
        SeenIds = [.. f.SeenIds]
    };

    private static RssRule CloneRule(RssRule r) => new()
    {
        Id = r.Id,
        Name = r.Name,
        FeedId = r.FeedId,
        IncludeRegex = r.IncludeRegex,
        ExcludeRegex = r.ExcludeRegex,
        SaveDirectory = r.SaveDirectory,
        Category = r.Category,
        AddPaused = r.AddPaused,
        Enabled = r.Enabled
    };
}
