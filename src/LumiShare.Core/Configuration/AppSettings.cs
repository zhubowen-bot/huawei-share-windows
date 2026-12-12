using System.Text.Json;
using System.Text.Json.Serialization;

namespace LumiShare.Core.Configuration;

public sealed class TrustedDevice
{
    public required string Fingerprint { get; set; }
    public string Name { get; set; } = "Huawei 设备";
    public string? LastIp { get; set; }
    public DateTimeOffset FirstSeen { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeen { get; set; } = DateTimeOffset.UtcNow;
    public bool AutoAccept { get; set; } = true;
}

/// <summary>Persistent local trust. Trust is keyed by the peer RSA public key
/// fingerprint proven during the GCM handshake, not by a spoofable name/IP.</summary>
public sealed class TrustedDeviceStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private List<TrustedDevice> _devices = new();

    public TrustedDeviceStore(string? path = null)
    {
        _path = path ?? System.IO.Path.Combine(AppPaths.DataDirectory, "trusted.json");
        Load();
    }

    public IReadOnlyList<TrustedDevice> Devices
    {
        get { lock (_gate) return _devices.ToList(); }
    }

    public TrustedDevice? Get(string fingerprint)
    {
        lock (_gate)
            return _devices.FirstOrDefault(d =>
                d.Fingerprint.Equals(fingerprint, StringComparison.OrdinalIgnoreCase));
    }

    public string? NameFor(string fingerprint) => Get(fingerprint)?.Name;

    public void AddOrUpdate(string fingerprint, string name, string ip, bool autoAccept = true)
    {
        lock (_gate)
        {
            var item = _devices.FirstOrDefault(d =>
                d.Fingerprint.Equals(fingerprint, StringComparison.OrdinalIgnoreCase));
            if (item == null)
            {
                item = new TrustedDevice { Fingerprint = fingerprint, Name = name };
                _devices.Add(item);
            }
            if (!string.IsNullOrWhiteSpace(name) && !name.StartsWith("Huawei", StringComparison.Ordinal))
                item.Name = name;
            item.LastIp = ip;
            item.LastSeen = DateTimeOffset.UtcNow;
            item.AutoAccept = autoAccept;
            SaveLocked();
        }
    }

    public void Remove(string fingerprint)
    {
        lock (_gate)
        {
            _devices.RemoveAll(d => d.Fingerprint.Equals(fingerprint, StringComparison.OrdinalIgnoreCase));
            SaveLocked();
        }
    }

    public void SetAutoAccept(string fingerprint, bool value)
    {
        lock (_gate)
        {
            var item = _devices.FirstOrDefault(d =>
                d.Fingerprint.Equals(fingerprint, StringComparison.OrdinalIgnoreCase));
            if (item == null) return;
            item.AutoAccept = value;
            SaveLocked();
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var json = File.ReadAllText(_path);
            _devices = JsonSerializer.Deserialize<List<TrustedDevice>>(json) ?? new();
        }
        catch { _devices = new(); }
    }

    private void SaveLocked()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_devices,
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, _path, true);
        }
        catch { }
    }
}

public sealed class AppSettings
{
    public string DisplayName { get; set; } = Environment.MachineName + " · 华为分享";
    public string ReceiveDirectory { get; set; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "华为分享");
    public bool AutoAcceptTrusted { get; set; }
    public bool AllowAll { get; set; }
    public bool StartWithWindows { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool ShowNotifications { get; set; } = true;
    public bool AlwaysDiscoverable { get; set; } = true;
    public bool EnableBle { get; set; } = true;
    public bool EnableDirectLink { get; set; } = true;
    public bool PreferDirectLink { get; set; }
    public int FileChannels { get; set; } = 1;
    public int ChunkSize { get; set; } = 65485;
    public int ReceivePort { get; set; } = 5684;
    public string Language { get; set; } = "zh-CN";
    public string Theme { get; set; } = "glass";
    [JsonIgnore] public string FilePath { get; set; } = "";

    public static AppSettings Load(string? path = null)
    {
        path ??= System.IO.Path.Combine(AppPaths.DataDirectory, "settings.json");
        try
        {
            if (File.Exists(path))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new();
                s.FilePath = path;
                var changed = false;
                if (s.AutoAcceptTrusted)
                {
                    s.AutoAcceptTrusted = false;
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(s.DisplayName) && s.DisplayName.Contains("LumiShare", StringComparison.OrdinalIgnoreCase))
                {
                    s.DisplayName = s.DisplayName.Replace("LumiShare", "华为分享", StringComparison.OrdinalIgnoreCase);
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(s.ReceiveDirectory) &&
                    s.ReceiveDirectory.TrimEnd('\\', '/').EndsWith("LumiShare", StringComparison.OrdinalIgnoreCase))
                {
                    var parent = System.IO.Path.GetDirectoryName(s.ReceiveDirectory.TrimEnd('\\', '/'));
                    if (!string.IsNullOrEmpty(parent))
                        s.ReceiveDirectory = System.IO.Path.Combine(parent, "华为分享");
                    changed = true;
                }
                if (changed) s.Save();
                return s;
            }
        }
        catch { }
        var created = new AppSettings { FilePath = path };
        created.Save();
        return created;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this,
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, true);
        }
        catch { }
    }
}

public static class AppPaths
{
    public static string DataDirectory
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var dir = System.IO.Path.Combine(local, "HuaweiShare");
            var old = System.IO.Path.Combine(local, "LumiShare");
            try
            {
                if (!Directory.Exists(dir) && Directory.Exists(old))
                {
                    Directory.CreateDirectory(dir);
                    foreach (var name in new[] { "identity.pem", "settings.json", "trusted.json", "history.json" })
                    {
                        var src = System.IO.Path.Combine(old, name);
                        if (File.Exists(src)) File.Copy(src, System.IO.Path.Combine(dir, name), true);
                    }
                }
            }
            catch { }
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string LogDirectory => System.IO.Path.Combine(DataDirectory, "logs");
    public static string IdentityPath => System.IO.Path.Combine(DataDirectory, "identity.pem");
    public static string TrustPath => System.IO.Path.Combine(DataDirectory, "trusted.json");
    public static string SettingsPath => System.IO.Path.Combine(DataDirectory, "settings.json");
    public static string HistoryPath => System.IO.Path.Combine(DataDirectory, "history.json");
}
