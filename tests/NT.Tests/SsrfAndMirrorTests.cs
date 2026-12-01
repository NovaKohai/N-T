using System.Net;
using System.Net.Sockets;
using System.Text;
using NT.Core;

namespace NT.Tests;

public static class SsrfAndMirrorTests
{
    public static async Task RunAsync(Func<(string Download, string State)> pathsFactory)
    {
        // 1. SSRF IP classification tests
        string[] blockedIps =
        [
            "127.0.0.1", "10.0.0.1", "172.16.0.5", "172.31.255.1",
            "192.168.1.50", "169.254.169.254", "100.64.0.1", "224.0.0.1",
            "::1", "fe80::1", "fc00::1", "fd12:3456::1", "::ffff:127.0.0.1", "::ffff:169.254.169.254"
        ];
        foreach (var s in blockedIps)
            Check(SsrfHttpGuard.IsBlockedAddress(IPAddress.Parse(s)), $"Expected blocked IP: {s}");

        string[] publicIps = ["93.184.216.34", "1.1.1.1", "2606:2800:220:1::248"];
        foreach (var s in publicIps)
            Check(!SsrfHttpGuard.IsBlockedAddress(IPAddress.Parse(s)), $"Expected permitted public IP: {s}");

        Check(!SsrfHttpGuard.IsAllowedRemoteUri(new Uri("file:///C:/Windows/win.ini")), "file:// rejected");
        Check(!SsrfHttpGuard.IsAllowedRemoteUri(new Uri("http://localhost:8080/a"), allowLoopbackForTesting: false), "localhost blocked when testing disabled");
        Check(SsrfHttpGuard.IsAllowedRemoteUri(new Uri("http://127.0.0.1:8080/a"), allowLoopbackForTesting: true), "127.0.0.1 permitted only with explicit opt-in");

        // 2. Safe redirects: reject SSRF target on redirect, reject >5 hops, reject embedded credentials
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int rPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        using (var redirSrv = new HttpListener())
        {
            redirSrv.Prefixes.Add($"http://127.0.0.1:{rPort}/");
            redirSrv.Start();
            _ = Task.Run(async () =>
            {
                while (redirSrv.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await redirSrv.GetContextAsync(); } catch { return; }
                    string p = ctx.Request.Url!.AbsolutePath;
                    ctx.Response.StatusCode = 302;
                    if (p == "/to-imds") ctx.Response.RedirectLocation = "http://169.254.169.254/latest/meta-data/";
                    else if (p == "/to-creds") ctx.Response.RedirectLocation = $"http://alice:pw@127.0.0.1:{rPort}/ok";
                    else if (p.StartsWith("/hop"))
                    {
                        int n = int.Parse(p[4..]);
                        ctx.Response.RedirectLocation = $"http://127.0.0.1:{rPort}/hop{n + 1}";
                    }
                    else if (p == "/big")
                    {
                        ctx.Response.StatusCode = 200;
                        await ctx.Response.OutputStream.WriteAsync(new byte[4096]);
                    }
                    ctx.Response.Close();
                }
            });

            using var http = new HttpClient(SsrfHttpGuard.CreateHandler(allowLoopbackForTesting: true));
            bool blockedImds = false;
            try
            {
                await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, new Uri($"http://127.0.0.1:{rPort}/to-imds"), u => new HttpRequestMessage(HttpMethod.Get, u), allowLoopbackForTesting: true);
            }
            catch (HttpRequestException) { blockedImds = true; }
            Check(blockedImds, "Redirect to 169.254.169.254 blocked");

            bool blockedCreds = false;
            try
            {
                await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, new Uri($"http://127.0.0.1:{rPort}/to-creds"), u => new HttpRequestMessage(HttpMethod.Get, u), allowLoopbackForTesting: true);
            }
            catch (HttpRequestException) { blockedCreds = true; }
            Check(blockedCreds, "Redirect with embedded userinfo rejected");

            bool tooManyHops = false;
            try
            {
                await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, new Uri($"http://127.0.0.1:{rPort}/hop0"), u => new HttpRequestMessage(HttpMethod.Get, u), allowLoopbackForTesting: true);
            }
            catch (HttpRequestException) { tooManyHops = true; }
            Check(tooManyHops, ">5 redirect hops rejected");

            using var bigResp = await http.GetAsync($"http://127.0.0.1:{rPort}/big", HttpCompletionOption.ResponseHeadersRead);
            bool bounded = false;
            try { await SsrfHttpGuard.ReadBoundedBytesAsync(bigResp, maxBytes: 1024); }
            catch (InvalidDataException) { bounded = true; }
            Check(bounded, "ReadBoundedBytesAsync aborted oversized response");
        }

        // 3. Mirror failover + cross-origin Referer/Cookie stripping + invalid MirrorUrl validation
        using var primarySrv = new FixtureServer();
        using var mirrorSrv = new FixtureServer();
        var paths = pathsFactory();
        using (var manager = new DownloadManager(paths.Download, paths.State, new DownloadOptions { MaxConcurrentDownloads = 2, MaxSegments = 2, RetryCount = 1, RequestTimeout = TimeSpan.FromSeconds(4) }))
        {
            // Invalid mirror rejected upfront
            bool badMirrorRejected = false;
            try { await manager.AddAsync(new DownloadRequest(primarySrv.BaseUrl + "/range", MirrorUrls: ["file:///C:/bad.exe"])); }
            catch (ArgumentException) { badMirrorRejected = true; }
            Check(badMirrorRejected, "Non-HTTP MirrorUrl rejected");

            // Mirror failover: primary returns 404 (/n/missing or /fail -> 503), switches to mirrorSrv /range cleanly and scrubs Referer/Cookie!
            var job = await manager.AddAsync(new DownloadRequest(
                primarySrv.BaseUrl + "/fail",
                FileName: "mirrored.bin",
                Referer: primarySrv.BaseUrl + "/secret-ref",
                Cookie: "sid=secret_cookie",
                MirrorUrls: [mirrorSrv.BaseUrl + "/range"],
                ExpectedHash: FixtureServer.Hash(mirrorSrv.Payload),
                HashAlgorithm: "SHA256"));

            var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            DownloadJob snap;
            while (true)
            {
                snap = manager.Jobs.Single(j => j.Id == job.Id);
                if (snap.Status is "Completed" or "Failed") break;
                if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException("Mirror download timed out");
                await Task.Delay(25);
            }
            Check(snap.Status == "Completed", $"Mirror download failed: {snap.Error}");
            Check(snap.ActiveMirrorIndex == 1, $"Expected ActiveMirrorIndex == 1, got {snap.ActiveMirrorIndex}");
            Check(FixtureServer.Hash(File.ReadAllBytes(snap.FilePath)) == FixtureServer.Hash(mirrorSrv.Payload), "Mirror payload exact SHA-256");

            // Verify primary auth/Referer were NOT leaked to cross-origin mirror!
            foreach (var h in mirrorSrv.Headers)
            {
                Check(string.IsNullOrEmpty(h.Cookie), $"Primary cookie leaked to cross-origin mirror: {h.Cookie}");
                Check(string.IsNullOrEmpty(h.Referer), $"Primary referer leaked to cross-origin mirror: {h.Referer}");
            }
        }
    }

    private static void Check(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("SsrfAndMirrorTests failed: " + msg);
    }
}
