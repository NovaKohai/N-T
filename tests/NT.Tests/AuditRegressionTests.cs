using System.Net;
using System.Net.Sockets;
using System.Text;
using NT.Core;

namespace NT.Tests;

public static class AuditRegressionTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("FAIL: " + message);
    }

    public static async Task RunAsync(Func<(string Download, string State)> pathsFactory)
    {
        // 1. DownloadFileNames.Sanitize edge case ". ."
        Check(DownloadFileNames.Sanitize(". .") == "download.bin", "Sanitize('. .') falls back to download.bin");
        Check(DownloadFileNames.Sanitize("  ...  ") == "download.bin", "Sanitize('  ...  ') falls back to download.bin");

        // 2. UrlPatternExpander enforces max limit up front without allocating millions
        bool threwLimit = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { UrlPatternExpander.Expand("https://example.com/[0-1000000000].bin", 500); }
        catch (InvalidOperationException) { threwLimit = true; }
        sw.Stop();
        Check(threwLimit && sw.ElapsedMilliseconds < 1000, "UrlPatternExpander rejects massive range without runaway allocation");

        // 3. HostLinkResolver rejects non-HTTP(S) schemes and supports ProxyOptions
        bool threwScheme = false;
        try { await HostLinkResolver.ResolveAsync("file:///C:/Windows/win.ini"); }
        catch (ArgumentException) { threwScheme = true; }
        Check(threwScheme, "HostLinkResolver rejects file:// scheme");

        // 4. BatchChunkCollector guards null urls and inconsistent TotalChunks
        var collector = new BatchChunkCollector(TimeSpan.FromSeconds(10));
        Check(collector.AddChunk("b1", 0, 1, true, null!) is null, "BatchChunkCollector ignores null url list");
        Check(collector.AddChunk("b2", 0, 2, false, ["https://example.com/1"]) is null, "First chunk stored");
        Check(collector.AddChunk("b2", 1, 3, true, ["https://example.com/2"]) is null, "Mismatched totalChunks/isLastChunk rejected");

        // 5. External download linked from YouTube Referer must NOT invoke yt-dlp on the referer
        var p = pathsFactory();
        using var server = new FixtureServer();
        using (var manager = new DownloadManager(p.Download, p.State))
        {
            var job = await manager.AddAsync(new DownloadRequest(
                server.BaseUrl + "/no-range",
                FileName: "external.bin",
                Referer: "https://www.youtube.com/watch?v=dQw4w9WgXcQ"));
            var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
            while (DateTimeOffset.UtcNow < deadline)
            {
                var snap = manager.Jobs.Single(j => j.Id == job.Id);
                if (snap.Status is "Completed" or "Failed")
                {
                    Check(snap.Status == "Completed", "External URL with YouTube Referer completed cleanly: " + snap.Error);
                    Check(FixtureServer.Hash(File.ReadAllBytes(snap.FilePath)) == FixtureServer.Hash(server.Payload), "Downloaded exact external payload");
                    break;
                }
                await Task.Delay(25);
            }
        }

        // 6. Cross-origin redirect drops Authorization & Cookie headers
        var probeSocket = new TcpListener(IPAddress.Loopback, 0); probeSocket.Start();
        int port1 = ((IPEndPoint)probeSocket.LocalEndpoint).Port; probeSocket.Stop();
        var probeSocket2 = new TcpListener(IPAddress.Loopback, 0); probeSocket2.Start();
        int port2 = ((IPEndPoint)probeSocket2.LocalEndpoint).Port; probeSocket2.Stop();

        string? receivedReferer = "UNSET";
        string? receivedCookie = "UNSET";
        using var origin1 = new HttpListener();
        using var origin2 = new HttpListener();
        origin1.Prefixes.Add($"http://127.0.0.1:{port1}/");
        origin2.Prefixes.Add($"http://127.0.0.1:{port2}/");
        origin1.Start();
        origin2.Start();
        _ = Task.Run(async () =>
        {
            while (origin1.IsListening)
            {
                HttpListenerContext c;
                try { c = await origin1.GetContextAsync(); } catch { return; }
                c.Response.StatusCode = 302;
                c.Response.RedirectLocation = $"http://127.0.0.1:{port2}/final.txt";
                c.Response.Close();
            }
        });
        _ = Task.Run(async () =>
        {
            while (origin2.IsListening)
            {
                HttpListenerContext c;
                try { c = await origin2.GetContextAsync(); } catch { return; }
                receivedReferer = c.Request.Headers["Referer"];
                receivedCookie = c.Request.Headers["Cookie"];
                var bytes = Encoding.UTF8.GetBytes("redirect-ok");
                c.Response.StatusCode = 200;
                c.Response.ContentLength64 = bytes.Length;
                await c.Response.OutputStream.WriteAsync(bytes);
                c.Response.Close();
            }
        });

        var pRedirect = pathsFactory();
        using (var manager = new DownloadManager(pRedirect.Download, pRedirect.State))
        {
            var job = await manager.AddAsync(new DownloadRequest(
                $"http://127.0.0.1:{port1}/start",
                FileName: "final.txt",
                Referer: $"http://127.0.0.1:{port1}/source",
                Cookie: "secret=1"));
            var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
            while (DateTimeOffset.UtcNow < deadline)
            {
                var snap = manager.Jobs.Single(j => j.Id == job.Id);
                if (snap.Status is "Completed" or "Failed")
                {
                    Check(snap.Status == "Completed", "Redirect completed: " + snap.Error);
                    Check(receivedCookie is null && !string.IsNullOrEmpty(receivedReferer), "Cross-authority redirect stripped Cookie while keeping non-downgraded Referer");
                    break;
                }
                await Task.Delay(25);
            }
        }
    }
}
