using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using NT.Core;

namespace NT.App;

public enum NotificationStyle
{
    Toast,
    Window,
    None
}

public sealed class AppSettings
{
    public string DownloadDirectory { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    /// <summary>Theme id from <see cref="ThemeCatalog"/> (Light, Dark, System, Midnight, ...). Unknown values load as Light.</summary>
    public string Theme { get; set; } = "Light";
    /// <summary>Optional #RRGGBB accent that replaces the theme's own accent; null = the theme's accent.</summary>
    public string? AccentOverride { get; set; }
    public int MaxSegments { get; set; } = 8;
    public int MaxConcurrentDownloads { get; set; } = 3;
    public int RetryCount { get; set; } = 3;
    public int RequestTimeoutSeconds { get; set; } = 30;
    public bool EnableDynamicSegmentation { get; set; } = true;
    public long? GlobalSpeedLimitBytesPerSecond { get; set; }
    public bool EnableClipboardMonitoring { get; set; } = false;
    public bool ShowCompletionDialog { get; set; } = true;
    public bool ShowCompletionToast { get; set; } = true;
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public NotificationStyle NotificationStyle { get; set; } = NotificationStyle.Toast;
    public bool ShowProgressForCapturedDownloads { get; set; } = true;
    /// <summary>Re-open (or restore) a download's own window when it finishes, in the Complete state. A download can override this in its 'Options on completion' tab.</summary>
    public bool ShowProgressOnCompletion { get; set; } = true;
    public bool PlayCompletionSound { get; set; } = true;
    public bool AutoExtractZip { get; set; } = false;
    public bool ShowSplashScreen { get; set; } = false;
    public bool ShowMiniWidget { get; set; } = false;
    public double? MiniWidgetLeft { get; set; }
    public double? MiniWidgetTop { get; set; }
    public bool EnableBandwidthSchedule { get; set; } = false;
    public int ScheduledSpeedLimitKiB { get; set; } = 512;
    public int ScheduleStartHour { get; set; } = 8;
    public int ScheduleEndHour { get; set; } = 23;
    // Updates: checked periodically via Cloudflare Worker CDN or GitHub release fallback.
    public bool CheckForUpdates { get; set; } = true;
    public string UpdateEndpoint { get; set; } = "";
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }
    public string SkippedUpdateVersion { get; set; } = "";
    /// <summary>Settings schema marker. 2 = category folders default to on; 3 = completion sound defaults to on (a persisted false from the old default is switched once on load); 4 = 'open the download window when a download finishes' defaults to on; 5 = extension installation guide shown once after install/upgrade. The migrations run once; later explicit choices carry the new marker.</summary>
    public int SettingsSchema { get; set; } = CurrentSchema;
    public const int CurrentSchema = 5;
    /// <summary>Set to true once the browser-extension installation guide has been shown. Reset to false on upgrade from schema &lt; 5 so existing users see it once after upgrading to 1.5.0.</summary>
    public bool ExtensionGuideShown { get; set; } = false;
    public bool EnableCategoryFolders { get; set; } = true;
    public string ProgramsFolder { get; set; } = "Programs";
    public string CompressedFolder { get; set; } = "Compressed";
    public string MusicFolder { get; set; } = "Music";
    public string VideoFolder { get; set; } = "Video";
    public string DocumentsFolder { get; set; } = "Documents";
    // 'When all downloads finish'. CompletionAction is the remembered choice; SessionCompletionAction is what is live in this run.
    [JsonConverter(typeof(JsonStringEnumConverter))] public CompletionActionKind CompletionAction { get; set; } = CompletionActionKind.None;
    public bool CompletionRemember { get; set; } = false;
    public bool CompletionForceClose { get; set; } = false;
    public bool CompletionIgnoreScheduled { get; set; } = false;
    public bool RunProgramEnabled { get; set; } = false;
    public string RunProgramPath { get; set; } = "";
    public string RunProgramArguments { get; set; } = "";
    // Torrents. Defaults keep seeding forever; "stop at ratio" is an explicit opt-in. Empty folder = general rules.
    public string TorrentDownloadDirectory { get; set; } = "";
    public int TorrentListenPort { get; set; } = 6881;
    public bool TorrentEnableDht { get; set; } = true;
    public bool TorrentEnablePex { get; set; } = true;
    public bool TorrentEnableLsd { get; set; } = true;
    public bool TorrentEnablePortForwarding { get; set; } = true;
    [JsonConverter(typeof(JsonStringEnumConverter))] public TorrentEncryptionMode TorrentEncryption { get; set; } = TorrentEncryptionMode.Enabled;
    public int TorrentMaxConnections { get; set; } = 150;
    public int TorrentMaxDownloadKiB { get; set; } = 0;
    public int TorrentMaxUploadKiB { get; set; } = 0;
    public bool TorrentStopSeedingAtRatio { get; set; } = false;
    public double TorrentSeedRatioLimit { get; set; } = 1.0;
    // Proxy. The password is never stored in clear text: ProxyPasswordProtected is a Windows DPAPI (current user) blob.
    [JsonConverter(typeof(JsonStringEnumConverter))] public ProxyKind ProxyType { get; set; } = ProxyKind.None;
    public string ProxyHost { get; set; } = "";
    public int ProxyPort { get; set; } = 8080;
    public string ProxyUsername { get; set; } = "";
    public string ProxyPasswordProtected { get; set; } = "";
    public string DebridKeysProtected { get; set; } = "";
    public string ArchivePasswordsProtected { get; set; } = "";
    public bool EnableMultiLinkClipboardGrabber { get; set; } = false;
    public bool AutoShowLinkGrabberOnBatch { get; set; } = true;
    public int TorrentMaxActiveDownloads { get; set; } = 3;
    public int TorrentMaxActiveSeeds { get; set; } = 3;
    public string TorrentCompletedDirectory { get; set; } = "";
    public bool TorrentMoveCompleted { get; set; } = false;
    public string TorrentBindInterfaceIp { get; set; } = "";
    public string TorrentBlocklistPath { get; set; } = "";
    public int TorrentDiskCacheMiB { get; set; } = 32;
    public bool ProxyResolveHostsThroughProxy { get; set; } = true;
    public bool ProxyForDownloads { get; set; } = true;
    public bool ProxyForPeers { get; set; } = true;
    public bool ProxyForTrackers { get; set; } = true;
    [JsonIgnore] public CompletionActionKind SessionCompletionAction { get; set; } = CompletionActionKind.None;
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalSettings { get; set; }

