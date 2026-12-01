using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace NT.Torrent;

/// <summary>
/// Thread-safe, zero-dependency IPv4 and IPv6 IP range blocklist supporting CIDR (e.g. 1.2.3.0/24)
/// and PeerGuardian/eMule .p2p/.txt range syntax (Label:start-end).
/// All IPv4-mapped IPv6 addresses (::ffff:a.b.c.d) are normalized to IPv4 before lookup.
/// </summary>
public sealed class IpBlocklist
{
    public const long DefaultMaxFileBytes = 32 * 1024 * 1024;

    private readonly (uint Start, uint End)[] _v4;
    private readonly (UInt128 Start, UInt128 End)[] _v6;

    public static IpBlocklist Empty { get; } = new([], []);

    public int RuleCount => _v4.Length + _v6.Length;

    private IpBlocklist((uint Start, uint End)[] v4, (UInt128 Start, UInt128 End)[] v6)
    {
        _v4 = v4;
        _v6 = v6;
    }

    public static IpBlocklist LoadFromFile(string? path, long maxBytes = DefaultMaxFileBytes)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return Empty;
        var fi = new FileInfo(path);
        if (fi.Length > maxBytes)
            throw new InvalidDataException($"IP blocklist file exceeds {maxBytes / (1024 * 1024)} MiB safety limit.");

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sr = new StreamReader(fs);
        return Parse(sr);
    }

    public static IpBlocklist Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Empty;
        using var sr = new StringReader(text);
        return Parse(sr);
    }

    public static IpBlocklist Parse(TextReader reader)
    {
        var v4 = new List<(uint Start, uint End)>();
        var v6 = new List<(UInt128 Start, UInt128 End)>();

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            ReadOnlySpan<char> s = line.AsSpan().Trim();
            if (s.IsEmpty || s[0] == '#' || s[0] == ';') continue;

            // Format 1 (P2P / eMule): Description:1.2.3.0-1.2.3.255
            int lastColon = s.LastIndexOf(':');
            int dash = s.IndexOf('-');
            if (dash > 0)
            {
                // IPv6 literals contain colons too; detect range strictly around '-'
                var left = lastColon >= 0 && lastColon < dash ? s[(lastColon + 1)..dash].Trim() : s[..dash].Trim();
                var right = s[(dash + 1)..].Trim();
                if (IPAddress.TryParse(left, out var a1) && IPAddress.TryParse(right, out var a2))
                {
                    AddRange(a1, a2, v4, v6);
                    continue;
                }
            }

            // Format 2 (CIDR): 1.2.3.0/24 or 2001:db8::/32
            int slash = s.IndexOf('/');
            if (slash > 0)
            {
                var ipSpan = s[..slash].Trim();
                var prefixSpan = s[(slash + 1)..].Trim();
                if (IPAddress.TryParse(ipSpan, out var addr) && int.TryParse(prefixSpan, out int prefix))
                {
                    AddCidr(addr, prefix, v4, v6);
                    continue;
                }
            }

            // Format 3 (Single IP)
            if (IPAddress.TryParse(s, out var single))
            {
                AddRange(single, single, v4, v6);
            }
        }

        return new IpBlocklist(MergeV4(v4), MergeV6(v6));
    }

    public bool IsBlocked(IPAddress? address)
    {
        if (address is null || (_v4.Length == 0 && _v6.Length == 0)) return false;
        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            if (_v4.Length == 0) return false;
            uint val = ToUInt32(ip);
            int lo = 0, hi = _v4.Length - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                var r = _v4[mid];
                if (val < r.Start) hi = mid - 1;
                else if (val > r.End) lo = mid + 1;
                else return true;
            }
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && _v6.Length > 0)
        {
            UInt128 val = ToUInt128(ip);
            int lo = 0, hi = _v6.Length - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                var r = _v6[mid];
                if (val < r.Start) hi = mid - 1;
                else if (val > r.End) lo = mid + 1;
                else return true;
            }
        }

        return false;
    }

    private static void AddRange(IPAddress a1, IPAddress a2, List<(uint Start, uint End)> v4, List<(UInt128 Start, UInt128 End)> v6)
    {
        a1 = a1.IsIPv4MappedToIPv6 ? a1.MapToIPv4() : a1;
        a2 = a2.IsIPv4MappedToIPv6 ? a2.MapToIPv4() : a2;
        if (a1.AddressFamily != a2.AddressFamily) return;

        if (a1.AddressFamily == AddressFamily.InterNetwork)
        {
            uint u1 = ToUInt32(a1), u2 = ToUInt32(a2);
            v4.Add(u1 <= u2 ? (u1, u2) : (u2, u1));
        }
        else if (a1.AddressFamily == AddressFamily.InterNetworkV6)
        {
            UInt128 u1 = ToUInt128(a1), u2 = ToUInt128(a2);
            v6.Add(u1 <= u2 ? (u1, u2) : (u2, u1));
        }
    }

    private static void AddCidr(IPAddress addr, int prefix, List<(uint Start, uint End)> v4, List<(UInt128 Start, UInt128 End)> v6)
    {
        addr = addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4() : addr;
        if (addr.AddressFamily == AddressFamily.InterNetwork)
        {
            if (prefix is < 0 or > 32) return;
            uint mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
            uint val = ToUInt32(addr);
            uint start = val & mask;
            uint end = start | ~mask;
            v4.Add((start, end));
        }
        else if (addr.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (prefix is < 0 or > 128) return;
            UInt128 mask = prefix == 0 ? UInt128.Zero : (~UInt128.Zero) << (128 - prefix);
            UInt128 val = ToUInt128(addr);
            UInt128 start = val & mask;
            UInt128 end = start | ~mask;
            v6.Add((start, end));
        }
    }

    private static (uint Start, uint End)[] MergeV4(List<(uint Start, uint End)> list)
    {
        if (list.Count == 0) return [];
        list.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<(uint Start, uint End)>(list.Count) { list[0] };
        for (int i = 1; i < list.Count; i++)
        {
            var cur = list[i];
            var last = merged[^1];
            if (cur.Start <= last.End || (last.End < uint.MaxValue && cur.Start == last.End + 1))
                merged[^1] = (last.Start, Math.Max(last.End, cur.End));
            else
                merged.Add(cur);
        }
        return [.. merged];
    }

    private static (UInt128 Start, UInt128 End)[] MergeV6(List<(UInt128 Start, UInt128 End)> list)
    {
        if (list.Count == 0) return [];
        list.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<(UInt128 Start, UInt128 End)>(list.Count) { list[0] };
        for (int i = 1; i < list.Count; i++)
        {
            var cur = list[i];
            var last = merged[^1];
            if (cur.Start <= last.End || (last.End < UInt128.MaxValue && cur.Start == last.End + 1))
                merged[^1] = (last.Start, cur.End > last.End ? cur.End : last.End);
            else
                merged.Add(cur);
        }
        return [.. merged];
    }

    private static uint ToUInt32(IPAddress ip)
    {
        Span<byte> b = stackalloc byte[4];
        ip.TryWriteBytes(b, out _);
        return BinaryPrimitives.ReadUInt32BigEndian(b);
    }

    private static UInt128 ToUInt128(IPAddress ip)
    {
        Span<byte> b = stackalloc byte[16];
        ip.TryWriteBytes(b, out _);
        return BinaryPrimitives.ReadUInt128BigEndian(b);
    }
}

/// <summary>Maintains both static CIDR/P2P blocklists and runtime banned peer IPs.</summary>
sealed class PeerFilterSet
{
    private volatile IpBlocklist _staticList = IpBlocklist.Empty;
    private readonly ConcurrentDictionary<IPAddress, byte> _banned = new();

    public int RuleCount => _staticList.RuleCount + _banned.Count;

    public void SetStaticBlocklist(IpBlocklist list) => _staticList = list ?? IpBlocklist.Empty;

    public void Ban(IPAddress address)
    {
        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        _banned.TryAdd(ip, 0);
    }

    public bool Unban(IPAddress address)
    {
        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return _banned.TryRemove(ip, out _);
    }

    public IReadOnlyList<IPAddress> BannedAddresses => [.. _banned.Keys];

    public bool IsBlocked(IPAddress? address)
    {
        if (address is null) return false;
        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return _banned.ContainsKey(ip) || _staticList.IsBlocked(ip);
    }
}
