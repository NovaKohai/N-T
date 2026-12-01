namespace NT.Core;

/// <summary>
/// Thread-safe collector that buffers and reassembles segmented batch import chunks
/// received over Native Messaging or IPC named pipes.
/// Automatically cleans up abandoned or stale batches after a configurable timeout.
/// </summary>
public sealed class BatchChunkCollector
{
    private sealed class BatchState
    {
        public string BatchId { get; }
        public int TotalChunks { get; set; }
        public string? Referer { get; set; }
        public string? Cookie { get; set; }
        public Dictionary<int, List<string>> Chunks { get; } = new();
        public DateTimeOffset LastActivity { get; set; }

        public BatchState(string batchId, int totalChunks, string? referer, string? cookie)
        {
            BatchId = batchId;
            TotalChunks = totalChunks;
            Referer = referer;
            Cookie = cookie;
            LastActivity = DateTimeOffset.UtcNow;
        }
    }

    private const int MaxActiveBatches = 64;
    private const int MaxUrlsPerBatch = 10000;
    private readonly object _lock = new();
    private readonly Dictionary<string, BatchState> _batches = new(StringComparer.Ordinal);
    private readonly TimeSpan _timeout;

    public BatchChunkCollector(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
    }

    /// <summary>
    /// Adds a chunk to the collector.
    /// Returns a completed <see cref="BatchResult"/> when all chunks (from 0 to totalChunks - 1)
    /// have arrived; otherwise returns null.
    /// </summary>
    public BatchResult? AddChunk(
        string batchId,
        int chunkIndex,
        int totalChunks,
        bool isLastChunk,
        IEnumerable<string>? urls,
        string? referer = null,
        string? cookie = null)
    {
        if (urls is null || string.IsNullOrWhiteSpace(batchId) || chunkIndex < 0 || totalChunks <= 0 || chunkIndex >= totalChunks)
            return null;
        if (isLastChunk != (chunkIndex == totalChunks - 1))
            return null;

        lock (_lock)
        {
            PruneStaleBatchesLocked();

            if (!_batches.TryGetValue(batchId, out var state))
            {
                while (_batches.Count >= MaxActiveBatches)
                {
                    var oldest = _batches.OrderBy(kv => kv.Value.LastActivity).First().Key;
                    _batches.Remove(oldest);
                }
                state = new BatchState(batchId, totalChunks, referer, cookie);
                _batches[batchId] = state;
            }
            else if (totalChunks != state.TotalChunks)
            {
                return null;
            }

            state.LastActivity = DateTimeOffset.UtcNow;
            if (!string.IsNullOrEmpty(referer) && string.IsNullOrEmpty(state.Referer)) state.Referer = referer;
            if (!string.IsNullOrEmpty(cookie) && string.IsNullOrEmpty(state.Cookie)) state.Cookie = cookie;

            int existingCount = state.Chunks.Sum(kv => kv.Key == chunkIndex ? 0 : kv.Value.Count);
            int remainingBudget = Math.Max(0, MaxUrlsPerBatch - existingCount);
            state.Chunks[chunkIndex] = urls.Where(u => !string.IsNullOrWhiteSpace(u)).Take(remainingBudget).ToList();

            if (state.Chunks.Count >= state.TotalChunks)
            {
                bool complete = true;
                for (int i = 0; i < state.TotalChunks; i++)
                {
                    if (!state.Chunks.ContainsKey(i))
                    {
                        complete = false;
                        break;
                    }
                }

                if (complete)
                {
                    _batches.Remove(batchId);
                    var combined = new List<string>();
                    for (int i = 0; i < state.TotalChunks; i++)
                    {
                        combined.AddRange(state.Chunks[i]);
                    }
                    return new BatchResult(batchId, combined, state.Referer, state.Cookie);
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Explicitly cleans up batches whose last activity exceeds the configured timeout.
    /// </summary>
    public void PruneStaleBatches()
    {
        lock (_lock)
        {
            PruneStaleBatchesLocked();
        }
    }

    /// <summary>
    /// Returns the number of currently active incomplete batches.
    /// </summary>
    public int ActiveBatchCount
    {
        get
        {
            lock (_lock)
            {
                PruneStaleBatchesLocked();
                return _batches.Count;
            }
        }
    }

    private void PruneStaleBatchesLocked()
    {
        var now = DateTimeOffset.UtcNow;
        var stale = new List<string>();
        foreach (var (id, state) in _batches)
        {
            if (now - state.LastActivity > _timeout)
                stale.Add(id);
        }

        foreach (var id in stale)
        {
            _batches.Remove(id);
        }
    }
}

/// <summary>
/// Fully reassembled batch download import payload.
/// </summary>
public sealed record BatchResult(
    string BatchId,
    IReadOnlyList<string> Urls,
    string? Referer,
    string? Cookie);
