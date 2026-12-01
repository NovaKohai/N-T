using System.Xml;
using NT.Core;

namespace NT.Tests;

public static class LinkGrabberTests
{
    public static async Task RunAsync()
    {
        // 1. Extraction from text/HTML + magnet + pattern expansion
        string raw = """
            <div>Download here: https://example.com/archive.part[01-02].rar</div>
            Mirror: https://mirror.org/other.zip;
            magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=Ubuntu+ISO
            file:///C:/local.txt
            """;
        var extracted = LinkGrabberService.ExtractUrlsFromText(raw);
        Check(extracted.Contains("https://example.com/archive.part01.rar"), "Pattern 01 extracted");
        Check(extracted.Contains("https://example.com/archive.part02.rar"), "Pattern 02 extracted");
        Check(extracted.Contains("https://mirror.org/other.zip"), "Normal HTTP URL extracted");
        Check(extracted.Any(u => u.StartsWith("magnet:?xt=urn:btih:", StringComparison.OrdinalIgnoreCase)), "Magnet extracted");
        Check(!extracted.Any(u => u.StartsWith("file:", StringComparison.OrdinalIgnoreCase)), "file:// ignored");

        // 2. Metalink / Meta4 parsing & XXE rejection
        string metalink = """
            <?xml version="1.0" encoding="utf-8"?>
            <metalink xmlns="urn:ietf:params:xml:ns:metalink">
              <file name="installer.iso">
                <size>1048576</size>
                <url priority="1">https://cdn1.example/installer.iso</url>
                <url priority="2">https://cdn2.example/installer.iso</url>
              </file>
            </metalink>
            """;
        var mlItems = LinkGrabberService.ParseMetalinkXml(metalink);
        Check(mlItems.Count == 2 && mlItems[0].FileName == "installer.iso" && mlItems[0].SizeBytes == 1048576, "Metalink parsed mirrors and size");

        bool xxeBlocked = false;
        try
        {
            LinkGrabberService.ParseMetalinkXml("""<!DOCTYPE foo [<!ENTITY xxe SYSTEM "file:///C:/Windows/win.ini">]><metalink><file name="a"><url>&xxe;</url></file></metalink>""");
        }
        catch (XmlException) { xxeBlocked = true; }
        Check(xxeBlocked, "Metalink DTD/XXE rejected cleanly");

        // 3. Crawljob parsing
        string crawljob = """
            # Sample container
            text=https://host1.example/pack.part1.rar
            packageName=My Release
            downloadFolder=D:\Downloads\MyRelease
            extractPasswords=hunter2

            text=https://host1.example/pack.part2.rar
            packageName=My Release
            """;
        var cj = LinkGrabberService.ParseCrawljob(crawljob);
        Check(cj.Count == 2 && cj[0].PackageName == "My Release" && cj[0].ArchivePassword == "hunter2", "Crawljob parsed entries and metadata");

        // 4. ComputePackageStem normalization across archive formats
        Check(LinkGrabberService.ComputePackageStem("Game.v1.part01.rar") == "Game.v1", "part01.rar stem");
        Check(LinkGrabberService.ComputePackageStem("Game.v1.part02.rar") == "Game.v1", "part02.rar stem");
        Check(LinkGrabberService.ComputePackageStem("Backup.7z.001") == "Backup", ".7z.001 stem");
        Check(LinkGrabberService.ComputePackageStem("Backup.zip.002") == "Backup", ".zip.002 stem");
        Check(LinkGrabberService.ComputePackageStem("Archive.r00") == "Archive", ".r00 stem");

        // 5. ProbeAndGroupAsync + mirror deduplication & offline promotion + package grouping
        var urls = new[]
        {
            "https://hostA.example/Pack.part1.rar", // Offline on hostA!
            "https://hostB.example/Pack.part1.rar", // Online mirror on hostB!
            "https://hostC.example/Pack.part1.rar", // Second Online mirror on hostC!
            "https://hostB.example/Pack.part2.rar",
            "https://hostA.example/captcha.zip"
        };
        var packages = await LinkGrabberService.ProbeAndGroupAsync(
            urls,
            customProber: (url, _) =>
            {
                if (url.Contains("captcha"))
                    return Task.FromResult(new HostProbeResult(url, LinkStatus.NeedsVerification, FileName: "captcha.zip", ProviderName: "hostA", Error: "Anti-bot required"));
                if (url.Contains("hostA") && url.Contains("part1"))
                    return Task.FromResult(new HostProbeResult(url, LinkStatus.Offline, FileName: "Pack.part1.rar", SizeBytes: 500_000_000, ProviderName: "hostA", Error: "404"));
                if (url.Contains("part1"))
                    return Task.FromResult(new HostProbeResult(url, LinkStatus.Online, url + "/dl", "Pack.part1.rar", 500_000_000, url.Contains("hostB") ? "hostB" : "hostC"));
                return Task.FromResult(new HostProbeResult(url, LinkStatus.Online, url + "/dl", "Pack.part2.rar", 250_000_000, "hostB"));
            });

        var packPkg = packages.Single(p => p.Name == "Pack");
        Check(packPkg.Entries.Count == 2, $"Expected 2 unique parts in Pack package, got {packPkg.Entries.Count}");
        var p1 = packPkg.Entries.Single(e => e.FileName == "Pack.part1.rar");
        Check(p1.Status == LinkStatus.Online && p1.ProviderName == "hostB", "Promoted Online mirror hostB over Offline hostA");
        Check(p1.MirrorUrls.Count == 1 && p1.MirrorUrls[0] == "https://hostC.example/Pack.part1.rar/dl", "Paired hostC as backup mirror and skipped offline hostA");

        var captchaPkg = packages.Single(p => p.Name == "captcha");
        Check(captchaPkg.Entries[0].Status == LinkStatus.NeedsVerification, "Preserved NeedsVerification status");

        // 6. Missing archive part detection, CleanDisplayName, unknown-size multi-part mirror pairing, and HTML deep crawl
        var missing = LinkGrabberService.DetectMissingArchiveParts(["Pack.part01.rar", "Pack.part03.rar", "Pack.part04.rar"]);
        Check(missing.Count == 1 && missing[0].Contains("2"), "DetectMissingArchiveParts caught missing part 2");
        Check(LinkGrabberService.CleanDisplayName("My_Cool_Release_--_.part01.rar") == "My Cool Release.part01.rar", "CleanDisplayName normalized filename");

        var unkMirrors = await LinkGrabberService.ProbeAndGroupAsync(
            ["https://host1.example/x#Release_Game.part01.rar", "https://host2.example/y#Release_Game.part01.rar"],
            customProber: (url, _) => Task.FromResult(new HostProbeResult(url, LinkStatus.NeedsVerification, FileName: "Release_Game.part01.rar", ProviderName: url.Contains("host1") ? "host1" : "host2")));
        Check(unkMirrors.Count == 1 && unkMirrors[0].Entries.Count == 1 && unkMirrors[0].Entries[0].MirrorUrls.Count == 1, "Paired unknown-size multi-part mirrors into one entry");

        using var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
        var serveTask = Task.Run(async () =>
        {
            using var client = await tcp.AcceptTcpClientAsync();
            using var ns = client.GetStream();
            byte[] reqBuf = new byte[2048];
            _ = await ns.ReadAsync(reqBuf);
            string html = "<html><body><link href=\"/style.css\"><a href=\"https://datanodes.to/abc/Pack.part01.rar\">Part 1</a><a href=\"magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567\">Magnet</a></body></html>";
            string rawHttp = $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {System.Text.Encoding.UTF8.GetByteCount(html)}\r\nConnection: close\r\n\r\n{html}";
            await ns.WriteAsync(System.Text.Encoding.UTF8.GetBytes(rawHttp));
        });
        var crawled = await LinkGrabberService.CrawlWebpageLinksAsync($"http://127.0.0.1:{port}/release-page", allowLoopbackForTesting: true);
        await serveTask;
        Check(crawled.Count == 2 && crawled.Any(u => u.Contains("datanodes.to")) && crawled.Any(u => u.StartsWith("magnet:")), "CrawlWebpageLinksAsync extracted hoster and magnet while filtering style.css");
    }

    private static void Check(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("LinkGrabberTests failed: " + msg);
    }
}
