using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LumiShare.Core.Protocol;

namespace LumiShare.Core.Network;

public sealed class DiscoveryOptions
{
    public int Port { get; set; } = 5684;
    public TimeSpan BeaconInterval { get; set; } = TimeSpan.FromMilliseconds(900);
    public TimeSpan IdleQueryInterval { get; set; } = TimeSpan.FromSeconds(1.5);
    public TimeSpan BusyQueryInterval { get; set; } = TimeSpan.FromSeconds(10);
    public bool EnableBroadcast { get; set; } = true;
    public bool EnableMulticast { get; set; } = true;
    public bool IncludeVirtualInterfaces { get; set; }
}

/// <summary>
/// UDP/CoAP Huawei Share discovery. It advertises on every usable IPv4
/// interface (Wi-Fi, Ethernet, USB tethering, Wi-Fi Direct/SoftAP, ...), answers
/// unicast queries immediately, and keeps the peer table hot without a
/// fixed "share for 10 minutes" timer.
/// </summary>
public sealed class DiscoveryService : IAsyncDisposable
{
    private readonly DeviceIdentity _identity;
    private readonly DiscoveryOptions _options;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<string, Peer> _peers = new(StringComparer.OrdinalIgnoreCase);

    private UdpClient? _listener;
    private readonly Dictionary<string, UdpClient> _senders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _lastReply = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private Task? _recvTask;
    private Task? _beaconTask;
    private Task? _gcTask;
    private volatile bool _paused;
    private int _tcpPort;
    private string _displayName;
    private List<LocalNic> _nics = new();
    private DateTimeOffset _nextQuery = DateTimeOffset.MinValue;
    private long _packetsSent;
    private long _packetsReceived;

    public event Action<Peer>? PeerUpserted;
    public event Action<Peer>? PeerUpdated;
    public event Action<string>? PeerRemoved;

    public DiscoveryService(DeviceIdentity identity, int tcpPort, string displayName,
        DiscoveryOptions? options = null, Action<string>? log = null)
    {
        _identity = identity;
        _tcpPort = tcpPort;
        _displayName = displayName;
        _options = options ?? new DiscoveryOptions();
        _log = log;
    }

    public IReadOnlyList<Peer> Peers => _peers.Values.OrderByDescending(p => p.IsOnline)
        .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    public IReadOnlyList<LocalNic> Nics => _nics;
    public long PacketsSent => Interlocked.Read(ref _packetsSent);
    public long PacketsReceived => Interlocked.Read(ref _packetsReceived);
    public bool Paused => _paused;
    public int Port => _tcpPort;

    public void UpdateEndpoint(int tcpPort, string displayName)
    {
        _tcpPort = tcpPort;
        _displayName = displayName;
    }

    public void SetPaused(bool paused) => _paused = paused;
    public void ScanNow() => _nextQuery = DateTimeOffset.MinValue;

