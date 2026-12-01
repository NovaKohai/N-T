using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NT.Core;

public enum LinkStatus
{
    Unknown,
    Online,
    Offline,
    Cooldown,
    NeedsVerification,
    NeedsDebrid
}

public sealed record HostProbeResult(
    string OriginalUrl,
    LinkStatus Status,
    string? DirectUrl = null,
    string? FileName = null,
    long? SizeBytes = null,
    string ProviderName = "",
    TimeSpan? RetryAfter = null,
    IReadOnlyList<HostProbeResult>? FolderChildren = null,
    string? Error = null,
    string? PackageHint = null,
    IReadOnlyDictionary<string, string>? ExtraHeaders = null);

public interface IHostResolver
{
    string Name { get; }
    bool CanHandle(Uri uri);
    Task<HostProbeResult> ProbeAsync(Uri uri, HttpClient http, bool allowLoopbackForTesting, CancellationToken ct);
}

/// <summary>
/// Pure .NET 8 cryptographic helpers for Mega.nz metadata attributes (AES-128-CBC zero IV),
/// folder node keys (AES-128-ECB), file stream chunks (AES-128-CTR), and CBC-MAC Meta-MAC verification.
/// </summary>
public static class MegaCryptoHelper
{
    private static readonly long[] ChunkSizesPrefix =
    [
        131072, 262144, 393216, 524288, 655360, 786432, 917504
    ];

    public static bool TryParseUrl(Uri uri, out bool isFolder, out string id, out byte[] rawKey)
    {
        isFolder = false;
        id = "";
        rawKey = Array.Empty<byte>();
        if (!IsMegaHost(uri.Host)) return false;

        string path = uri.AbsolutePath.Trim('/');
        string frag = uri.Fragment.TrimStart('#');

        // Format 1: /file/<id>#<key> or /folder/<id>#<key>
        var m = Regex.Match(path, @"^(file|folder)/([A-Za-z0-9_-]{6,})$", RegexOptions.IgnoreCase);
        if (m.Success && !string.IsNullOrWhiteSpace(frag))
        {
            isFolder = m.Groups[1].Value.Equals("folder", StringComparison.OrdinalIgnoreCase);
            id = m.Groups[2].Value;
            string keyStr = frag.Split('/')[0];
            return TryDecodeBase64Url(keyStr, out rawKey) && rawKey.Length is 16 or 32;
        }

        // Format 2: /#!<id>!<key> or /#F!<id>!<key>
        if (frag.StartsWith('!') || frag.StartsWith("F!", StringComparison.OrdinalIgnoreCase) || frag.StartsWith("N!", StringComparison.OrdinalIgnoreCase))
        {
            var parts = frag.Split('!');
            if (parts.Length >= 3)
            {
                isFolder = parts[0].Equals("F", StringComparison.OrdinalIgnoreCase);
                id = parts[1];
                return TryDecodeBase64Url(parts[2], out rawKey) && rawKey.Length is 16 or 32;
            }
        }
        return false;
    }

    public static bool IsMegaHost(string? host) =>
        !string.IsNullOrEmpty(host) &&
        (host.Equals("mega.nz", StringComparison.OrdinalIgnoreCase) ||
         host.EndsWith(".mega.nz", StringComparison.OrdinalIgnoreCase) ||
         host.Equals("mega.co.nz", StringComparison.OrdinalIgnoreCase) ||
         host.EndsWith(".mega.co.nz", StringComparison.OrdinalIgnoreCase));

    public static bool TryDecodeBase64Url(string input, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(input)) return false;
        string s = input.Trim().Replace('-', '+').Replace('_', '/');
        int mod = s.Length % 4;
        if (mod == 1) return false;
        if (mod == 2) s += "==";
        else if (mod == 3) s += "=";
        try
        {
            bytes = Convert.FromBase64String(s);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static (byte[] AesKey16, byte[] Nonce8, byte[] ExpectedMetaMac8) UnfoldFileKey(ReadOnlySpan<byte> key32)
    {
        if (key32.Length == 16)
            return (key32.ToArray(), new byte[8], new byte[8]);
        if (key32.Length != 32)
            throw new ArgumentException("Mega file key must be 16 or 32 bytes.", nameof(key32));

        var aesKey = new byte[16];
        for (int i = 0; i < 16; i++)
            aesKey[i] = (byte)(key32[i] ^ key32[i + 16]);

        var nonce = key32.Slice(16, 8).ToArray();
        var metaMac = key32.Slice(24, 8).ToArray();
        return (aesKey, nonce, metaMac);
    }

    public static byte[] DecryptNodeKeyEcb(ReadOnlySpan<byte> encryptedKey, ReadOnlySpan<byte> masterKey16)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.Key = masterKey16.ToArray();
        using var dec = aes.CreateDecryptor();
        var output = new byte[encryptedKey.Length];
        dec.TransformBlock(encryptedKey.ToArray(), 0, encryptedKey.Length, output, 0);
        return output;
    }

    public static string? TryDecryptAttributeName(ReadOnlySpan<byte> encryptedAttrs, ReadOnlySpan<byte> aesKey16)
    {
        if (encryptedAttrs.Length < 16 || encryptedAttrs.Length % 16 != 0) return null;
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        aes.Key = aesKey16.ToArray();
        aes.IV = new byte[16];
        using var dec = aes.CreateDecryptor();
        var plain = dec.TransformFinalBlock(encryptedAttrs.ToArray(), 0, encryptedAttrs.Length);
        var text = Encoding.UTF8.GetString(plain).TrimEnd('\0');
        if (!text.StartsWith("MEGA{", StringComparison.Ordinal)) return null;
        var json = text[4..];
        int lastBrace = json.LastIndexOf('}');
        if (lastBrace < 0) return null;
        using var doc = JsonDocument.Parse(json[..(lastBrace + 1)]);
        return doc.RootElement.TryGetProperty("n", out var np) ? np.GetString() : null;
    }

    public static List<(long Offset, int Length)> ComputeChunks(long totalSize)
    {
        var list = new List<(long, int)>();
        if (totalSize <= 0) return list;
        long offset = 0;
        int idx = 0;
        while (offset < totalSize)
        {
            long maxChunk = idx < ChunkSizesPrefix.Length ? ChunkSizesPrefix[idx] : 1048576;
            int len = (int)Math.Min(maxChunk, totalSize - offset);
            list.Add((offset, len));
            offset += len;
            idx++;
        }
        return list;
    }

    /// <summary>Decrypts a Mega stream chunk starting at <paramref name="chunkOffset"/> and computes its 16-byte CBC-MAC.</summary>
    public static byte[] DecryptChunk(ReadOnlySpan<byte> cipherChunk, long chunkOffset, ReadOnlySpan<byte> aesKey16, ReadOnlySpan<byte> nonce8, Span<byte> outPlain)
    {
        if (outPlain.Length < cipherChunk.Length) throw new ArgumentException("Output span too small.");

        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.Key = aesKey16.ToArray();
        using var ecb = aes.CreateEncryptor();

        Span<byte> ctrBlock = stackalloc byte[16];
        nonce8.CopyTo(ctrBlock[..8]);
        ulong blockCounter = (ulong)(chunkOffset / 16);

        var counterArr = new byte[16];
        var keystream = new byte[16];
        int pos = 0;
        while (pos < cipherChunk.Length)
        {
            ctrBlock.CopyTo(counterArr);
            BinaryPrimitives.WriteUInt64BigEndian(counterArr.AsSpan(8, 8), blockCounter++);
            ecb.TransformBlock(counterArr, 0, 16, keystream, 0);
            int take = Math.Min(16, cipherChunk.Length - pos);
            for (int i = 0; i < take; i++)
                outPlain[pos + i] = (byte)(cipherChunk[pos + i] ^ keystream[i]);
            pos += take;
        }

        // Compute Mega chunk CBC-MAC (16-byte IV = [nonce8 | nonce8], zero-padded tail)
        var macState = new byte[16];
        nonce8.CopyTo(macState.AsSpan(0, 8));
        nonce8.CopyTo(macState.AsSpan(8, 8));
        var blockBuf = new byte[16];
        for (int i = 0; i < cipherChunk.Length; i += 16)
        {
            int take = Math.Min(16, cipherChunk.Length - i);
            Array.Clear(blockBuf);
            for (int j = 0; j < take; j++)
                blockBuf[j] = (byte)(macState[j] ^ outPlain[i + j]);
            if (take < 16)
            {
                for (int j = take; j < 16; j++)
                    blockBuf[j] = macState[j];
            }
            ecb.TransformBlock(blockBuf, 0, 16, macState, 0);
        }
        return macState;
    }

