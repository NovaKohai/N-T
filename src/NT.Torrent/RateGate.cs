using System.Collections.Concurrent;
using System.Net;
using MonoTorrent.Connections.Peer;
using ReusableTasks;

namespace NT.Torrent;

/// <summary>Thread-safe token bucket (bytes/s) shared globally or per torrent.</summary>
sealed class RateGate
{
    readonly object _l = new();
    long _rate;
    double _tokens;
    long _last = Environment.TickCount64;

    public long Rate { get { lock (_l) return _rate; } }

    public void SetRate(long bytesPerSecond)
    {
        lock (_l)
        {
            _rate = Math.Max(0, bytesPerSecond);
            _tokens = Math.Min(_tokens, Capacity);
            _last = Environment.TickCount64;
        }
    }

    double Capacity => Math.Max(16384, _rate / 4.0);

    public async ValueTask<int> AcquireAsync(int want, CancellationToken cancellationToken = default)
    {
        if (want <= 0) return want;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int delay;
            lock (_l)
            {
                if (_rate <= 0) return want;
                var now = Environment.TickCount64;
                _tokens = Math.Min(Capacity, _tokens + (now - _last) * _rate / 1000.0);
                _last = now;
                var need = Math.Min(want, 4096);
                if (_tokens >= need)
                {
                    var grant = (int)Math.Min(want, _tokens);
                    _tokens -= grant;
                    return grant;
                }
                delay = (int)Math.Clamp((need - _tokens) * 1000.0 / _rate, 5, 100);
            }
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    public void Refund(int bytes)
    {
        if (bytes <= 0) return;
        lock (_l) _tokens = Math.Min(Capacity, _tokens + bytes);
    }
}

/// <summary>Tracks live peer connections so per-torrent rate limits and immediate IP bans apply deterministically.</summary>
sealed class PeerConnectionTracker
{
    readonly ConcurrentDictionary<ThrottledPeerConnection, byte> _active = new();

    public void Register(ThrottledPeerConnection conn) => _active.TryAdd(conn, 0);

    public void Unregister(ThrottledPeerConnection conn) => _active.TryRemove(conn, out _);

    public void BindTorrent(Uri? peerUri, string torrentId, RateGate? downGate, RateGate? upGate)
    {
        if (peerUri is null) return;
        string key = NormalizeUriKey(peerUri);
        // Prefer an unbound connection matching the peer URI; fall back to any matching connection
        ThrottledPeerConnection? candidate = null;
        foreach (var conn in _active.Keys)
        {
            if (conn.Disposed) continue;
            if (!NormalizeConnectionKey(conn).Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            candidate = conn;
            if (conn.BoundTorrentId is null || conn.BoundTorrentId == torrentId) break;
        }
        candidate?.BindEntryGates(torrentId, downGate, upGate);
    }

    public void UnbindTorrent(Uri? peerUri, string torrentId)
    {
        if (peerUri is null) return;
        string key = NormalizeUriKey(peerUri);
        foreach (var conn in _active.Keys)
        {
            if (conn.BoundTorrentId == torrentId &&
                NormalizeConnectionKey(conn).Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                conn.BindEntryGates(null, null, null);
                break;
            }
        }
    }

    public int DisconnectBlocked(IPAddress target)
    {
        var normalized = target.IsIPv4MappedToIPv6 ? target.MapToIPv4() : target;
        int closed = 0;
        foreach (var conn in _active.Keys)
        {
            var addr = conn.EndPoint?.Address;
            if (addr is null) continue;
            var ip = addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4() : addr;
            if (ip.Equals(normalized))
            {
                try { conn.Dispose(); closed++; } catch { }
            }
        }
        return closed;
    }

    private static string NormalizeConnectionKey(ThrottledPeerConnection conn)
    {
        var ep = conn.EndPoint;
        if (ep is not null)
        {
            var ip = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
            return $"{ip}:{ep.Port}";
        }
        return NormalizeUriKey(conn.Uri);
    }

    private static string NormalizeUriKey(Uri uri)
    {
        var host = uri.Host.Trim('[', ']');
        if (IPAddress.TryParse(host, out var ip))
        {
            ip = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
            return $"{ip}:{uri.Port}";
        }
        return $"{host}:{uri.Port}";
    }
}

sealed class ThrottledPeerConnection : IPeerConnection
{
    private readonly IPeerConnection _inner;
    private readonly RateGate _globalDownload;
    private readonly RateGate _globalUpload;
    private readonly PeerConnectionTracker? _tracker;
    private readonly CancellationTokenSource _cts = new();
    private volatile RateGate? _entryDownload;
    private volatile RateGate? _entryUpload;
    private volatile string? _boundTorrentId;
    private int _disposed;

