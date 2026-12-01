using NT.Core;

namespace NT.Tests;

public static class BatchChunkCollectorTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static async Task RunAsync()
    {
        TestSingleChunkBatch();
        TestMultiChunkInOrder();
        TestMultiChunkOutOfOrder();
        TestIncompleteBatch();
        TestDuplicateChunkReplacesGracefully();
        await TestStaleBatchPruningAsync();
        TestInvalidArguments();
    }

    private static void TestSingleChunkBatch()
    {
        var collector = new BatchChunkCollector();
        var urls = new[] { "https://example.com/file1.zip", "https://example.com/file2.zip" };
        var result = collector.AddChunk("b-single", 0, 1, true, urls, "https://example.com/page", "auth=tok123");

        Check(result != null, "Single-chunk batch must complete immediately");
        Check(result!.BatchId == "b-single", "BatchId should match");
        Check(result.Urls.Count == 2, $"Expected 2 urls, got {result.Urls.Count}");
        Check(result.Urls[0] == "https://example.com/file1.zip", "First URL mismatch");
        Check(result.Urls[1] == "https://example.com/file2.zip", "Second URL mismatch");
        Check(result.Referer == "https://example.com/page", "Referer mismatch");
        Check(result.Cookie == "auth=tok123", "Cookie mismatch");
        Check(collector.ActiveBatchCount == 0, "ActiveBatchCount should be 0 after completion");
    }

    private static void TestMultiChunkInOrder()
    {
        var collector = new BatchChunkCollector();
        var chunk0 = new[] { "https://example.com/a.mp4", "https://example.com/b.mp4" };
        var chunk1 = new[] { "https://example.com/c.mp4" };
        var chunk2 = new[] { "https://example.com/d.mp4", "https://example.com/e.mp4" };

        var r0 = collector.AddChunk("b-multi", 0, 3, false, chunk0, "https://example.com/gallery", "session=xyz");
        Check(r0 == null, "Chunk 0 should not complete 3-chunk batch");
        Check(collector.ActiveBatchCount == 1, "ActiveBatchCount should be 1");

        var r1 = collector.AddChunk("b-multi", 1, 3, false, chunk1);
        Check(r1 == null, "Chunk 1 should not complete 3-chunk batch");

        var r2 = collector.AddChunk("b-multi", 2, 3, true, chunk2);
        Check(r2 != null, "Chunk 2 must complete 3-chunk batch");
        Check(r2!.Urls.Count == 5, $"Expected 5 urls, got {r2.Urls.Count}");
        Check(r2.Urls[0] == "https://example.com/a.mp4", "Chunk 0 first URL");
        Check(r2.Urls[2] == "https://example.com/c.mp4", "Chunk 1 URL");
        Check(r2.Urls[4] == "https://example.com/e.mp4", "Chunk 2 last URL");
        Check(r2.Referer == "https://example.com/gallery", "Referer preserved from chunk 0");
        Check(r2.Cookie == "session=xyz", "Cookie preserved from chunk 0");
        Check(collector.ActiveBatchCount == 0, "Batch must be removed on completion");
    }

    private static void TestMultiChunkOutOfOrder()
    {
        var collector = new BatchChunkCollector();
        var chunk0 = new[] { "https://example.com/1" };
        var chunk1 = new[] { "https://example.com/2" };
        var chunk2 = new[] { "https://example.com/3" };

        // Arrival order: Chunk 2, then Chunk 0, then Chunk 1
        var r2 = collector.AddChunk("b-ooo", 2, 3, true, chunk2);
        Check(r2 == null, "Chunk 2 first should not complete");

        var r0 = collector.AddChunk("b-ooo", 0, 3, false, chunk0, "https://example.com/ref", "cookie=1");
        Check(r0 == null, "Chunk 0 second should not complete");

        var r1 = collector.AddChunk("b-ooo", 1, 3, false, chunk1);
        Check(r1 != null, "Chunk 1 should complete the batch");
        Check(r1!.Urls.Count == 3, "All 3 URLs present");
        Check(r1.Urls[0] == "https://example.com/1", "Index 0 must come from Chunk 0");
        Check(r1.Urls[1] == "https://example.com/2", "Index 1 must come from Chunk 1");
        Check(r1.Urls[2] == "https://example.com/3", "Index 2 must come from Chunk 2");
        Check(r1.Referer == "https://example.com/ref", "Referer preserved");
        Check(r1.Cookie == "cookie=1", "Cookie preserved");
    }

    private static void TestIncompleteBatch()
    {
        var collector = new BatchChunkCollector();
        collector.AddChunk("b-inc", 0, 3, false, new[] { "https://example.com/1" });
        collector.AddChunk("b-inc", 2, 3, true, new[] { "https://example.com/3" });

        Check(collector.ActiveBatchCount == 1, "Incomplete batch must stay in collector");
    }

    private static void TestDuplicateChunkReplacesGracefully()
    {
        var collector = new BatchChunkCollector();
        collector.AddChunk("b-dup", 0, 2, false, new[] { "https://example.com/old" });
        collector.AddChunk("b-dup", 0, 2, false, new[] { "https://example.com/new" }); // replace

        var r = collector.AddChunk("b-dup", 1, 2, true, new[] { "https://example.com/last" });
        Check(r != null, "Batch should complete");
        Check(r!.Urls.Count == 2, "Should contain exactly 2 URLs (replaced chunk + last chunk)");
        Check(r.Urls[0] == "https://example.com/new", "Replaced chunk must have new URL");
    }

    private static async Task TestStaleBatchPruningAsync()
    {
        // Short timeout for fast testing
        var collector = new BatchChunkCollector(TimeSpan.FromMilliseconds(50));
        collector.AddChunk("b-stale", 0, 2, false, new[] { "https://example.com/stale" });
        Check(collector.ActiveBatchCount == 1, "Batch should be active before timeout");

        await Task.Delay(100);
        collector.PruneStaleBatches();
        Check(collector.ActiveBatchCount == 0, "Stale batch should have been pruned after timeout");
    }

    private static void TestInvalidArguments()
    {
        var collector = new BatchChunkCollector();
        Check(collector.AddChunk("", 0, 1, true, new[] { "https://example.com" }) == null, "Empty batchId rejected");
        Check(collector.AddChunk("b", -1, 1, true, new[] { "https://example.com" }) == null, "Negative chunkIndex rejected");
        Check(collector.AddChunk("b", 0, 0, true, new[] { "https://example.com" }) == null, "Zero totalChunks rejected");
        Check(collector.AddChunk("b", 1, 1, true, new[] { "https://example.com" }) == null, "chunkIndex >= totalChunks rejected");
    }
}