    public static byte[] ComputeFinalMetaMac(IReadOnlyList<byte[]> chunkMacs, ReadOnlySpan<byte> aesKey16)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.Key = aesKey16.ToArray();
        using var ecb = aes.CreateEncryptor();

        var state = new byte[16];
        var xored = new byte[16];
        foreach (var cm in chunkMacs)
        {
            for (int i = 0; i < 16; i++)
                xored[i] = (byte)(state[i] ^ cm[i]);
            ecb.TransformBlock(xored, 0, 16, state, 0);
        }

        var metaMac = new byte[8];
        for (int i = 0; i < 4; i++)
        {
            metaMac[i] = (byte)(state[i] ^ state[i + 4]);
            metaMac[i + 4] = (byte)(state[i + 8] ^ state[i + 12]);
        }
        return metaMac;
    }

    public static bool VerifyMetaMac(IReadOnlyList<byte[]> chunkMacs, ReadOnlySpan<byte> aesKey16, ReadOnlySpan<byte> expectedMetaMac8)
    {
        var actual = ComputeFinalMetaMac(chunkMacs, aesKey16);
        return CryptographicOperations.FixedTimeEquals(actual, expectedMetaMac8);
    }
}

public static class HostResolverRegistry
{
    public const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly IReadOnlyList<IHostResolver> Resolvers =
    [
        new DatanodesResolver(),
        new FuckingfastResolver(),
        new CivitaiResolver(),
        new MediaFireResolver(),
        new GoFileResolver(),
        new PixeldrainResolver(),
        new KrakenfilesResolver(),
        new BuzzheavierResolver(),
        new VikingfileResolver(),
        new CyberfileResolver(),
        new OneFichierResolver(),
        new GoogleDriveResolver(),
        new DropboxResolver(),
        new GitHubReleaseResolver(),
        new MegaNzResolver()
    ];

    public static IHostResolver? Match(Uri? uri) => uri is null ? null : Resolvers.FirstOrDefault(r => r.CanHandle(uri));

    public static bool CanResolve(Uri? uri) => Match(uri) is not null;

