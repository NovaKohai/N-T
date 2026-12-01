using System.Net.Http.Headers;
using System.Text.Json;

namespace NT.Core;

public enum DebridProvider
{
    RealDebrid,
    AllDebrid,
    TorBox
}

/// <summary>Transient in-memory Debrid API credential. Never persisted plaintext in NT.Core queues.</summary>
public sealed record DebridCredential(DebridProvider Provider, string ApiToken, bool Enabled = true);

public sealed record DebridAccountStatus(
    DebridProvider Provider,
    bool Ok,
    string? Username,
    DateTimeOffset? PremiumUntil,
    string? Error = null);

public sealed record DebridUnlockResult(
    bool Success,
    string? DirectUrl,
    string? FileName = null,
    long? SizeBytes = null,
    DebridProvider? Provider = null,
    string? Error = null);

/// <summary>
/// Multi-host Debrid REST client supporting Real-Debrid, AllDebrid, and TorBox.
/// Tokens remain strictly in transient Authorization headers and never enter queue persistence or exception text.
/// </summary>
public static class DebridClient
{
    private const int MaxApiBytes = 1024 * 1024;

    public static async Task<DebridAccountStatus> VerifyAccountAsync(
        DebridCredential credential,
        HttpClient? client = null,
        ProxyOptions? proxy = null,
        bool allowLoopbackForTesting = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(credential.ApiToken))
            return new DebridAccountStatus(credential.Provider, false, null, null, "API token is empty.");

        using var owned = client is null ? CreateClient(proxy, allowLoopbackForTesting) : null;
        var http = client ?? owned!;
        try
        {
            return credential.Provider switch
            {
                DebridProvider.RealDebrid => await VerifyRealDebridAsync(credential.ApiToken.Trim(), http, ct).ConfigureAwait(false),
                DebridProvider.AllDebrid => await VerifyAllDebridAsync(credential.ApiToken.Trim(), http, ct).ConfigureAwait(false),
                DebridProvider.TorBox => await VerifyTorBoxAsync(credential.ApiToken.Trim(), http, ct).ConfigureAwait(false),
                _ => new DebridAccountStatus(credential.Provider, false, null, null, "Unsupported Debrid provider.")
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new DebridAccountStatus(credential.Provider, false, null, null, SanitizeError(ex.Message, credential.ApiToken));
        }
    }

