using System.Text.Json;
using Microsoft.Win32;

namespace LumiShare.Core.Configuration;

public sealed class TransferRecord
{
    public DateTimeOffset Time { get; set; } = DateTimeOffset.UtcNow;
    public string Direction { get; set; } = "send"; // send / receive
    public string Peer { get; set; } = "";
    public int Files { get; set; }
    public long Bytes { get; set; }
    public double Seconds { get; set; }
    public bool Success { get; set; }
    public string? Error { get; set; }
    public string? Folder { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string DirectionLabel => Direction == "send" ? "发送" : "接收";
}

public sealed class HistoryStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private List<TransferRecord> _items = new();

    public HistoryStore(string? path = null)
    {
        _path = path ?? AppPaths.HistoryPath;
        try
        {
            if (File.Exists(_path))
                _items = JsonSerializer.Deserialize<List<TransferRecord>>(File.ReadAllText(_path)) ?? new();
        }
        catch { }
    }

    public IReadOnlyList<TransferRecord> Items
    {
        get { lock (_gate) return _items.OrderByDescending(x => x.Time).Take(500).ToList(); }
    }

    public void Add(TransferRecord record)
    {
        lock (_gate)
        {
            _items.Add(record);
            if (_items.Count > 800) _items = _items.OrderByDescending(x => x.Time).Take(500).ToList();
            try
            {
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_items.OrderByDescending(x => x.Time).Take(500)));
                File.Move(tmp, _path, true);
            }
            catch { }
        }
    }
}

/// <summary>
/// Read-only view of the official Huawei PC Manager pairing metadata. It lets
/// the user keep the same device name/continuity without cloning Huawei's
/// DPAPI-protected private key or claiming Huawei cloud credentials.
/// </summary>
public sealed record OfficialPairingInfo(
    string? PhoneName,
    string? PhoneDeviceId,
    string? PcBluetoothName,
    string? PhoneType,
    string? ReceivePath,
    bool HasOfficialKey,
    string? AccountName)
{
    public static OfficialPairingInfo? TryRead()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var hi = Registry.CurrentUser.OpenSubKey(@"Software\Huawei\PCManager\HiShare");
            if (hi == null) return null;
            using var pair = hi.OpenSubKey("PairPhone2");
            var phoneName = pair?.GetValue("SendToPhoneDevName") as string;
            var phoneId = pair?.GetValue("SendPhoneDeviceId") as string;
            var btName = hi.GetValue("BTName") as string;
            var phoneType = hi.GetValue("PhoneTypeName") as string;
            var receivePath = hi.GetValue("ReceivePath") as string;
            var hasKey = !string.IsNullOrEmpty(hi.GetValue("HwShareRSAPrivateKey") as string);

            string? account = null;
            using var pc = Registry.CurrentUser.OpenSubKey(@"Software\Huawei\PCManager");
            using var personal = pc?.OpenSubKey("PersonalCenter");
            account = personal?.GetValue("NickName") as string
                      ?? personal?.GetValue("nickName") as string;
            if (string.IsNullOrWhiteSpace(account))
            {
                using var hms = Registry.CurrentUser.OpenSubKey(@"Software\Huawei\HMS");
                account = hms?.GetValue("nickName") as string;
            }
            return new OfficialPairingInfo(phoneName, phoneId, btName, phoneType, receivePath, hasKey, account);
        }
        catch
        {
            return null;
        }
    }
}