    internal static bool ContainsAntiBotChallenge(string body) =>
        body.Contains("cf-turnstile", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("challenges.cloudflare.com", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("hcaptcha.com/1/api.js", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("g-recaptcha", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("Just a moment...", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("Attention Required", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("Enable JavaScript and cookies", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("robot check", StringComparison.OrdinalIgnoreCase);

    internal static HostProbeResult? CheckChallengeOrHttpError(
        HttpResponseMessage resp,
        string body,
        string originalUrl,
        string provider,
        string? fileName = null,
        long? size = null)
    {
        bool cfMitigated = resp.Headers.TryGetValues("Cf-Mitigated", out var cfVals) &&
                           cfVals.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase));

        if ((int)resp.StatusCode is 404 or 410)
            return new HostProbeResult(originalUrl, LinkStatus.Offline, FileName: fileName, SizeBytes: size, ProviderName: provider, Error: $"File not found (HTTP {(int)resp.StatusCode}).");

        if ((int)resp.StatusCode == 429)
            return new HostProbeResult(originalUrl, LinkStatus.Cooldown, FileName: fileName, SizeBytes: size, ProviderName: provider, RetryAfter: resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(60), Error: $"{provider} rate limit (HTTP 429).");

        if (cfMitigated || ContainsAntiBotChallenge(body) || (int)resp.StatusCode is 403 or 503)
            return new HostProbeResult(originalUrl, LinkStatus.NeedsVerification, FileName: fileName, SizeBytes: size, ProviderName: provider, Error: "Verification required in browser or Debrid.");

        if (!resp.IsSuccessStatusCode)
            return new HostProbeResult(originalUrl, LinkStatus.Unknown, FileName: fileName, SizeBytes: size, ProviderName: provider, Error: $"{provider} returned HTTP {(int)resp.StatusCode}.");

        return null;
    }

    internal static HttpRequestMessage BrowserGet(Uri uri, Uri? referer = null, HttpMethod? method = null)
    {
        var req = new HttpRequestMessage(method ?? HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        if (referer is not null) req.Headers.Referrer = referer;
        return req;
    }
}

internal sealed class CivitaiResolver : IHostResolver
{
    public string Name => "Civitai";
    public bool CanHandle(Uri uri) =>
        uri.Host.Equals("civitai.com", StringComparison.OrdinalIgnoreCase) ||
        uri.Host.EndsWith(".civitai.com", StringComparison.OrdinalIgnoreCase) ||
        uri.Host.Equals("civitai.red", StringComparison.OrdinalIgnoreCase) ||
        uri.Host.EndsWith(".civitai.red", StringComparison.OrdinalIgnoreCase);

    public async Task<HostProbeResult> ProbeAsync(Uri uri, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        var versionMatch = Regex.Match(uri.AbsolutePath, @"^/(?:api/download/models|model-versions)/(\d+)", RegexOptions.IgnoreCase);
        var modelMatch = Regex.Match(uri.AbsolutePath, @"^/models/(\d+)", RegexOptions.IgnoreCase);
        string? fileId = TryGetQueryParam(uri, "fileId");
        string? qVersionId = TryGetQueryParam(uri, "modelVersionId");
        string? versionId = versionMatch.Success ? versionMatch.Groups[1].Value : qVersionId;

        string origin = allowLoopback && IPAddress.TryParse(uri.Host, out _)
            ? uri.GetLeftPart(UriPartial.Authority)
            : $"https://{uri.Host}";

        if (!string.IsNullOrEmpty(versionId))
        {
            var apiUri = new Uri($"{origin}/api/v1/model-versions/{versionId}");
            return await ProbeVersionApiAsync(uri, apiUri, fileId, http, allowLoopback, ct).ConfigureAwait(false);
        }

        if (modelMatch.Success)
        {
            var apiUri = new Uri($"{origin}/api/v1/models/{modelMatch.Groups[1].Value}");
            using var resp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, apiUri, u => HostResolverRegistry.BrowserGet(u), allowLoopback, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return new HostProbeResult(uri.AbsoluteUri, (int)resp.StatusCode is 404 or 410 ? LinkStatus.Offline : LinkStatus.Unknown, ProviderName: Name);

            var json = await SsrfHttpGuard.ReadBoundedStringAsync(resp, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("modelVersions", out var versions) && versions.ValueKind == JsonValueKind.Array && versions.GetArrayLength() > 0)
            {
                string? pkgTitle = doc.RootElement.TryGetProperty("name", out var mp) ? mp.GetString() : null;
                return ParseVersionElement(uri, versions[0], fileId, pkgTitle);
            }
        }

        return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Unknown, ProviderName: Name);
    }

    private async Task<HostProbeResult> ProbeVersionApiAsync(Uri originalUri, Uri apiUri, string? fileId, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        try
        {
            using var resp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, apiUri, u => HostResolverRegistry.BrowserGet(u), allowLoopback, ct).ConfigureAwait(false);
            if ((int)resp.StatusCode is 404 or 410)
                return new HostProbeResult(originalUri.AbsoluteUri, LinkStatus.Offline, ProviderName: Name, Error: "Model version not found on Civitai.");
            if (!resp.IsSuccessStatusCode)
                return new HostProbeResult(originalUri.AbsoluteUri, LinkStatus.Unknown, ProviderName: Name);

            var json = await SsrfHttpGuard.ReadBoundedStringAsync(resp, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            return ParseVersionElement(originalUri, doc.RootElement, fileId, null);
        }
        catch
        {
            return new HostProbeResult(originalUri.AbsoluteUri, LinkStatus.Unknown, ProviderName: Name);
        }
    }

    private HostProbeResult ParseVersionElement(Uri originalUri, JsonElement root, string? fileId, string? fallbackPkg)
    {
        string? modelName = fallbackPkg;
        if (string.IsNullOrWhiteSpace(modelName) && root.TryGetProperty("model", out var modelEl) && modelEl.TryGetProperty("name", out var mn))
            modelName = mn.GetString();

        if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() == 0)
            return new HostProbeResult(originalUri.AbsoluteUri, LinkStatus.Unknown, FileName: modelName, ProviderName: Name, PackageHint: modelName);

        JsonElement chosen = files[0];
        bool matchedId = false;
        if (!string.IsNullOrEmpty(fileId))
        {
            foreach (var f in files.EnumerateArray())
            {
                if (f.TryGetProperty("id", out var idEl) && idEl.ToString() == fileId)
                {
                    chosen = f;
                    matchedId = true;
                    break;
                }
            }
        }
        if (!matchedId)
        {
            foreach (var f in files.EnumerateArray())
            {
                if (f.TryGetProperty("primary", out var pr) && pr.ValueKind == JsonValueKind.True)
                {
                    chosen = f;
                    break;
                }
            }
        }

        string? fileName = chosen.TryGetProperty("name", out var np) ? np.GetString() : null;
        long? sizeBytes = chosen.TryGetProperty("sizeKB", out var sk) && sk.TryGetDouble(out var kb) && kb > 0
            ? (long)Math.Round(kb * 1024.0)
            : null;
        string? direct = chosen.TryGetProperty("downloadUrl", out var dlp) ? dlp.GetString() : null;
        string? resolved = !string.IsNullOrWhiteSpace(direct) ? direct : originalUri.AbsoluteUri;

        return new HostProbeResult(
            originalUri.AbsoluteUri,
            LinkStatus.Online,
            DirectUrl: null, // Download endpoint itself may require browser cookies/session; keep original/direct gated safely while reporting exact name & size
            FileName: !string.IsNullOrWhiteSpace(fileName) ? DownloadFileNames.Sanitize(fileName) : modelName,
            SizeBytes: sizeBytes,
            ProviderName: Name,
            PackageHint: modelName);
    }

    private static string? TryGetQueryParam(Uri uri, string key)
    {
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && part[..eq].Equals(key, StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return null;
    }
}

internal sealed class DatanodesResolver : IHostResolver
{
    public string Name => "datanodes.to";
    public bool CanHandle(Uri uri) =>
        uri.Host.Equals("datanodes.to", StringComparison.OrdinalIgnoreCase) ||
        uri.Host.EndsWith(".datanodes.to", StringComparison.OrdinalIgnoreCase);

    public async Task<HostProbeResult> ProbeAsync(Uri uri, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        if (uri.AbsolutePath.StartsWith("/d/", StringComparison.OrdinalIgnoreCase) || (uri.Port != 80 && uri.Port != 443 && uri.Port != -1))
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, uri.AbsoluteUri, Path.GetFileName(uri.AbsolutePath), null, Name);

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments[0].Equals("download", StringComparison.OrdinalIgnoreCase))
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, ProviderName: Name, Error: "Invalid datanodes.to URL structure.");

        string fileCode = segments[0];
        string fileName = segments.Length > 1 ? Uri.UnescapeDataString(segments[^1]) : fileCode;
        string endpoint = uri.IsDefaultPort ? $"https://{uri.Host}/download" : $"{uri.Scheme}://{uri.Authority}/download";
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.TryAddWithoutValidation("User-Agent", HostResolverRegistry.BrowserUserAgent);
        request.Headers.TryAddWithoutValidation("Origin", uri.GetLeftPart(UriPartial.Authority));
        request.Headers.TryAddWithoutValidation("Referer", endpoint);
        request.Headers.TryAddWithoutValidation("Cookie", $"lang=english; file_name={fileName}; file_code={fileCode};");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["op"] = "download2",
            ["id"] = fileCode,
            ["rand"] = "",
            ["referer"] = endpoint,
            ["method_free"] = "Free Download >>",
            ["method_premium"] = "",
            ["dl"] = "1"
        });

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.Headers.Location is { } loc)
        {
            var next = loc.IsAbsoluteUri ? loc : new Uri(uri, loc);
            if (!SsrfHttpGuard.IsAllowedRemoteUri(next, allowLoopback))
                return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, ProviderName: Name, Error: "Blocked unsafe redirect.");
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, next.AbsoluteUri, fileName, null, Name);
        }

        var body = await SsrfHttpGuard.ReadBoundedStringAsync(response, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
        bool hasBotCheck = HostResolverRegistry.ContainsAntiBotChallenge(body)
                        || body.Contains("robot check", StringComparison.OrdinalIgnoreCase)
                        || (int)response.StatusCode is 403 or 503;

        if (!hasBotCheck && response.IsSuccessStatusCode)
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("url", out var urlProp) && urlProp.GetString() is { } rawUrl && !string.IsNullOrWhiteSpace(rawUrl))
                {
                    string direct = Uri.UnescapeDataString(rawUrl);
                    if (!Uri.TryCreate(direct, UriKind.Absolute, out var du) || !SsrfHttpGuard.IsAllowedRemoteUri(du, allowLoopback))
                        return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Unknown, FileName: fileName, ProviderName: Name, Error: "Blocked invalid resolved URL.");
                    return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, direct, fileName, null, Name);
                }
                if (doc.RootElement.TryGetProperty("error", out var errProp) && errProp.GetString() is { } err && !string.IsNullOrWhiteSpace(err))
                {
                    hasBotCheck = err.Contains("robot", StringComparison.OrdinalIgnoreCase)
                               || err.Contains("captcha", StringComparison.OrdinalIgnoreCase)
                               || err.Contains("reload", StringComparison.OrdinalIgnoreCase)
                               || doc.RootElement.TryGetProperty("reload", out _);
                    if (!hasBotCheck)
                        return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, FileName: fileName, ProviderName: Name, Error: $"datanodes.to: {err}");
                }
                else if (doc.RootElement.TryGetProperty("msg", out var msgProp) && msgProp.GetString() is { } msg && !string.IsNullOrWhiteSpace(msg))
                {
                    bool isDead = msg.Contains("not found", StringComparison.OrdinalIgnoreCase)
                               || msg.Contains("no longer available", StringComparison.OrdinalIgnoreCase)
                               || msg.Contains("removed", StringComparison.OrdinalIgnoreCase);
                    if (isDead)
                        return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, FileName: fileName, ProviderName: Name, Error: $"datanodes.to: {msg}");
                }
            }
            catch (JsonException)
            {
                var match = Regex.Match(body, @"https?://[^\s""'<>]+(?:/download/[^\s""'<>]+|\.rar|\.zip|\.7z|\.bin|\.iso|\.exe|\.mp4)");
                if (match.Success && Uri.TryCreate(match.Value, UriKind.Absolute, out var mu) && SsrfHttpGuard.IsAllowedRemoteUri(mu, allowLoopback))
                    return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, mu.AbsoluteUri, fileName, null, Name);
                hasBotCheck = true;
            }
        }

        if ((int)response.StatusCode == 429)
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Cooldown, FileName: fileName, ProviderName: Name, RetryAfter: TimeSpan.FromSeconds(60), Error: "datanodes.to rate limit (HTTP 429).");
        if ((int)response.StatusCode is 404 or 410)
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, FileName: fileName, ProviderName: Name, Error: $"datanodes.to returned HTTP {(int)response.StatusCode}.");

        return await ProbePageMetadataAsync(uri, fileName, http, allowLoopback, ct).ConfigureAwait(false);
    }

    private async Task<HostProbeResult> ProbePageMetadataAsync(Uri uri, string fileName, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        try
        {
            var refererUri = new Uri($"{uri.GetLeftPart(UriPartial.Authority)}/users");
            using var getResp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(
                http,
                uri,
                u =>
                {
                    var req = HostResolverRegistry.BrowserGet(u, refererUri);
                    req.Headers.TryAddWithoutValidation("Cookie", "lang=english");
                    return req;
                },
                allowLoopback,
                ct,
                preserveSameHostCookies: true).ConfigureAwait(false);

            if ((int)getResp.StatusCode is 404 or 410)
                return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, FileName: fileName, ProviderName: Name, Error: "File is not available on DataNodes.");

            var html = await SsrfHttpGuard.ReadBoundedStringAsync(getResp, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
            if (html.Contains("This file is not available", StringComparison.OrdinalIgnoreCase) ||
                html.Contains("No file at this link", StringComparison.OrdinalIgnoreCase) ||
                html.Contains("File not found - DataNodes", StringComparison.OrdinalIgnoreCase) ||
                html.Contains("Page not found - DataNodes", StringComparison.OrdinalIgnoreCase) ||
                html.Contains("There is nothing at this address", StringComparison.OrdinalIgnoreCase))
            {
                return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, FileName: fileName, ProviderName: Name, Error: "This file is not available on DataNodes.");
            }

            string parsedName = fileName;
            long? parsedSize = null;

            var cardFile = Regex.Match(html, @"data-scan-file=""([^""]+)""", RegexOptions.IgnoreCase);
            if (cardFile.Success && !string.IsNullOrWhiteSpace(cardFile.Groups[1].Value))
                parsedName = WebUtility.HtmlDecode(cardFile.Groups[1].Value.Trim());

            var cardSize = Regex.Match(html, @"data-scan-size=""([^""]+)""", RegexOptions.IgnoreCase);
            if (cardSize.Success)
                parsedSize = MediaFireResolver.ParseHumanSize(cardSize.Groups[1].Value);

            bool hasOgTitle = false;
            if (parsedSize is null)
            {
                var og = Regex.Match(html, @"property=""og:title""\s+content=""([^""]+?)\s*\(([^)]+)\)""", RegexOptions.IgnoreCase);
                if (og.Success)
                {
                    hasOgTitle = true;
                    if (string.IsNullOrWhiteSpace(parsedName) || parsedName == fileName)
                        parsedName = WebUtility.HtmlDecode(og.Groups[1].Value.Trim());
                    parsedSize = MediaFireResolver.ParseHumanSize(og.Groups[2].Value);
                }
            }

            bool hasDownloadForm = html.Contains("id=\"downloadForm\"", StringComparison.OrdinalIgnoreCase) ||
                                   html.Contains("name=\"op\" value=\"download1\"", StringComparison.OrdinalIgnoreCase);

            if (cardFile.Success || cardSize.Success || hasOgTitle || parsedSize is not null || hasDownloadForm)
            {
                return new HostProbeResult(
                    uri.AbsoluteUri,
                    LinkStatus.Online,
                    DirectUrl: null,
                    FileName: parsedName,
                    SizeBytes: parsedSize,
                    ProviderName: Name);
            }

            return new HostProbeResult(
                uri.AbsoluteUri,
                LinkStatus.Unknown,
                FileName: parsedName,
                SizeBytes: parsedSize,
                ProviderName: Name,
                Error: "Availability could not be verified automatically.");
        }
        catch
        {
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Unknown, FileName: fileName, ProviderName: Name, Error: "Availability could not be checked remotely.");
        }
    }
}

