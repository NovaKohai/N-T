using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using MonoTorrent;
using MonoTorrent.Connections;
using MonoTorrent.Connections.Peer;
using MonoTorrent.Trackers;
using NT.Core;
using ReusableTasks;

namespace NT.Torrent;

/// <summary>Outgoing peer connection tunnelled through a SOCKS5 / HTTP CONNECT proxy. MonoTorrent 3.0.2 has no proxy support of its own;
/// this plugs into its peer-connection factory. Credentials stay inside <see cref="ProxyOptions"/> and are never logged.</summary>
sealed class ProxiedPeerConnection : IPeerConnection
{
    readonly ProxyOptions _proxy;
    readonly PeerFilterSet? _filter;
    readonly CancellationTokenSource _cancel = new();
    readonly object _gate = new();
    Stream? _stream;
    int _disposed;

    public ProxiedPeerConnection(Uri uri, ProxyOptions proxy, PeerFilterSet? filter = null)
    {
        ArgumentNullException.ThrowIfNull(uri);
        Uri = uri; _proxy = proxy ?? throw new ArgumentNullException(nameof(proxy));
        _filter = filter;
        if (!IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) || uri.Port is < 1 or > 65535)
            throw new ArgumentException($"Invalid peer URI '{uri}'.", nameof(uri));
        EndPoint = new IPEndPoint(address, uri.Port);
        AddressBytes = EndPoint.Address.GetAddressBytes();
    }

    public ReadOnlyMemory<byte> AddressBytes { get; }
    public bool CanReconnect => true;
    public bool Disposed => Volatile.Read(ref _disposed) != 0;
    public IPEndPoint EndPoint { get; }
    public bool IsIncoming => false;
    public Uri Uri { get; }

    public async ReusableTask ConnectAsync()
    {
        if (_filter is not null && _filter.IsBlocked(EndPoint.Address))
            throw new SocketException((int)SocketError.AccessDenied);

        CancellationToken ct;
        lock (_gate)
        {
            if (Disposed) throw new ObjectDisposedException(nameof(ProxiedPeerConnection));
            ct = _cancel.Token;
        }
        var stream = await ProxyTunnel.ConnectAsync(_proxy, EndPoint.Address.ToString(), EndPoint.Port, ct).ConfigureAwait(false);
        lock (_gate)
        {
            if (!Disposed)
            {
                _stream = stream;
                return;
            }
        }
        await stream.DisposeAsync().ConfigureAwait(false);
        throw new ObjectDisposedException(nameof(ProxiedPeerConnection));
    }

    public async ReusableTask<int> ReceiveAsync(Memory<byte> buffer)
    {
        Stream? s;
        CancellationToken ct;
        lock (_gate)
        {
            if (Disposed) throw new ObjectDisposedException(nameof(ProxiedPeerConnection));
            s = _stream;
            ct = _cancel.Token;
        }
        if (s is null) throw new InvalidOperationException("Not connected.");
        return await s.ReadAsync(buffer, ct).ConfigureAwait(false);
    }

    public async ReusableTask<int> SendAsync(Memory<byte> buffer)
    {
        Stream? s;
        CancellationToken ct;
        lock (_gate)
        {
            if (Disposed) throw new ObjectDisposedException(nameof(ProxiedPeerConnection));
            s = _stream;
            ct = _cancel.Token;
        }
        if (s is null) throw new InvalidOperationException("Not connected.");
        await s.WriteAsync(buffer, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
        return buffer.Length;
    }

    public void Dispose()
    {
        Stream? streamToDispose;
        lock (_gate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            streamToDispose = _stream;
            _stream = null;
            try { _cancel.Cancel(); } catch (ObjectDisposedException) { }
        }
        try { streamToDispose?.Dispose(); } catch (Exception) { }
        try { _cancel.Dispose(); } catch (ObjectDisposedException) { }
    }
}