    public static AppSettings Load(string directory)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "settings.json")));
            if (document.RootElement.ValueKind != JsonValueKind.Object) return new();
            var settings = new AppSettings { SettingsSchema = 0 }; // a file without the marker predates schema 2
            var properties = typeof(AppSettings).GetProperties().Where(p => p.Name != nameof(AdditionalSettings)).ToDictionary(p => p.Name);
            foreach (var field in document.RootElement.EnumerateObject())
            {
                if (!properties.TryGetValue(field.Name, out var property))
                {
                    (settings.AdditionalSettings ??= new())[field.Name] = field.Value.Clone();
                    continue;
                }
                try { property.SetValue(settings, field.Value.Deserialize(property.PropertyType, EnumNames)); }
                catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException) { }
            }
            if (settings.SettingsSchema < 2) settings.EnableCategoryFolders = true; // one-time switch; explicit choices saved afterwards carry schema 2
            if (settings.SettingsSchema < 3) settings.PlayCompletionSound = true; // one-time: the old default was off
            if (settings.SettingsSchema < 4) settings.ShowProgressOnCompletion = true; // one-time: the option did not exist before
            if (settings.SettingsSchema < 5) settings.ExtensionGuideShown = false;  // one-time: show the extension guide after upgrading to 1.5.0
            settings.NotificationStyle = settings.ShowCompletionDialog
                ? NotificationStyle.Window
                : (settings.ShowCompletionToast ? NotificationStyle.Toast : NotificationStyle.None);
            settings.SettingsSchema = CurrentSchema;
            if (string.IsNullOrWhiteSpace(settings.DownloadDirectory) || !Path.IsPathFullyQualified(settings.DownloadDirectory)) settings.DownloadDirectory = new AppSettings().DownloadDirectory;
            else if (string.Equals(Path.GetFileName(settings.DownloadDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), "New Download Manager", StringComparison.OrdinalIgnoreCase)) settings.DownloadDirectory = new AppSettings().DownloadDirectory;
            settings.Theme = ThemeCatalog.Normalize(settings.Theme);
            settings.AccentOverride = ThemeCatalog.NormalizeAccent(settings.AccentOverride);
            settings.MaxSegments = Bound(settings.MaxSegments, 1, 32, 8);
            settings.MaxConcurrentDownloads = Bound(settings.MaxConcurrentDownloads, 1, 16, 3);
            settings.RetryCount = Bound(settings.RetryCount, 0, 8, 3);
            settings.RequestTimeoutSeconds = Bound(settings.RequestTimeoutSeconds, 1, 300, 30);
            settings.TorrentListenPort = Bound(settings.TorrentListenPort, 1, 65535, 6881);
            settings.TorrentMaxConnections = Bound(settings.TorrentMaxConnections, 1, 10000, 150);
            settings.TorrentMaxDownloadKiB = Bound(settings.TorrentMaxDownloadKiB, 0, 2_000_000, 0);
            settings.TorrentMaxUploadKiB = Bound(settings.TorrentMaxUploadKiB, 0, 2_000_000, 0);
            if (!double.IsFinite(settings.TorrentSeedRatioLimit) || settings.TorrentSeedRatioLimit < 0.1 || settings.TorrentSeedRatioLimit > 1000) settings.TorrentSeedRatioLimit = 1.0;
            if (!Enum.IsDefined(settings.TorrentEncryption)) settings.TorrentEncryption = TorrentEncryptionMode.Enabled;
            if (!Enum.IsDefined(settings.ProxyType)) settings.ProxyType = ProxyKind.None;
            settings.ProxyHost = (settings.ProxyHost ?? "").Trim(); settings.ProxyUsername ??= ""; settings.ProxyPasswordProtected ??= "";
            settings.ProxyPort = Bound(settings.ProxyPort, 1, 65535, 8080);
            settings.TorrentDownloadDirectory = (settings.TorrentDownloadDirectory ?? "").Trim();
            if (settings.TorrentDownloadDirectory.Length > 0 && !Path.IsPathFullyQualified(settings.TorrentDownloadDirectory)) settings.TorrentDownloadDirectory = "";
            settings.DebridKeysProtected ??= "";
            settings.ArchivePasswordsProtected ??= "";
            settings.TorrentMaxActiveDownloads = Bound(settings.TorrentMaxActiveDownloads, 0, 100, 3);
            settings.TorrentMaxActiveSeeds = Bound(settings.TorrentMaxActiveSeeds, 0, 100, 3);
            settings.TorrentDiskCacheMiB = Bound(settings.TorrentDiskCacheMiB, 0, 512, 32);
            settings.TorrentCompletedDirectory = (settings.TorrentCompletedDirectory ?? "").Trim();
            if (settings.TorrentCompletedDirectory.Length > 0 && !Path.IsPathFullyQualified(settings.TorrentCompletedDirectory)) settings.TorrentCompletedDirectory = "";
            settings.TorrentBindInterfaceIp = (settings.TorrentBindInterfaceIp ?? "").Trim();
            if (settings.TorrentBindInterfaceIp.Length > 0 && !System.Net.IPAddress.TryParse(settings.TorrentBindInterfaceIp, out _)) settings.TorrentBindInterfaceIp = "";
            settings.TorrentBlocklistPath = (settings.TorrentBlocklistPath ?? "").Trim();
            if (!Enum.IsDefined(settings.CompletionAction)) settings.CompletionAction = CompletionActionKind.None;
            settings.RunProgramPath ??= ""; settings.RunProgramArguments ??= ""; settings.SkippedUpdateVersion ??= "";
            settings.SessionCompletionAction = settings.CompletionRemember ? settings.CompletionAction : CompletionActionKind.None;
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) { return new(); }
    }
    private static readonly JsonSerializerOptions EnumNames = new() { Converters = { new JsonStringEnumConverter() } };
    private static int Bound(int value, int min, int max, int fallback) => value >= min && value <= max ? value : fallback;
    public AppSettings Copy() { var copy = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this))!; copy.SessionCompletionAction = SessionCompletionAction; return copy; }
    // Update the shared instance only after durable persistence succeeds.
    public void CopyFrom(AppSettings source)
    {
        DownloadDirectory = source.DownloadDirectory; Theme = source.Theme; AccentOverride = source.AccentOverride;
        MaxSegments = source.MaxSegments; MaxConcurrentDownloads = source.MaxConcurrentDownloads;
        RetryCount = source.RetryCount; RequestTimeoutSeconds = source.RequestTimeoutSeconds;
        EnableDynamicSegmentation = source.EnableDynamicSegmentation;
        ShowCompletionDialog = source.ShowCompletionDialog; ShowCompletionToast = source.ShowCompletionToast; NotificationStyle = source.NotificationStyle; ShowProgressForCapturedDownloads = source.ShowProgressForCapturedDownloads; ShowProgressOnCompletion = source.ShowProgressOnCompletion; PlayCompletionSound = source.PlayCompletionSound; AutoExtractZip = source.AutoExtractZip;
        ShowSplashScreen = source.ShowSplashScreen;
        ShowMiniWidget = source.ShowMiniWidget; MiniWidgetLeft = source.MiniWidgetLeft; MiniWidgetTop = source.MiniWidgetTop; EnableBandwidthSchedule = source.EnableBandwidthSchedule; ScheduledSpeedLimitKiB = source.ScheduledSpeedLimitKiB; ScheduleStartHour = source.ScheduleStartHour; ScheduleEndHour = source.ScheduleEndHour;
        EnableCategoryFolders = source.EnableCategoryFolders; SettingsSchema = source.SettingsSchema;
        ProgramsFolder = source.ProgramsFolder; CompressedFolder = source.CompressedFolder;
        MusicFolder = source.MusicFolder; VideoFolder = source.VideoFolder; DocumentsFolder = source.DocumentsFolder;
        CompletionAction = source.CompletionAction; CompletionRemember = source.CompletionRemember;
        CompletionForceClose = source.CompletionForceClose; CompletionIgnoreScheduled = source.CompletionIgnoreScheduled;
        RunProgramEnabled = source.RunProgramEnabled; RunProgramPath = source.RunProgramPath; RunProgramArguments = source.RunProgramArguments;
        TorrentDownloadDirectory = source.TorrentDownloadDirectory; TorrentListenPort = source.TorrentListenPort;
        TorrentEnableDht = source.TorrentEnableDht; TorrentEnablePex = source.TorrentEnablePex; TorrentEnableLsd = source.TorrentEnableLsd;
        TorrentEnablePortForwarding = source.TorrentEnablePortForwarding; TorrentEncryption = source.TorrentEncryption;
        TorrentMaxConnections = source.TorrentMaxConnections; TorrentMaxDownloadKiB = source.TorrentMaxDownloadKiB; TorrentMaxUploadKiB = source.TorrentMaxUploadKiB;
        TorrentStopSeedingAtRatio = source.TorrentStopSeedingAtRatio; TorrentSeedRatioLimit = source.TorrentSeedRatioLimit;
        ProxyType = source.ProxyType; ProxyHost = source.ProxyHost; ProxyPort = source.ProxyPort; ProxyUsername = source.ProxyUsername;
        ProxyPasswordProtected = source.ProxyPasswordProtected; ProxyResolveHostsThroughProxy = source.ProxyResolveHostsThroughProxy;
        DebridKeysProtected = source.DebridKeysProtected; ArchivePasswordsProtected = source.ArchivePasswordsProtected;
        EnableMultiLinkClipboardGrabber = source.EnableMultiLinkClipboardGrabber; AutoShowLinkGrabberOnBatch = source.AutoShowLinkGrabberOnBatch;
        TorrentMaxActiveDownloads = source.TorrentMaxActiveDownloads; TorrentMaxActiveSeeds = source.TorrentMaxActiveSeeds;
        TorrentCompletedDirectory = source.TorrentCompletedDirectory; TorrentMoveCompleted = source.TorrentMoveCompleted;
        TorrentBindInterfaceIp = source.TorrentBindInterfaceIp; TorrentBlocklistPath = source.TorrentBlocklistPath;
        TorrentDiskCacheMiB = source.TorrentDiskCacheMiB;
        ProxyForDownloads = source.ProxyForDownloads; ProxyForPeers = source.ProxyForPeers; ProxyForTrackers = source.ProxyForTrackers;
        CheckForUpdates = source.CheckForUpdates; UpdateEndpoint = source.UpdateEndpoint; LastUpdateCheckUtc = source.LastUpdateCheckUtc; SkippedUpdateVersion = source.SkippedUpdateVersion;
        SessionCompletionAction = source.SessionCompletionAction;
        AdditionalSettings = source.AdditionalSettings;
    }
    /// <summary>Stores the password protected for the current Windows user; an empty value clears it. Never writes clear text.</summary>
    public void SetProxyPassword(string? password) => ProxyPasswordProtected = string.IsNullOrEmpty(password) ? "" : ProxySecret.Protect(password);
    public bool HasProxyPassword => ProxyPasswordProtected.Length > 0;
    public bool HasDebridKeys => DebridKeysProtected.Length > 0;
    public bool HasArchivePasswords => ArchivePasswordsProtected.Length > 0;

    private static readonly byte[] SecretsEntropy = System.Text.Encoding.UTF8.GetBytes("NeoDM.Secrets.v1");

    public IReadOnlyList<DebridCredential> GetDebridCredentials()
    {
        var json = UnprotectScoped(DebridKeysProtected, SecretsEntropy);
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var items = JsonSerializer.Deserialize<List<StoredDebridEntry>>(json);
            if (items is null) return [];
            return items
                .Where(x => Enum.TryParse<DebridProvider>(x.Provider, true, out _) && !string.IsNullOrWhiteSpace(x.Token))
                .Select(x => new DebridCredential(Enum.Parse<DebridProvider>(x.Provider, true), x.Token, x.Enabled))
                .ToList();
        }
        catch { return []; }
    }

    public void SetDebridCredentials(IEnumerable<DebridCredential>? credentials)
    {
        var list = (credentials ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c.ApiToken))
            .Select(c => new StoredDebridEntry(c.Provider.ToString(), c.ApiToken.Trim(), c.Enabled))
            .ToList();
        DebridKeysProtected = list.Count == 0 ? "" : ProtectScoped(JsonSerializer.Serialize(list), SecretsEntropy);
    }

    public IReadOnlyList<string> GetArchivePasswords()
    {
        var json = UnprotectScoped(ArchivePasswordsProtected, SecretsEntropy);
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return (JsonSerializer.Deserialize<List<string>>(json) ?? [])
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }
        catch { return []; }
    }

    public void SetArchivePasswords(IEnumerable<string>? passwords)
    {
        var list = (passwords ?? [])
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        ArchivePasswordsProtected = list.Count == 0 ? "" : ProtectScoped(JsonSerializer.Serialize(list), SecretsEntropy);
    }

    private sealed record StoredDebridEntry(string Provider, string Token, bool Enabled);

    private static string ProtectScoped(string plain, byte[] entropy) =>
        Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(plain), entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser));

    private static string? UnprotectScoped(string? blob, byte[] entropy)
    {
        if (string.IsNullOrEmpty(blob)) return null;
        try { return System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(blob), entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser)); }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException) { return null; }
    }
    /// <summary>The configured proxy (with the decrypted password, kept in memory only), or null when none is set.
    /// A password that cannot be decrypted (other user/machine) is treated as absent rather than an error.</summary>
    public ProxyOptions? BuildProxy()
    {
        if (ProxyType == ProxyKind.None || string.IsNullOrWhiteSpace(ProxyHost)) return null;
        var proxy = new ProxyOptions
        {
            Kind = ProxyType, Host = ProxyHost.Trim(), Port = ProxyPort,
            Username = ProxyUsername.Length > 0 ? ProxyUsername : null,
            Password = ProxyUsername.Length > 0 ? ProxySecret.TryUnprotect(ProxyPasswordProtected) : null,
            ResolveHostsThroughProxy = ProxyResolveHostsThroughProxy
        };
        return proxy.IsEnabled ? proxy : null;
    }
    public void Save(string directory)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "settings.json");
        string temporary = Path.Combine(directory, ".settings-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, this, new JsonSerializerOptions { WriteIndented = true });
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

public enum TorrentEncryptionMode { Disabled, Enabled, Required }

/// <summary>Windows DPAPI (CurrentUser) wrapper: secrets are readable only by the same Windows account on the same machine.</summary>
public static class ProxySecret
{
    private static readonly byte[] Entropy = System.Text.Encoding.UTF8.GetBytes("NeoDM.Proxy.v1");
    public static string Protect(string plain) =>
        Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(plain), Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser));
    public static string? TryUnprotect(string? protectedText)
    {
        if (string.IsNullOrEmpty(protectedText)) return null;
        try { return System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(protectedText), Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser)); }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException) { return null; }
    }
}