internal sealed class FuckingfastResolver : IHostResolver
{
    public string Name => "fuckingfast.co";
    public bool CanHandle(Uri uri) =>
        uri.Host.Equals("fuckingfast.co", StringComparison.OrdinalIgnoreCase) ||
        uri.Host.EndsWith(".fuckingfast.co", StringComparison.OrdinalIgnoreCase);

    public async Task<HostProbeResult> ProbeAsync(Uri uri, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        string? fragmentName = !string.IsNullOrWhiteSpace(uri.Fragment)
            ? Uri.UnescapeDataString(uri.Fragment.TrimStart('#')).Trim()
            : null;
        if (uri.AbsolutePath.StartsWith("/dl/", StringComparison.OrdinalIgnoreCase))
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, uri.AbsoluteUri, fragmentName ?? Path.GetFileName(uri.AbsolutePath), null, Name);

        try
        {
            using var resp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, uri, u => HostResolverRegistry.BrowserGet(u), allowLoopback, ct).ConfigureAwait(false);
            if ((int)resp.StatusCode is 404 or 410)
                return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, FileName: fragmentName, ProviderName: Name, Error: $"File not found (HTTP {(int)resp.StatusCode}).");
            if ((int)resp.StatusCode == 429)
                return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Cooldown, FileName: fragmentName, ProviderName: Name, RetryAfter: resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(60), Error: $"{Name} rate limit (HTTP 429).");

            var body = await SsrfHttpGuard.ReadBoundedStringAsync(resp, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
            bool cfMitigated = resp.Headers.TryGetValues("Cf-Mitigated", out var cfVals) &&
                               cfVals.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase));

            var titleMatch = Regex.Match(body, @"<title>\s*(.*?)\s*</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            string? name = titleMatch.Success ? WebUtility.HtmlDecode(titleMatch.Groups[1].Value).Trim() : null;
            if (!string.IsNullOrEmpty(name))
            {
                if (name.Contains("Just a moment", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Attention Required", StringComparison.OrdinalIgnoreCase))
                {
                    name = null;
                }
                else
                {
                    var ffIdx = name.IndexOf(" - FuckingFast", StringComparison.OrdinalIgnoreCase);
                    if (ffIdx > 0) name = name[..ffIdx].Trim();
                }
            }
            if (string.IsNullOrWhiteSpace(name)) name = fragmentName;

            if (cfMitigated || HostResolverRegistry.ContainsAntiBotChallenge(body) || (int)resp.StatusCode is 403 or 503)
            {
                return new HostProbeResult(
                    uri.AbsoluteUri,
                    LinkStatus.Unknown,
                    FileName: name,
                    ProviderName: Name,
                    Error: "Availability unchecked behind host protection.");
            }

            var winMatch = Regex.Match(body, @"window\.open\(\s*[""'](https?://[^""']+)[""']", RegexOptions.IgnoreCase);
            if (winMatch.Success && Uri.TryCreate(winMatch.Groups[1].Value, UriKind.Absolute, out var wu) && SsrfHttpGuard.IsAllowedRemoteUri(wu, allowLoopback))
                return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, wu.AbsoluteUri, name, null, Name);

            var match = Regex.Match(body, @"https?://[^\s""'<>]+/dl/[a-zA-Z0-9_\-]+", RegexOptions.IgnoreCase);
            if (match.Success && Uri.TryCreate(match.Value, UriKind.Absolute, out var du) && SsrfHttpGuard.IsAllowedRemoteUri(du, allowLoopback))
                return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, du.AbsoluteUri, name, null, Name);

            bool deadBody = body.Contains("Not Found", StringComparison.OrdinalIgnoreCase)
                         || body.Contains("expired", StringComparison.OrdinalIgnoreCase)
                         || body.Contains("deleted", StringComparison.OrdinalIgnoreCase)
                         || body.Contains("removed", StringComparison.OrdinalIgnoreCase);
            return new HostProbeResult(
                uri.AbsoluteUri,
                deadBody ? LinkStatus.Offline : LinkStatus.Unknown,
                FileName: name,
                ProviderName: Name,
                Error: deadBody ? "Could not extract direct link from fuckingfast.co (removed or expired)." : "Availability unchecked; direct URL will be resolved when download starts.");
        }
        catch
        {
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Unknown, FileName: fragmentName, ProviderName: Name, Error: "Availability could not be checked remotely.");
        }
    }
}

internal sealed class MediaFireResolver : IHostResolver
{
    public string Name => "MediaFire";
    public bool CanHandle(Uri uri) =>
        uri.Host.Equals("mediafire.com", StringComparison.OrdinalIgnoreCase) ||
        uri.Host.EndsWith(".mediafire.com", StringComparison.OrdinalIgnoreCase);

