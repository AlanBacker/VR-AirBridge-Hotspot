using System.Collections.Concurrent;
using System.Net;
using VRAirBridge.Core.Dhcp;
using VRAirBridge.Core.Hotspot;
using VRAirBridge.Core.Net;
using VRAirBridge.Core.Util;

namespace VRAirBridge.Core.Clients;

/// <summary>
/// Who is connected to the direct access point. Windows' hotspot hands out a list of its devices; the direct access
/// point has none, so a device counts as connected while it shows signs of life on the hotspot's network: it just
/// talked to this app's DHCP server, or it answers an ARP request for its address. Devices are asked in the
/// background (an unanswered request takes about three seconds), at most one request per address at a time.
/// </summary>
public sealed class DirectClients
{
    /// <summary>How long after its last sign of life a device still counts as connected.</summary>
    public static readonly TimeSpan OnlineFor = TimeSpan.FromSeconds(12);

    private readonly Func<IPAddress, IPAddress, string?> _probe;
    private readonly Action<Action> _run;
    private readonly Func<DateTime> _clock;
    private readonly ConcurrentDictionary<string, DateTime> _alive = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _asking = new();

    /// <param name="probe">Asks "who has this address" from the given own address; the MAC that answered, or null.</param>
    /// <param name="run">Runs a probe in the background (tests run it inline).</param>
    /// <param name="clock">The time (UTC) an answer is stamped with.</param>
    public DirectClients(Func<IPAddress, IPAddress, string?>? probe = null, Action<Action>? run = null, Func<DateTime>? clock = null)
    {
        _probe = probe ?? IpHelper.ArpProbe;
        _run = run ?? (a => Task.Run(a));
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public void Reset()
    {
        _alive.Clear();
    }

    /// <summary>
    /// The devices that are connected right now. Candidates are the active leases of this app's DHCP server and the
    /// neighbor entries of the hotspot adapter, both inside the hotspot's network.
    /// </summary>
    public List<TetheringClientInfo> Update(IPAddress goIp, IPAddress mask, IEnumerable<DhcpLease> leases, IEnumerable<NeighborEntry> neighbors, DateTime nowUtc)
    {
        var cands = new Dictionary<string, (IPAddress Ip, string? Name)>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in leases)
        {
            if (!l.IsActive(nowUtc) || !IPAddress.TryParse(l.Ip, out var ip) || !NetworkInfo.SameSubnet(ip, goIp, mask)) continue;
            var mac = MacUtil.Format(l.Mac);
            if (mac.Length == 0) continue;
            cands[mac] = (ip, l.HostName);
            if (nowUtc - l.LastSeen < OnlineFor) Note(mac, l.LastSeen);
        }
        foreach (var n in neighbors)
        {
            if (n.Address.Equals(goIp) || !NetworkInfo.SameSubnet(n.Address, goIp, mask)) continue;
            var b = n.Address.GetAddressBytes();
            if (b[3] == 255 || b[0] >= 224) continue;
            var mac = MacUtil.Format(n.Mac);
            if (mac.Length == 0 || cands.ContainsKey(mac)) continue;
            cands[mac] = (n.Address, null);
        }

        foreach (var (mac, c) in cands)
        {
            var key = c.Ip.ToString();
            if (!_asking.TryAdd(key, 0)) continue;
            _run(() =>
            {
                try
                {
                    var answered = _probe(c.Ip, goIp);
                    if (answered != null) Note(MacUtil.Format(answered), _clock());
                }
                catch { }
                finally { _asking.TryRemove(key, out _); }
            });
        }

        var list = new List<TetheringClientInfo>();
        foreach (var (mac, c) in cands)
            if (_alive.TryGetValue(mac, out var t) && nowUtc - t < OnlineFor)
                list.Add(new TetheringClientInfo(mac, string.IsNullOrWhiteSpace(c.Name) ? Array.Empty<string>() : new[] { c.Name! }));
        foreach (var mac in _alive.Keys.Where(m => !cands.ContainsKey(m)).ToList())
            if (_alive.TryGetValue(mac, out var t) && nowUtc - t > TimeSpan.FromMinutes(5)) _alive.TryRemove(mac, out _);
        return list;
    }

    private void Note(string mac, DateTime whenUtc) =>
        _alive.AddOrUpdate(mac, whenUtc, (_, old) => whenUtc > old ? whenUtc : old);
}
