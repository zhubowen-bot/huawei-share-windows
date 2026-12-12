using Windows.Devices.WiFiDirect;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace LumiShare.Platform;

public enum DirectLinkMode
{
    Off,
    WiFiDirect,
    SoftAp,
    Failed,
}

public sealed record DirectLinkState(DirectLinkMode Mode, string? Ssid, string? Passphrase, string? Error)
{
    public bool IsActive => Mode is DirectLinkMode.WiFiDirect or DirectLinkMode.SoftAp;
    public string QrPayload => Ssid == null
        ? ""
        : $"WIFI:T:WPA;S:{Escape(Ssid)};P:{Escape(Passphrase ?? "")};;";

    private static string Escape(string s) => s
        .Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,")
        .Replace(":", "\\:").Replace("\"", "\\\"");
}

/// <summary>
/// Router-free transport. Tries an autonomous Wi-Fi Direct group first (works
/// without internet and with AP isolation), then Windows Mobile Hotspot. The
/// same UDP discovery + iShare/DFile protocol runs over the resulting NIC.
/// </summary>
public sealed class DirectLinkManager : IDisposable
{
    private readonly Action<string>? _log;
    private WiFiDirectAdvertisementPublisher? _publisher;
    private WiFiDirectConnectionListener? _listener;
    private NetworkOperatorTetheringManager? _tethering;
    private DirectLinkState _state = new(DirectLinkMode.Off, null, null, null);

    public event Action<DirectLinkState>? StateChanged;
    public DirectLinkState State => _state;

    public DirectLinkManager(Action<string>? log = null) => _log = log;

    public async Task<DirectLinkState> StartAsync()
    {
        if (_state.IsActive) return _state;
        var suffix = Random.Shared.Next(0x1000, 0xFFFF).ToString("X4");
        var ssid = $"HUAWEI-Share-{suffix}";
        var psk = RandomPassword(12);

        try
        {
            _publisher = new WiFiDirectAdvertisementPublisher();
            var adv = _publisher.Advertisement;
            adv.IsAutonomousGroupOwnerEnabled = true;
            adv.ListenStateDiscoverability = WiFiDirectAdvertisementListenStateDiscoverability.Normal;
            adv.LegacySettings.IsEnabled = true;
            adv.LegacySettings.Ssid = ssid;
            adv.LegacySettings.Passphrase = new Windows.Security.Credentials.PasswordCredential { Password = psk };
            _listener = new WiFiDirectConnectionListener();
            _listener.ConnectionRequested += (_, args) =>
            {
                _log?.Invoke("[直连] 收到 Wi-Fi Direct 接入请求");
            };
            _publisher.StatusChanged += (_, e) =>
            {
                _log?.Invoke($"[直连] Wi-Fi Direct 状态 {e.Status} {e.Error}");
                if (e.Status == WiFiDirectAdvertisementPublisherStatus.Started)
                    Set(new DirectLinkState(DirectLinkMode.WiFiDirect, ssid, psk, null));
                else if (e.Status == WiFiDirectAdvertisementPublisherStatus.Aborted)
                    Set(new DirectLinkState(DirectLinkMode.Failed, null, null, e.Error.ToString()));
            };
            _publisher.Start();
            // Give the radio a moment to create the P2P interface.
            await Task.Delay(1200).ConfigureAwait(false);
            Set(new DirectLinkState(DirectLinkMode.WiFiDirect, ssid, psk, null));
            _log?.Invoke($"[直连] Wi-Fi Direct 已开启 SSID={ssid}");
            return _state;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[直连] Wi-Fi Direct 不可用：{ex.Message}");
            try { _publisher?.Stop(); } catch { }
            _publisher = null;
        }

        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile()
                          ?? NetworkInformation.GetConnectionProfiles()
                              .FirstOrDefault(p => p.IsWlanConnectionProfile);
            if (profile == null)
                throw new InvalidOperationException("没有可用的网络配置");
            _tethering = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
            var config = _tethering.GetCurrentAccessPointConfiguration();
            config.Ssid = ssid;
            config.Passphrase = psk;
            await _tethering.ConfigureAccessPointAsync(config).AsTask().ConfigureAwait(false);
            var result = await _tethering.StartTetheringAsync().AsTask().ConfigureAwait(false);
            if (result.Status.ToString() != "Success")
                throw new InvalidOperationException($"移动热点启动失败：{result.Status}");
            Set(new DirectLinkState(DirectLinkMode.SoftAp, ssid, psk, null));
            _log?.Invoke($"[直连] 移动热点已开启 SSID={ssid}");
            return _state;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[直连] 移动热点不可用：{ex.Message}");
            Set(new DirectLinkState(DirectLinkMode.Failed, null, null, ex.Message));
            return _state;
        }
    }

    private void Set(DirectLinkState state)
    {
        _state = state;
        StateChanged?.Invoke(state);
    }

    public async Task StopAsync()
    {
        try { _publisher?.Stop(); } catch { }
        _publisher = null;
        _listener = null;
        if (_tethering != null)
        {
            try { await _tethering.StopTetheringAsync().AsTask().ConfigureAwait(false); } catch { }
            _tethering = null;
        }
        Set(new DirectLinkState(DirectLinkMode.Off, null, null, null));
    }

    public void Dispose()
    {
        try { _publisher?.Stop(); } catch { }
        try { _tethering?.StopTetheringAsync().AsTask().Wait(1500); } catch { }
    }

    private static string RandomPassword(int length)
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        return new string(Enumerable.Range(0, length)
            .Select(_ => alphabet[Random.Shared.Next(alphabet.Length)]).ToArray());
    }
}
