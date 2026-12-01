using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NT.Core;

/// <summary>
/// Shared HTTP hardening helpers for metadata resolvers, LinkGrabber probes, RSS feeds, Debrid APIs,
/// and WebSeeds: enforces HTTP(S) schemes, validates DNS targets against private/loopback ranges
/// (preventing SSRF), bounds redirect hops, and caps response body reads.
/// </summary>
public static class SsrfHttpGuard
{
    public const int DefaultMaxBodyBytes = 2 * 1024 * 1024;
    public const int MaxRedirects = 5;

    /// <summary>
    /// Returns true if an IP address belongs to loopback, link-local/IMDS, private RFC1918/ULA,
    /// CGNAT, multicast, or unspecified/reserved space that must not be reached by untrusted links.
    /// </summary>
    public static bool IsBlockedAddress(IPAddress address)
    {
        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (!ip.TryWriteBytes(b, out _)) return true;

            if (b[0] == 0) return true;                                  // 0.0.0.0/8 ("this network")
            if (b[0] == 10) return true;                                 // 10.0.0.0/8 (RFC1918)
            if (b[0] == 100 && (b[1] & 0xC0) == 64) return true;         // 100.64.0.0/10 (CGNAT)
            if (b[0] == 127) return true;                                // 127.0.0.0/8 (Loopback)
            if (b[0] == 169 && b[1] == 254) return true;                 // 169.254.0.0/16 (Link-local / IMDS)
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return true;     // 172.16.0.0/12 (RFC1918)
            if (b[0] == 192 && b[1] == 0 && b[2] == 0) return true;      // 192.0.0.0/24 (IETF protocol)
            if (b[0] == 192 && b[1] == 168) return true;                 // 192.168.0.0/16 (RFC1918)
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return true;  // 198.18.0.0/15 (Benchmarking)
            if (b[0] >= 224) return true;                                // 224.0.0.0+ (Multicast / Reserved / Broadcast)
            return false;
        }

        if (ip.Equals(IPAddress.IPv6Any) || IPAddress.IsLoopback(ip) ||
            ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6Teredo)
        {
            return true;
        }