/// <summary>Socket connector enforcing local network interface binding and active IP blocklists on outgoing connections.</summary>
sealed class BoundSocketConnector(Func<IPAddress?> getBindAddress, PeerFilterSet filter) : ISocketConnector
{
    public async ReusableTask<Socket> ConnectAsync(Uri uri, CancellationToken token)
    {
        if (!IPAddress.TryParse(uri.Host.Trim('[', ']'), out var targetIp))
            throw new SocketException((int)SocketError.HostNotFound);

        if (filter.IsBlocked(targetIp))
            throw new SocketException((int)SocketError.AccessDenied);

        var bind = getBindAddress();
        if (bind is not null)
        {
            if (bind.AddressFamily == AddressFamily.InterNetwork && targetIp.IsIPv4MappedToIPv6)
                targetIp = targetIp.MapToIPv4();
            else if (bind.AddressFamily == AddressFamily.InterNetworkV6 && targetIp.AddressFamily == AddressFamily.InterNetwork)
                targetIp = targetIp.MapToIPv6();
        }

        var socket = new Socket(targetIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (bind is not null)
            {
                socket.Bind(new IPEndPoint(bind, 0));
            }
            await socket.ConnectAsync(targetIp, uri.Port, token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

static class TrackerHttp
{
    /// <summary>
    /// HTTP client for tracker announces and WebSeeds: enforces proxy rules, optional local interface binding,
    /// SSRF redirect protection, and rejects full-file 200 OK dumps when requesting ranged WebSeed chunks.
    /// </summary>
    public static HttpClient Create(
        ProxyOptions? proxy,
        AddressFamily family,
        IPAddress? bindAddress = null,
        bool allowLoopbackForTesting = true)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        if (proxy is { IsEnabled: true })
        {
            ProxyHttp.Apply(handler, proxy);
        }
        else
        {
            handler.ConnectCallback = SsrfHttpGuard.CreateSocketConnectCallback(allowLoopbackForTesting, bindAddress);
        }

        var outer = new SafeTrackerWebSeedHandler(handler, allowLoopbackForTesting);
        return new HttpClient(outer, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(30) };
    }
}

sealed class SafeTrackerWebSeedHandler(HttpMessageHandler inner, bool allowLoopback) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        bool hasRange = request.Headers.Range is not null;
        var currentUri = request.RequestUri!;
        if (!SsrfHttpGuard.IsAllowedRemoteUri(currentUri, allowLoopback))
            throw new HttpRequestException("Blocked non-HTTP(S) or restricted tracker/WebSeed URL.");

        var curReq = request;
        var ownedReqs = new List<HttpRequestMessage>();
        try
        {
            var resp = await base.SendAsync(curReq, cancellationToken).ConfigureAwait(false);
            for (int hop = 0; hop < SsrfHttpGuard.MaxRedirects; hop++)
            {
                if ((int)resp.StatusCode is not (301 or 302 or 303 or 307 or 308) || resp.Headers.Location is null)
                    break;

                var next = resp.Headers.Location.IsAbsoluteUri ? resp.Headers.Location : new Uri(currentUri, resp.Headers.Location);
                resp.Dispose();
                if (!SsrfHttpGuard.IsAllowedRemoteUri(next, allowLoopback))
                    throw new HttpRequestException("Blocked unsafe redirect target in tracker/WebSeed.");

                var nextReq = new HttpRequestMessage(request.Method, next);
                foreach (var h in request.Headers)
                    if (!h.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                        nextReq.Headers.TryAddWithoutValidation(h.Key, h.Value);
                ownedReqs.Add(nextReq);
                currentUri = next;
                resp = await base.SendAsync(nextReq, cancellationToken).ConfigureAwait(false);
            }

            // Guard BEP 19 WebSeeds against ignoring Range headers and streaming a multi-GB 200 OK body into RAM
            if (hasRange && resp.StatusCode == HttpStatusCode.OK && resp.Content.Headers.ContentLength is > 32 * 1024 * 1024)
            {
                resp.Dispose();
                throw new HttpRequestException("WebSeed ignored Range request and attempted oversized full-file response.");
            }
            return resp;
        }
        finally
        {
            // Keep final request attached to returned response if any, dispose intermediate redirect hops
            for (int i = 0; i < ownedReqs.Count - 1; i++)
                ownedReqs[i].Dispose();
        }
    }
}

/// <summary>Stands in for a UDP tracker while a tracker proxy is active: UDP cannot be proxied, so it is reported offline instead of leaking the real address.</summary>
sealed class BlockedTracker(Uri uri) : ITracker
{
    const string Reason = "UDP trackers are not used while a proxy is active (UDP cannot be proxied).";
    public bool CanScrape => false;
    public TimeSpan MinUpdateInterval => TimeSpan.FromMinutes(30);
    public TimeSpan UpdateInterval => TimeSpan.FromMinutes(30);
    public TimeSpan TimeSinceLastAnnounce => TimeSpan.MaxValue;
    public TrackerState Status => TrackerState.Offline;
    public Uri Uri { get; } = uri;
    public string WarningMessage => "";
    public string FailureMessage => Reason;
    public async ReusableTask<AnnounceResponse> AnnounceAsync(AnnounceRequest requestParameters, CancellationToken token)
    {
        await ReusableTasks.ReusableTask.CompletedTask;
        return new AnnounceResponse(TrackerState.Offline, new Dictionary<InfoHash, IList<PeerInfo>>(), null, null, new Dictionary<InfoHash, ScrapeInfo>(), "", Reason);
    }
    public async ReusableTask<ScrapeResponse> ScrapeAsync(ScrapeRequest requestParameters, CancellationToken token)
    {
        await ReusableTasks.ReusableTask.CompletedTask;
        return new ScrapeResponse(TrackerState.Offline, new Dictionary<InfoHash, ScrapeInfo>(), "", Reason);
    }
}