    public async Task<HostProbeResult> ProbeAsync(Uri uri, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        using var resp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, uri, u => HostResolverRegistry.BrowserGet(u), allowLoopback, ct).ConfigureAwait(false);
        var html = await SsrfHttpGuard.ReadBoundedStringAsync(resp, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
        if (HostResolverRegistry.CheckChallengeOrHttpError(resp, html, uri.AbsoluteUri, Name) is { } errResult)
            return errResult;
        if (html.Contains("Invalid or Deleted File", StringComparison.OrdinalIgnoreCase) || html.Contains("File Removed", StringComparison.OrdinalIgnoreCase))
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, ProviderName: Name, Error: "File was removed or invalid.");

        var linkMatch = Regex.Match(html, @"href=""(https?://download[^""]+)""[^>]*id=""downloadButton""|id=""downloadButton""[^>]*href=""(https?://[^""]+)""", RegexOptions.IgnoreCase);
        string? direct = linkMatch.Success ? WebUtility.HtmlDecode(!string.IsNullOrEmpty(linkMatch.Groups[1].Value) ? linkMatch.Groups[1].Value : linkMatch.Groups[2].Value) : null;

        var nameMatch = Regex.Match(html, @"class=""filename""[^>]*>([^<]+)<|<div class=""dl-btn-label""[^>]*title=""([^""]+)""", RegexOptions.IgnoreCase);
        string? name = nameMatch.Success ? WebUtility.HtmlDecode(!string.IsNullOrEmpty(nameMatch.Groups[1].Value) ? nameMatch.Groups[1].Value : nameMatch.Groups[2].Value).Trim() : null;
        long? size = ParseHumanSize(Regex.Match(html, @"Download\s*\(([\d.]+\s*[KMG]B)\)", RegexOptions.IgnoreCase).Groups[1].Value);

        if (!string.IsNullOrWhiteSpace(direct) && Uri.TryCreate(direct, UriKind.Absolute, out var du) && SsrfHttpGuard.IsAllowedRemoteUri(du, allowLoopback))
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, du.AbsoluteUri, name, size, Name);

        return new HostProbeResult(uri.AbsoluteUri, LinkStatus.NeedsVerification, ProviderName: Name, FileName: name, SizeBytes: size, Error: "Could not locate MediaFire download button without verification.");
    }

    internal static long? ParseHumanSize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var m = Regex.Match(raw.Trim(), @"^([\d.]+)\s*([KMG]?i?B)$", RegexOptions.IgnoreCase);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val)) return null;
        double mult = m.Groups[2].Value.ToUpperInvariant() switch
        {
            "KB" or "KIB" => 1024,
            "MB" or "MIB" => 1024 * 1024,
            "GB" or "GIB" => 1024L * 1024 * 1024,
            _ => 1
        };
        return (long)(val * mult);
    }
}

internal sealed class GoFileResolver : IHostResolver
{
    public string Name => "GoFile";
    public bool CanHandle(Uri uri) =>
        uri.Host.Equals("gofile.io", StringComparison.OrdinalIgnoreCase) ||
        uri.Host.EndsWith(".gofile.io", StringComparison.OrdinalIgnoreCase);

    public async Task<HostProbeResult> ProbeAsync(Uri uri, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        var m = Regex.Match(uri.AbsolutePath, @"^/d/([A-Za-z0-9]+)", RegexOptions.IgnoreCase);
        if (!m.Success)
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, ProviderName: Name, Error: "Unsupported GoFile link format.");

        string contentId = m.Groups[1].Value;
        string apiOrigin = allowLoopback && IPAddress.TryParse(uri.Host, out _) ? uri.GetLeftPart(UriPartial.Authority) : "https://api.gofile.io";

        // 1. Acquire guest token
        using var accReq = new HttpRequestMessage(HttpMethod.Post, $"{apiOrigin}/accounts");
        accReq.Headers.TryAddWithoutValidation("User-Agent", HostResolverRegistry.BrowserUserAgent);
        using var accResp = await http.SendAsync(accReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var accJson = await SsrfHttpGuard.ReadBoundedStringAsync(accResp, 262144, ct).ConfigureAwait(false);
        if (HostResolverRegistry.CheckChallengeOrHttpError(accResp, accJson, uri.AbsoluteUri, Name) is { } accErr)
            return accErr;
        string? token = null;
        using (var accDoc = JsonDocument.Parse(accJson))
        {
            if (accDoc.RootElement.TryGetProperty("data", out var d) && d.TryGetProperty("token", out var tp))
                token = tp.GetString();
        }
        if (string.IsNullOrWhiteSpace(token))
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Unknown, ProviderName: Name, Error: "Could not obtain GoFile guest token.");

        // 2. Fetch folder/file metadata
        using var contentReq = new HttpRequestMessage(HttpMethod.Get, $"{apiOrigin}/contents/{contentId}?wt=4fd6sg89d7s6");
        contentReq.Headers.TryAddWithoutValidation("User-Agent", HostResolverRegistry.BrowserUserAgent);
        contentReq.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        using var cResp = await http.SendAsync(contentReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var cJson = await SsrfHttpGuard.ReadBoundedStringAsync(cResp, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
        if (HostResolverRegistry.CheckChallengeOrHttpError(cResp, cJson, uri.AbsoluteUri, Name) is { } cErr)
            return cErr;
        using var doc = JsonDocument.Parse(cJson);
        if (!doc.RootElement.TryGetProperty("status", out var st) || st.GetString() != "ok" || !doc.RootElement.TryGetProperty("data", out var data))
        {
            string? statusStr = doc.RootElement.TryGetProperty("status", out var st2) ? st2.GetString() : null;
            bool notFound = statusStr is not null && statusStr.Contains("notFound", StringComparison.OrdinalIgnoreCase);
            return new HostProbeResult(uri.AbsoluteUri, notFound ? LinkStatus.Offline : LinkStatus.NeedsVerification, ProviderName: Name, Error: "GoFile link unavailable or protected.");
        }

        string folderName = data.TryGetProperty("name", out var fn) ? (fn.GetString() ?? contentId) : contentId;
        var children = new List<HostProbeResult>();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Cookie"] = $"accountToken={token}" };

        if (data.TryGetProperty("children", out var childrenEl) && childrenEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in childrenEl.EnumerateObject())
            {
                var node = prop.Value;
                if (node.TryGetProperty("type", out var t) && t.GetString() == "file" &&
                    node.TryGetProperty("link", out var linkProp) && linkProp.GetString() is { } dlLink &&
                    Uri.TryCreate(dlLink, UriKind.Absolute, out var du) && SsrfHttpGuard.IsAllowedRemoteUri(du, allowLoopback))
                {
                    string fileName = node.TryGetProperty("name", out var nProp) ? (nProp.GetString() ?? prop.Name) : prop.Name;
                    long? size = node.TryGetProperty("size", out var sProp) && sProp.TryGetInt64(out var sVal) ? sVal : null;
                    children.Add(new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, dlLink, fileName, size, Name, PackageHint: folderName, ExtraHeaders: headers));
                }
            }
        }
        else if (data.TryGetProperty("link", out var singleLink) && singleLink.GetString() is { } dl &&
                 Uri.TryCreate(dl, UriKind.Absolute, out var su) && SsrfHttpGuard.IsAllowedRemoteUri(su, allowLoopback))
        {
            long? size = data.TryGetProperty("size", out var sProp) && sProp.TryGetInt64(out var sVal) ? sVal : null;
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, dl, folderName, size, Name, PackageHint: folderName, ExtraHeaders: headers);
        }

        if (children.Count == 1) return children[0];
        if (children.Count > 1) return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, FolderChildren: children, ProviderName: Name, FileName: folderName, PackageHint: folderName);
        return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, ProviderName: Name, Error: "No downloadable files found in GoFile link.");
    }
}

internal sealed class PixeldrainResolver : IHostResolver
{
    public string Name => "Pixeldrain";
    public bool CanHandle(Uri uri) =>
        uri.Host.Equals("pixeldrain.com", StringComparison.OrdinalIgnoreCase) ||
        uri.Host.EndsWith(".pixeldrain.com", StringComparison.OrdinalIgnoreCase);