    public static async Task<DebridUnlockResult> UnrestrictAsync(
        string url,
        DebridCredential credential,
        HttpClient? client = null,
        ProxyOptions? proxy = null,
        bool allowLoopbackForTesting = false,
        CancellationToken ct = default)
    {
        if (!credential.Enabled || string.IsNullOrWhiteSpace(credential.ApiToken))
            return new DebridUnlockResult(false, null, Provider: credential.Provider, Error: "Debrid credential is disabled or empty.");

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return new DebridUnlockResult(false, null, Provider: credential.Provider, Error: "Only HTTP(S) URLs can be unlocked.");

        using var owned = client is null ? CreateClient(proxy, allowLoopbackForTesting) : null;
        var http = client ?? owned!;
        try
        {
            return credential.Provider switch
            {
                DebridProvider.RealDebrid => await UnrestrictRealDebridAsync(uri.AbsoluteUri, credential.ApiToken.Trim(), http, ct).ConfigureAwait(false),
                DebridProvider.AllDebrid => await UnrestrictAllDebridAsync(uri.AbsoluteUri, credential.ApiToken.Trim(), http, ct).ConfigureAwait(false),
                DebridProvider.TorBox => await UnrestrictTorBoxAsync(uri.AbsoluteUri, credential.ApiToken.Trim(), http, ct).ConfigureAwait(false),
                _ => new DebridUnlockResult(false, null, Provider: credential.Provider, Error: "Unsupported provider.")
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new DebridUnlockResult(false, null, Provider: credential.Provider, Error: SanitizeError(ex.Message, credential.ApiToken));
        }
    }

    public static async Task<DebridUnlockResult> TryUnlockAnyAsync(
        string url,
        IEnumerable<DebridCredential>? credentials,
        HttpClient? client = null,
        ProxyOptions? proxy = null,
        bool allowLoopbackForTesting = false,
        CancellationToken ct = default)
    {
        if (credentials is null) return new DebridUnlockResult(false, null, Error: "No Debrid accounts configured.");

        string? lastError = null;
        foreach (var cred in credentials)
        {
            if (!cred.Enabled || string.IsNullOrWhiteSpace(cred.ApiToken)) continue;
            var res = await UnrestrictAsync(url, cred, client, proxy, allowLoopbackForTesting, ct).ConfigureAwait(false);
            if (res.Success && !string.IsNullOrWhiteSpace(res.DirectUrl)) return res;
            lastError = res.Error ?? lastError;
        }
        return new DebridUnlockResult(false, null, Error: lastError ?? "No enabled Debrid provider could unlock this link.");
    }

    private static HttpClient CreateClient(ProxyOptions? proxy, bool allowLoopbackForTesting) =>
        new(SsrfHttpGuard.CreateHandler(proxy, allowLoopbackForTesting, TimeSpan.FromSeconds(15)), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(25)
        };

    private static string SanitizeError(string message, string token)
    {
        if (string.IsNullOrEmpty(message)) return "Request failed.";
        if (!string.IsNullOrEmpty(token))
        {
            message = message.Replace(token, "[redacted]", StringComparison.Ordinal);
        }
        return message;
    }

    private static async Task<DebridAccountStatus> VerifyRealDebridAsync(string token, HttpClient http, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.real-debrid.com/rest/1.0/user");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var json = await SsrfHttpGuard.ReadBoundedStringAsync(resp, MaxApiBytes, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return new DebridAccountStatus(DebridProvider.RealDebrid, false, null, null, $"HTTP {(int)resp.StatusCode}");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var user = root.TryGetProperty("username", out var u) ? u.GetString() : null;
        DateTimeOffset? exp = root.TryGetProperty("expiration", out var e) && DateTimeOffset.TryParse(e.GetString(), out var dt) ? dt : null;
        return new DebridAccountStatus(DebridProvider.RealDebrid, true, user, exp);
    }

    private static async Task<DebridUnlockResult> UnrestrictRealDebridAsync(string url, string token, HttpClient http, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.real-debrid.com/rest/1.0/unrestrict/link");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("link", url)]);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var json = await SsrfHttpGuard.ReadBoundedStringAsync(resp, MaxApiBytes, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!resp.IsSuccessStatusCode)
        {
            var err = root.TryGetProperty("error", out var ep) ? ep.GetString() : $"HTTP {(int)resp.StatusCode}";
            return new DebridUnlockResult(false, null, Provider: DebridProvider.RealDebrid, Error: err);
        }
        var dl = root.TryGetProperty("download", out var dp) ? dp.GetString() : null;
        var name = root.TryGetProperty("filename", out var np) ? np.GetString() : null;
        long? size = root.TryGetProperty("filesize", out var sp) && sp.TryGetInt64(out var s) ? s : null;
        return !string.IsNullOrWhiteSpace(dl)
            ? new DebridUnlockResult(true, dl, name, size, DebridProvider.RealDebrid)
            : new DebridUnlockResult(false, null, Provider: DebridProvider.RealDebrid, Error: "Missing download field.");
    }

    private static async Task<DebridAccountStatus> VerifyAllDebridAsync(string token, HttpClient http, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.alldebrid.com/v4/user?agent=NT");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var json = await SsrfHttpGuard.ReadBoundedStringAsync(resp, MaxApiBytes, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return new DebridAccountStatus(DebridProvider.AllDebrid, false, null, null, $"HTTP {(int)resp.StatusCode}");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("data", out var data) && data.TryGetProperty("user", out var u))
        {
            var name = u.TryGetProperty("username", out var np) ? np.GetString() : null;
            DateTimeOffset? exp = u.TryGetProperty("premiumUntil", out var pp) && pp.TryGetInt64(out var unix) && unix > 0
                ? DateTimeOffset.FromUnixTimeSeconds(unix)
                : null;
            return new DebridAccountStatus(DebridProvider.AllDebrid, true, name, exp);
        }
        var err = root.TryGetProperty("error", out var e) && e.TryGetProperty("message", out var mp) ? mp.GetString() : "Verification failed.";
        return new DebridAccountStatus(DebridProvider.AllDebrid, false, null, null, err);
    }

    private static async Task<DebridUnlockResult> UnrestrictAllDebridAsync(string url, string token, HttpClient http, CancellationToken ct)
    {
        var apiUrl = $"https://api.alldebrid.com/v4/link/unlock?agent=NT&link={Uri.EscapeDataString(url)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var json = await SsrfHttpGuard.ReadBoundedStringAsync(resp, MaxApiBytes, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("data", out var data))
        {
            var dl = data.TryGetProperty("link", out var lp) ? lp.GetString() : null;
            var name = data.TryGetProperty("filename", out var fp) ? fp.GetString() : null;
            long? size = data.TryGetProperty("filesize", out var sp) && sp.TryGetInt64(out var s) ? s : null;
            if (!string.IsNullOrWhiteSpace(dl))
                return new DebridUnlockResult(true, dl, name, size, DebridProvider.AllDebrid);
        }
        var err = root.TryGetProperty("error", out var e) && e.TryGetProperty("message", out var mp) ? mp.GetString() : $"HTTP {(int)resp.StatusCode}";
        return new DebridUnlockResult(false, null, Provider: DebridProvider.AllDebrid, Error: err);
    }

    private static async Task<DebridAccountStatus> VerifyTorBoxAsync(string token, HttpClient http, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.torbox.app/v1/api/user/me");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var json = await SsrfHttpGuard.ReadBoundedStringAsync(resp, MaxApiBytes, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return new DebridAccountStatus(DebridProvider.TorBox, false, null, null, $"HTTP {(int)resp.StatusCode}");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        bool ok = root.TryGetProperty("success", out var sp) && sp.GetBoolean();
        if (ok && root.TryGetProperty("data", out var data))
        {
            var email = data.TryGetProperty("email", out var ep) ? ep.GetString() : null;
            DateTimeOffset? exp = data.TryGetProperty("premium_expires_at", out var xp) && DateTimeOffset.TryParse(xp.GetString(), out var dt) ? dt : null;
            return new DebridAccountStatus(DebridProvider.TorBox, true, email, exp);
        }
        var err = root.TryGetProperty("detail", out var dp) ? dp.GetString() : "Verification failed.";
        return new DebridAccountStatus(DebridProvider.TorBox, false, null, null, err);
    }

    private static async Task<DebridUnlockResult> UnrestrictTorBoxAsync(string url, string token, HttpClient http, CancellationToken ct)
    {
        using var createReq = new HttpRequestMessage(HttpMethod.Post, "https://api.torbox.app/v1/api/webdl/createwebdownload");
        createReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        createReq.Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("link", url)]);
        using var createResp = await http.SendAsync(createReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var createJson = await SsrfHttpGuard.ReadBoundedStringAsync(createResp, MaxApiBytes, ct).ConfigureAwait(false);
        using var createDoc = JsonDocument.Parse(createJson);
        var root = createDoc.RootElement;
        if (!createResp.IsSuccessStatusCode || !(root.TryGetProperty("success", out var sp) && sp.GetBoolean()))
        {
            var err = root.TryGetProperty("detail", out var dp) ? dp.GetString() : $"HTTP {(int)createResp.StatusCode}";
            return new DebridUnlockResult(false, null, Provider: DebridProvider.TorBox, Error: err);
        }

        if (!root.TryGetProperty("data", out var data) || !data.TryGetProperty("webdownload_id", out var idProp))
            return new DebridUnlockResult(false, null, Provider: DebridProvider.TorBox, Error: "TorBox did not return a download id.");

        string webId = idProp.ToString();
        using var dlReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.torbox.app/v1/api/webdl/requestdl?web_id={Uri.EscapeDataString(webId)}");
        dlReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var dlResp = await http.SendAsync(dlReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var dlJson = await SsrfHttpGuard.ReadBoundedStringAsync(dlResp, MaxApiBytes, ct).ConfigureAwait(false);
        using var dlDoc = JsonDocument.Parse(dlJson);
        if (dlResp.IsSuccessStatusCode && dlDoc.RootElement.TryGetProperty("data", out var dlUrlProp) && dlUrlProp.ValueKind == JsonValueKind.String)
        {
            var dlUrl = dlUrlProp.GetString();
            if (!string.IsNullOrWhiteSpace(dlUrl))
                return new DebridUnlockResult(true, dlUrl, Provider: DebridProvider.TorBox);
        }

        var dlErr = dlDoc.RootElement.TryGetProperty("detail", out var dep) ? dep.GetString() : "Download link not ready yet.";
        return new DebridUnlockResult(false, null, Provider: DebridProvider.TorBox, Error: dlErr);
    }
}
