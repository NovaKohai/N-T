using System.Net;
using System.Text;
using NT.Core;

namespace NT.Tests;

public static class HostLinkResolverTests
{
    private sealed class MockHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public MockHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_handler(request));
        }
    }

    public static async Task RunAsync()
    {
        // 1. CanResolve tests
        AssertTrue(HostLinkResolver.CanResolve("https://datanodes.to/abc123def/archive.rar"));
        AssertTrue(HostLinkResolver.CanResolve("http://datanodes.to/abc123def"));
        AssertTrue(HostLinkResolver.CanResolve("https://sub.datanodes.to/xyz987"));
        AssertTrue(HostLinkResolver.CanResolve("https://fuckingfast.co/abc123xyz"));
        AssertTrue(HostLinkResolver.CanResolve("https://fuckingfast.co/dl/download_code-123"));
        AssertTrue(HostLinkResolver.CanResolve("http://mirror.fuckingfast.co/test"));

        AssertFalse(HostLinkResolver.CanResolve("https://example.com/file.zip"));
        AssertFalse(HostLinkResolver.CanResolve("https://youtube.com/watch?v=dQw4w9WgXcQ"));
        AssertFalse(HostLinkResolver.CanResolve((string?)null));
        AssertFalse(HostLinkResolver.CanResolve((Uri?)null));
        AssertFalse(HostLinkResolver.CanResolve(""));
        AssertFalse(HostLinkResolver.CanResolve("   "));
        AssertFalse(HostLinkResolver.CanResolve("not-a-valid-url"));

        // 2. Resolve Datanodes valid JSON
        var datanodesHandler = new MockHttpMessageHandler(req =>
        {
            if (req.Method != HttpMethod.Post) throw new Exception("Expected POST");
            if (req.RequestUri?.AbsolutePath != "/download") throw new Exception("Expected /download");

            var form = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
            if (!form.Contains("op=download2") || !form.Contains("id=test123code"))
                throw new Exception("Missing form payload parameters");

            var json = "{\"url\": \"https%3A%2F%2Fstorage1.datanodes.to%3A8080%2Fd%2Ftest123code%2Farchive.rar\"}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });
        using (var http = new HttpClient(datanodesHandler))
        {
            string direct = await HostLinkResolver.ResolveAsync("https://datanodes.to/test123code/archive.rar", http);
            AssertEqual("https://storage1.datanodes.to:8080/d/test123code/archive.rar", direct);
        }

        // 3. Resolve Datanodes error response
        var datanodesErrorHandler = new MockHttpMessageHandler(_ =>
        {
            var json = "{\"error\": \"File Not Found or has been deleted\"}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });
        using (var http = new HttpClient(datanodesErrorHandler))
        {
            bool threw = false;
            try
            {
                await HostLinkResolver.ResolveAsync("https://datanodes.to/deleted123/file.rar", http);
            }
            catch (InvalidOperationException ex)
            {
                threw = true;
                AssertTrue(ex.Message.Contains("File Not Found"));
            }
            AssertTrue(threw);
        }

        // 3b. Datanodes robot check falls back to GET metadata -> Online with size (never false Offline)
        var datanodesBotHandler = new MockHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"error\":\"The robot check did not go through.\",\"reload\":1}", Encoding.UTF8, "application/json")
                };
            }
            string html = "<html><head><meta property=\"og:title\" content=\"Game_Pack.part01.rar (2.0 GB)\"></head><body>Free</body></html>";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            };
        });
        using (var http = new HttpClient(datanodesBotHandler))
        {
            var probe = await HostLinkResolver.ProbeAsync("https://datanodes.to/5gdrzgg5sf0v/Game_Pack.part01.rar", http);
            AssertEqual(LinkStatus.Online, probe.Status);
            AssertEqual("Game_Pack.part01.rar", probe.FileName);
            AssertEqual(2L * 1024 * 1024 * 1024, probe.SizeBytes);
        }

        // 4. Resolve Datanodes already direct link
        {
            string directStorage = "https://storage1.datanodes.to:8080/d/abc/file.rar";
            string res = await HostLinkResolver.ResolveAsync(directStorage);
            AssertEqual(directStorage, res);
        }

        // 5. Resolve Fuckingfast HTML extraction
        var fuckingfastHandler = new MockHttpMessageHandler(req =>
        {
            if (req.Method != HttpMethod.Get) throw new Exception("Expected GET");
            string html = "<html><head><script>const downloadUrl = \"https://fuckingfast.co/dl/ABC_123-xyz_999\";</script></head><body>Download</body></html>";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            };
        });
        using (var http = new HttpClient(fuckingfastHandler))
        {
            string direct = await HostLinkResolver.ResolveAsync("https://fuckingfast.co/view/ABC_123", http);
            AssertEqual("https://fuckingfast.co/dl/ABC_123-xyz_999", direct);
        }

        // 6. Resolve Fuckingfast already direct link
        {
            string directDl = "https://fuckingfast.co/dl/ABC_123-xyz_999";
            string res = await HostLinkResolver.ResolveAsync(directDl);
            AssertEqual(directDl, res);
        }

        // 7. Resolve Fuckingfast missing/expired link
        var fuckingfastExpiredHandler = new MockHttpMessageHandler(_ =>
        {
            string html = "<html><body><h1>404 Not Found - File expired</h1></body></html>";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            };
        });
        using (var http = new HttpClient(fuckingfastExpiredHandler))
        {
            bool threw = false;
            try
            {
                await HostLinkResolver.ResolveAsync("https://fuckingfast.co/expired123", http);
            }
            catch (InvalidOperationException ex)
            {
                threw = true;
                AssertTrue(ex.Message.Contains("Could not extract direct link"));
            }
            AssertTrue(threw);
        }

        // 8. ResolveAllAsync batch operations
        var batchHandler = new MockHttpMessageHandler(req =>
        {
            if (req.RequestUri?.Host.Contains("datanodes") == true)
            {
                if (req.Content?.ReadAsStringAsync().GetAwaiter().GetResult().Contains("id=bad") == true)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"error\":\"Dead link\"}", Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"url\":\"https%3A%2F%2Fstorage.datanodes.to%2Fd%2Fok.zip\"}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using (var http = new HttpClient(batchHandler))
        {
            var urls = new[]
            {
                "https://datanodes.to/ok/file.zip",
                "https://datanodes.to/bad/file.zip",
                "https://example.com/direct.bin"
            };

            var progressReports = new List<(int Index, int Total, string Url, bool Success)>();
            var progress = new Progress<(int Index, int Total, string Url, bool Success)>(p => progressReports.Add(p));

            var batchResults = await HostLinkResolver.ResolveAllAsync(urls, http, progress);
            AssertEqual(3, batchResults.Count);

            AssertTrue(batchResults[0].Success);
            AssertEqual("https://storage.datanodes.to/d/ok.zip", batchResults[0].ResolvedUrl);

            AssertFalse(batchResults[1].Success);
            AssertTrue(batchResults[1].Error?.Contains("Dead link") == true);

            AssertTrue(batchResults[2].Success);
            AssertEqual("https://example.com/direct.bin", batchResults[2].ResolvedUrl);
        }

        // 9. DownloadableLinkDetector integration
        AssertTrue(DownloadableLinkDetector.TryDetect("https://datanodes.to/abc123/file.rar", out var d1, out var isM1) && !isM1);
        AssertEqual("https://datanodes.to/abc123/file.rar", d1);

        AssertTrue(DownloadableLinkDetector.TryDetect("https://fuckingfast.co/xyz789", out var d2, out var isM2) && !isM2);
        AssertEqual("https://fuckingfast.co/xyz789", d2);

        // 10. Datanodes same-host 302 -> /download cookie preservation + genuine dead page
        string? capturedCookie = null;
        string? capturedReferer = null;
        var datanodesRedirectHandler = new MockHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"error\":\"The robot check did not go through.\",\"reload\":1}", Encoding.UTF8, "application/json")
                };
            }
            if (req.RequestUri!.AbsolutePath.EndsWith("/download", StringComparison.OrdinalIgnoreCase))
            {
                capturedCookie = req.Headers.TryGetValues("Cookie", out var cVals) ? string.Join("; ", cVals) : null;
                capturedReferer = req.Headers.Referrer?.AbsoluteUri;
                if (capturedCookie?.Contains("file_code=5gdrzgg5sf0v", StringComparison.Ordinal) != true)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Page not found - DataNodes", Encoding.UTF8, "text/html") };
                string html = "<html><head><meta property=\"og:title\" content=\"Clive_Barkers_Hellraiser_Revival.part01.rar (2.0 GB)\"></head><body><form id=\"downloadForm\"><div data-scan-file=\"Clive_Barkers_Hellraiser_Revival.part01.rar\" data-scan-size=\"2.0 GB\"></div></form></body></html>";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };
            }
            var redir = new HttpResponseMessage(HttpStatusCode.Found);
            redir.Headers.Location = new Uri("/download", UriKind.Relative);
            redir.Headers.TryAddWithoutValidation("Set-Cookie", "file_code=5gdrzgg5sf0v; path=/; HttpOnly");
            return redir;
        });
        using (var http = new HttpClient(datanodesRedirectHandler))
        {
            var probe = await HostLinkResolver.ProbeAsync("https://datanodes.to/5gdrzgg5sf0v/Clive_Barkers_Hellraiser_Revival.part01.rar", http);
            AssertEqual(LinkStatus.Online, probe.Status);
            AssertEqual(2L * 1024 * 1024 * 1024, probe.SizeBytes);
            AssertTrue(capturedCookie?.Contains("file_code=5gdrzgg5sf0v") == true);
            AssertEqual("https://datanodes.to/users", capturedReferer);
        }

        // 10b. Cross-host redirect cookie isolation when preserveSameHostCookies=true
        string? secondHostCookie = null;
        var crossHostHandler = new MockHttpMessageHandler(req =>
        {
            if (req.RequestUri!.Host.Equals("origin-a.example", StringComparison.OrdinalIgnoreCase))
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://origin-b.example/final");
                r.Headers.TryAddWithoutValidation("Set-Cookie", "session_secret=topsecret; path=/");
                return r;
            }
            secondHostCookie = req.Headers.TryGetValues("Cookie", out var c) ? string.Join("; ", c) : null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        });
        using (var http = new HttpClient(crossHostHandler))
        {
            using var resp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(
                http,
                new Uri("https://origin-a.example/start"),
                u => new HttpRequestMessage(HttpMethod.Get, u),
                allowLoopbackForTesting: true,
                preserveSameHostCookies: true);
            AssertTrue(string.IsNullOrEmpty(secondHostCookie));
        }

        // 10c. Datanodes genuine dead page returns Offline
        var datanodesDeadHandler = new MockHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"error\":\"The robot check did not go through.\",\"reload\":1}", Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<title>Page not found - DataNodes</title><p>There is nothing at this address.</p>", Encoding.UTF8, "text/html") };
        });
        using (var http = new HttpClient(datanodesDeadHandler))
        {
            var probe = await HostLinkResolver.ProbeAsync("https://datanodes.to/deadcode1234/missing.rar", http);
            AssertEqual(LinkStatus.Offline, probe.Status);
        }

        // 11. Fuckingfast Cloudflare challenge -> Unknown (Unchecked) with #fragment name, never blocking selection
        var cfChallengeHandler = new MockHttpMessageHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("<html><title>Just a moment...</title><div>Enable JavaScript and cookies</div></html>", Encoding.UTF8, "text/html")
            };
            r.Headers.TryAddWithoutValidation("Cf-Mitigated", "challenge");
            return r;
        });
        using (var http = new HttpClient(cfChallengeHandler))
        {
            var probe = await HostLinkResolver.ProbeAsync("https://fuckingfast.co/mnfuajxd3cll#Game_Pack_--_fitgirl.part01.rar", http);
            AssertEqual(LinkStatus.Unknown, probe.Status);
            AssertEqual("Game_Pack_--_fitgirl.part01.rar", probe.FileName);
            var pkgs = LinkGrabberService.BuildPackages([
                new LinkGrabberEntry
                {
                    OriginalUrl = probe.OriginalUrl,
                    ResolvedUrl = probe.OriginalUrl,
                    FileName = probe.FileName!,
                    Status = probe.Status,
                    ProviderName = probe.ProviderName!,
                    Error = probe.Error,
                    Selected = probe.Status != LinkStatus.Offline && probe.Status != LinkStatus.Cooldown,
                    PackageName = LinkGrabberService.ComputePackageStem(probe.FileName!)
                }
            ]);
            AssertTrue(pkgs.Count == 1 && pkgs[0].Entries[0].Selected);
        }

        // 12. Civitai resolver: resolves real filename and size from /api/v1/model-versions/{id} using matching fileId
        var civitaiHandler = new MockHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/v1/model-versions/3491567")
            {
                string json = """
                    {
                      "id": 3491567,
                      "model": { "name": "FinePorn v7 - Turbo" },
                      "files": [
                        { "id": 3401188, "sizeKB": 31.90625, "name": "WF_Ultimate.json", "primary": false },
                        { "id": 3401206, "sizeKB": 8123824.046875, "name": "Model_V7_NVFP4.safetensors", "primary": true }
                      ]
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using (var http = new HttpClient(civitaiHandler))
        {
            var probe = await HostLinkResolver.ProbeAsync("https://civitai.red/api/download/models/3491567?fileId=3401206", http);
            AssertEqual(LinkStatus.Online, probe.Status);
            AssertEqual("Model_V7_NVFP4.safetensors", probe.FileName);
            AssertEqual((long)Math.Round(8123824.046875 * 1024.0), probe.SizeBytes);

            var secondary = await HostLinkResolver.ProbeAsync("https://civitai.com/api/download/models/3491567?fileId=3401188", http);
            AssertEqual("WF_Ultimate.json", secondary.FileName);
        }
    }

    private static void AssertTrue(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Assertion failed: expected true.");
    }

    private static void AssertFalse(bool condition)
    {
        if (condition) throw new InvalidOperationException("Assertion failed: expected false.");
    }

    private static void AssertEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Assertion failed: expected '{expected}' but got '{actual}'.");
    }
}