    public async Task<HostProbeResult> ProbeAsync(Uri uri, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        string baseAuthority = allowLoopback && IPAddress.TryParse(uri.Host, out _) ? uri.GetLeftPart(UriPartial.Authority) : "https://pixeldrain.com";
        var fileMatch = Regex.Match(uri.AbsolutePath, @"^/(?:u|api/file)/([A-Za-z0-9]+)", RegexOptions.IgnoreCase);
        if (fileMatch.Success)
        {
            string id = fileMatch.Groups[1].Value;
            using var resp = await http.GetAsync($"{baseAuthority}/api/file/{id}/info", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var json = await SsrfHttpGuard.ReadBoundedStringAsync(resp, 262144, ct).ConfigureAwait(false);
            if (HostResolverRegistry.CheckChallengeOrHttpError(resp, json, uri.AbsoluteUri, Name) is { } err) return err;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? name = root.TryGetProperty("name", out var np) ? np.GetString() : $"{id}.bin";
            long? size = root.TryGetProperty("size", out var sp) && sp.TryGetInt64(out var sz) ? sz : null;
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, $"{baseAuthority}/api/file/{id}?download", name, size, Name);
        }

        var listMatch = Regex.Match(uri.AbsolutePath, @"^/(?:l|api/list)/([A-Za-z0-9]+)", RegexOptions.IgnoreCase);
        if (listMatch.Success)
        {
            string listId = listMatch.Groups[1].Value;
            using var resp = await http.GetAsync($"{baseAuthority}/api/list/{listId}", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var json = await SsrfHttpGuard.ReadBoundedStringAsync(resp, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
            if (HostResolverRegistry.CheckChallengeOrHttpError(resp, json, uri.AbsoluteUri, Name) is { } err) return err;
            using var doc = JsonDocument.Parse(json);
            string title = doc.RootElement.TryGetProperty("title", out var tp) ? (tp.GetString() ?? listId) : listId;
            var children = new List<HostProbeResult>();
            if (doc.RootElement.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in files.EnumerateArray())
                {
                    string? fid = f.TryGetProperty("id", out var idp) ? idp.GetString() : null;
                    if (string.IsNullOrEmpty(fid)) continue;
                    string fname = f.TryGetProperty("name", out var np) ? (np.GetString() ?? fid) : fid;
                    long? fsize = f.TryGetProperty("size", out var sp) && sp.TryGetInt64(out var sz) ? sz : null;
                    children.Add(new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, $"{baseAuthority}/api/file/{fid}?download", fname, fsize, Name, PackageHint: title));
                }
            }
            return children.Count > 0
                ? new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, FolderChildren: children, ProviderName: Name, FileName: title, PackageHint: title)
                : new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, ProviderName: Name, Error: "Empty Pixeldrain list.");
        }

        return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Unknown, ProviderName: Name);
    }
}

internal sealed class KrakenfilesResolver : IHostResolver
{
    public string Name => "Krakenfiles";
    public bool CanHandle(Uri uri) => uri.Host.Equals("krakenfiles.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".krakenfiles.com", StringComparison.OrdinalIgnoreCase);

    public async Task<HostProbeResult> ProbeAsync(Uri uri, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        using var resp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, uri, u => HostResolverRegistry.BrowserGet(u), allowLoopback, ct).ConfigureAwait(false);
        var html = await SsrfHttpGuard.ReadBoundedStringAsync(resp, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
        if (HostResolverRegistry.CheckChallengeOrHttpError(resp, html, uri.AbsoluteUri, Name) is { } err) return err;

        var tokenMatch = Regex.Match(html, @"name=""token""[^>]*value=""([^""]+)""|id=""dl-token""[^>]*value=""([^""]+)""", RegexOptions.IgnoreCase);
        var hashMatch = Regex.Match(uri.AbsolutePath, @"/view/([A-Za-z0-9]+)", RegexOptions.IgnoreCase);
        if (tokenMatch.Success && hashMatch.Success)
        {
            string tk = !string.IsNullOrEmpty(tokenMatch.Groups[1].Value) ? tokenMatch.Groups[1].Value : tokenMatch.Groups[2].Value;
            using var postReq = new HttpRequestMessage(HttpMethod.Post, new Uri(uri, $"/download/{hashMatch.Groups[1].Value}"));
            postReq.Headers.TryAddWithoutValidation("User-Agent", HostResolverRegistry.BrowserUserAgent);
            postReq.Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("token", tk)]);
            using var postResp = await http.SendAsync(postReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var json = await SsrfHttpGuard.ReadBoundedStringAsync(postResp, 262144, ct).ConfigureAwait(false);
            if (HostResolverRegistry.CheckChallengeOrHttpError(postResp, json, uri.AbsoluteUri, Name) is { } postErr) return postErr;
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("url", out var up) && up.GetString() is { } dl && Uri.TryCreate(dl, UriKind.Absolute, out var du) && SsrfHttpGuard.IsAllowedRemoteUri(du, allowLoopback))
                return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, du.AbsoluteUri, ProviderName: Name);
        }
        return new HostProbeResult(uri.AbsoluteUri, LinkStatus.NeedsVerification, ProviderName: Name, Error: "Direct extraction unavailable without verification or Debrid.");
    }
}

internal sealed class BuzzheavierResolver : IHostResolver
{
    public string Name => "Buzzheavier";
    public bool CanHandle(Uri uri) => uri.Host.Equals("buzzheavier.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".buzzheavier.com", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("bzzhr.co", StringComparison.OrdinalIgnoreCase);

    public async Task<HostProbeResult> ProbeAsync(Uri uri, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        var dlUri = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/download");
        using var req = HostResolverRegistry.BrowserGet(dlUri, uri);
        req.Headers.TryAddWithoutValidation("hx-current-url", uri.AbsoluteUri);
        req.Headers.TryAddWithoutValidation("hx-request", "true");
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.Headers.TryGetValues("hx-redirect", out var hxVals) && hxVals.FirstOrDefault() is { } redir)
        {
            var next = Uri.TryCreate(redir, UriKind.Absolute, out var abs) ? abs : new Uri(uri, redir);
            if (SsrfHttpGuard.IsAllowedRemoteUri(next, allowLoopback))
                return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, next.AbsoluteUri, ProviderName: Name);
        }
        var html = await SsrfHttpGuard.ReadBoundedStringAsync(resp, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
        if (HostResolverRegistry.CheckChallengeOrHttpError(resp, html, uri.AbsoluteUri, Name) is { } err) return err;
        return new HostProbeResult(uri.AbsoluteUri, LinkStatus.NeedsVerification, ProviderName: Name, Error: "Verification or Debrid required.");
    }
}

internal sealed class VikingfileResolver : IHostResolver
{
    public string Name => "Vikingfile";
    public bool CanHandle(Uri uri) => uri.Host.Equals("vikingfile.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".vikingfile.com", StringComparison.OrdinalIgnoreCase);

    public async Task<HostProbeResult> ProbeAsync(Uri uri, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        using var resp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, uri, u => HostResolverRegistry.BrowserGet(u), allowLoopback, ct).ConfigureAwait(false);
        var html = await SsrfHttpGuard.ReadBoundedStringAsync(resp, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
        if (HostResolverRegistry.CheckChallengeOrHttpError(resp, html, uri.AbsoluteUri, Name) is { } err) return err;
        var match = Regex.Match(html, @"href=""(https?://[^""]+/download/[^""]+)""", RegexOptions.IgnoreCase);
        if (match.Success && Uri.TryCreate(WebUtility.HtmlDecode(match.Groups[1].Value), UriKind.Absolute, out var du) && SsrfHttpGuard.IsAllowedRemoteUri(du, allowLoopback))
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, du.AbsoluteUri, ProviderName: Name);
        return new HostProbeResult(uri.AbsoluteUri, LinkStatus.NeedsDebrid, ProviderName: Name, Error: "Use Debrid or open in browser to complete download.");
    }
}

internal sealed class CyberfileResolver : IHostResolver
{
    public string Name => "Cyberfile";
    public bool CanHandle(Uri uri) => uri.Host.Equals("cyberfile.me", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".cyberfile.me", StringComparison.OrdinalIgnoreCase);

