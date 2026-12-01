using System.Text.Json;

namespace NT.Torrent;

sealed class SavedTorrent
{
    public string Id { get; set; } = "";
    public string SavePath { get; set; } = "";
    /// <summary>File name inside the state "torrents" directory.</summary>
    public string TorrentFile { get; set; } = "";
    public int[] Priorities { get; set; } = [];
    public long[] FileDownloaded { get; set; } = [];
    public DateTimeOffset? AddedUtc { get; set; }
    public int QueueOrder { get; set; }
    public bool ForceStarted { get; set; }
    public bool PausedByQueue { get; set; }
    public int MaxDownloadRate { get; set; }
    public int MaxUploadRate { get; set; }
    public long CumulativeUploaded { get; set; }
    public long CumulativeDownloaded { get; set; }
    public double SeedRatioLimit { get; set; }
    public string Category { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public List<string> WebSeeds { get; set; } = [];
    public bool IsSequential { get; set; }
}

sealed class SavedState
{
    public int Version { get; set; } = 1;
    public List<SavedTorrent> Torrents { get; set; } = [];
    public List<string> BannedIps { get; set; } = [];
}

/// <summary>Torrent list persisted as JSON plus a copy of each .torrent in the state directory.</summary>
sealed class TorrentStateStore(string stateDir)
{
    public string StateDir { get; } = stateDir;
    public string TorrentsDir => Path.Combine(StateDir, "torrents");
    public string CacheDir => Path.Combine(StateDir, "cache");
    string StatePath => Path.Combine(StateDir, "torrents.json");

    public void EnsureDirs() { Directory.CreateDirectory(TorrentsDir); Directory.CreateDirectory(CacheDir); }

    public string TorrentPath(string id) => Path.Combine(TorrentsDir, id + ".torrent");

    public void WriteTorrent(string id, byte[] data) => AtomicWrite(TorrentPath(id), data);

    public SavedState Load(out string? warning)
    {
        warning = null;
        if (!File.Exists(StatePath)) return new SavedState();
        try
        {
            return JsonSerializer.Deserialize<SavedState>(File.ReadAllBytes(StatePath)) ?? new SavedState();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Fail closed: keep the unreadable file for inspection and start empty.
            var bad = StatePath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            try { File.Move(StatePath, bad, true); } catch { /* ignore */ }
            warning = "Torrent state was unreadable and was moved to " + bad + ": " + ex.Message;
            return new SavedState();
        }
    }

    public void Save(SavedState state) =>
        AtomicWrite(StatePath, JsonSerializer.SerializeToUtf8Bytes(state, new JsonSerializerOptions { WriteIndented = true }));

    static void AtomicWrite(string path, byte[] data)
    {
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, path, true);
    }
}
