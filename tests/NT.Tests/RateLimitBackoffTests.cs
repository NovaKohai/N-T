using System.Net;
using System.Net.Sockets;
using System.Text;
using NT.Core;

namespace NT.Tests;

public static class RateLimitBackoffTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static async Task RunAsync()
    {
        TestParseRetryAfterSeconds();
        TestParseRetryAfterHttpDate();
        TestParseRetryAfterInvalidAndPast();
        TestExponentialBackoff();
        TestJitterBounds();
        Test5MinuteCap();
        TestHostCoordination();
        await TestDownloadManagerPausesOnCapExceededAsync();
        await TestCancellationResponsivenessAsync();
    }

    private static void TestParseRetryAfterSeconds()
    {
        using var resp = new HttpResponseMessage((HttpStatusCode)429);
        resp.Headers.TryAddWithoutValidation("Retry-After", "120");

        var parsed = HostRateLimiter.ParseRetryAfter(resp);
        Check(parsed.HasValue, "Retry-After seconds should be parsed");
        Check(parsed!.Value == TimeSpan.FromSeconds(120), $"Expected 120s, got {parsed.Value.TotalSeconds}s");
    }

    private static void TestParseRetryAfterHttpDate()
    {
        var future = DateTimeOffset.UtcNow.AddSeconds(90);
        using var resp = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        resp.Headers.TryAddWithoutValidation("Retry-After", future.ToString("r"));

        var now = DateTimeOffset.UtcNow;
        var parsed = HostRateLimiter.ParseRetryAfter(resp, now);
        Check(parsed.HasValue, "Retry-After HTTP-Date should be parsed");
        var diff = Math.Abs((parsed!.Value - (future - now)).TotalSeconds);
        Check(diff < 2.0, $"Expected approx 90s, got {parsed.Value.TotalSeconds}s");
    }

    private static void TestParseRetryAfterInvalidAndPast()
    {
        // 1. Missing header
        using var respNone = new HttpResponseMessage((HttpStatusCode)429);
        Check(HostRateLimiter.ParseRetryAfter(respNone) == null, "Missing header returns null");

        // 2. Malformed header
        using var respInvalid = new HttpResponseMessage((HttpStatusCode)429);
        respInvalid.Headers.TryAddWithoutValidation("Retry-After", "invalid-duration");
        Check(HostRateLimiter.ParseRetryAfter(respInvalid) == null, "Malformed header returns null");

        // 3. Past HTTP-Date
        var past = DateTimeOffset.UtcNow.AddMinutes(-5);
        using var respPast = new HttpResponseMessage((HttpStatusCode)429);
        respPast.Headers.TryAddWithoutValidation("Retry-After", past.ToString("r"));
        Check(HostRateLimiter.ParseRetryAfter(respPast) == null, "Past HTTP-Date returns null");

        // 4. Zero / negative seconds
        using var respZero = new HttpResponseMessage((HttpStatusCode)429);
        respZero.Headers.TryAddWithoutValidation("Retry-After", "0");
        Check(HostRateLimiter.ParseRetryAfter(respZero) == null, "Zero seconds returns null");
    }

    private static void TestExponentialBackoff()
    {
        var b0 = HostRateLimiter.ComputeExponentialBackoff(0);
        var b1 = HostRateLimiter.ComputeExponentialBackoff(1);
        var b2 = HostRateLimiter.ComputeExponentialBackoff(2);

        Check(b0 == TimeSpan.FromSeconds(2), $"Attempt 0 expected 2s, got {b0.TotalSeconds}s");
        Check(b1 == TimeSpan.FromSeconds(4), $"Attempt 1 expected 4s, got {b1.TotalSeconds}s");
        Check(b2 == TimeSpan.FromSeconds(8), $"Attempt 2 expected 8s, got {b2.TotalSeconds}s");

        var capped = HostRateLimiter.ComputeExponentialBackoff(10);
        Check(capped <= TimeSpan.FromSeconds(60), "Exponential backoff capped at 60s");
    }

    private static void TestJitterBounds()
    {
        var baseDelay = TimeSpan.FromSeconds(100);

        // Lower bound (-15%): factor 0.85 -> 85s
        var minJitter = HostRateLimiter.ApplyJitter(baseDelay, 0.0);
        Check(Math.Abs(minJitter.TotalSeconds - 85.0) < 0.1, $"Min jitter expected 85s, got {minJitter.TotalSeconds}s");

        // Upper bound (+15%): factor 1.15 -> 115s
        var maxJitter = HostRateLimiter.ApplyJitter(baseDelay, 1.0);
        Check(Math.Abs(maxJitter.TotalSeconds - 115.0) < 0.1, $"Max jitter expected 115s, got {maxJitter.TotalSeconds}s");

        // Center (0%): factor 1.0 -> 100s
        var midJitter = HostRateLimiter.ApplyJitter(baseDelay, 0.5);
        Check(Math.Abs(midJitter.TotalSeconds - 100.0) < 0.1, $"Mid jitter expected 100s, got {midJitter.TotalSeconds}s");

        // Statistical distribution
        for (int i = 0; i < 50; i++)
        {
            var j = HostRateLimiter.ApplyJitter(baseDelay);
            Check(j >= TimeSpan.FromSeconds(84.9) && j <= TimeSpan.FromSeconds(115.1),
                $"Jitter {j.TotalSeconds}s was out of ±15% bounds [85s, 115s]");
        }
    }

    private static void Test5MinuteCap()
    {
        var limiter = new HostRateLimiter();

        // 1. Within cap (e.g. 180s)
        using var respOk = new HttpResponseMessage((HttpStatusCode)429);
        respOk.Headers.TryAddWithoutValidation("Retry-After", "180");
        var decisionOk = limiter.RecordHit("example.com", respOk);
        Check(!decisionOk.ExceededCap, "180s should be within 5m cap");
        Check(decisionOk.AllowedConcurrency == 1, "Concurrency throttled to 1");

        // 2. Exceeds cap (e.g. 301s)
        using var respOver = new HttpResponseMessage((HttpStatusCode)429);
        respOver.Headers.TryAddWithoutValidation("Retry-After", "301");
        var decisionOver = limiter.RecordHit("capped.com", respOver);
        Check(decisionOver.ExceededCap, "301s should exceed 5m cap");
        Check(decisionOver.RawDelay == TimeSpan.FromSeconds(301), "Raw delay preserved");
    }

    private static void TestHostCoordination()
    {
        var limiter = new HostRateLimiter();
        string hostA = "https://cdn.mysite.com/video.mp4";
        string hostA2 = "https://cdn.mysite.com/stream.m3u8";
        string hostB = "https://other.org/file.zip";

        // Initial concurrency
        Check(limiter.GetAllowedConcurrency(hostA, 4) == 4, "Host A initial concurrency 4");
        Check(limiter.GetAllowedConcurrency(hostB, 4) == 4, "Host B initial concurrency 4");

        // Record 429 on Host A
        using var resp = new HttpResponseMessage((HttpStatusCode)429);
        resp.Headers.TryAddWithoutValidation("Retry-After", "10");
        limiter.RecordHit(hostA, resp);

        // Host A and all URLs on Host A are coordinated: concurrency reduced to 1 and wait active
        Check(limiter.GetAllowedConcurrency(hostA, 4) == 1, "Host A concurrency reduced to 1");
        Check(limiter.GetAllowedConcurrency(hostA2, 4) == 1, "Host A2 shares host throttle");
        Check(limiter.GetRemainingWait(hostA) > TimeSpan.Zero, "Host A has remaining wait");

        // Host B remains completely unthrottled
        Check(limiter.GetAllowedConcurrency(hostB, 4) == 4, "Host B unaffected");
        Check(limiter.GetRemainingWait(hostB) == TimeSpan.Zero, "Host B wait is zero");

        // Record success on Host A -> restores concurrency
        limiter.RecordSuccess(hostA);
        // Wait expires / success clears state
        Check(limiter.GetAllowedConcurrency(hostA, 4) == 4, "Host A restored after success");
    }

    private static async Task TestDownloadManagerPausesOnCapExceededAsync()
    {
        // Stand up a loopback server returning 429 with Retry-After: 600 (> 5 minutes)
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(cts.Token);
                using var stream = client.GetStream();
                var buf = new byte[1024];
                int read = await stream.ReadAsync(buf, cts.Token);
                var header = Encoding.ASCII.GetBytes("HTTP/1.1 429 Too Many Requests\r\nRetry-After: 600\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, cts.Token);
            }
            catch { }
            finally { try { listener.Stop(); } catch { } }
        });

        var scratch = Path.Combine(Path.GetTempPath(), "ndm-ratelimit-" + Guid.NewGuid().ToString("N"));
        var dl = Path.Combine(scratch, "dl");
        var st = Path.Combine(scratch, "st");
        Directory.CreateDirectory(dl); Directory.CreateDirectory(st);

        try
        {
            using var manager = new DownloadManager(dl, st, new DownloadOptions { RetryCount = 0 });
            var job = await manager.AddAsync(new DownloadRequest($"http://127.0.0.1:{port}/file.bin"));

            // Wait for manager to pause the job
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(8))
            {
                var snap = manager.Jobs.FirstOrDefault(j => j.Id == job.Id);
                if (snap != null && snap.Status == "Paused" && snap.Error != null && snap.Error.Contains("Server rate limit"))
                {
                    // Success! Paused with clear error
                    return;
                }
                await Task.Delay(50);
            }

            var finalSnap = manager.Jobs.FirstOrDefault(j => j.Id == job.Id);
            throw new Exception($"Expected Paused status with rate limit error, got: Status={finalSnap?.Status}, Error={finalSnap?.Error}");
        }
        finally
        {
            try { await serverTask; } catch { }
            try { Directory.Delete(scratch, true); } catch { }
        }
    }

    private static async Task TestCancellationResponsivenessAsync()
    {
        var limiter = new HostRateLimiter();
        using var resp = new HttpResponseMessage((HttpStatusCode)429);
        resp.Headers.TryAddWithoutValidation("Retry-After", "120"); // 2 minutes
        limiter.RecordHit("slowhost.com", resp);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool cancelled = false;
        try
        {
            await limiter.WaitIfNeededAsync("slowhost.com", cts.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Check(cancelled, "WaitIfNeededAsync should throw OperationCanceledException when token is cancelled");
        Check(sw.ElapsedMilliseconds < 500, $"Cancellation should be immediate (<500ms), took {sw.ElapsedMilliseconds}ms");
    }
}