    public async Task<HostProbeResult> ProbeAsync(Uri uri, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        using var resp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, uri, u => HostResolverRegistry.BrowserGet(u), allowLoopback, ct).ConfigureAwait(false);
        var html = await SsrfHttpGuard.ReadBoundedStringAsync(resp, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
        if (HostResolverRegistry.CheckChallengeOrHttpError(resp, html, uri.AbsoluteUri, Name) is { } err) return err;
        var match = Regex.Match(html, @"https?://[^\s""'<>]+\?download_token=[A-Za-z0-9_-]+", RegexOptions.IgnoreCase);
        if (match.Success && Uri.TryCreate(match.Value, UriKind.Absolute, out var du) && SsrfHttpGuard.IsAllowedRemoteUri(du, allowLoopback))
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, du.AbsoluteUri, ProviderName: Name);
        return new HostProbeResult(uri.AbsoluteUri, LinkStatus.NeedsVerification, ProviderName: Name, Error: "Verification or Debrid required.");
    }
}

internal sealed class OneFichierResolver : IHostResolver
{
    public string Name => "1fichier";
    public bool CanHandle(Uri uri) => uri.Host.Equals("1fichier.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".1fichier.com", StringComparison.OrdinalIgnoreCase);

    public async Task<HostProbeResult> ProbeAsync(Uri uri, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        using var resp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, uri, u => HostResolverRegistry.BrowserGet(u), allowLoopback, ct).ConfigureAwait(false);
        var html = await SsrfHttpGuard.ReadBoundedStringAsync(resp, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
        if (HostResolverRegistry.CheckChallengeOrHttpError(resp, html, uri.AbsoluteUri, Name) is { } err) return err;
        if (html.Contains("does not exist", StringComparison.OrdinalIgnoreCase) || html.Contains("has been deleted", StringComparison.OrdinalIgnoreCase))
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, ProviderName: Name, Error: "File does not exist.");

        var nameMatch = Regex.Match(html, @"Filename\s*:\s*</td>\s*<td[^>]*>([^<]+)<", RegexOptions.IgnoreCase);
        string? name = nameMatch.Success ? WebUtility.HtmlDecode(nameMatch.Groups[1].Value).Trim() : null;
        if (html.Contains("must wait", StringComparison.OrdinalIgnoreCase))
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Cooldown, FileName: name, ProviderName: Name, RetryAfter: TimeSpan.FromMinutes(2), Error: "1fichier IP cooldown active; use Debrid or wait.");

        return new HostProbeResult(uri.AbsoluteUri, LinkStatus.NeedsDebrid, FileName: name, ProviderName: Name, Error: "1fichier direct slot requires Debrid or manual browser start.");
    }
}

internal sealed class GoogleDriveResolver : IHostResolver
{
    public string Name => "Google Drive";
    public bool CanHandle(Uri uri) =>
        uri.Host.Equals("drive.google.com", StringComparison.OrdinalIgnoreCase) ||
        uri.Host.Equals("drive.usercontent.google.com", StringComparison.OrdinalIgnoreCase);

    public async Task<HostProbeResult> ProbeAsync(Uri uri, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        var idMatch = Regex.Match(uri.AbsoluteUri, @"(?:/file/d/|id=)([A-Za-z0-9_-]{10,})", RegexOptions.IgnoreCase);
        if (!idMatch.Success) return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Unknown, ProviderName: Name);

        string id = idMatch.Groups[1].Value;
        string baseHost = allowLoopback && IPAddress.TryParse(uri.Host, out _) ? uri.GetLeftPart(UriPartial.Authority) : "https://drive.usercontent.google.com";
        var exportUri = new Uri($"{baseHost}/download?id={Uri.EscapeDataString(id)}&export=download&confirm=t");
        using var req = HostResolverRegistry.BrowserGet(exportUri);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if ((int)resp.StatusCode is 404 or 410) return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, ProviderName: Name, Error: "File not found.");
        string? cd = resp.Content.Headers.ContentDisposition?.FileNameStar ?? resp.Content.Headers.ContentDisposition?.FileName?.Trim('"');
        long? len = resp.Content.Headers.ContentLength;
        string ctHeader = resp.Content.Headers.ContentType?.MediaType ?? "";
        if (resp.IsSuccessStatusCode && !ctHeader.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, exportUri.AbsoluteUri, cd, len, Name);

        var html = await SsrfHttpGuard.ReadBoundedStringAsync(resp, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
        if (HostResolverRegistry.CheckChallengeOrHttpError(resp, html, uri.AbsoluteUri, Name, cd, len) is { } err) return err;
        var titleMatch = Regex.Match(html, @"<span class=""uc-name-size""><a[^>]*>([^<]+)</a>\s*\(([^)]+)\)", RegexOptions.IgnoreCase);
        string? name = titleMatch.Success ? WebUtility.HtmlDecode(titleMatch.Groups[1].Value).Trim() : cd;
        long? size = titleMatch.Success ? MediaFireResolver.ParseHumanSize(titleMatch.Groups[2].Value) : len;
        var uuidMatch = Regex.Match(html, @"name=""uuid""\s+value=""([^""]+)""", RegexOptions.IgnoreCase);
        string finalUrl = uuidMatch.Success
            ? $"{baseHost}/download?id={Uri.EscapeDataString(id)}&export=download&confirm=t&uuid={Uri.EscapeDataString(uuidMatch.Groups[1].Value)}"
            : exportUri.AbsoluteUri;
        return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, finalUrl, name, size, Name);
    }
}

internal sealed class DropboxResolver : IHostResolver
{
    public string Name => "Dropbox";
    public bool CanHandle(Uri uri) => uri.Host.Equals("www.dropbox.com", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("dropbox.com", StringComparison.OrdinalIgnoreCase);

    public async Task<HostProbeResult> ProbeAsync(Uri uri, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        var ub = new UriBuilder(uri);
        var q = ub.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !p.StartsWith("dl=", StringComparison.OrdinalIgnoreCase))
            .Append("dl=1");
        ub.Query = string.Join('&', q);
        var resp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, ub.Uri, u => HostResolverRegistry.BrowserGet(u, method: HttpMethod.Head), allowLoopback, ct).ConfigureAwait(false);
        try
        {
            if ((int)resp.StatusCode is 405 or 501 or 403)
            {
                resp.Dispose();
                resp = await SsrfHttpGuard.SendWithSafeRedirectsAsync(http, ub.Uri, u =>
                {
                    var req = HostResolverRegistry.BrowserGet(u);
                    req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                    return req;
                }, allowLoopback, ct).ConfigureAwait(false);
            }
            string? fallbackName = Path.GetFileName(uri.AbsolutePath);
            if (!resp.IsSuccessStatusCode && HostResolverRegistry.CheckChallengeOrHttpError(resp, "", uri.AbsoluteUri, Name, fallbackName) is { } err)
                return err;
            string? name = resp.Content.Headers.ContentDisposition?.FileNameStar ?? resp.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? fallbackName;
            long? len = resp.Content.Headers.ContentRange?.Length ?? resp.Content.Headers.ContentLength;
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, ub.Uri.AbsoluteUri, name, len, Name);
        }
        finally
        {
            resp.Dispose();
        }
    }
}

internal sealed class GitHubReleaseResolver : IHostResolver
{
    public string Name => "GitHub Release";
    public bool CanHandle(Uri uri) => uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath.Contains("/releases/", StringComparison.OrdinalIgnoreCase);

    public async Task<HostProbeResult> ProbeAsync(Uri uri, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        // Only expand /releases/tag/<tag> or /releases/latest; direct /releases/download/ works cleanly via HTTP
        if (uri.AbsolutePath.Contains("/releases/download/", StringComparison.OrdinalIgnoreCase))
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, uri.AbsoluteUri, Path.GetFileName(uri.AbsolutePath), null, Name);

