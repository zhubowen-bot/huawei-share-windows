using System.Text;
using System.Text.Json;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;
using LumiShare.Core;
using LumiShare.Core.Network;

namespace LumiShare.Platform;

public sealed record BlePeer(ulong Address, string Name, string Id, short Rssi, DateTimeOffset LastSeen);

/// <summary>
/// BLE side of the transport: advertises a Huawei-compatible 0xFE35 / Nearby
/// service plus the SoftBus 11C8B310 GATT service, and exposes a small JSON
/// handover characteristic so a nearby phone or another LumiShare instance can
/// obtain the current LAN/direct-link endpoint. It also scans Huawei
/// advertisements so the UI can show a device before UDP replies arrive.
/// </summary>
public sealed class BleShareService : IDisposable
{
    public static readonly Guid NearbyService = new("0000fe35-0000-1000-8000-00805f9b34fb");
    public static readonly Guid SoftBusService = new("11c8b310-80e4-4276-afc0-f81590b2177f");
    public static readonly Guid NearbyRead = new("00002a00-0000-1000-8000-00805f9b34fb");
    public static readonly Guid NearbyNotify = new("00002a01-0000-1000-8000-00805f9b34fb");
    public static readonly Guid SoftBusRead = new("00002b00-0000-1000-8000-00805f9b34fb");
    public static readonly Guid SoftBusNotify = new("00002b01-0000-1000-8000-00805f9b34fb");

    private readonly DeviceIdentity _identity;
    private readonly Action<string>? _log;
    private BluetoothLEAdvertisementPublisher? _publisher;
    private readonly List<BluetoothLEAdvertisementPublisher> _nearbyPublishers = new();
    private ulong _btAddress;
    private bool _btAddressKnown;
    private BluetoothLEAdvertisementWatcher? _watcher;
    private readonly List<GattServiceProvider> _providers = new();
    private readonly List<GattLocalCharacteristic> _notifyChars = new();
    private CancellationTokenSource? _cts;
    private string _displayName;
    private ushort _port;
    private string _localIp = "";
    private bool _stopping;
    private readonly object _gate = new();

    public event Action<BlePeer>? PhoneSeen;
    /// <summary>A parsed Nearby AdvA from a Huawei phone (discovery).</summary>
    public event Action<NearbyBle.AdvAInfo, ulong, short>? NearbyPhoneSeen;
    public bool Advertising { get; private set; }
    public bool Scanning { get; private set; }
    public string? LastError { get; private set; }
    public string AdvertisedSsid { get; set; } = "";
    public string AdvertisedPsk { get; set; } = "";
    public IReadOnlyList<BlePeer> RecentPeers
    {
        get
        {
            lock (_gate)
                return _peers.Values.OrderByDescending(p => p.LastSeen).Take(32).ToList();
        }
    }
    private readonly Dictionary<ulong, BlePeer> _peers = new();

    public BleShareService(DeviceIdentity identity, string displayName, ushort port, Action<string>? log = null)
    {
        _identity = identity;
        _displayName = displayName;
        _port = port;
        _log = log;
    }

