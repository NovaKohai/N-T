using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using MonoTorrent;
using MonoTorrent.BEncoding;
using NT.Core;
using NT.Tests;
using NT.Torrent;

var root = Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "hermes", "cache", "scratch"), "ndm-torrent-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var failures = new List<string>(); var passed = 0;
var tests = new (string Name, Func<Task> Run)[]
{
    ("download via direct loopback peer, exact SHA-256, snapshot fields", Download),
    ("pause/resume keeps data and completes", PauseResume),
    ("skipped file stays absent, others verified", SkipFile),
    ("magnet parse validation errors", MagnetValidation),
    ("torrent file validation: garbage, oversize, traversal names", TorrentValidation),
    ("final-path guard rejects escapes and sibling prefixes", PathGuard),
    ("disk space validation rejects oversized requirements and accepts valid sizes", DiskSpaceTest),
    ("persistence restores paused with priorities, resumes via fast-resume", Persistence),
    ("remove with and without deleteFiles", Remove),
    ("rate limit, connection, port, discovery and encryption setters", Setters),
    ("download rate limit actually throttles", Throttle),
    ("limited: pausing one torrent does not stall another", PauseOtherLimited),
    ("Changed event, duplicate add, safe/idempotent disposal", Lifecycle),
    ("magnet resolves via ut_metadata from loopback seeder and downloads", MagnetLoopback),
    ("magnet metadata fetch times out when nobody has it", MagnetTimeout),
    ("peer connections tunnel through SOCKS5 (auth) and download exactly", ProxyPeersSocks),
    ("peer connections tunnel through HTTP CONNECT", ProxyPeersConnect),
    ("proxy settings apply live; bad proxy login fails the peer, no direct fallback", ProxyLiveAndDenied),
    ("HTTP tracker announce goes through the tracker proxy", ProxyTracker),
    ("remove reports deleted and locked files", RemoveReport),
    ("batch priority and sequential toggle", BatchPriorityAndSequential),
    ("tracker and peer telemetry", TrackerAndPeerTelemetry),
    ("force reannounce: executes tracker announce, respects cooldown and min_interval", ForceReannounce),
    ("disabled proxy option is ignored even with unreachable proxy host/port", DisabledProxyIgnored),
    ("IP blocklist CIDR and P2P parsing with IPv4-mapped normalization", ProTorrentTests.IpBlocklistTest),
    ("torrent RSS feed polling, regex rules, SSRF and XXE rejection", () => ProTorrentTests.RssFeedAndRulesTest(Dir)),
    ("pro torrent engine: active queue, ForceStart, recheck, MoveStorage, creator, trackers, bans", () => ProTorrentTests.QueueForceRecheckMoveStorageCreatorAndBansTest(Dir, Loopback, MakePayload, MakePayloadNamed, StartSeeder, WaitDone, Wait, VerifyFiles)),
};
var filter = args.FirstOrDefault();
foreach (var test in tests.Where(t => filter == null || filter.Split('|').Any(f => t.Name.Contains(f, StringComparison.OrdinalIgnoreCase))))
{
    var clock = Stopwatch.StartNew();
    try { await test.Run(); passed++; Console.WriteLine($"PASS {test.Name} ({clock.ElapsedMilliseconds} ms)"); }
    catch (Exception ex) { failures.Add(test.Name); Console.WriteLine($"FAIL {test.Name}: {ex}"); }
}
Console.WriteLine($"RESULT {passed}/{passed + failures.Count} passed; {failures.Count} failed");
Console.WriteLine($"Artifacts: {root}");
if (failures.Count == 0) try { Directory.Delete(root, true); } catch { }
return failures.Count == 0 ? 0 : 1;