        Span<byte> v6 = stackalloc byte[16];
        if (!ip.TryWriteBytes(v6, out _)) return true;
        if ((v6[0] & 0xFE) == 0xFC) return true; // fc00::/7 (Unique Local Address)
        return false;
    }

    public static bool IsAllowedRemoteUri(Uri? uri, bool allowLoopbackForTesting = false)
    {
        if (uri is null || !uri.IsAbsoluteUri) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        if (string.IsNullOrWhiteSpace(uri.Host)) return false;

        if (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var literal))
        {
            if (IsBlockedAddress(literal))
            {
                return allowLoopbackForTesting && IPAddress.IsLoopback(literal);
            }
        }
        else if (!allowLoopbackForTesting &&
                 (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                  uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
                  uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return true;
    }

    public static SocketsHttpHandler CreateHandler(
        ProxyOptions? proxy = null,
        bool allowLoopbackForTesting = false,
        TimeSpan? connectTimeout = null,
        IPAddress? bindAddress = null,
        DecompressionMethods decompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = decompression,
            ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ResponseHeaderEncodingSelector = (_, _) => Encoding.Latin1
        };

        if (proxy is { IsEnabled: true })
        {
            proxy.Validate();
            if (proxy.Kind == ProxyKind.Socks5 && !proxy.ResolveHostsThroughProxy)
            {
                handler.UseProxy = false;
                handler.ConnectCallback = async (ctx, ct) =>
                {
                    if (!allowLoopbackForTesting)
                    {
                        string h = ctx.DnsEndPoint.Host.Trim('[', ']');
                        string formattedHost = h.Contains(':') ? $"[{h}]" : h;
                        if (!IsAllowedRemoteUri(new Uri($"http://{formattedHost}:{ctx.DnsEndPoint.Port}"), false))
                            throw new HttpRequestException($"Blocked connection to restricted host: {ctx.DnsEndPoint.Host}");
                    }
                    return await ProxyTunnel.ConnectAsync(proxy, ctx.DnsEndPoint.Host, ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
                };
            }
            else
            {
                handler.UseProxy = true;
                handler.Proxy = new WebProxy(proxy.ProxyUri) { Credentials = proxy.Credentials };
                handler.ConnectCallback = CreateSocketConnectCallback(allowLoopbackForTesting: true, bindAddress: bindAddress); // connecting to proxy endpoint itself
            }
        }
        else
        {
            handler.UseProxy = false;
            handler.ConnectCallback = CreateSocketConnectCallback(allowLoopbackForTesting, bindAddress);
        }

        return handler;
    }

    public static Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> CreateSocketConnectCallback(
        bool allowLoopbackForTesting = false,
        IPAddress? bindAddress = null)
    {
        return async (context, ct) =>
        {
            IPAddress[] addresses;
            string host = context.DnsEndPoint.Host.Trim('[', ']');
            if (IPAddress.TryParse(host, out var parsedIp))
            {
                addresses = [parsedIp];
            }
            else
            {
                addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            }

            if (addresses.Length == 0)
                throw new HttpRequestException($"Could not resolve host: {host}");

            var permitted = new List<IPAddress>(addresses.Length);
            foreach (var addr in addresses)
            {
                bool blocked = IsBlockedAddress(addr);
                if (!blocked || (allowLoopbackForTesting && IPAddress.IsLoopback(addr)))
                {
                    permitted.Add(addr);
                }
            }

            if (permitted.Count == 0)
            {
                throw new HttpRequestException($"Blocked request to private or restricted IP address ({addresses[0]}).");
            }

            Socket? connected = null;
            Exception? lastEx = null;
            foreach (var addr in permitted)
            {
                if (bindAddress is not null && bindAddress.AddressFamily != addr.AddressFamily)
                    continue;

                var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    if (bindAddress is not null)
                    {
                        socket.Bind(new IPEndPoint(bindAddress, 0));
                    }
                    await socket.ConnectAsync(addr, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    connected = socket;
                    break;
                }
                catch (Exception ex)
                {
                    socket.Dispose();
                    lastEx = ex;
                }
            }

            if (connected is null)
                throw lastEx ?? new SocketException((int)SocketError.AddressNotAvailable);

            return new NetworkStream(connected, ownsSocket: true);
        };
    }

    public static async Task<HttpResponseMessage> SendWithSafeRedirectsAsync(
        HttpClient client,
        Uri initialUri,
        Func<Uri, HttpRequestMessage> requestFactory,
        bool allowLoopbackForTesting = false,
        CancellationToken ct = default,
        int maxRedirects = MaxRedirects,
        bool preserveSameHostCookies = false)
    {
        if (!IsAllowedRemoteUri(initialUri, allowLoopbackForTesting))
        {
            throw new HttpRequestException("Blocked non-HTTP(S) or restricted target URL.");
        }

        var cookieJar = preserveSameHostCookies
            ? new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
            : null;
        Uri uri = initialUri;
        HttpRequestMessage current = requestFactory(uri);
        for (int hop = 0; hop <= maxRedirects; hop++)
        {
            if (cookieJar is { Count: > 0 })
            {
                ApplySameHostCookies(current, uri, cookieJar);
            }

            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(current, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            finally
            {
                current.Dispose();
            }

            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is null)
            {
                return response;
            }

            if (cookieJar is not null)
            {
                CollectSetCookies(response, uri, cookieJar);
            }

            Uri next = response.Headers.Location.IsAbsoluteUri
                ? response.Headers.Location
                : new Uri(uri, response.Headers.Location);
            response.Dispose();

            if (!IsAllowedRemoteUri(next, allowLoopbackForTesting))
            {
                throw new HttpRequestException("Blocked unsafe redirect target.");
            }

            if (hop == maxRedirects)
            {
                throw new HttpRequestException("Too many redirects.");
            }

            uri = next;
            current = requestFactory(next);
            if (current.RequestUri is not null && !string.IsNullOrEmpty(current.RequestUri.UserInfo))
            {
                current.Dispose();
                throw new HttpRequestException("Credentials embedded in redirect URL are rejected.");
            }
        }

        throw new HttpRequestException("Too many redirects.");
    }

    private static void CollectSetCookies(
        HttpResponseMessage response,
        Uri originUri,
        Dictionary<string, Dictionary<string, string>> jar)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            return;

        string origin = originUri.GetLeftPart(UriPartial.Authority);
        if (!jar.TryGetValue(origin, out var bucket))
        {
            bucket = new Dictionary<string, string>(StringComparer.Ordinal);
            jar[origin] = bucket;
        }

        foreach (var raw in setCookies)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.IndexOfAny(['\r', '\n']) >= 0) continue;
            var segments = raw.Split(';', StringSplitOptions.TrimEntries);
            if (segments.Length == 0) continue;
            int eq = segments[0].IndexOf('=');
            if (eq <= 0) continue;
            string name = segments[0][..eq].Trim();
            string val = segments[0][(eq + 1)..].Trim();
            if (name.Length == 0 || name.IndexOfAny([';', ',', ' ']) >= 0) continue;
            bool expired = segments.Skip(1).Any(a => a.Equals("Max-Age=0", StringComparison.OrdinalIgnoreCase));
            if (expired)
                bucket.Remove(name);
            else
                bucket[name] = val;
        }
    }

    private static void ApplySameHostCookies(
        HttpRequestMessage request,
        Uri targetUri,
        Dictionary<string, Dictionary<string, string>> jar)
    {
        string origin = targetUri.GetLeftPart(UriPartial.Authority);
        if (!jar.TryGetValue(origin, out var stored) || stored.Count == 0)
            return;

        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        if (request.Headers.TryGetValues("Cookie", out var existing))
        {
            foreach (var header in existing)
            {
                foreach (var pair in header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    int eq = pair.IndexOf('=');
                    if (eq > 0) merged[pair[..eq].Trim()] = pair[(eq + 1)..].Trim();
                }
            }
        }

        foreach (var kv in stored)
            merged[kv.Key] = kv.Value;

        if (merged.Count == 0) return;
        request.Headers.Remove("Cookie");
        request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", merged.Select(kv => $"{kv.Key}={kv.Value}")));
    }

    public static async Task<byte[]> ReadBoundedBytesAsync(HttpResponseMessage response, int maxBytes = DefaultMaxBodyBytes, CancellationToken ct = default)
    {
        if (response.Content.Headers.ContentLength is { } len && len > maxBytes)
        {
            throw new InvalidDataException($"Response length ({len} bytes) exceeds {maxBytes}-byte safety limit.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream(response.Content.Headers.ContentLength is > 0 and <= DefaultMaxBodyBytes
            ? (int)response.Content.Headers.ContentLength.Value
            : 8192);
        var buffer = new byte[16384];
        int total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"Response body exceeds {maxBytes}-byte safety limit.");
            }
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    public static async Task<string> ReadBoundedStringAsync(HttpResponseMessage response, int maxBytes = DefaultMaxBodyBytes, CancellationToken ct = default)
    {
        var bytes = await ReadBoundedBytesAsync(response, maxBytes, ct).ConfigureAwait(false);
        var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"', ' ');
        Encoding enc = Encoding.UTF8;
        if (!string.IsNullOrEmpty(charset))
        {
            try { enc = Encoding.GetEncoding(charset); } catch { }
        }
        return enc.GetString(bytes);
    }
}