    public void Start()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        BindListener();
        RefreshNics();
        _recvTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        _beaconTask = Task.Run(() => BeaconLoopAsync(_cts.Token));
        _gcTask = Task.Run(() => GcLoopAsync(_cts.Token));
        _log?.Invoke($"[发现] 监听 UDP {_options.Port}，网卡 {NetworkInterfaces.Describe(_nics)}");
    }

    private void BindListener()
    {
        try
        {
            var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.ReceiveBufferSize = 1 << 20;
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, _options.Port));
            _listener = udp;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[发现] 绑定 UDP {_options.Port} 失败：{ex.Message}");
            throw;
        }
    }

    public void RefreshNics()
    {
        var all = NetworkInterfaces.Snapshot();
        _nics = all.Where(n => _options.IncludeVirtualInterfaces || !n.IsVirtual || n.Gateway != null ||
                               n.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) ||
                               n.Address.ToString().StartsWith("192.168.137."))
                   .Take(8).ToList();
        // keep senders in sync
        var keep = new HashSet<string>(_nics.Select(n => n.Address.ToString()));
        foreach (var key in _senders.Keys.ToList())
        {
            if (!keep.Contains(key))
            {
                try { _senders[key].Dispose(); } catch { }
                _senders.Remove(key);
            }
        }
        foreach (var nic in _nics)
        {
            var key = nic.Address.ToString();
            if (_senders.ContainsKey(key)) continue;
            try
            {
                var s = new UdpClient(new IPEndPoint(nic.Address, 0));
                s.EnableBroadcast = true;
                s.Client.SendBufferSize = 64 * 1024;
                _senders[key] = s;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[发现] 网卡 {key} 发送套接字失败：{ex.Message}");
            }
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_listener == null) { await Task.Delay(500, ct); continue; }
                var result = await _listener.ReceiveAsync(ct).ConfigureAwait(false);
                Interlocked.Increment(ref _packetsReceived);
                await HandleDatagramAsync(result.Buffer, result.RemoteEndPoint, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log?.Invoke($"[发现] 接收异常：{ex.Message}");
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleDatagramAsync(byte[] data, IPEndPoint remote, CancellationToken ct)
    {
        if (data.Length < 32 || !IsDiscoveryPacket(data)) return;
        var src = remote.Address;
        if (_nics.Any(n => n.Address.Equals(src))) return;

        var parsed = ParseBeacon(data, src);
        if (parsed == null) return;
        var (peer, confirmable, msgId) = parsed.Value;
        if (string.IsNullOrEmpty(peer.Id) || peer.Id.Equals(_identity.Identity, StringComparison.OrdinalIgnoreCase))
            return;
        if (!_nics.Any(n => n.Contains(src))) return;

        if (confirmable && _listener != null)
        {
            var ack = new byte[] { 0x60, 0x00, msgId[0], msgId[1] };
            try { await _listener.SendAsync(ack, remote, ct).ConfigureAwait(false); } catch { }
        }

        var isNew = false;
        var updated = _peers.AddOrUpdate(peer.Id,
            _ => { isNew = true; return peer; },
            (_, old) =>
            {
                if (old.Ip != peer.Ip || old.Port != peer.Port) old.LastEndpointChange = DateTimeOffset.UtcNow;
                old.Name = peer.Name;
                old.Ip = peer.Ip;
                old.Port = peer.Port;
                old.Kind = peer.Kind;
                old.Accepts = peer.Accepts;
                old.Brand = peer.Brand;
                old.Transport = peer.Transport;
                old.Rssi = peer.Rssi;
                old.LastSeen = DateTimeOffset.UtcNow;
                return old;
            });

        if (isNew)
        {
            _log?.Invoke($"[发现] {updated.Name} ({updated.KindLabel}) @ {updated.Endpoint} id={updated.ShortId}");
            PeerUpserted?.Invoke(updated);
        }
        else
        {
            PeerUpdated?.Invoke(updated);
        }

        // answer this peer with our mode 10 (proactive) beacon, throttled per IP
        var key = src.ToString();
        if (!_lastReply.TryGetValue(key, out var last) || (DateTimeOffset.UtcNow - last) > TimeSpan.FromSeconds(2))
        {
            _lastReply[key] = DateTimeOffset.UtcNow;
            var nic = _nics.FirstOrDefault(n => n.Contains(src));
            if (nic != null)
            {
                var answer = BuildBeacon(nic.Address.ToString(), false);
                try
                {
                    if (_senders.TryGetValue(nic.Address.ToString(), out var s))
                        await s.SendAsync(answer, new IPEndPoint(src, _options.Port), ct).ConfigureAwait(false);
                    else if (_listener != null)
                        await _listener.SendAsync(answer, new IPEndPoint(src, _options.Port), ct).ConfigureAwait(false);
                }
                catch { }
            }
        }
    }

    private async Task BeaconLoopAsync(CancellationToken ct)
    {
        var lastNicRefresh = DateTimeOffset.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_paused)
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    continue;
                }
                if ((DateTimeOffset.UtcNow - lastNicRefresh) > TimeSpan.FromSeconds(3))
                {
                    lastNicRefresh = DateTimeOffset.UtcNow;
                    RefreshNics();
                }
                foreach (var nic in _nics)
                {
                    if (!_senders.TryGetValue(nic.Address.ToString(), out var sender)) continue;
                    var localIp = nic.Address.ToString();
                    var beacon = BuildBeacon(localIp, true);
                    try
                    {
                        await sender.SendAsync(beacon, new IPEndPoint(nic.Broadcast, _options.Port), ct).ConfigureAwait(false);
                        if (_options.EnableBroadcast)
                            await sender.SendAsync(beacon, new IPEndPoint(IPAddress.Broadcast, _options.Port), ct).ConfigureAwait(false);
                        Interlocked.Add(ref _packetsSent, 2);
                    }
                    catch { }

                    if (DateTimeOffset.UtcNow >= _nextQuery)
                    {
                        var query = BuildQuery(localIp);
                        try
                        {
                            await sender.SendAsync(query, new IPEndPoint(nic.Broadcast, _options.Port), ct).ConfigureAwait(false);
                            Interlocked.Increment(ref _packetsSent);
                        }
                        catch { }
                    }
                }
                _nextQuery = DateTimeOffset.UtcNow +
                    (_peers.Values.Any(p => p.IsOnline) ? _options.BusyQueryInterval : _options.IdleQueryInterval);
                await Task.Delay(_options.BeaconInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log?.Invoke($"[发现] 广播异常：{ex.Message}");
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task GcLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
                var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(90);
                foreach (var kv in _peers.ToArray())
                {
                    if (kv.Value.LastSeen < cutoff)
                    {
                        if (_peers.TryRemove(kv.Key, out _)) PeerRemoved?.Invoke(kv.Key);
                    }
                }
                foreach (var key in _lastReply.Keys.ToList())
                    if (DateTimeOffset.UtcNow - _lastReply[key] > TimeSpan.FromMinutes(5))
                        _lastReply.Remove(key);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    public static bool IsDiscoveryPacket(ReadOnlySpan<byte> data)
    {
        if (data.Length < 32) return false;
        return data.IndexOf("device_discover"u8) >= 0;
    }

    public static (Peer Peer, bool Confirmable, byte[] MessageId)? ParseBeacon(ReadOnlySpan<byte> data, IPAddress src)
    {
        if (data.Length < 8) return null;
        if ((data[0] >> 6) != 1 || (data[0] & 0x0F) > 8) return null;
        var messageType = (data[0] >> 4) & 3;
        if (messageType > 1 || data[1] != 2) return null;
        var tokenSize = data[0] & 0x0F;
        var off = 4 + tokenSize;
        if (off >= data.Length) return null;

        string? resource = null;
        while (off < data.Length && data[off] != 0xFF)
        {
            var initial = data[off++];
            var delta = initial >> 4;
            var len = initial & 0x0F;
            if (delta == 13) delta = data[off++] + 13;
            else if (delta == 14) { delta = (data[off] << 8 | data[off + 1]) + 269; off += 2; }
            if (len == 13) len = data[off++] + 13;
            else if (len == 14) { len = (data[off] << 8 | data[off + 1]) + 269; off += 2; }
            if (off + len > data.Length) return null;
            // We only care about a single option at a time; option numbers are cumulative.
            // For discovery packets the resource is option 11.
            var value = data.Slice(off, len);
            if (resource == null && value.SequenceEqual("device_discover"u8)) resource = "device_discover";
            off += len;
        }
        if (off >= data.Length || data[off] != 0xFF) return null;
        if (resource != "device_discover") return null;
        var payload = data[(off + 1)..];
        if (payload.Length > 0 && payload[^1] == 0) payload = payload[..^1];
        if (payload.Length == 0 || payload.Length > 4096) return null;

        try
        {
            using var doc = JsonDocument.Parse(payload.ToArray());
            var root = doc.RootElement;
            var name = root.TryGetProperty("devicename", out var n) ? n.GetString() ?? "Huawei" : "Huawei";
            if (name.Length > 120) name = name[..120];
            var type = root.TryGetProperty("type", out var t) && t.TryGetInt32(out var ti) ? ti : 0;
            var service = root.TryGetProperty("serviceData", out var sd) ? sd.GetString() ?? "" : "";
            var port = 0;
            foreach (var item in service.Split(','))
            {
                var s = item.Trim();
                if (s.StartsWith("port:", StringComparison.OrdinalIgnoreCase) &&
                    ushort.TryParse(s[5..], out var p)) { port = p; break; }
            }
            if (port == 0) return null;
            var deviceIdRaw = root.TryGetProperty("deviceId", out var did) ? did.GetString() ?? "" : "";
            var id = deviceIdRaw;
            if (deviceIdRaw.StartsWith('{'))
            {
                try
                {
                    using var idoc = JsonDocument.Parse(deviceIdRaw);
                    if (idoc.RootElement.TryGetProperty("UDID", out var u))
                        id = u.GetString() ?? "";
                }
                catch { }
            }
            id = id.Trim();
            if (id.Length == 0 || id.Length > 128) id = src.ToString();

            var caps = 0UL;
            if (root.TryGetProperty("capabilityBitmap", out var cb) && cb.ValueKind == JsonValueKind.Array)
            {
                var first = cb.EnumerateArray().FirstOrDefault();
                if (first.ValueKind == JsonValueKind.Number) first.TryGetUInt64(out caps);
            }
            var accepts = (caps & 256) != 0;
            // Idle phones (192) still show up; they just cannot accept yet.
            var kind = type switch
            {
                14 => PeerKind.Phone,
                17 => PeerKind.Tablet,
                12 => PeerKind.Computer,
                _ => PeerKind.Unknown,
            };
            var brand = name.Contains("HONOR", StringComparison.OrdinalIgnoreCase) ? "HONOR" : "Huawei";
            var peer = new Peer
            {
                Id = id,
                Name = name,
                Ip = src.ToString(),
                Port = (ushort)port,
                Kind = kind,
                Accepts = accepts,
                Brand = brand,
                Transport = "LAN",
            };
            var confirmable = messageType == 0;
            var mid = new[] { data[2], data[3] };
            return (peer, confirmable, mid);
        }
        catch
        {
            return null;
        }
    }

    public byte[] BuildBeacon(string localIp, bool discovering)
    {
        var seq = Random.Shared.Next(0, 65535);
        var deviceId = JsonSerializer.Serialize($"{{\"UDID\":\"{_identity.Identity}\"}}");
        var mode = discovering ? 1 : 10;
        var extend = discovering
            ? $"summary:{Crypto.HexUpper(Crypto.Sha1(Encoding.UTF8.GetBytes(_identity.Identity)))},nbVer:9,OH:1,icon:1,abl:31,rssi:-58"
            : "osType:2,nbVer:9,rssi:-58,abl:8";
        var json = new StringBuilder(512);
        json.Append("{\"deviceId\":").Append(deviceId)
            .Append(",\"devicename\":").Append(JsonSerializer.Serialize(_displayName))
            .Append(",\"type\":12,\"hicomversion\":\"\",\"mode\":").Append(mode)
            .Append(",\"deviceHash\":\"\",\"serviceData\":\"port:").Append(_tcpPort)
            .Append(",\",\"extendServiceData\":").Append(JsonSerializer.Serialize(extend))
            .Append(",\"wlanIp\":").Append(JsonSerializer.Serialize(localIp))
            .Append(",\"capabilityBitmap\":[455],\"bType\":5,\"seqNo\":").Append(seq).Append('}');

        using var ms = new MemoryStream(640);
        if (discovering)
        {
            ms.WriteByte(0x50); ms.WriteByte(0x02);
            ms.WriteByte((byte)(seq >> 8)); ms.WriteByte((byte)seq);
            PushOption(ms, 3, Encoding.ASCII.GetBytes(localIp));
            PushOption(ms, 8, "device_discover"u8);
            ms.WriteByte(0xFF);
        }
        else
        {
            ms.WriteByte(0x42); ms.WriteByte(0x02);
            ms.Write(Crypto.RandomBytes(4));
            ms.WriteByte(0xBD); ms.WriteByte(0x02);
            ms.Write("device_discover"u8);
            ms.WriteByte(0x11); ms.WriteByte(0x32);
            ms.WriteByte(0xFF);
        }
        var body = Encoding.UTF8.GetBytes(json.ToString());
        ms.Write(body);
        return ms.ToArray();
    }

    public byte[] BuildQuery(string localIp)
    {
        var seq = Random.Shared.Next(0, 65535);
        var deviceId = JsonSerializer.Serialize($"{{\"UDID\":\"{_identity.Identity}\"}}");
        var json = $"{{\"deviceId\":{deviceId},\"devicename\":{JsonSerializer.Serialize(_displayName)},\"type\":12,\"hicomversion\":\"\",\"mode\":1,\"deviceHash\":\"\",\"serviceData\":\"port:{_tcpPort},\",\"extendServiceData\":\"osType:2,nbVer:9,rssi:-58,abl:8\",\"wlanIp\":{JsonSerializer.Serialize(localIp)},\"capabilityBitmap\":[455],\"bType\":5,\"seqNo\":{seq},\"coapUri\":\"coap://{localIp}/device_discover\"}}";
        using var ms = new MemoryStream(640);
        ms.WriteByte(0x42); ms.WriteByte(0x02);
        ms.Write(Crypto.RandomBytes(4));
        ms.WriteByte(0xBD); ms.WriteByte(0x02);
        ms.Write("device_discover"u8);
        ms.WriteByte(0x11); ms.WriteByte(0x32);
        ms.WriteByte(0xFF);
        ms.Write(Encoding.UTF8.GetBytes(json));
        return ms.ToArray();
    }

    private static void PushOption(Stream s, byte delta, ReadOnlySpan<byte> value)
    {
        var len = value.Length;
        if (len < 13)
        {
            s.WriteByte((byte)((delta << 4) | len));
        }
        else
        {
            s.WriteByte((byte)((delta << 4) | 13));
            s.WriteByte((byte)(len - 13));
        }
        s.Write(value);
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Dispose(); } catch { }
        foreach (var s in _senders.Values) { try { s.Dispose(); } catch { } }
        _senders.Clear();
        if (_recvTask != null) try { await _recvTask.ConfigureAwait(false); } catch { }
        if (_beaconTask != null) try { await _beaconTask.ConfigureAwait(false); } catch { }
        if (_gcTask != null) try { await _gcTask.ConfigureAwait(false); } catch { }
        _cts?.Dispose();
    }
}
