using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LumiShare.Core.Network;

public sealed record LocalNic(
    string Name,
    string Description,
    string Id,
    IPAddress Address,
    IPAddress Mask,
    IPAddress Broadcast,
    IPAddress? Gateway,
    long Speed,
    NetworkInterfaceType Type,
    bool IsVirtual,
    int Score)
{
    public bool Contains(IPAddress other)
    {
        if (other.AddressFamily != AddressFamily.InterNetwork || Address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var a = ToUInt(Address);
        var b = ToUInt(other);
        var m = ToUInt(Mask);
        return (a & m) == (b & m);
    }

    private static uint ToUInt(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }
}

public static class NetworkInterfaces
{
    private static readonly string[] VirtualHints =
    {
        "hyper-v", "vethernet", "wsl", "virtualbox", "vmware", "virtual",
        "tap-", "tun", "wireguard", "openvpn", "zerotier", "tailscale",
        "sangfor", "atrust", "meta tunnel", "loopback", "bluetooth",
        "wi-fi direct virtual", "microsoft wi-fi direct", "npcap", "vpn"
    };

    public static List<LocalNic> Snapshot()
    {
        var list = new List<LocalNic>();
        NetworkInterface[] nics;
        try { nics = NetworkInterface.GetAllNetworkInterfaces(); }
        catch { return list; }

        foreach (var ni in nics)
        {
            try
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = ni.GetIPProperties();
                var gw = props.GatewayAddresses
                    .Select(g => g.Address)
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                var desc = ni.Description ?? "";
                var name = ni.Name ?? "";
                var hay = (desc + " " + name).ToLowerInvariant();
                var isVirtual = VirtualHints.Any(h => hay.Contains(h)) ||
                                ni.NetworkInterfaceType is NetworkInterfaceType.Tunnel;

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(ua.Address)) continue;
                    var mask = ua.IPv4Mask;
                    if (mask == null) continue;
                    var ipb = ua.Address.GetAddressBytes();
                    var mb = mask.GetAddressBytes();
                    var bb = new byte[4];
                    for (var i = 0; i < 4; i++) bb[i] = (byte)(ipb[i] | ~mb[i]);
                    var broadcast = new IPAddress(bb);
                    var score = Score(ni, desc, ua.Address, gw, isVirtual);
                    list.Add(new LocalNic(name, desc, ni.Id, ua.Address, mask, broadcast,
                        gw, ni.Speed, ni.NetworkInterfaceType, isVirtual, score));
                }
            }
            catch { }
        }

        // stable ordering: best path first, then address
        list.Sort((a, b) =>
        {
            var c = b.Score.CompareTo(a.Score);
            if (c != 0) return c;
            return string.CompareOrdinal(a.Address.ToString(), b.Address.ToString());
        });
        return list;
    }

    private static int Score(NetworkInterface ni, string desc, IPAddress ip, IPAddress? gw, bool isVirtual)
    {
        var s = 50;
        if (isVirtual) s = 5;
        if (gw != null) s += 10;
        if (ni.Speed >= 1_000_000_000) s += 8;
        else if (ni.Speed >= 100_000_000) s += 4;

        var hay = (desc + " " + ni.Name).ToLowerInvariant();
        if (hay.Contains("wi-fi direct") || hay.Contains("p2p")) s += 45;
        if (hay.Contains("rndis") || hay.Contains("usb") && hay.Contains("ethernet")) s += 35;
        if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet) s += 25;
        if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) s += 20;
        if (hay.Contains("wlan") || hay.Contains("wi-fi") || hay.Contains("wireless")) s += 18;
        if (ip.ToString().StartsWith("192.168.137.")) s += 30; // Windows P2P / ICS
        if (ip.ToString().StartsWith("169.254.")) s -= 20;
        return s;
    }

    public static IPAddress? LocalAddressFor(string peerIp)
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(peerIp, 9);
            return ((IPEndPoint)s.LocalEndPoint!).Address;
        }
        catch
        {
            return null;
        }
    }

    public static LocalNic? FindByAddress(IEnumerable<LocalNic> nics, IPAddress address) =>
        nics.FirstOrDefault(n => n.Address.Equals(address));

    public static bool IsInAnySubnet(IEnumerable<LocalNic> nics, IPAddress address) =>
        nics.Any(n => n.Contains(address));

    public static string Describe(IEnumerable<LocalNic> nics)
    {
        return string.Join("; ", nics.Select(n => $"{n.Name}={n.Address}/{Prefix(n.Mask)}"));
    }

    private static int Prefix(IPAddress mask)
    {
        var bits = 0;
        foreach (var b in mask.GetAddressBytes())
            for (var i = 7; i >= 0; i--)
                if ((b & (1 << i)) != 0) bits++;
                else return bits;
        return bits;
    }
}