    public async Task StartAsync()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        RefreshEndpoint();
        try
        {
            await InitBtAddressAsync().ConfigureAwait(false);
            await StartGattAsync().ConfigureAwait(false);
            StartAdvertisement();
            StartScanner();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _log?.Invoke($"[BLE] 启动失败：{ex.Message}");
        }
    }

    public void UpdateEndpoint(string displayName, ushort port)
    {
        _displayName = displayName;
        _port = port;
        RefreshEndpoint();
        if (Advertising)
        {
            StopNearbyPublishers();
            StartAdvertisement();
        }
    }

    private async Task InitBtAddressAsync()
    {
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask().ConfigureAwait(false);
            if (adapter != null && adapter.BluetoothAddress != 0)
            {
                _btAddress = adapter.BluetoothAddress;
                _btAddressKnown = true;
                _log?.Invoke($"[Nearby] 本机蓝牙地址 {_btAddress:X12} 摘要={NearbyBle.SummaryHex(NearbyBle.MacToDisplayBytes(_btAddress))}");
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[Nearby] 读取蓝牙地址失败：{ex.Message}");
        }
    }

    private BluetoothLEAdvertisementPublisher? _rotatePub;
    private CancellationTokenSource? _rotateCts;

    private void StartRotatingPublisher(byte[] advA, byte[] advB, byte[] advC)
    {
        var pub = new BluetoothLEAdvertisementPublisher();
        _rotatePub = pub;
        _nearbyPublishers.Add(pub);
        pub.StatusChanged += (sender, e) =>
        {
            if (e.Status == BluetoothLEAdvertisementPublisherStatus.Aborted && !_stopping)
            {
                _log?.Invoke($"[Nearby] 轮换广播状态 {e.Status} {e.Error}，2 秒后重启");
                _ = Task.Run(async () => { await Task.Delay(2000).ConfigureAwait(false); if (!_stopping) StartAdvertisement(); });
            }
        };
        _rotateCts = new CancellationTokenSource();
        var ct = _rotateCts.Token;
        var payloads = new (bool IsSvc, byte[] Data)[] { (false, advA), (true, advB), (true, advC) };
        _ = Task.Run(async () =>
        {
            int i = 0;
            while (!ct.IsCancellationRequested && !_stopping)
            {
                try
                {
                    var adv = pub.Advertisement;
                    try { pub.Stop(); } catch { }
                    adv.ManufacturerData.Clear();
                    adv.DataSections.Clear();
                    var (isSvc, data) = payloads[i % payloads.Length];
                    if (isSvc)
                    {
                        using var w = new DataWriter();
                        w.WriteBytes(new byte[] { 0x35, 0xFE });
                        w.WriteBytes(data);
                        adv.DataSections.Add(new BluetoothLEAdvertisementDataSection(0x16, w.DetachBuffer()));
                    }
                    else
                    {
                        using var w = new DataWriter();
                        w.WriteBytes(data);
                        adv.ManufacturerData.Add(new BluetoothLEManufacturerData(NearbyBle.CompanyId, w.DetachBuffer()));
                    }
                    pub.Start();
                    i++;
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[Nearby] 轮换广播失败：{ex.Message}");
                }
                try { await Task.Delay(300, ct).ConfigureAwait(false); } catch { break; }
            }
        }, ct);
        _log?.Invoke("[Nearby] 轮换广播已启动（AdvA/AdvB/AdvC 单发布器轮换）");
    }

    private void StopNearbyPublishers()
    {
        try { _rotateCts?.Cancel(); } catch { }
        try { _rotateCts?.Dispose(); } catch { }
        _rotateCts = null;
        try { _rotatePub?.Stop(); } catch { }
        _rotatePub = null;
        foreach (var p in _nearbyPublishers) { try { p.Stop(); } catch { } }
        _nearbyPublishers.Clear();
        Advertising = false;
    }

    private void RefreshEndpoint()
    {
        var nic = NetworkInterfaces.Snapshot().FirstOrDefault(n => !n.IsVirtual);
        _localIp = nic?.Address.ToString() ?? "";
    }

    private byte[] BuildDevicePayload()
    {
        var json = JsonSerializer.Serialize(new
        {
            v = 1,
            name = _displayName,
            id = _identity.Identity,
            ip = _localIp,
            port = _port,
            type = 12,
            ssid = AdvertisedSsid,
            psk = AdvertisedPsk,
            fp = _identity.PublicFingerprint[..16],
        });
        return Encoding.UTF8.GetBytes(json);
    }

    private async Task StartGattAsync()
    {
        // FE35 is the Nearby service a Huawei phone expects from a share target.
        // The SoftBus 11C8B310 service is also published: the Windows GATT
        // stack advertises its service UUIDs (UUID-list sections that the
        // publisher API blocks for unpackaged apps), matching the official
        // PC's always-on SoftBus advertisement shape. Publishing alone does
        // not trigger HiChain; that only happens if the phone connects and
        // starts SoftBus auth, which the iShare route does not do.
        await AddGattServiceAsync(NearbyService, NearbyRead, NearbyNotify, false, startAdvertising: false).ConfigureAwait(false);
        await AddGattServiceAsync(SoftBusService, SoftBusRead, SoftBusNotify, true).ConfigureAwait(false);
        _log?.Invoke("[BLE] GATT 服务已发布（FE35 + 11C8B310）");
    }

    private async Task AddGattServiceAsync(Guid serviceUuid, Guid readUuid, Guid notifyUuid, bool softBus, bool startAdvertising = true)
    {
        var provider = await GattServiceProvider.CreateAsync(serviceUuid).AsTask().ConfigureAwait(false);
        if (provider.Error != BluetoothError.Success)
        {
            _log?.Invoke($"[BLE] 创建服务 {serviceUuid} 失败：{provider.Error}");
            return;
        }
        var service = provider.ServiceProvider.Service;

        var readParams = new GattLocalCharacteristicParameters
        {
            CharacteristicProperties = GattCharacteristicProperties.Read |
                                       GattCharacteristicProperties.Write |
                                       GattCharacteristicProperties.WriteWithoutResponse,
            UserDescription = softBus ? "SoftBus" : "Nearby",
            ReadProtectionLevel = GattProtectionLevel.Plain,
            WriteProtectionLevel = GattProtectionLevel.Plain,
        };
        var readResult = await service.CreateCharacteristicAsync(readUuid, readParams).AsTask().ConfigureAwait(false);
        if (readResult.Error == BluetoothError.Success)
        {
            var ch = readResult.Characteristic;
            ch.SubscribedClientsChanged += (_, _) => _log?.Invoke($"[BLE] 客户端订阅：{ch.SubscribedClients.Count}");
            ch.ReadRequested += async (_, args) =>
            {
                var deferral = args.GetDeferral();
                try
                {
                    _log?.Invoke("[BLE] GATT 读取");
                    var payload = BuildDevicePayload();
                    var request = await args.GetRequestAsync();
                    using var writer = new DataWriter();
                    writer.WriteBytes(payload);
                    request.RespondWithValue(writer.DetachBuffer());
                }
                catch { try { var r = await args.GetRequestAsync(); r.RespondWithProtocolError(0x80); } catch { } }
                finally { deferral.Complete(); }
            };
            ch.WriteRequested += async (_, args) =>
            {
                var deferral = args.GetDeferral();
                GattWriteRequest? request = null;
                try
                {
                    request = await args.GetRequestAsync();
                    var buffer = request.Value;
                    var bytes = new byte[buffer.Length];
                    using var reader = DataReader.FromBuffer(buffer);
                    reader.ReadBytes(bytes);
                    var text = Encoding.UTF8.GetString(bytes).TrimEnd('\0');
                    _log?.Invoke($"[BLE] 写入 {(softBus ? "SoftBus" : "Nearby")}：{text[..Math.Min(120, text.Length)]}");
                    request.Respond();
                    if (text.Contains("handover", StringComparison.OrdinalIgnoreCase) ||
                        text.Contains("connect", StringComparison.OrdinalIgnoreCase) ||
                        text.Contains("ssid", StringComparison.OrdinalIgnoreCase))
                    {
                        await NotifyAllAsync(BuildDevicePayload()).ConfigureAwait(false);
                    }
                }
                catch { try { request?.RespondWithProtocolError(0x80); } catch { } }
                finally { deferral.Complete(); }
            };
        }

        var notifyParams = new GattLocalCharacteristicParameters
        {
            CharacteristicProperties = GattCharacteristicProperties.Read | GattCharacteristicProperties.Notify,
            UserDescription = softBus ? "SoftBus Notify" : "Nearby Notify",
            ReadProtectionLevel = GattProtectionLevel.Plain,
        };
        var notifyResult = await service.CreateCharacteristicAsync(notifyUuid, notifyParams).AsTask().ConfigureAwait(false);
        if (notifyResult.Error == BluetoothError.Success)
        {
            var nch = notifyResult.Characteristic;
            nch.SubscribedClientsChanged += (_, _) => _log?.Invoke($"[BLE] 通知订阅：{nch.SubscribedClients.Count}");
            nch.ReadRequested += async (_, args) =>
            {
                var deferral = args.GetDeferral();
                try
                {
                    _log?.Invoke("[BLE] GATT 读取通知特征");
                    var payload = BuildDevicePayload();
                    var request = await args.GetRequestAsync();
                    using var writer = new DataWriter();
                    writer.WriteBytes(payload);
                    request.RespondWithValue(writer.DetachBuffer());
                }
                catch { }
                finally { deferral.Complete(); }
            };
            _notifyChars.Add(nch);
        }

        if (startAdvertising)
        {
            var advParams = new GattServiceProviderAdvertisingParameters
            {
                IsDiscoverable = true,
                IsConnectable = true,
            };
            provider.ServiceProvider.StartAdvertising(advParams);
        }
        _providers.Add(provider.ServiceProvider);
    }

    private async Task NotifyAllAsync(byte[] payload)
    {
        foreach (var ch in _notifyChars.ToList())
        {
            try
            {
                using var writer = new DataWriter();
                writer.WriteBytes(payload);
                await ch.NotifyValueAsync(writer.DetachBuffer()).AsTask().ConfigureAwait(false);
            }
            catch { }
        }
    }

    private void StartAdvertisement()
    {
        // Huawei Nearby discovery: three manufacturer-data (0x027D) payloads
        // published simultaneously, exactly like the official stack and like
        // Huawei phones do (AdvA / AdvB / AdvC). See NearbyBle.cs.
        try
        {
            StopNearbyPublishers();
            _extAborted = false;
            if (!_btAddressKnown)
            {
                _log?.Invoke("[Nearby] 蓝牙地址未知，跳过 Nearby 广播");
                return;
            }
            var mac = NearbyBle.MacToDisplayBytes(_btAddress);
            var deviceIdEnc = NearbyBle.EncryptDeviceId(mac);
            var advA = NearbyBle.BuildAdvA(0, 0, 1, 1, deviceIdEnc);
            var advB = NearbyBle.BuildAdvB(_displayName, Environment.MachineName);
            var advC = NearbyBle.BuildAdvC(_identity.PublicDer);
            _log?.Invoke($"[Nearby] AdvA={Convert.ToHexString(advA)}");
            _log?.Invoke($"[Nearby] AdvB={Convert.ToHexString(advB)} AdvC={Convert.ToHexString(advC)}");
            // Official Nearby discovery framing (captured over the air):
            // AdvA in manufacturer data 0x027D, AdvB/AdvC in FE35 service
            // data. Windows assigns a different RPA per publisher (and per
            // content change), so separate legacy PDUs never merge on the
            // phone. One extended-advertising PDU from a single publisher
            // carries all three sections under one address; fall back to
            // rotating legacy publishers when extended advertising is
            // unavailable.
            if (!TryPublishExtended(advA, advB, advC))
                StartRotatingPublisher(advA, advB, advC);
            PublishSoftBusAdvertisement();
            Advertising = true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Advertising = false;
            _log?.Invoke($"[Nearby] 广播失败：{ex.Message}");
        }
    }

    private void PublishSoftBusAdvertisement()
    {
        // Official SoftBus advertisement shape (captured over the air):
        // legacy connectable PDU with UUID16 list [180A, FE35], UUID128
        // list [11C8B310...], and the local name in the scan response.
        // ServiceUuids/LocalName require the bluetooth capability, which
        // unpackaged apps do not get (add throws); the MSIX build declares
        // it. Fall back to service-data sections when unavailable.
        var pub = new BluetoothLEAdvertisementPublisher();
        var adv = pub.Advertisement;
        bool fullForm = false;
        try
        {
            adv.ServiceUuids.Add(new Guid("0000180a-0000-1000-8000-00805f9b34fb"));
            adv.ServiceUuids.Add(NearbyService);
            adv.ServiceUuids.Add(SoftBusService);
            // No LocalName here: legacy ADV budget (flags+UUID lists = 27B)
            // leaves no room, and the publisher API validates the total
            // instead of spilling the name to the scan response. The name
            // reaches the phone via Nearby AdvB instead.
            pub.Start();
            fullForm = true;
            _log?.Invoke("[Nearby] 使用完整 SoftBus 广播（UUID列表）");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[Nearby] UUID列表广播不可用（{ex.Message}），回退服务数据段");
            try { pub.Stop(); } catch { }
            pub = new BluetoothLEAdvertisementPublisher();
            adv = pub.Advertisement;
            var uuid128Le = new byte[] { 0x7F, 0x17, 0xB2, 0x90, 0x15, 0xF8, 0xC0, 0xAF, 0x76, 0x42, 0xE4, 0x80, 0x10, 0xB3, 0xC8, 0x11 };
            using (var w = new DataWriter())
            {
                w.WriteBytes(uuid128Le);
                adv.DataSections.Add(new BluetoothLEAdvertisementDataSection(0x21, w.DetachBuffer()));
            }
            using (var w = new DataWriter())
            {
                w.WriteBytes(new byte[] { 0x35, 0xFE, 0x0F, 0x40 });
                adv.DataSections.Add(new BluetoothLEAdvertisementDataSection(0x16, w.DetachBuffer()));
            }
            pub.Start();
        }
        pub.StatusChanged += (sender, e) =>
        {
            _log?.Invoke($"[Nearby] SoftBus 广播状态 {e.Status} {e.Error}");
            if (e.Status == BluetoothLEAdvertisementPublisherStatus.Aborted && !_stopping)
                _ = Task.Run(async () => { await Task.Delay(2000).ConfigureAwait(false); if (!_stopping) StartAdvertisement(); });
        };
        _nearbyPublishers.Add(pub);
        _log?.Invoke(fullForm ? "[Nearby] SoftBus 广播已启动" : "[Nearby] SoftBus 兼容广播已启动");
    }

    private bool _extAborted;

    private bool TryPublishExtended(byte[] advA, byte[] advB, byte[] advC)
    {
        try
        {
            if (!Windows.Foundation.Metadata.ApiInformation.IsPropertyPresent(
                    "Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementPublisher",
                    "UseExtendedAdvertisement"))
                return false;
            var pub = new BluetoothLEAdvertisementPublisher();
            pub.UseExtendedAdvertisement = true;
            var adv = pub.Advertisement;
            using (var w = new DataWriter())
            {
                w.WriteBytes(advA);
                adv.ManufacturerData.Add(new BluetoothLEManufacturerData(NearbyBle.CompanyId, w.DetachBuffer()));
            }
            foreach (var payload in new[] { advB, advC })
            {
                using var w = new DataWriter();
                w.WriteBytes(new byte[] { 0x35, 0xFE });
                w.WriteBytes(payload);
                adv.DataSections.Add(new BluetoothLEAdvertisementDataSection(0x16, w.DetachBuffer()));
            }
            pub.StatusChanged += (sender, e) =>
            {
                _log?.Invoke($"[Nearby] 扩展广播状态 {e.Status} {e.Error}");
                if (e.Status == BluetoothLEAdvertisementPublisherStatus.Aborted && !_stopping && !_extAborted)
                {
                    _extAborted = true;
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(1000).ConfigureAwait(false);
                        if (!_stopping) StartAdvertisement();
                    });
                }
            };
            pub.Start();
            _nearbyPublishers.Add(pub);
            _log?.Invoke("[Nearby] 扩展广播已启动（AdvA+AdvB+AdvC 单包）");
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[Nearby] 扩展广播不可用，回退传统广播：{ex.Message}");
            return false;
        }
    }

    private void PublishServiceData(byte[] payload, string label)
    {
        var pub = new BluetoothLEAdvertisementPublisher();
        var adv = pub.Advertisement;
        using (var writer = new DataWriter())
        {
            writer.WriteBytes(new byte[] { 0x35, 0xFE }); // FE35, little-endian
            writer.WriteBytes(payload);
            adv.DataSections.Add(new BluetoothLEAdvertisementDataSection(0x16, writer.DetachBuffer()));
        }
        pub.StatusChanged += (sender, e) =>
        {
            _log?.Invoke($"[Nearby] {label} 广播状态 {e.Status} {e.Error}");
            if (e.Status == BluetoothLEAdvertisementPublisherStatus.Aborted && !_stopping)
                _ = Task.Run(async () => { await Task.Delay(2000).ConfigureAwait(false); if (!_stopping) StartAdvertisement(); });
        };
        pub.Start();
        _nearbyPublishers.Add(pub);
    }

    private void PublishMfg(byte[] payload, string label)
    {
        var pub = new BluetoothLEAdvertisementPublisher();
        var adv = pub.Advertisement;
        using (var writer = new DataWriter())
        {
            writer.WriteBytes(payload);
            adv.ManufacturerData.Add(new BluetoothLEManufacturerData(NearbyBle.CompanyId, writer.DetachBuffer()));
        }
        pub.StatusChanged += (sender, e) =>
        {
            _log?.Invoke($"[Nearby] {label} 广播状态 {e.Status} {e.Error}");
            if (e.Status == BluetoothLEAdvertisementPublisherStatus.Aborted && !_stopping)
                _ = Task.Run(async () => { await Task.Delay(2000).ConfigureAwait(false); if (!_stopping) StartAdvertisement(); });
        };
        pub.Start();
        _nearbyPublishers.Add(pub);
    }

    private void StartScanner()
    {
        try
        {
            _watcher = new BluetoothLEAdvertisementWatcher
            {
                ScanningMode = BluetoothLEScanningMode.Active,
            };
            _watcher.Received += (sender, e) =>
            {
                try
                {
                    var isHuawei = e.Advertisement.ServiceUuids.Any(u => u == NearbyService || u == SoftBusService);
                    var hasCompany = e.Advertisement.ManufacturerData.Any(m => m.CompanyId == 0x027D);
                    if (!isHuawei && !hasCompany) return;
                    var name = e.Advertisement.LocalName;
                    if (string.IsNullOrWhiteSpace(name)) name = "Huawei 设备";
                    var id = e.BluetoothAddress.ToString("X12");
                    foreach (var m in e.Advertisement.ManufacturerData)
                    {
                        if (m.CompanyId != 0x027D || m.Data == null) continue;
                        var bytes = new byte[m.Data.Length];
                        using var reader = DataReader.FromBuffer(m.Data);
                        reader.ReadBytes(bytes);
                        if (bytes.Length >= 8)
                            id = Convert.ToHexString(bytes.AsSpan(4, 4));
                        try
                        {
                            var advA = NearbyBle.TryParseAdvA(bytes, e.BluetoothAddress);
                            if (advA != null)
                            {
                                _log?.Invoke($"[Nearby] AdvA <- {e.BluetoothAddress:X12} rssi={e.RawSignalStrengthInDBm} macMatch={advA.MacMatchesAddress} senderType={advA.SenderType} senderBID={advA.SenderBid} hwId={(advA.HwIdHash == null ? "-" : Convert.ToHexString(advA.HwIdHash))}");
                                NearbyPhoneSeen?.Invoke(advA, e.BluetoothAddress, e.RawSignalStrengthInDBm);
                            }
                        }
                        catch { }
                    }
                    var peer = new BlePeer(e.BluetoothAddress, name, id, e.RawSignalStrengthInDBm, DateTimeOffset.UtcNow);
                    lock (_gate) _peers[e.BluetoothAddress] = peer;
                    try
                    {
                        foreach (var d in e.Advertisement.DataSections)
                        {
                            if (d.Data == null) continue;
                            var raw = new byte[d.Data.Length];
                            using var dr = DataReader.FromBuffer(d.Data);
                            dr.ReadBytes(raw);
                            _log?.Invoke($"[BLE] RX adv type=0x{d.DataType:X2} {Convert.ToHexString(raw)}");
                        }
                        foreach (var m in e.Advertisement.ManufacturerData)
                        {
                            if (m.Data == null) continue;
                            var raw = new byte[m.Data.Length];
                            using var dr = DataReader.FromBuffer(m.Data);
                            dr.ReadBytes(raw);
                            _log?.Invoke($"[BLE] RX mfg 0x{m.CompanyId:X4} {Convert.ToHexString(raw)}");
                        }
                    }
                    catch { }
                    PhoneSeen?.Invoke(peer);
                }
                catch { }
            };
            _watcher.Stopped += (sender, e) =>
            {
                Scanning = false;
                if (e.Error == BluetoothError.Success || _stopping) return;
                _log?.Invoke($"[BLE] 扫描停止：{e.Error}");
                _ = Task.Run(async () => { await Task.Delay(2000).ConfigureAwait(false); if (!_stopping) StartScanner(); });
            };
            _watcher.Start();
            Scanning = true;
            _log?.Invoke("[BLE] 扫描已启动");
        }
        catch (Exception ex)
        {
            Scanning = false;
            _log?.Invoke($"[BLE] 扫描失败：{ex.Message}");
        }
    }

    public void Stop()
    {
        _stopping = true;
        try { _cts?.Cancel(); } catch { }
        try { _publisher?.Stop(); } catch { }
        StopNearbyPublishers();
        try { _watcher?.Stop(); } catch { }
        foreach (var p in _providers) { try { p.StopAdvertising(); } catch { } }
        Advertising = false;
        Scanning = false;
    }

    public void Dispose()
    {
        Stop();
        _publisher = null;
        _watcher = null;
        _providers.Clear();
        _notifyChars.Clear();
        _cts?.Dispose();
        _cts = null;
        _stopping = false;
    }
}

