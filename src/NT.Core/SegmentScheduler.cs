namespace NT.Core;

public sealed partial class DownloadManager
{
    // A connection cap is not a persisted shard cap. Bound both independently.
    private const int MaximumShards = 256;

    private DownloadJob SnapshotLocked(Work w)
    {
        var job = w.Job.Snapshot();
        job.ConnectionLimit = options.MaxSegments;
        job.SpeedLimitBytesPerSecond = w.SpeedLimit;
        job.ActiveConnectionCount = w.Segments.Count(s => s.Active) + (w.Probing ? 1 : 0);
        if (w.Streaming && job.ActiveConnectionCount == 0) job.ActiveConnectionCount = 1;
        job.Segments = Array.AsReadOnly(w.Segments.Select(s =>
            new DownloadSegmentSnapshot(s.Start, s.Length == long.MaxValue ? 0 : s.Length, s.Done, s.Active)).ToArray());
        job.RemainingTime = SnapshotTime.Remaining(job);
        job.ExpectedHash = w.Request.ExpectedHash;
        job.HashAlgorithm = w.Request.HashAlgorithm;
        job.ChecksumVerified = w.ChecksumVerified;
        job.PackageId = w.Request.PackageId;
        job.PackageName = w.Request.PackageName;
        job.MirrorUrls = w.Request.MirrorUrls;
        job.ActiveMirrorIndex = w.ActiveMirrorIndex;
        var activeUrl = (w.ActiveMirrorIndex > 0 && w.Request.MirrorUrls is { Count: > 0 } mirrors && w.ActiveMirrorIndex <= mirrors.Count)
            ? mirrors[w.ActiveMirrorIndex - 1]
            : (w.ResolvedUrl ?? w.Request.Url);
        var until = _hostLimiter.GetBackoffUntil(HostRateLimiter.GetHostKey(activeUrl));
        if (until.HasValue && job.Status == "Downloading")
        {
            job.CooldownUntil = until;
            int secs = Math.Max(1, (int)Math.Ceiling((until.Value - DateTimeOffset.UtcNow).TotalSeconds));
            job.StatusDetail = $"Host cooldown ({secs}s)";
        }
        return job;
    }

    private async Task DownloadSegmentsAsync(Work w, Probe probe, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        var running = new Dictionary<Segment, SegmentRunner>();
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                // Only this coordinator owns the topology and worker lifecycle.
                foreach (var pair in running.Where(p => p.Value.Task.IsCompleted).ToArray())
                {
                    await pair.Value.Task.ConfigureAwait(false);
                    running.Remove(pair.Key);
                    pair.Value.Cancellation.Dispose();
                }
                linked.Token.ThrowIfCancellationRequested();
                var host = HostRateLimiter.GetHostKey(w.ResolvedUrl ?? w.Request.Url);
                int effectiveConcurrency = _hostLimiter.GetAllowedConcurrency(host, options.MaxSegments);
                Segment[] pending;
                lock (gate) pending = w.Segments.Where(s => s.Done < s.Length && !running.ContainsKey(s))
                    .Take(Math.Max(0, effectiveConcurrency - running.Count)).ToArray();
                foreach (var s in pending)
                {
                    var cancellation = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                    lock (gate) s.Active = true;
                    var task = RunSegmentOwnedAsync(w, s, probe, cancellation.Token);
                    running.Add(s, new SegmentRunner(task, cancellation));
                    _ = task.ContinueWith(_ => linked.Cancel(), CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
                if (running.Count == 0) return;

                Segment? candidate = null;
                lock (gate)
                {
                    // An aggregate rate limit is already the bottleneck; avoid pointless
                    // cancellation/re-request churn and discarded throttle reservations.
                    if (options.EnableDynamicSegmentation && effectiveConcurrency > 1 && w.SpeedLimit == null &&
                        running.Count < effectiveConcurrency && w.Segments.Count < MaximumShards)
                        candidate = running.Keys.Where(s => s.Active && s.Length - s.Done >= options.MinimumSegmentSize &&
                            (s.Length - s.Done) / 2 >= options.MinimumSegmentSize)
                            .OrderByDescending(s => s.Length - s.Done).FirstOrDefault();
                }
                if (candidate != null)
                {
                    var owner = running[candidate];
                    owner.Cancellation.Cancel();
                    // Join and dispose the original immutable HTTP range and writer
                    // BEFORE changing endpoints or assigning the undownloaded tail.
                    try { await owner.Task.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (owner.Cancellation.IsCancellationRequested && !linked.IsCancellationRequested) { }
                    running.Remove(candidate);
                    owner.Cancellation.Dispose();
                    token.ThrowIfCancellationRequested();
                    linked.Token.ThrowIfCancellationRequested();
                    lock (gate)
                    {
                        var remaining = candidate.Length - candidate.Done;
                        var pieces = Math.Min(options.MaxSegments - running.Count, MaximumShards - w.Segments.Count + 1);
                        pieces = Math.Min(pieces, (int)(remaining / options.MinimumSegmentSize));
                        if (pieces >= 2)
                        {
                            var oldLength = candidate.Length;
                            var pieceSize = remaining / pieces;
                            candidate.Length = candidate.Done + pieceSize;
                            for (var i = 1; i < pieces; i++)
                            {
                                var tailStart = candidate.Start + candidate.Done + i * pieceSize;
                                var tail = new Segment
                                {
                                    PartId = Enumerable.Range(0, MaximumShards).First(id => w.Segments.All(s => s.PartId != id)),
                                    Start = tailStart,
                                    Length = i == pieces - 1 ? (candidate.Start + oldLength) - tailStart : pieceSize
                                };
                                w.Segments.Add(tail);
                            }
                            w.Segments.Sort((a, b) => a.Start.CompareTo(b.Start));
                            if (!ValidSegments(w)) throw new IOException("Invalid split coverage.");
                            DebounceSaveLocked(TimeSpan.FromSeconds(1.5));
                        }
                    }
                    continue;
                }
                await Task.WhenAny(running.Values.Select(r => r.Task)).ConfigureAwait(false);
            }
        }
        catch
        {
            linked.Cancel();
            try { await Task.WhenAll(running.Values.Select(r => r.Task)).ConfigureAwait(false); }
            catch { /* Choose the originating error, not sibling cancellation. */ }
            var errors = running.Values.Where(r => r.Task.IsFaulted)
                .SelectMany(r => r.Task.Exception!.Flatten().InnerExceptions).ToArray();
            if (errors.Any(e => e is RangeRejectedException)) throw new RangeRejectedException();
            var error = errors.FirstOrDefault();
            if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            throw;
        }
        finally
        {
            foreach (var runner in running.Values) runner.Cancellation.Dispose();
        }
    }

    private async Task RunSegmentOwnedAsync(Work w, Segment segment, Probe probe, CancellationToken token)
    {
        try { await SegmentAsync(w, segment, probe, token).ConfigureAwait(false); }
        finally { lock (gate) segment.Active = false; }
    }

    private sealed record SegmentRunner(Task Task, CancellationTokenSource Cancellation);
}
