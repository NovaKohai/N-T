using System.Net;
using System.Net.Sockets;
using System.Text;
using NT.Core;
using NT.Torrent;

static class ProTorrentTests
{
    static void Check(bool cond, string msg)
    {
        if (!cond) throw new Exception("ProTorrentTests failed: " + msg);
    }

    public static Task IpBlocklistTest()
    {
        string sample = """
            # Comment line
            ; Another comment
            TrackerRange:10.20.30.0-10.20.30.255
            192.168.50.0/24
            2001:db8:abcd::/48
            203.0.113.77
            """;
        var bl = IpBlocklist.Parse(sample);
        Check(bl.RuleCount == 4, $"Expected 4 merged rules, got {bl.RuleCount}");
        Check(bl.IsBlocked(IPAddress.Parse("10.20.30.42")), "P2P range blocked");
        Check(bl.IsBlocked(IPAddress.Parse("192.168.50.255")), "CIDR IPv4 blocked");
        Check(bl.IsBlocked(IPAddress.Parse("::ffff:192.168.50.10")), "IPv4-mapped IPv6 normalized and blocked");
        Check(bl.IsBlocked(IPAddress.Parse("2001:db8:abcd::1234")), "IPv6 CIDR blocked");
        Check(bl.IsBlocked(IPAddress.Parse("203.0.113.77")), "Single IP blocked");
        Check(!bl.IsBlocked(IPAddress.Parse("8.8.8.8")), "Public DNS IP not blocked");
        Check(!bl.IsBlocked(IPAddress.Parse("2001:db8:9999::1")), "Unlisted IPv6 not blocked");

        var merged = IpBlocklist.Parse("1.1.1.0/25\n1.1.1.128/25");
        Check(merged.RuleCount == 1 && merged.IsBlocked(IPAddress.Parse("1.1.1.200")), "Adjacent CIDR blocks merged");
        return Task.CompletedTask;
    }

    public static async Task RssFeedAndRulesTest(Func<string, string> dirFn)
    {
        var state = dirFn("rss-state");
        var rss = new TorrentRssService(state);

        bool threwRegex = false;
        try { TorrentRssService.ValidateRegex("[invalid(", "Include"); }
        catch (ArgumentException) { threwRegex = true; }
        Check(threwRegex, "Invalid regex rejected");

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        using var srv = new HttpListener();
        srv.Prefixes.Add($"http://127.0.0.1:{port}/");
        srv.Start();
        _ = Task.Run(async () =>
        {
            while (srv.IsListening)
            {
                HttpListenerContext c;
                try { c = await srv.GetContextAsync(); } catch { return; }
                string p = c.Request.Url!.AbsolutePath;
                if (p == "/ssrf")
                {
                    c.Response.StatusCode = 302;
                    c.Response.RedirectLocation = "http://169.254.169.254/latest/meta-data/";
                }
                else if (p == "/xxe")
                {
                    var bytes = Encoding.UTF8.GetBytes("""<!DOCTYPE a [<!ENTITY b SYSTEM "file:///C:/Windows/win.ini">]><rss><channel><item><title>&b;</title><link>https://example.com/a.torrent</link></item></channel></rss>""");
                    c.Response.ContentType = "application/xml";
                    await c.Response.OutputStream.WriteAsync(bytes);
                }
                else
                {
                    var bytes = Encoding.UTF8.GetBytes("""
                        <?xml version="1.0" encoding="utf-8"?>
                        <rss version="2.0"><channel><title>Linux Releases</title>
                          <item>
                            <title>Ubuntu 24.04 x64 Desktop</title>
                            <guid>rel-1</guid>
                            <enclosure url="https://releases.example.org/ubuntu-24.04.torrent" length="4096" type="application/x-bittorrent" />
                          </item>
                          <item>
                            <title>Ubuntu 24.10 Alpha Test</title>
                            <guid>rel-2</guid>
                            <link>magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&amp;dn=Alpha</link>
                          </item>
                        </channel></rss>
                        """);
                    c.Response.ContentType = "application/rss+xml";
                    await c.Response.OutputStream.WriteAsync(bytes);
                }
                c.Response.Close();
            }
        });

        var goodFeed = rss.AddOrUpdateFeed(new RssFeedSubscription { Name = "Linux", Url = $"http://127.0.0.1:{port}/feed" });
        rss.AddOrUpdateRule(new RssRule { Name = "Ubuntu Stable", FeedId = goodFeed.Id, IncludeRegex = "Ubuntu.*x64", ExcludeRegex = "Alpha" });

        var poll1 = await rss.PollFeedAsync(goodFeed.Id, allowLoopbackForTesting: true);
        Check(poll1.Error is null && poll1.Items.Count == 2, $"Expected 2 RSS items, error={poll1.Error}");
        Check(poll1.MatchedForAutoAdd.Count == 1 && poll1.MatchedForAutoAdd[0].Item.Id == "rel-1", "Rule matched stable x64 and excluded Alpha");

        var poll2 = await rss.PollFeedAsync(goodFeed.Id, allowLoopbackForTesting: true);
        Check(poll2.MatchedForAutoAdd.Count == 0 && poll2.Items.Any(i => i.Id == "rel-1" && i.AlreadySeen), "Seen guid skipped on second poll");

        var ssrfFeed = rss.AddOrUpdateFeed(new RssFeedSubscription { Name = "SSRF", Url = $"http://127.0.0.1:{port}/ssrf" });
        var pollSsrf = await rss.PollFeedAsync(ssrfFeed.Id, allowLoopbackForTesting: true);
        Check(!string.IsNullOrEmpty(pollSsrf.Error), "RSS SSRF redirect blocked");

        var xxeFeed = rss.AddOrUpdateFeed(new RssFeedSubscription { Name = "XXE", Url = $"http://127.0.0.1:{port}/xxe" });
        var pollXxe = await rss.PollFeedAsync(xxeFeed.Id, allowLoopbackForTesting: true);
        Check(!string.IsNullOrEmpty(pollXxe.Error), "RSS DTD/XXE rejected cleanly");

        var rss2 = new TorrentRssService(state);
        Check(rss2.Feeds.Any(f => f.Id == goodFeed.Id && f.SeenIds.Contains("rel-1")), "RSS state persisted");
    }