// ---------------------------------------------------------------- helpers
void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
async Task Wait(Func<bool> condition, string message, int seconds = 30)
{
    var clock = Stopwatch.StartNew();
    while (!condition())
    {
        if (clock.Elapsed > TimeSpan.FromSeconds(seconds)) throw new TimeoutException(message);
        await Task.Delay(25);
    }
}
async Task ThrowsAsync<T>(Func<Task> action, string what) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    catch (Exception ex) { throw new Exception($"{what}: expected {typeof(T).Name}, got {ex.GetType().Name}: {ex.Message}"); }
    throw new Exception($"{what}: expected {typeof(T).Name}, nothing thrown");
}
int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }
string Dir(string label) { var d = Path.Combine(root, label + "-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(d); return d; }
string Sha(string path)
{
    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    return Convert.ToHexString(SHA256.HashData(fs));
}
TorrentServiceOptions Loopback(int rate = 0) => new()
{
    ListenPort = FreePort(), ListenAddress = IPAddress.Loopback, EnableDht = false, EnableLsd = false,
    EnablePortForwarding = false, MaxDownloadRate = rate,
};

// Payload (multi-file, pieces divide every file size so skipping a file cannot touch it via shared pieces).
(string Dir, string Parent, byte[] Torrent, string Name) MakePayload()
{
    var parent = Dir("src"); var payload = Path.Combine(parent, "NeoPack"); Directory.CreateDirectory(Path.Combine(payload, "sub"));
    var rng = new Random(12345);
    foreach (var (rel, size) in new[] { ("a.bin", 1 << 20), ("sub/b.bin", 1 << 20), ("c.bin", 1 << 19) })
    { var b = new byte[size]; rng.NextBytes(b); File.WriteAllBytes(Path.Combine(payload, rel), b); }
    var creator = new TorrentCreator();
    var bytes = creator.CreateAsync(new TorrentFileSource(payload)).GetAwaiter().GetResult().Encode();
    var t = Torrent.Load(bytes);
    Check((1 << 19) % t.PieceLength == 0, "fixture piece length must divide file sizes, got " + t.PieceLength);
    return (payload, parent, bytes, "NeoPack");
}

async Task<(TorrentService Seeder, TorrentJob SeedJob, IPEndPoint Ep)> StartSeeder((string Dir, string Parent, byte[] Torrent, string Name) p)
{
    var opt = Loopback();
    var seeder = await TorrentService.CreateAsync(Dir("seedstate"), opt);
    var job = await seeder.AddTorrentFileAsync(p.Torrent, p.Parent);
    await Wait(() => seeder.Get(job.Id)!.State == "Seeding", "seeder did not reach Seeding (state " + seeder.Get(job.Id)!.State + ")");
    return (seeder, job, new IPEndPoint(IPAddress.Loopback, opt.ListenPort));
}

async Task WaitDone(TorrentService s, string id, int seconds = 40)
{
    await Wait(() => s.Get(id)!.State is "Seeding" or "Completed" or "Failed", "download did not finish; state=" + s.Get(id)!.State + " " + s.Get(id)!.Progress.ToString("0.0") + "%", seconds);
    var j = s.Get(id)!; Check(j.State != "Failed", "download failed: " + j.Error);
}

void VerifyFiles(string payload, string downloadRoot, string name, params string[] rels)
{
    foreach (var rel in rels)
        Check(Sha(Path.Combine(payload, rel)) == Sha(Path.Combine(downloadRoot, name, rel)), "SHA-256 mismatch for " + rel);
}

// ---------------------------------------------------------------- tests
async Task Download()
{
    var p = MakePayload(); var (seeder, seedJob, ep) = await StartSeeder(p);
    await using var _s = seeder;
    Check(seedJob.Id.Length == 40, "id should be hex info hash: " + seedJob.Id);
    await using var d = await TorrentService.CreateAsync(Dir("dlstate"), Loopback());
    var dl = Dir("dl");
    var job = await d.AddTorrentFileAsync(p.Torrent, dl);
    Check(job.Id == seedJob.Id && job.Name == p.Name && job.TotalBytes == (1 << 20) * 2 + (1 << 19) && job.Files.Count == 3, "initial snapshot");
    Check(await d.AddPeerAsync(job.Id, ep), "AddPeer returned false");
    await WaitDone(d, job.Id);
    var done = d.Get(job.Id)!;
    Check(done.Progress == 100 && done.DownloadedBytes == done.TotalBytes && done.Files.All(f => f.Progress == 100 && f.Selected), "progress");
    Check(done.Error == null, "no error");
    VerifyFiles(p.Dir, dl, p.Name, "a.bin", "sub/b.bin", "c.bin");
    Check(done.Files.All(f => f.FullPath.StartsWith(dl, StringComparison.OrdinalIgnoreCase)), "paths inside save dir");
    await Wait(() => seeder.Get(seedJob.Id)!.Ratio > 0.5, "seeder ratio should rise, got " + seeder.Get(seedJob.Id)!.Ratio);
    Console.WriteLine($"    seeder ratio {seeder.Get(seedJob.Id)!.Ratio:0.00}, state {done.State}");
}

async Task PauseResume()
{
    var p = MakePayload(); var (seeder, _, ep) = await StartSeeder(p);
    await using var _s = seeder;
    await using var d = await TorrentService.CreateAsync(Dir("dlstate"), Loopback(rate: 512 * 1024));
    var dl = Dir("dl");
    var job = await d.AddTorrentFileAsync(p.Torrent, dl);
    await d.AddPeerAsync(job.Id, ep);
    await Wait(() => d.Get(job.Id)!.DownloadedBytes > 200_000, "no progress before pause");
    await d.PauseAsync(job.Id);
    var paused = d.Get(job.Id)!;
    Check(paused.State == "Paused", "state after pause: " + paused.State);
    await Task.Delay(800);
    var later = d.Get(job.Id)!;
    Check(later.DownloadedBytes == paused.DownloadedBytes && later.DownloadSpeed == 0, $"progress moved while paused {paused.DownloadedBytes}->{later.DownloadedBytes}");
    Check(later.DownloadedBytes < later.TotalBytes, "finished before pause could be tested");
    await d.ResumeAsync(job.Id);
    await d.AddPeerAsync(job.Id, ep);
    await WaitDone(d, job.Id, 60);
    VerifyFiles(p.Dir, dl, p.Name, "a.bin", "sub/b.bin", "c.bin");
}

async Task SkipFile()
{
    var p = MakePayload(); var (seeder, _, ep) = await StartSeeder(p);
    await using var _s = seeder;
    await using var d = await TorrentService.CreateAsync(Dir("dlstate"), Loopback());
    var dl = Dir("dl");
    var job = await d.AddTorrentFileAsync(p.Torrent, dl, start: false);
    var skipIdx = job.Files.Single(f => f.Path.Replace('\\', '/') == "sub/b.bin").Index;
    await d.SkipFileAsync(job.Id, skipIdx);
    var j2 = d.Get(job.Id)!;
    Check(!j2.Files[skipIdx].Selected && j2.SelectedBytes == j2.TotalBytes - (1 << 20), "selection reflected in snapshot");
    await d.ResumeAsync(job.Id);
    await d.AddPeerAsync(job.Id, ep);
    await WaitDone(d, job.Id);
    var done = d.Get(job.Id)!;
    Check(done.Progress == 100 && done.DownloadedBytes == done.TotalBytes - (1 << 20), $"selected progress {done.Progress}, downloaded {done.DownloadedBytes}");
    VerifyFiles(p.Dir, dl, p.Name, "a.bin", "c.bin");
    Check(!File.Exists(Path.Combine(dl, p.Name, "sub", "b.bin")), "skipped file must be absent");
    await ThrowsAsync<ArgumentOutOfRangeException>(() => d.SetFilePriorityAsync(job.Id, 99, FilePriority.High), "bad file index");
}

async Task MagnetValidation()
{
    await using var d = await TorrentService.CreateAsync(Dir("st"), Loopback());
    var save = Dir("dl");
    var bad = new[]
    {
        "", "   ", "http://example.com/a.torrent", "https://x/y?xt=urn:btih:" + new string('a', 40), "ftp://x", "file:///c:/a.torrent",
        "magnet:", "magnet:?dn=nohash", "magnet:?xt=urn:btih:zzzz", "magnet:?xt=urn:btih:abc", "magnet:?xt=urn:sha1:" + new string('a', 40),
        "magnet:?xt=urn:btih:" + new string('a', 40) + "\n&dn=x", "magnet:?xt=urn:btih:" + new string('a', 40) + "&dn=" + new string('x', 9000),
        "javascript:alert(1)", "C:\\evil.torrent",
    };
    foreach (var m in bad)
        await ThrowsAsync<TorrentRejectedException>(() => d.AddMagnetAsync(m, save, TimeSpan.FromSeconds(1)), "magnet '" + (m.Length > 40 ? m[..40] + "..." : m) + "'");
    await ThrowsAsync<TorrentRejectedException>(() => d.AddMagnetAsync("magnet:?xt=urn:btih:" + new string('a', 40), "", TimeSpan.FromSeconds(1)), "empty save dir");
    await ThrowsAsync<TorrentRejectedException>(() => d.FetchMetadataAsync("http://x", TimeSpan.FromSeconds(1)), "fetch non-magnet");
    var ok = TorrentValidator.ParseMagnet("magnet:?xt=urn:btih:" + new string('a', 40) + "&dn=Test&tr=udp%3A%2F%2Ftracker.invalid%3A1%2Fannounce");
    Check(ok.Name == "Test" && ok.AnnounceUrls.Count == 1, "valid magnet parsed");
    var reordered = TorrentValidator.ParseMagnet("magnet:?dn=Reordered+Name&tr=udp%3A%2F%2Ftracker.invalid%3A1%2Fannounce&xt=urn:btih:" + new string('b', 40));
    Check(reordered.Name == "Reordered Name" && reordered.AnnounceUrls.Count == 1, "reordered magnet parsed");
    var b32 = TorrentValidator.ParseMagnet("magnet:?xt=urn:btih:YEX6DQDLXISUVHOJ6UM7GNJYBXA7OTBY&dn=Base32");
    Check(b32.Name == "Base32", "base32 magnet parsed");
    Check(d.List().Count == 0, "nothing added");
}

byte[] Crafted(string name, string[]? path, bool multi = true)
{
    var info = new BEncodedDictionary { ["name"] = (BEncodedString)name, ["piece length"] = (BEncodedNumber)16384, ["pieces"] = (BEncodedString)new byte[20] };
    if (multi)
    {
        var l = new BEncodedList(); foreach (var s in path!) l.Add((BEncodedString)s);
        info["files"] = new BEncodedList { new BEncodedDictionary { ["length"] = (BEncodedNumber)100, ["path"] = l } };
    }
    else info["length"] = (BEncodedNumber)100;
    return new BEncodedDictionary { ["info"] = info }.Encode();
}

async Task TorrentValidation()
{
    await using var d = await TorrentService.CreateAsync(Dir("st"), Loopback());
    var parent = Dir("sandbox"); var save = Path.Combine(parent, "save"); Directory.CreateDirectory(save);
    var cases = new (string Label, byte[] Data)[]
    {
        ("garbage", new byte[] { 1, 2, 3, 4 }), ("empty", []), ("not bencode text", "hello world"u8.ToArray()),
        ("file path ..", Crafted("ok", new[] { "..", "evil.txt" })),
        ("file path deep ..", Crafted("ok", new[] { "a", "..", "..", "evil.txt" })),
        ("file path absolute", Crafted("ok", new[] { "C:\\evil.txt" })),
        ("file path slash ..", Crafted("ok", new[] { "a/../../evil.txt" })),
        ("name ..", Crafted("..", new[] { "x.txt" })),
        ("name ../../evil", Crafted("../../evil", new[] { "x.txt" })),
        ("name absolute", Crafted("C:\\Windows\\x", new[] { "x.txt" })),
        ("single-file name with ..\\", Crafted("..\\evil.bin", null, false)),
        ("single-file name ..", Crafted("..", null, false)),
        ("stream/colon name", Crafted("ok", new[] { "a.txt:ads" })),
        ("reserved device name", Crafted("ok", new[] { "CON" })),
        ("reserved device with ext", Crafted("ok", new[] { "nul.txt" })),
        ("trailing dot", Crafted("ok", new[] { "a." })),
    };
    foreach (var (label, data) in cases)
        await ThrowsAsync<TorrentRejectedException>(() => d.AddTorrentFileAsync(data, save), label);
    // oversize
    d.MaxTorrentFileBytes = 1000;
    var big = Path.Combine(parent, "big.torrent"); File.WriteAllBytes(big, new byte[5000]);
    await ThrowsAsync<TorrentRejectedException>(() => d.AddTorrentFileAsync(big, save), "oversize file (by length, before reading)");
    await ThrowsAsync<TorrentRejectedException>(() => d.AddTorrentFileAsync(new byte[5000], save), "oversize bytes");
    await ThrowsAsync<FileNotFoundException>(() => d.AddTorrentFileAsync(Path.Combine(parent, "missing.torrent"), save), "missing file");
    d.MaxTorrentFileBytes = TorrentValidator.DefaultMaxTorrentFileBytes;
    Check(d.List().Count == 0, "no malicious torrent was added");
    Check(Directory.GetFileSystemEntries(parent).Select(Path.GetFileName).OrderBy(x => x).SequenceEqual(new[] { "big.torrent", "save" }), "nothing escaped into sandbox parent");
    Check(Directory.GetFileSystemEntries(save).Length == 0, "nothing created in save dir");
    // a legitimate crafted torrent is accepted by validator
    TorrentValidator.LoadTorrent(Crafted("fine name", new[] { "dir", "file.txt" }));
}

Task PathGuard()
{
    var r = Path.Combine(root, "guard"); 
    Check(TorrentValidator.IsInside(r, Path.Combine(r, "a", "b.txt")), "child inside");
    Check(!TorrentValidator.IsInside(r, r), "root itself is not a file target");
    Check(!TorrentValidator.IsInside(r, Path.Combine(r, "..", "x.txt")), "dotdot escape");
    Check(!TorrentValidator.IsInside(r, r + "-sibling" + Path.DirectorySeparatorChar + "x.txt"), "sibling with common prefix");
    Check(!TorrentValidator.IsInside(r, Path.Combine(Path.GetPathRoot(r)!, "evil.txt")), "drive root");
    return Task.CompletedTask;
}

Task DiskSpaceTest()
{
    var r = Path.Combine(root, "space");
    Directory.CreateDirectory(r);
    TorrentValidator.EnsureDiskSpace(r, 0);
    TorrentValidator.EnsureDiskSpace(r, 1024);
    bool threw = false;
    try { TorrentValidator.EnsureDiskSpace(r, 10_000_000_000_000_000L); }
    catch (DiskSpaceException) { threw = true; }
    Check(threw, "TorrentValidator.EnsureDiskSpace throws on huge requirement");
    return Task.CompletedTask;
}

async Task Persistence()
{
    var p = MakePayload(); var (seeder, _, ep) = await StartSeeder(p);
    await using var _s = seeder;
    var state = Dir("dlstate"); var dl = Dir("dl");
    string id; TorrentJob before;
    var opt = Loopback(rate: 512 * 1024);
    await using (var d = await TorrentService.CreateAsync(state, opt))
    {
        var job = await d.AddTorrentFileAsync(p.Torrent, dl); id = job.Id;
        var cIdx = job.Files.Single(f => f.Path == "c.bin").Index;
        await d.SetFilePriorityAsync(id, cIdx, FilePriority.High);
        await d.SetSequentialAsync(id, true);
        Check(d.Get(id)!.IsSequential, "sequential set");
        await d.AddPeerAsync(id, ep);
        await Wait(() => d.Get(id)!.DownloadedBytes > 200_000, "no progress");
        await d.PauseAsync(id);
        before = d.Get(id)!;
        Check(before.Files[cIdx].Priority == FilePriority.High, "priority set");
    }
    Check(File.Exists(Path.Combine(state, "torrents.json")) && File.Exists(Path.Combine(state, "torrents", id + ".torrent")), "state files written");
    await using (var d2 = await TorrentService.CreateAsync(state, Loopback()))
    {
        Check(d2.RestoreWarnings.Count == 0, "no restore warnings: " + string.Join(";", d2.RestoreWarnings));
        var r = d2.Get(id) ?? throw new Exception("torrent not restored");
        Check(r.State == "Paused", $"restored paused, got {r.State} progress={r.Progress} dl={r.DownloadedBytes}/{r.TotalBytes} before={before.DownloadedBytes} files=" + string.Join(",", r.Files.Select(f => f.DownloadedBytes)));
        Check(r.Name == before.Name && r.TotalBytes == before.TotalBytes, "restored metadata");
        Check(r.DownloadedBytes == before.DownloadedBytes, $"restored progress {r.DownloadedBytes} vs {before.DownloadedBytes}");
        Check(r.Files.Select(f => f.Priority).SequenceEqual(before.Files.Select(f => f.Priority)), "restored priorities");
        Check(r.IsSequential, "restored sequential");
        await Task.Delay(500);
        Check(d2.Get(id)!.State == "Paused", "must not auto-start");
        await d2.ResumeAsync(id);
        await d2.AddPeerAsync(id, ep);
        await WaitDone(d2, id, 60);
        VerifyFiles(p.Dir, dl, p.Name, "a.bin", "sub/b.bin", "c.bin");
    }
    // completed torrent restored as Completed (not auto-seeding), and re-verifies from disk on resume with no peers.
    await using var d3 = await TorrentService.CreateAsync(state, Loopback());
    var c = d3.Get(id)!;
    Check(c.State == "Completed" && c.Progress == 100, $"completed restore: {c.State} {c.Progress}");
    await d3.ResumeAsync(id);
    await Wait(() => d3.Get(id)!.State == "Seeding", "resume of complete torrent should verify and seed; state=" + d3.Get(id)!.State);
}

async Task Remove()
{
    var p = MakePayload(); var (seeder, _, ep) = await StartSeeder(p);
    await using var _s = seeder;
    await using var d = await TorrentService.CreateAsync(Dir("dlstate"), Loopback());
    // keep files
    var keep = Dir("dl-keep");
    var j1 = await d.AddTorrentFileAsync(p.Torrent, keep); await d.AddPeerAsync(j1.Id, ep); await WaitDone(d, j1.Id);
    await d.RemoveAsync(j1.Id, deleteFiles: false);
    Check(d.Get(j1.Id) == null && d.List().Count == 0, "removed from list");
    Check(File.Exists(Path.Combine(keep, p.Name, "a.bin")), "files kept when deleteFiles=false");
    await ThrowsAsync<KeyNotFoundException>(() => d.RemoveAsync(j1.Id, false), "remove unknown");
    // delete files, plus a foreign file must survive and keep its folder
    var del = Dir("dl-del");
    var j2 = await d.AddTorrentFileAsync(p.Torrent, del); await d.AddPeerAsync(j2.Id, ep); await WaitDone(d, j2.Id);
    var foreign = Path.Combine(del, p.Name, "notes.txt"); File.WriteAllText(foreign, "mine");
    await d.RemoveAsync(j2.Id, deleteFiles: true);
    Check(!File.Exists(Path.Combine(del, p.Name, "a.bin")) && !File.Exists(Path.Combine(del, p.Name, "sub", "b.bin")) && !File.Exists(Path.Combine(del, p.Name, "c.bin")), "torrent files deleted");
    Check(File.Exists(foreign), "foreign file untouched");
    Check(!Directory.Exists(Path.Combine(del, p.Name, "sub")), "empty subfolder removed");
    Check(Directory.Exists(del), "save dir itself kept");
    // clean-case: delete removes the empty containing folder; state no longer lists it
    var del2 = Dir("dl-del2");
    var j3 = await d.AddTorrentFileAsync(p.Torrent, del2); await d.AddPeerAsync(j3.Id, ep); await WaitDone(d, j3.Id);
    await d.RemoveAsync(j3.Id, true);
    Check(!Directory.Exists(Path.Combine(del2, p.Name)) && Directory.Exists(del2), "containing folder removed, save dir kept");
}

async Task Setters()
{
    var state = Dir("st");
    await using var d = await TorrentService.CreateAsync(state, Loopback());
    await d.SetRateLimitsAsync(123456, 65432);
    Check(d.Options.MaxDownloadRate == 123456 && d.Options.MaxUploadRate == 65432, "options reflect rates");
    Check(d.EffectiveRateLimits == (123456, 65432), "gates enforce rates; got " + d.EffectiveRateLimits);
    await d.SetRateLimitsAsync(0, 0);
    Check(d.EffectiveRateLimits == (0, 0), "unlimited");
    await d.SetMaxConnectionsAsync(77);
    Check(d.EngineSettingsView().Connections == 77, "max connections");
    var np = FreePort(); await d.SetListenPortAsync(np);
    Check(d.EngineSettingsView().Port == np && d.Options.ListenPort == np, "listen port");
    await d.SetDiscoveryAsync(dht: true, pex: false, lsd: true);
    var v2 = d.EngineSettingsView(); Check(v2.Dht && v2.Lsd && !d.Options.EnablePex, "discovery on");
    await d.SetDiscoveryAsync(false, true, false);
    var v3 = d.EngineSettingsView(); Check(!v3.Dht && !v3.Lsd && d.Options.EnablePex, "discovery off");
    await d.SetEncryptionAsync(TorrentEncryption.Required); Check(d.Options.Encryption == TorrentEncryption.Required, "encryption");
    await ThrowsAsync<ArgumentOutOfRangeException>(() => d.SetRateLimitsAsync(-1, 0), "negative rate");
    Check(d.EffectiveRateLimits == (0, 0), "rejected rate left gates untouched");
    await ThrowsAsync<ArgumentOutOfRangeException>(() => d.SetListenPortAsync(0), "port 0");
    await ThrowsAsync<ArgumentOutOfRangeException>(() => d.SetListenPortAsync(70000), "port 70000");
    await ThrowsAsync<ArgumentOutOfRangeException>(() => d.SetMaxConnectionsAsync(0), "zero connections");
    Check(d.EngineSettingsView().Port == np, "rejected change left settings untouched");
}

async Task Throttle()
{
    var p = MakePayload(); var (seeder, _, ep) = await StartSeeder(p);
    await using var _s = seeder;
    await using var d = await TorrentService.CreateAsync(Dir("dlstate"), Loopback(rate: 256 * 1024));
    var job = await d.AddTorrentFileAsync(p.Torrent, Dir("dl"));
    await d.AddPeerAsync(job.Id, ep);
    var clock = Stopwatch.StartNew();
    await Wait(() => d.Get(job.Id)!.DownloadedBytes >= 1_000_000, "limited download never reached 1 MB: " + d.Get(job.Id)!.DownloadedBytes);
    var t = clock.Elapsed.TotalSeconds;
    Console.WriteLine($"    1 MB at 256 KiB/s limit took {t:0.0}s");
    Check(t > 2.5 && t < 8, $"limit not enforced as expected: 1 MB in {t:0.0}s");
    await d.SetRateLimitsAsync(0, 0);
    await WaitDone(d, job.Id);
}

async Task PauseOtherLimited()
{
    var p = MakePayload(); var (seeder, _, ep) = await StartSeeder(p);
    await using var _s = seeder;
    var p2 = MakePayloadNamed("Second");
    var seeder2Opt = Loopback();
    await using var seeder2 = await TorrentService.CreateAsync(Dir("seed2state"), seeder2Opt);
    var sj2 = await seeder2.AddTorrentFileAsync(p2.Torrent, p2.Parent);
    await Wait(() => seeder2.Get(sj2.Id)!.State == "Seeding", "seeder2");
    var ep2 = new IPEndPoint(IPAddress.Loopback, seeder2Opt.ListenPort);
    await using var d = await TorrentService.CreateAsync(Dir("dlstate"), Loopback(rate: 512 * 1024));
    var a = await d.AddTorrentFileAsync(p.Torrent, Dir("dlA")); await d.AddPeerAsync(a.Id, ep);
    await Wait(() => d.Get(a.Id)!.DownloadedBytes > 100_000, "A no progress");
    await d.PauseAsync(a.Id);
    var b = await d.AddTorrentFileAsync(p2.Torrent, Dir("dlB")); await d.AddPeerAsync(b.Id, ep2);
    await WaitDone(d, b.Id, 30);
    Console.WriteLine("    second limited torrent finished after first was paused mid-transfer");
}

(string Dir, string Parent, byte[] Torrent, string Name) MakePayloadNamed(string name)
{
    var parent = Dir("srcN"); var payload = Path.Combine(parent, name); Directory.CreateDirectory(payload);
    var rng = new Random(Guid.NewGuid().GetHashCode());
    foreach (var f in new[] { "m.bin", "n.bin" }) { var b = new byte[512 * 1024]; rng.NextBytes(b); File.WriteAllBytes(Path.Combine(payload, f), b); }
    return (payload, parent, new TorrentCreator().CreateAsync(new TorrentFileSource(payload)).GetAwaiter().GetResult().Encode(), name);
}

async Task Lifecycle()
{
    var p = MakePayload();
    var d = await TorrentService.CreateAsync(Dir("st"), Loopback());
    int changed = 0; d.Changed += (_, _) => Interlocked.Increment(ref changed);
    d.Changed += (_, _) => throw new InvalidOperationException("subscriber failure must not escape");
    var job = await d.AddTorrentFileAsync(p.Torrent, Dir("dl"), start: false);
    await Wait(() => Volatile.Read(ref changed) > 0, "Changed not raised");
    await ThrowsAsync<InvalidOperationException>(() => d.AddTorrentFileAsync(p.Torrent, Dir("dl2"), start: false), "duplicate add");
    Check(d.List().Count == 1, "still one torrent");
    Check(d.Get("nope") == null, "unknown id => null");
    await d.DisposeAsync(); await d.DisposeAsync(); d.Dispose();
    await ThrowsAsync<ObjectDisposedException>(() => d.PauseAsync(job.Id), "use after dispose");
    Check(Throws(() => d.List()), "List after dispose throws");
    bool Throws(Action a) { try { a(); return false; } catch (ObjectDisposedException) { return true; } }
}

async Task MagnetLoopback()
{
    var p = MakePayload(); var (seeder, seedJob, ep) = await StartSeeder(p);
    await using var _s = seeder;
    await using var d = await TorrentService.CreateAsync(Dir("st"), Loopback());
    using var tracker = new LoopbackTracker(ep);
    var magnet = $"magnet:?xt=urn:btih:{seedJob.Id}&dn=ignored&tr={Uri.EscapeDataString(tracker.Url)}";
    var meta = await d.FetchMetadataAsync(magnet, TimeSpan.FromSeconds(30));
    Check(tracker.Hits > 0, "tracker was contacted");
    Check(meta.Id == seedJob.Id && meta.Name == p.Name && meta.Files.Count == 3 && meta.TotalBytes == seedJob.TotalBytes, "metadata fetched over ut_metadata");
    Check(meta.TorrentBytes is not null && meta.TorrentBytes.Length > 0, "torrent bytes included in metadata");
    var loaded = TorrentValidator.LoadTorrent(meta.TorrentBytes!);
    Check(loaded.Name == p.Name && loaded.Files.Count == 3, "torrent bytes load successfully");
    Check(d.List().Count == 0, "FetchMetadata does not add");
    var dl = Dir("dl");
    var job = await d.AddMagnetAsync(magnet, dl, TimeSpan.FromSeconds(30));
    Check(job.Id == seedJob.Id && job.Name == p.Name, "magnet job");
    await d.AddPeerAsync(job.Id, ep);
    await WaitDone(d, job.Id);
    VerifyFiles(p.Dir, dl, p.Name, "a.bin", "sub/b.bin", "c.bin");
}

async Task MagnetTimeout()
{
    await using var d = await TorrentService.CreateAsync(Dir("st"), Loopback());
    var clock = Stopwatch.StartNew();
    await ThrowsAsync<TimeoutException>(() => d.FetchMetadataAsync("magnet:?xt=urn:btih:" + new string('b', 40), TimeSpan.FromSeconds(1.5)), "timeout");
    Check(clock.Elapsed < TimeSpan.FromSeconds(10), "timeout should be prompt: " + clock.Elapsed);
    await ThrowsAsync<TimeoutException>(() => d.AddMagnetAsync("magnet:?xt=urn:btih:" + new string('c', 40), Dir("dl"), TimeSpan.FromSeconds(1)), "add timeout");
    Check(d.List().Count == 0, "nothing added after timeout");
    using var cts = new CancellationTokenSource(300);
    await ThrowsAsync<OperationCanceledException>(() => d.FetchMetadataAsync("magnet:?xt=urn:btih:" + new string('d', 40), TimeSpan.FromSeconds(30), cts.Token), "caller cancel");
}

// ---------------------------------------------------------------- proxy tests
TorrentServiceOptions Proxied(ProxyOptions? peers, ProxyOptions? trackers = null) { var o = Loopback(); o.PeerProxy = peers; o.TrackerProxy = trackers; return o; }

async Task ProxyDownload(FixtureProxy proxy, ProxyKind kind, bool auth)
{
    var p = MakePayload(); var (seeder, _, ep) = await StartSeeder(p);
    await using var _s = seeder;
    var opts = new ProxyOptions { Kind = kind, Host = "127.0.0.1", Port = proxy.Port, Username = auth ? "neo" : null, Password = auth ? "pw-123" : null };
    await using var d = await TorrentService.CreateAsync(Dir("dlstate"), Proxied(opts));
    var dl = Dir("dl");
    var job = await d.AddTorrentFileAsync(p.Torrent, dl);
    Check(await d.AddPeerAsync(job.Id, ep), "AddPeer returned false");
    await WaitDone(d, job.Id);
    VerifyFiles(p.Dir, dl, p.Name, "a.bin", "sub/b.bin", "c.bin");
    Check(proxy.Total > 0, "no connection reached the proxy");
    Check(proxy.Targets.All(t => t.EndsWith(":" + ep.Port, StringComparison.Ordinal)), "unexpected proxy targets: " + string.Join(",", proxy.Targets));
}
async Task ProxyPeersSocks()
{
    using var proxy = new FixtureProxy("neo", "pw-123");
    await ProxyDownload(proxy, ProxyKind.Socks5, true);
    Check(proxy.Socks > 0 && proxy.Connects == 0, "expected SOCKS5 tunnels only");
}
async Task ProxyPeersConnect()
{
    using var proxy = new FixtureProxy();
    await ProxyDownload(proxy, ProxyKind.Http, false);
    Check(proxy.Connects > 0 && proxy.Socks == 0, "expected CONNECT tunnels only");
}
async Task ProxyLiveAndDenied()
{
    var p = MakePayload(); var (seeder, _, ep) = await StartSeeder(p);
    await using var _s = seeder;
    using var proxy = new FixtureProxy("neo", "pw-123");
    var bad = new ProxyOptions { Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = proxy.Port, Username = "neo", Password = "wrong" };
    await using var d = await TorrentService.CreateAsync(Dir("dlstate"), Proxied(bad));
    var dl = Dir("dl");
    var job = await d.AddTorrentFileAsync(p.Torrent, dl);
    await d.AddPeerAsync(job.Id, ep);
    await Wait(() => proxy.Rejected > 0, "the proxy should have seen the bad login", 20);
    await Task.Delay(1500);
    Check(d.Get(job.Id)!.DownloadedBytes == 0, "a rejected proxy login must not fall back to a direct connection");
    // Fix the credentials live: the very same service then downloads through the proxy.
    var good = new ProxyOptions { Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = proxy.Port, Username = "neo", Password = "pw-123" };
    await d.UpdateOptionsAsync(o => o.PeerProxy = good);
    Check(d.PeerProxy is { } now && now.Password == "pw-123", "proxy option updated");
    await d.AddPeerAsync(job.Id, ep);
    await WaitDone(d, job.Id, 60);
    VerifyFiles(p.Dir, dl, p.Name, "a.bin", "sub/b.bin", "c.bin");
    Check(proxy.Socks > 0, "traffic went through the proxy after the live change");
}
async Task ProxyTracker()
{
    var p = MakePayload(); var (seeder, _, ep) = await StartSeeder(p);
    await using var _s = seeder;
    using var tracker = new LoopbackTracker(ep);   // answers every announce with the seeder as the one peer
    var bytes = (await new TorrentCreator { Announce = tracker.Url }.CreateAsync(new TorrentFileSource(p.Dir))).Encode();
    using var proxy = new FixtureProxy("neo", "pw");
    var opts = new ProxyOptions { Kind = ProxyKind.Http, Host = "127.0.0.1", Port = proxy.Port, Username = "neo", Password = "pw" };
    await using var d = await TorrentService.CreateAsync(Dir("dlstate"), Proxied(null, opts));
    var dl = Dir("dl");
    var job = await d.AddTorrentFileAsync(bytes, dl);
    await WaitDone(d, job.Id, 60);
    VerifyFiles(p.Dir, dl, p.Name, "a.bin", "sub/b.bin", "c.bin");
    Check(tracker.Hits > 0, "the tracker never saw an announce");
    var announce = new Uri(tracker.Url);
    Check(proxy.Forwarded > 0 && proxy.Targets.Any(t => t.StartsWith($"forward:127.0.0.1:{announce.Port}/announce", StringComparison.Ordinal)), "announce did not pass through the proxy: " + string.Join(",", proxy.Targets));
    Check(proxy.Connects == 0 && proxy.Socks == 0, "peer traffic stayed direct (peer scope is off)");
    Check(d.TrackerProxy is not null && d.PeerProxy is null, "scopes are independent");
}
async Task RemoveReport()
{
    var p = MakePayload(); var (seeder, _, ep) = await StartSeeder(p);
    await using var _s = seeder;
    await using var d = await TorrentService.CreateAsync(Dir("dlstate"), Loopback());
    var dl = Dir("dl");
    var job = await d.AddTorrentFileAsync(p.Torrent, dl); await d.AddPeerAsync(job.Id, ep); await WaitDone(d, job.Id);
    var outside = Path.Combine(Dir("other"), "keep.txt"); File.WriteAllText(outside, "mine");
    using var locked = new FileStream(Path.Combine(dl, p.Name, "c.bin"), FileMode.Open, FileAccess.Read, FileShare.Read);
    var report = await d.RemoveDetailedAsync(job.Id, deleteFiles: true);
    Check(report.Deleted == 2 && report.Failed == 1, $"expected 2 deleted and 1 locked, got {report}");
    Check(File.Exists(Path.Combine(dl, p.Name, "c.bin")) && File.Exists(outside), "locked and foreign files survive");
}

async Task BatchPriorityAndSequential()
{
    var p = MakePayload();
    await using var d = await TorrentService.CreateAsync(Dir("dlstate"), Loopback());
    var job = await d.AddTorrentFileAsync(p.Torrent, Dir("dl"), start: false);
    Check(!job.IsSequential, "starts non-sequential");
    await d.SetSequentialAsync(job.Id, true);
    Check(d.Get(job.Id)!.IsSequential, "sequential enabled");
    await d.SetSequentialAsync(job.Id, false);
    Check(!d.Get(job.Id)!.IsSequential, "sequential disabled");
    await d.SetFilesPriorityAsync(job.Id, new[] { 0, 2 }, FilePriority.Skip);
    var updated = d.Get(job.Id)!;
    Check(updated.Files[0].Priority == FilePriority.Skip && updated.Files[2].Priority == FilePriority.Skip, "batch skip applied");
    Check(updated.Files[1].Priority == FilePriority.Normal, "untouched file stays normal");
}

async Task TrackerAndPeerTelemetry()
{
    var p = MakePayload();
    var (seeder, seedJob, seedEp) = await StartSeeder(p);
    try
    {
        var dest = Dir("dst");
        var cState = Dir("clientstate");
        var client = await TorrentService.CreateAsync(cState, Loopback());
        try
        {
            var job = await client.AddTorrentFileAsync(p.Torrent, dest, start: true);
            var initialTrackers = client.GetTrackers(job.Id);
            Check(initialTrackers != null, "GetTrackers returns collection");
            var testTracker = new Uri("http://127.0.0.1:65500/announce");
            await client.AddTrackerAsync(job.Id, testTracker);
            var updatedTrackers = client.GetTrackers(job.Id);
            Check(updatedTrackers.Any(t => t.Url == testTracker.ToString()), "Added tracker appears in GetTrackers");

            Check(await client.AddPeerAsync(job.Id, seedEp), "AddPeerAsync should return true");
            await WaitDone(client, job.Id);

            var peers = await client.GetPeersAsync(job.Id);
            Check(peers != null, "GetPeersAsync returns list");
        }
        finally { await client.DisposeAsync(); }

        var clientRestored = await TorrentService.CreateAsync(cState, Loopback());
        try
        {
            var restoredTrackers = clientRestored.GetTrackers(seedJob.Id);
            Check(restoredTrackers.Any(t => t.Url == "http://127.0.0.1:65500/announce"), "Added tracker persisted across restore");
        }
        finally { await clientRestored.DisposeAsync(); }
    }
    finally { await seeder.DisposeAsync(); }
}

async Task ForceReannounce()
{
    var p = MakePayload();
    var (seeder, _, ep) = await StartSeeder(p);
    await using var _s = seeder;
    using var tracker = new LoopbackTracker(ep);
    var bytes = (await new TorrentCreator { Announce = tracker.Url }.CreateAsync(new TorrentFileSource(p.Dir))).Encode();
    await using var client = await TorrentService.CreateAsync(Dir("reannouncestate"), Loopback());
    var job = await client.AddTorrentFileAsync(bytes, Dir("reannouncedst"), start: true);

    await Wait(() => tracker.Hits > 0, "initial tracker announce should arrive", 15);
    int initialHits = tracker.Hits;

    var res1 = await client.ReannounceAsync(job.Id, force: false);
    Check(res1.Success, "first reannounce should succeed");
    Check(res1.LastAnnounced.HasValue, "last announced should be populated");
    Check(client.GetLastReannounced(job.Id) == res1.LastAnnounced, "GetLastReannounced should return recorded timestamp");
    await Wait(() => tracker.Hits > initialHits, "tracker hits should increase after reannounce", 15);
    int hitsAfterFirst = tracker.Hits;

    var res2 = await client.ReannounceAsync(job.Id, force: false);
    Check(!res2.Success, "immediate reannounce should be blocked by cooldown");
    Check(res2.CooldownRemaining.HasValue && res2.CooldownRemaining.Value > TimeSpan.Zero, "cooldown remaining should be positive");
    Check(res2.Message != null && res2.Message.Contains("Cooldown active"), "message should state cooldown active");
    Check(tracker.Hits == hitsAfterFirst, "tracker hits should not change during cooldown");

    var res3 = await client.ReannounceAsync(job.Id, force: true);
    Check(res3.Success, "forced reannounce should bypass cooldown");
    await Wait(() => tracker.Hits > hitsAfterFirst, "tracker hits should increase on forced reannounce", 15);

    var trackers = client.GetTrackers(job.Id);
    Check(trackers.Count > 0, "should have trackers");
    var t = trackers.First(x => x.Url == tracker.Url);
    Check(t.MinUpdateInterval >= TimeSpan.Zero, "MinUpdateInterval should be non-negative");
    Check(t.TimeSinceLastAnnounce >= TimeSpan.Zero, "TimeSinceLastAnnounce should be non-negative");
}

async Task DisabledProxyIgnored()
{
    var p = MakePayload();
    var (seeder, _, ep) = await StartSeeder(p);
    await using var _s = seeder;
    var opt = Loopback();
    opt.PeerProxy = new ProxyOptions { Kind = ProxyKind.None, Host = "127.0.0.1", Port = FreePort() };
    opt.TrackerProxy = new ProxyOptions { Kind = ProxyKind.None, Host = "127.0.0.1", Port = FreePort() };
    var dst = Dir("disabledproxy-dst");
    await using var client = await TorrentService.CreateAsync(Dir("disabledproxystate"), opt);
    var job = await client.AddTorrentFileAsync(p.Torrent, dst, start: true);
    Check(await client.AddPeerAsync(job.Id, ep), "AddPeerAsync accepts endpoint");
    await WaitDone(client, job.Id);
    VerifyFiles(p.Dir, dst, p.Name, "a.bin", "sub/b.bin", "c.bin");
}

/// <summary>Minimal HTTP tracker (loopback only) that answers every announce with one compact peer.</summary>
sealed class LoopbackTracker : IDisposable
{
    readonly HttpListener _l = new(); readonly IPEndPoint _peer; int _hits;
    public string Url { get; }
    public int Hits => Volatile.Read(ref _hits);
    public LoopbackTracker(IPEndPoint peer)
    {
        _peer = peer;
        var port = ((IPEndPoint)new Func<EndPoint>(() => { var t = new TcpListener(IPAddress.Loopback, 0); t.Start(); var e = t.LocalEndpoint; t.Stop(); return e; })()).Port;
        Url = $"http://127.0.0.1:{port}/announce";
        _l.Prefixes.Add($"http://127.0.0.1:{port}/"); _l.Start();
        _ = Task.Run(Loop);
    }
    async Task Loop()
    {
        while (_l.IsListening)
        {
            HttpListenerContext c;
            try { c = await _l.GetContextAsync(); } catch { return; }
            Interlocked.Increment(ref _hits);
            var compact = _peer.Address.GetAddressBytes().Concat(new[] { (byte)(_peer.Port >> 8), (byte)_peer.Port }).ToArray();
            var body = new BEncodedDictionary { ["interval"] = (BEncodedNumber)60, ["peers"] = (BEncodedString)compact }.Encode();
            c.Response.ContentType = "text/plain"; c.Response.ContentLength64 = body.Length;
            await c.Response.OutputStream.WriteAsync(body); c.Response.Close();
        }
    }
    public void Dispose() { try { _l.Close(); } catch { } }
}