        var m = Regex.Match(uri.AbsolutePath, @"^/([^/]+)/([^/]+)/releases/(?:tag/([^/]+)|(latest))", RegexOptions.IgnoreCase);
        if (!m.Success) return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Unknown, ProviderName: Name);

        string apiUrl = !string.IsNullOrEmpty(m.Groups[3].Value)
            ? $"https://api.github.com/repos/{m.Groups[1].Value}/{m.Groups[2].Value}/releases/tags/{Uri.EscapeDataString(m.Groups[3].Value)}"
            : $"https://api.github.com/repos/{m.Groups[1].Value}/{m.Groups[2].Value}/releases/latest";

        using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        req.Headers.TryAddWithoutValidation("User-Agent", "NT-DownloadManager/1.5");
        req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var json = await SsrfHttpGuard.ReadBoundedStringAsync(resp, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
        if (HostResolverRegistry.CheckChallengeOrHttpError(resp, json, uri.AbsoluteUri, Name) is { } err) return err;
        using var doc = JsonDocument.Parse(json);
        string tagName = doc.RootElement.TryGetProperty("tag_name", out var tp) ? (tp.GetString() ?? "release") : "release";
        string pkgName = $"{m.Groups[2].Value}-{tagName}";
        var children = new List<HostProbeResult>();
        if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in assets.EnumerateArray())
            {
                string? dl = a.TryGetProperty("browser_download_url", out var up) ? up.GetString() : null;
                if (string.IsNullOrEmpty(dl) || !Uri.TryCreate(dl, UriKind.Absolute, out var du) || !SsrfHttpGuard.IsAllowedRemoteUri(du, allowLoopback)) continue;
                string? aname = a.TryGetProperty("name", out var np) ? np.GetString() : null;
                long? asize = a.TryGetProperty("size", out var sp) && sp.TryGetInt64(out var sz) ? sz : null;
                children.Add(new HostProbeResult(dl, LinkStatus.Online, dl, aname, asize, Name, PackageHint: pkgName));
            }
        }
        return children.Count > 0
            ? new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, FolderChildren: children, ProviderName: Name, FileName: pkgName, PackageHint: pkgName)
            : new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, ProviderName: Name, Error: "Release contains no assets.");
    }
}

internal sealed class MegaNzResolver : IHostResolver
{
    public string Name => "Mega.nz";
    public bool CanHandle(Uri uri) => MegaCryptoHelper.IsMegaHost(uri.Host);

    public async Task<HostProbeResult> ProbeAsync(Uri uri, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        if (!MegaCryptoHelper.TryParseUrl(uri, out bool isFolder, out string id, out var rawKey))
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, ProviderName: Name, Error: "Invalid Mega link or missing decryption key.");

        string apiOrigin = allowLoopback && IPAddress.TryParse(uri.Host, out _) ? uri.GetLeftPart(UriPartial.Authority) : "https://g.api.mega.co.nz";
        if (!isFolder)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{apiOrigin}/cs");
            req.Content = new StringContent(JsonSerializer.Serialize(new[] { new { a = "g", g = 1, p = id } }), Encoding.UTF8, "application/json");
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var json = await SsrfHttpGuard.ReadBoundedStringAsync(resp, 524288, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, ProviderName: Name, Error: "Invalid Mega API response.");
            var item = doc.RootElement[0];
            if (item.ValueKind == JsonValueKind.Number)
            {
                int code = item.GetInt32();
                return code is -3 or -18
                    ? new HostProbeResult(uri.AbsoluteUri, LinkStatus.Cooldown, ProviderName: Name, RetryAfter: TimeSpan.FromSeconds(30), Error: $"Mega temporary rate limit ({code}).")
                    : new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, ProviderName: Name, Error: $"Mega unavailable (error {code}).");
            }
            long? size = item.TryGetProperty("s", out var sp) && sp.TryGetInt64(out var s) ? s : null;
            string? encAt = item.TryGetProperty("at", out var ap) ? ap.GetString() : null;
            string? fileName = null;
            if (!string.IsNullOrEmpty(encAt) && MegaCryptoHelper.TryDecodeBase64Url(encAt, out var attrBytes))
            {
                var (aesKey, _, _) = MegaCryptoHelper.UnfoldFileKey(rawKey);
                fileName = MegaCryptoHelper.TryDecryptAttributeName(attrBytes, aesKey);
            }
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, uri.AbsoluteUri, fileName ?? $"mega_{id}.bin", size, Name);
        }

        // Folder expansion
        using var fReq = new HttpRequestMessage(HttpMethod.Post, $"{apiOrigin}/cs?id=0&n={Uri.EscapeDataString(id)}");
        fReq.Content = new StringContent(JsonSerializer.Serialize(new[] { new { a = "f", c = 1, r = 1 } }), Encoding.UTF8, "application/json");
        using var fResp = await http.SendAsync(fReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var fJson = await SsrfHttpGuard.ReadBoundedStringAsync(fResp, SsrfHttpGuard.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
        using var fDoc = JsonDocument.Parse(fJson);
        if (fDoc.RootElement.ValueKind != JsonValueKind.Array || fDoc.RootElement.GetArrayLength() == 0)
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, ProviderName: Name, Error: "Invalid Mega folder response.");

        var fRoot = fDoc.RootElement[0];
        if (fRoot.ValueKind == JsonValueKind.Number || !fRoot.TryGetProperty("f", out var nodesEl) || nodesEl.ValueKind != JsonValueKind.Array)
            return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, ProviderName: Name, Error: "Mega folder unavailable.");

        var masterKey = rawKey.Length >= 16 ? rawKey[..16] : rawKey;
        var children = new List<HostProbeResult>();
        string folderTitle = $"Mega Folder {id}";
        foreach (var n in nodesEl.EnumerateArray())
        {
            int t = n.TryGetProperty("t", out var tp) ? tp.GetInt32() : -1;
            string? handle = n.TryGetProperty("h", out var hp) ? hp.GetString() : null;
            string? keyField = n.TryGetProperty("k", out var kp) ? kp.GetString() : null;
            string? attr = n.TryGetProperty("a", out var ap) ? ap.GetString() : null;
            if (string.IsNullOrEmpty(handle) || string.IsNullOrEmpty(keyField) || string.IsNullOrEmpty(attr)) continue;

            int colon = keyField.IndexOf(':');
            string encKeyB64 = colon >= 0 ? keyField[(colon + 1)..] : keyField;
            if (!MegaCryptoHelper.TryDecodeBase64Url(encKeyB64, out var encNodeKey)) continue;
            var decKey = MegaCryptoHelper.DecryptNodeKeyEcb(encNodeKey, masterKey);
            var (nodeAes, _, _) = decKey.Length == 32 ? MegaCryptoHelper.UnfoldFileKey(decKey) : (decKey.Length == 16 ? decKey : new byte[16], Array.Empty<byte>(), Array.Empty<byte>());
            if (!MegaCryptoHelper.TryDecodeBase64Url(attr, out var attrBytes)) continue;
            string? name = MegaCryptoHelper.TryDecryptAttributeName(attrBytes, nodeAes);
            if (t == 1 && string.IsNullOrEmpty(n.TryGetProperty("p", out var pp) ? pp.GetString() : null))
            {
                if (!string.IsNullOrWhiteSpace(name)) folderTitle = name;
            }
            else if (t == 0)
            {
                long? sz = n.TryGetProperty("s", out var sp) && sp.TryGetInt64(out var s) ? s : null;
                string decKeyUrl = Convert.ToBase64String(decKey).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                string itemUrl = $"{uri.GetLeftPart(UriPartial.Authority)}/file/{handle}#{decKeyUrl}";
                children.Add(new HostProbeResult(itemUrl, LinkStatus.Online, itemUrl, name ?? handle, sz, Name, PackageHint: folderTitle));
            }
        }
        return children.Count > 0
            ? new HostProbeResult(uri.AbsoluteUri, LinkStatus.Online, FolderChildren: children, ProviderName: Name, FileName: folderTitle, PackageHint: folderTitle)
            : new HostProbeResult(uri.AbsoluteUri, LinkStatus.Offline, ProviderName: Name, Error: "No files in Mega folder.");
    }
}
