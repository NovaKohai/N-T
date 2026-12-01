using System.Text.Json;

namespace NT.Core;

public readonly record struct ResolvedLinkResult(string OriginalUrl, string? ResolvedUrl, bool Success, string? Error);

/// <summary>
/// Resolves and probes intermediate file hoster links (including datanodes.to, fuckingfast.co,
/// MediaFire, GoFile, Pixeldrain, Krakenfiles, Buzzheavier, Vikingfile, Cyberfile, 1fichier,
/// Google Drive, Dropbox, GitHub Releases, and Mega.nz) into direct download metadata.
/// </summary>
public static class HostLinkResolver
{
    private static readonly HttpClient DefaultClient = new(SsrfHttpGuard.CreateHandler(null, allowLoopbackForTesting: false, TimeSpan.FromSeconds(15)))
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    public static bool CanResolve(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        return CanResolve(uri);
    }

    public static bool CanResolve(Uri? uri)
    {
        if (uri is null) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        return HostResolverRegistry.CanResolve(uri);
    }

    public static async Task<HostProbeResult> ProbeAsync(
        string url,
        HttpClient? client = null,
        CancellationToken ct = default,
        ProxyOptions? proxy = null,
        bool allowLoopbackForTesting = false)
    {
        if (string.IsNullOrWhiteSpace(url)) throw new ArgumentException("URL cannot be empty.", nameof(url));
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) throw new ArgumentException("Invalid URL format.", nameof(url));
        if (uri.Scheme is not ("http" or "https")) throw new ArgumentException("Only HTTP and HTTPS URLs are supported.", nameof(url));

        HttpClient? ownedClient = null;
        if (client is null && (proxy is { IsEnabled: true } || allowLoopbackForTesting))
        {
            ownedClient = new HttpClient(SsrfHttpGuard.CreateHandler(proxy, allowLoopbackForTesting, TimeSpan.FromSeconds(15)), disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(25)
            };
        }

        try
        {
            var http = client ?? ownedClient ?? DefaultClient;
            var resolver = HostResolverRegistry.Match(uri);
            if (resolver is null)
            {
                return new HostProbeResult(uri.AbsoluteUri, LinkStatus.Unknown, uri.AbsoluteUri);
            }
            return await resolver.ProbeAsync(uri, http, allowLoopbackForTesting || client is not null, ct).ConfigureAwait(false);
        }
        finally
        {
            ownedClient?.Dispose();
        }
    }

    public static async Task<string> ResolveAsync(string url, HttpClient? client = null, CancellationToken ct = default, ProxyOptions? proxy = null)
    {
        var probe = await ProbeAsync(url, client, ct, proxy).ConfigureAwait(false);
        if (probe.Status == LinkStatus.Online && !string.IsNullOrWhiteSpace(probe.DirectUrl))
            return probe.DirectUrl;
        if (HostResolverRegistry.Match(new Uri(url.Trim())) is null)
            return new Uri(url.Trim()).AbsoluteUri;
        throw new InvalidOperationException(probe.Error ?? $"Could not resolve URL from {probe.ProviderName}.");
    }

    public static async Task<IReadOnlyList<ResolvedLinkResult>> ResolveAllAsync(
        IEnumerable<string> urls,
        HttpClient? client = null,
        IProgress<(int Index, int Total, string Url, bool Success)>? progress = null,
        CancellationToken ct = default,
        ProxyOptions? proxy = null)
    {
        HttpClient? ownedClient = null;
        if (client is null && proxy is { IsEnabled: true })
        {
            ownedClient = new HttpClient(SsrfHttpGuard.CreateHandler(proxy, allowLoopbackForTesting: false, TimeSpan.FromSeconds(15)), disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(25)
            };
        }

        try
        {
            var effectiveClient = client ?? ownedClient;
            var list = urls.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).ToList();
            var results = new List<ResolvedLinkResult>(list.Count);
            int total = list.Count;

            for (int i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();
                string raw = list[i];
                if (!CanResolve(raw))
                {
                    results.Add(new ResolvedLinkResult(raw, raw, true, null));
                    progress?.Report((i + 1, total, raw, true));
                    continue;
                }

                try
                {
                    string resolved = await ResolveAsync(raw, effectiveClient, ct).ConfigureAwait(false);
                    results.Add(new ResolvedLinkResult(raw, resolved, true, null));
                    progress?.Report((i + 1, total, resolved, true));
                }
                catch (Exception ex)
                {
                    results.Add(new ResolvedLinkResult(raw, null, false, ex.Message));
                    progress?.Report((i + 1, total, raw, false));
                }
            }

            return results;
        }
        finally
        {
            ownedClient?.Dispose();
        }
    }
}