    public static async Task QueueForceRecheckMoveStorageCreatorAndBansTest(
        Func<string, string> dirFn,
        Func<int, TorrentServiceOptions> optFn,
        Func<(string Dir, string Parent, byte[] Torrent, string Name)> makePayloadFn,
        Func<string, (string Dir, string Parent, byte[] Torrent, string Name)> makeNamedFn,
        Func<(string Dir, string Parent, byte[] Torrent, string Name), Task<(TorrentService Seeder, TorrentJob SeedJob, IPEndPoint Ep)>> startSeederFn,
        Func<TorrentService, string, int, Task> waitDoneFn,
        Func<Func<bool>, string, int, Task> waitFn,
        Action<string, string, string, string[]> verifyFilesFn)
    {
        // 1. ParseMagnetWebSeeds strips SSRF targets cleanly
        var ws = TorrentValidator.ParseMagnetWebSeeds(
            "magnet:?xt=urn:btih:" + new string('a', 40) +
            "&ws=https%3A%2F%2Fcdn.example%2Ffile.iso&ws=http%3A%2F%2F169.254.169.254%2Fmeta&as=http%3A%2F%2F127.0.0.1%3A9000%2Fx",
            allowLoopbackForTesting: false);
        Check(ws.Count == 1 && ws[0].AbsoluteUri == "https://cdn.example/file.iso", "ParseMagnetWebSeeds kept only safe remote HTTP(S) WebSeed");

        // 2. TorrentCreator + Private torrent tracker protection
        var srcDir = dirFn("creator-src");
        Directory.CreateDirectory(srcDir);
        File.WriteAllBytes(Path.Combine(srcDir, "payload.bin"), new byte[64 * 1024]);
        var outTorrent = Path.Combine(dirFn("creator-out"), "signed.torrent");
        await TorrentService.CreateTorrentAsync(new CreateTorrentOptions(
            srcDir,
            outTorrent,
            Trackers: ["http://127.0.0.1:65501/announce"],
            PieceLengthBytes: 32768,
            IsPrivate: true,
            Comment: "N&T unit test",
            WebSeeds: ["https://cdn.example/base/"]));
        Check(File.Exists(outTorrent), "CreateTorrentAsync wrote .torrent file");

        var p1 = makePayloadFn();
        var (seeder1, _, ep1) = await startSeederFn(p1);
        await using var _s1 = seeder1;

        var p2 = makeNamedFn("SecondQueued");

        var state = dirFn("pro-state");
        var dl1 = dirFn("pro-dl1");
        var dl2 = dirFn("pro-dl2");

        var opts = optFn(0);
        opts.MaxActiveDownloads = 1;
        opts.DiskCacheMegabytes = 8;

        string id1;
        await using (var svc = await TorrentService.CreateAsync(state, opts))
        {
            // Private torrent rejects runtime tracker modifications
            var privJob = await svc.AddTorrentFileAsync(outTorrent, dl1, start: false);
            Check(privJob.IsPrivate && privJob.Comment == "N&T unit test" && privJob.PieceLength == 32768, "Created torrent metadata preserved");
            bool threwPrivate = false;
            try { await svc.AddTrackersAsync(privJob.Id, ["http://127.0.0.1:65502/announce"]); }
            catch (InvalidOperationException) { threwPrivate = true; }
            Check(threwPrivate, "Private torrent rejects tracker additions");
            await svc.RemoveAsync(privJob.Id, deleteFiles: false);

            // Queue limits (MaxActiveDownloads=1) + MoveToTopAsync + ForceStartAsync
            var job1 = await svc.AddTorrentFileAsync(p1.Torrent, dl1, start: true);
            id1 = job1.Id;
            var job2 = await svc.AddTorrentFileAsync(p2.Torrent, dl1, start: true);
            Check(svc.Get(job1.Id)!.State is "Downloading" or "Queued" or "Checking", "First job active in slot 1");
            Check(svc.Get(job2.Id)!.State == "Queued", $"Second job held in Queued by MaxActiveDownloads=1 (state={svc.Get(job2.Id)!.State})");

            await svc.MoveToTopAsync(job2.Id);
            Check(svc.Get(job2.Id)!.QueuePosition == 0 && svc.Get(id1)!.QueuePosition == 1, "MoveToTopAsync reordered QueuePosition");
            await svc.ForceStartAsync(id1);
            Check(svc.Get(id1)!.IsForceStarted, "ForceStartAsync bypassed queue slot");
            await svc.RemoveAsync(job2.Id, deleteFiles: true);

            // Category/tags, seed ratio limit, per-torrent rate limit, download & piece buckets
            await svc.SetCategoryAndTagsAsync(id1, "Linux", ["ISO", "64bit", "iso"]);
            await svc.SetSeedRatioLimitAsync(id1, 2.5);
            await svc.SetTorrentRateLimitsAsync(id1, 2 * 1024 * 1024, 512 * 1024);
            Check(await svc.AddPeerAsync(id1, ep1), "Added loopback seeder");

            await waitDoneFn(svc, id1, 45);
            verifyFilesFn(p1.Dir, dl1, p1.Name, ["a.bin", "sub/b.bin", "c.bin"]);

            var done = svc.Get(id1)!;
            Check(done.PieceCompletionBuckets is { Count: > 0 } && done.PieceCompletionBuckets.All(b => b == 100), "PieceCompletionBuckets 100% after completion");
            Check(done.Category == "Linux" && done.Tags?.Count == 2, "Category and deduplicated tags stored");
            Check(Math.Abs(done.SeedRatioLimit - 2.5) < 0.01 && done.MaxDownloadRate == 2 * 1024 * 1024, "Per-torrent limits stored");

            // Recheck test: corrupt 1 byte in a.bin, run RecheckAsync, then verify repair from seeder
            string aPath = Path.Combine(dl1, p1.Name, "a.bin");
            byte[] beforeCorrupt = File.ReadAllBytes(aPath);
            byte[] corrupted = (byte[])beforeCorrupt.Clone();
            corrupted[10] ^= 0xFF;
            File.WriteAllBytes(aPath, corrupted);

            await svc.RecheckAsync(id1);
            await svc.AddPeerAsync(id1, ep1);
            await waitFn(() =>
            {
                var snap = svc.Get(id1);
                if (snap is not { State: "Seeding" or "Completed", Progress: >= 100 } || !File.Exists(aPath))
                    return false;
                try { return File.ReadAllBytes(aPath).SequenceEqual(beforeCorrupt); }
                catch (IOException) { return false; }
            }, "recheck repaired corrupted byte from seeder", 45);

            // MoveStorage test
            await svc.MoveStorageAsync(id1, dl2);
            var moved = svc.Get(id1)!;
            Check(string.Equals(moved.SavePath, dl2, StringComparison.OrdinalIgnoreCase), "MoveStorage updated SavePath");
            Check(File.Exists(Path.Combine(dl2, p1.Name, "a.bin")) && !File.Exists(Path.Combine(dl1, p1.Name, "a.bin")), "Files moved cleanly to new directory");

            // Add/Remove tracker on public torrent
            await svc.AddTrackersAsync(id1, ["http://127.0.0.1:65499/announce"]);
            Check(svc.GetTrackers(id1).Any(t => t.Url == "http://127.0.0.1:65499/announce"), "Added tracker");
            Check(await svc.RemoveTrackerAsync(id1, "http://127.0.0.1:65499/announce"), "Removed tracker cleanly");
            Check(!svc.GetTrackers(id1).Any(t => t.Url == "http://127.0.0.1:65499/announce"), "Tracker absent after removal");

            // Ban peer IP & unban check
            await svc.BanPeerAsync("203.0.113.55");
            Check(svc.GetBannedPeers().Contains("203.0.113.55"), "Peer banned");
            Check(!await svc.AddPeerAsync(id1, new IPEndPoint(IPAddress.Parse("203.0.113.55"), 51413)), "Banned peer blocked upfront in AddPeerAsync");
        }

        // Verify persisted Pro fields survive restart
        await using (var svc2 = await TorrentService.CreateAsync(state, opts))
        {
            var r = svc2.Get(id1)!;
            Check(string.Equals(r.SavePath, dl2, StringComparison.OrdinalIgnoreCase), "Persisted new MoveStorage path");
            Check(r.Category == "Linux" && r.Tags?.Count == 2 && Math.Abs(r.SeedRatioLimit - 2.5) < 0.01, "Persisted category/tags/ratio limit");
            Check(svc2.GetBannedPeers().Contains("203.0.113.55"), "Persisted banned IP list");
            Check(await svc2.UnbanPeerAsync("203.0.113.55"), "Unbanned IP");
        }
    }
}