    public ThrottledPeerConnection(
        IPeerConnection inner,
        RateGate globalDownload,
        RateGate globalUpload,
        PeerConnectionTracker? tracker = null)
    {
        _inner = inner;
        _globalDownload = globalDownload;
        _globalUpload = globalUpload;
        _tracker = tracker;
        _tracker?.Register(this);
    }

    public string? BoundTorrentId => _boundTorrentId;

    public void BindEntryGates(string? torrentId, RateGate? entryDownload, RateGate? entryUpload)
    {
        _boundTorrentId = torrentId;
        _entryDownload = entryDownload;
        _entryUpload = entryUpload;
    }

    public ReadOnlyMemory<byte> AddressBytes => _inner.AddressBytes;
    public bool CanReconnect => _inner.CanReconnect;
    public bool Disposed => Volatile.Read(ref _disposed) != 0 || _inner.Disposed;
    public IPEndPoint EndPoint => _inner.EndPoint!;
    public bool IsIncoming => _inner.IsIncoming;
    public Uri Uri => _inner.Uri;

    public ReusableTask ConnectAsync() => _inner.ConnectAsync();

    public async ReusableTask<int> ReceiveAsync(Memory<byte> buffer)
    {
        var ct = _cts.Token;
        var ed = _entryDownload;
        int entryGrant = ed is not null ? await ed.AcquireAsync(buffer.Length, ct).ConfigureAwait(false) : buffer.Length;
        int globalGrant = 0;
        int read = 0;
        try
        {
            globalGrant = await _globalDownload.AcquireAsync(entryGrant, ct).ConfigureAwait(false);
            read = await _inner.ReceiveAsync(buffer[..globalGrant]).ConfigureAwait(false);
            return read;
        }
        finally
        {
            _globalDownload.Refund(globalGrant - read);
            ed?.Refund(entryGrant - read);
        }
    }

    public async ReusableTask<int> SendAsync(Memory<byte> buffer)
    {
        var ct = _cts.Token;
        var eu = _entryUpload;
        int entryGrant = eu is not null ? await eu.AcquireAsync(buffer.Length, ct).ConfigureAwait(false) : buffer.Length;
        int globalGrant = 0;
        int sent = 0;
        try
        {
            globalGrant = await _globalUpload.AcquireAsync(entryGrant, ct).ConfigureAwait(false);
            sent = await _inner.SendAsync(buffer[..globalGrant]).ConfigureAwait(false);
            return sent;
        }
        finally
        {
            _globalUpload.Refund(globalGrant - sent);
            eu?.Refund(entryGrant - sent);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _tracker?.Unregister(this);
        try { _cts.Cancel(); } catch { }
        try { _inner.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}

/// <summary>Wraps incoming connections so IP blocklists and rate throttling are enforced on accepted peers.</summary>
sealed class ThrottledListener : IPeerConnectionListener
{
    readonly IPeerConnectionListener _inner;
    readonly RateGate _down, _up;
    readonly PeerConnectionTracker _tracker;
    readonly PeerFilterSet? _filter;

    public ThrottledListener(
        IPeerConnectionListener inner,
        RateGate down,
        RateGate up,
        PeerConnectionTracker tracker,
        PeerFilterSet? filter = null)
    {
        _inner = inner;
        _down = down;
        _up = up;
        _tracker = tracker;
        _filter = filter;
        _inner.ConnectionReceived += (_, e) =>
        {
            var ip = e.Connection.EndPoint?.Address;
            if (_filter is not null && ip is not null && _filter.IsBlocked(ip))
            {
                try { e.Connection.Dispose(); } catch { }
                return;
            }
            ConnectionReceived?.Invoke(this, new PeerConnectionEventArgs(new ThrottledPeerConnection(e.Connection, _down, _up, _tracker), e.InfoHash));
        };
        _inner.StatusChanged += (_, e) => StatusChanged?.Invoke(this, e);
    }

    public IPEndPoint LocalEndPoint => _inner.LocalEndPoint!;
    public IPEndPoint PreferredLocalEndPoint => _inner.PreferredLocalEndPoint!;
    public MonoTorrent.Connections.ListenerStatus Status => _inner.Status;
    public event EventHandler<PeerConnectionEventArgs>? ConnectionReceived;
    public event EventHandler<EventArgs>? StatusChanged;
    public void Start() => _inner.Start();
    public void Stop() => _inner.Stop();
}
