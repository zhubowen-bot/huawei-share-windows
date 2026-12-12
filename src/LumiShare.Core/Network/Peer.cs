namespace LumiShare.Core.Network;

public enum PeerKind
{
    Unknown,
    Phone,
    Tablet,
    Computer,
    Pad,
}

public sealed class Peer
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    public required string Ip { get; set; }
    public ushort Port { get; set; }
    public PeerKind Kind { get; set; }
    public bool Accepts { get; set; }
    public string Brand { get; set; } = "Huawei";
    public string Transport { get; set; } = "LAN";
    public int Rssi { get; set; }
    public string? Model { get; set; }

    public DateTimeOffset FirstSeen { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeen { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastEndpointChange { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastAttempt { get; set; }
    public string? LastError { get; set; }

    public bool IsOnline => (DateTimeOffset.UtcNow - LastSeen) < TimeSpan.FromSeconds(4.5);
    public bool IsVisible => (DateTimeOffset.UtcNow - LastSeen) < TimeSpan.FromSeconds(90);
    public string Endpoint => $"{Ip}:{Port}";
    public string ShortId => Id.Length <= 12 ? Id : Id[..12];

    public string KindLabel => Kind switch
    {
        PeerKind.Phone => "手机",
        PeerKind.Tablet or PeerKind.Pad => "平板",
        PeerKind.Computer => "电脑",
        _ => "设备",
    };
}
