using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using LumiShare.Core;
using LumiShare.Core.Configuration;
using LumiShare.Core.Network;
using LumiShare.Core.Transfer;
using LumiShare.Platform;
using LumiShare.Core.Protocol;
using Microsoft.Win32;

namespace LumiShare.App;

public sealed class TransferItem : INotifyPropertyChanged
{
    private double _progress;
    private string _phase = "准备中";
    private string _detail = "";
    private double _speed;
    private string _title = "";
    private long _bytes;
    private long _total;
    private bool _isSending;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Title { get => _title; set { _title = value; OnPropertyChanged(); } }
    public string Phase { get => _phase; set { _phase = value; OnPropertyChanged(); } }
    public string Detail { get => _detail; set { _detail = value; OnPropertyChanged(); } }
    public double Progress { get => _progress; set { _progress = value; OnPropertyChanged(); } }
    public double Speed { get => _speed; set { _speed = value; OnPropertyChanged(); } }
    public long Bytes { get => _bytes; set { _bytes = value; OnPropertyChanged(); } }
    public long Total { get => _total; set { _total = value; OnPropertyChanged(); } }
    public bool IsSending { get => _isSending; set { _isSending = value; OnPropertyChanged(); } }
    public string SpeedText => Speed > 0 ? $"{Speed:F1} MB/s" : "";
    public string SizeText => Total > 0 ? $"{Bytes / 1048576.0:F1} / {Total / 1048576.0:F1} MB" : $"{Bytes / 1048576.0:F1} MB";
    public CancellationTokenSource? Cancellation { get; set; }
    public Peer? Peer { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class AppServices : INotifyPropertyChanged
{
    public static AppServices Current { get; } = new();

    public DeviceIdentity Identity { get; private set; } = null!;
    public AppSettings Settings { get; private set; } = null!;
    public TrustedDeviceStore Trust { get; private set; } = null!;
    public HistoryStore History { get; private set; } = null!;
    public DiscoveryService? Discovery { get; private set; }
    public ShareReceiver? Receiver { get; private set; }
    public BleShareService? Ble { get; private set; }
    public DirectLinkManager? Direct { get; private set; }

    public ObservableCollection<Peer> Peers { get; } = new();
    public ObservableCollection<TransferItem> ActiveTransfers { get; } = new();
    public ObservableCollection<TransferRecord> HistoryItems { get; } = new();
    public ObservableCollection<TrustedDevice> TrustedDevices { get; } = new();
    public ObservableCollection<BlePeer> BlePeers { get; } = new();
    public ObservableCollection<string> LogLines { get; } = new();

    private string _status = "正在启动…";
    private bool _isPaused;
    private bool _isDiscovering = true;
    private string? _directSsid;
    private string? _directPsk;
    private string _directMode = "未开启";
    private string? _lastError;
    private bool _firewallOk;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string, string>? ToastRequested;

    public string Status { get => _status; set { _status = value; OnPropertyChanged(); } }
    public bool IsPaused { get => _isPaused; set { _isPaused = value; OnPropertyChanged(); } }
    public bool IsDiscovering { get => _isDiscovering; set { _isDiscovering = value; OnPropertyChanged(); } }
    public string? DirectSsid { get => _directSsid; set { _directSsid = value; OnPropertyChanged(); } }
    public string? DirectPsk { get => _directPsk; set { _directPsk = value; OnPropertyChanged(); } }
    public string DirectMode { get => _directMode; set { _directMode = value; OnPropertyChanged(); } }
    public string? LastError { get => _lastError; set { _lastError = value; OnPropertyChanged(); } }
    public bool FirewallOk { get => _firewallOk; set { _firewallOk = value; OnPropertyChanged(); } }
    public string ReceiveDirectory => Settings.ReceiveDirectory;
    public string LocalName => Settings.DisplayName;
    public string LocalFingerprint => Identity?.PublicFingerprint ?? "";
    public string LocalIdentity => Identity?.Identity ?? "";
    public string Version => "1.0.0";

    private readonly object _logGate = new();
    private string? _logPath;
    private DispatcherTimer? _peerTimer;
    private static Dispatcher Dispatcher =>
        System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

    public async Task InitializeAsync()
    {
        Settings = AppSettings.Load();
        Trust = new TrustedDeviceStore();
        History = new HistoryStore();
        Identity = DeviceIdentity.LoadOrCreate(AppPaths.IdentityPath);
        ReloadTrusted();
        ReloadHistory();

        Receiver = new ShareReceiver(Identity, Settings.DisplayName, new ShareReceiverOptions
        {
            ReceiveDirectory = Settings.ReceiveDirectory,
            AllowAll = Settings.AllowAll,
            AutoAcceptTrusted = false,
            IdleTimeout = TimeSpan.FromSeconds(25),
            RejectAccountAuth = false,
        }, PromptConsentAsync, fp => Trust.NameFor(fp), Log, OnReceiveProgress);
        Receiver.Completed += OnReceiveCompleted;
        Receiver.Start((ushort)Math.Clamp(Settings.ReceivePort, 1024, 65000));

        Discovery = new DiscoveryService(Identity, Receiver.Port, Settings.DisplayName, null, Log);
        Discovery.PeerUpserted += p => Dispatcher.BeginInvoke(() => UpsertPeer(p));
        Discovery.PeerUpdated += p => Dispatcher.BeginInvoke(() => UpsertPeer(p));
        Discovery.PeerRemoved += id => Dispatcher.BeginInvoke(() =>
        {
            var p = Peers.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (p != null) Peers.Remove(p);
        });
        Discovery.Start();

        if (Settings.EnableBle)
        {
            try
            {
                Ble = new BleShareService(Identity, Settings.DisplayName, Receiver.Port, Log);
                Ble.PhoneSeen += p => Dispatcher.BeginInvoke(() =>
                {
                    var existing = BlePeers.FirstOrDefault(x => x.Address == p.Address);
                    if (existing != null) BlePeers.Remove(existing);
                    BlePeers.Insert(0, p);
                    while (BlePeers.Count > 24) BlePeers.RemoveAt(BlePeers.Count - 1);
                });
                await Ble.StartAsync();
            }
            catch (Exception ex) { Log($"[BLE] {ex.Message}"); }
        }

        Direct = new DirectLinkManager(Log);
        Direct.StateChanged += s => Dispatcher.BeginInvoke(() =>
        {
            DirectMode = s.Mode switch
            {
                DirectLinkMode.WiFiDirect => "Wi-Fi Direct",
                DirectLinkMode.SoftAp => "移动热点",
                DirectLinkMode.Failed => "不可用",
                _ => "未开启",
            };
            DirectSsid = s.Ssid;
            DirectPsk = s.Passphrase;
        });

        FirewallOk = FirewallHelper.RulesPresent();
        Status = "正在发现 · 常驻";
        IsDiscovering = true;
        _peerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _peerTimer.Tick += (_, _) => RefreshPeers();
        _peerTimer.Start();
        Log($"启动完成：{Settings.DisplayName} / {Identity.Identity} / TCP {Receiver.Port}");
    }

    public void RefreshPeers()
    {
        if (Discovery == null) return;
        var list = Discovery.Peers;
        // remove disappeared
        foreach (var old in Peers.ToList())
            if (!list.Any(p => p.Id.Equals(old.Id, StringComparison.OrdinalIgnoreCase)))
                Peers.Remove(old);
        foreach (var p in list)
        {
            var existing = Peers.FirstOrDefault(x => x.Id.Equals(p.Id, StringComparison.OrdinalIgnoreCase));
            if (existing == null) Peers.Add(p);
            else
            {
                existing.Name = p.Name;
                existing.Ip = p.Ip;
                existing.Port = p.Port;
                existing.Accepts = p.Accepts;
                existing.LastSeen = p.LastSeen;
                existing.Kind = p.Kind;
            }
        }
        Status = IsPaused ? "发现已暂停" : $"{Peers.Count} 台设备 · 常驻发现";
    }

    private void UpsertPeer(Peer p)
    {
        var existing = Peers.FirstOrDefault(x => x.Id.Equals(p.Id, StringComparison.OrdinalIgnoreCase));
        if (existing == null)
        {
            Peers.Add(p);
            UpdateStatus();
        }
    }

    private void UpdateStatus()
    {
        Status = IsPaused ? "发现已暂停" : $"{Peers.Count} 台设备 · 常驻发现";
    }

    public void ReloadTrusted()
    {
        TrustedDevices.Clear();
        foreach (var d in Trust.Devices.OrderByDescending(d => d.LastSeen)) TrustedDevices.Add(d);
    }

    public void ReloadHistory()
    {
        HistoryItems.Clear();
        foreach (var h in History.Items) HistoryItems.Add(h);
    }

    public void SetPaused(bool paused)
    {
        IsPaused = paused;
        Discovery?.SetPaused(paused);
        if (paused) Status = "发现已暂停";
        else { Discovery?.ScanNow(); Status = "正在发现 · 常驻"; }
    }

    public void ScanNow()
    {
        Discovery?.ScanNow();
        _ = Task.Run(() => Discovery?.RefreshNics());
    }

    public async Task SendAsync(Peer peer, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        var item = new TransferItem
        {
            Title = $"发送到 {peer.Name}",
            Peer = peer,
            Phase = "准备中",
            IsSending = true,
            Cancellation = new CancellationTokenSource(),
        };
        ActiveTransfers.Add(item);
        var sender = new ShareSender(Identity, Settings.DisplayName, new ShareSenderOptions
        {
            FileChannels = Math.Clamp(Settings.FileChannels, 1, 2),
            ChunkSize = Math.Clamp(Settings.ChunkSize, 512, Wire.DfileMaxContent),
        }, Log);
        try
        {
            var result = await sender.SendAsync(peer, paths, p =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    item.Phase = p.Phase switch
                    {
                        SendPhase.Connecting => "建立连接",
                        SendPhase.Handshaking => "安全握手",
                        SendPhase.WaitingApproval => "等待对方接收",
                        SendPhase.PreparingChannels => "建立数据通道",
                        SendPhase.Transferring => "正在传输",
                        SendPhase.Completed => "已完成",
                        SendPhase.Failed => "失败",
                        _ => "已取消",
                    };
                    item.Bytes = p.Bytes;
                    item.Total = p.Total;
                    item.Speed = p.SpeedMBps;
                    item.Progress = p.Total <= 0 ? 0 : p.Bytes * 100.0 / p.Total;
                    item.Detail = p.CurrentFile ?? "";
                });
            }, item.Cancellation.Token);
            History.Add(new TransferRecord
            {
                Direction = "send", Peer = peer.Name, Files = result.Files, Bytes = result.Bytes,
                Seconds = result.Duration.TotalSeconds, Success = result.Success, Error = result.Error,
            });
            ReloadHistory();
            if (result.Success)
            {
                item.Phase = "已完成"; item.Progress = 100; item.Speed = 0;
                Toast("发送完成", $"{result.Files} 个文件 · {result.Bytes / 1048576.0:F1} MB → {peer.Name}");
            }
            else
            {
                item.Phase = result.Cancelled ? "已取消" : "失败";
                item.Detail = result.Error ?? "";
                if (!result.Cancelled) Toast("发送失败", result.Error ?? "未知错误");
            }
        }
        catch (Exception ex)
        {
            item.Phase = "失败"; item.Detail = ex.Message;
            Toast("发送失败", ex.Message);
        }
        finally
        {
            await Task.Delay(1200);
            Dispatcher.BeginInvoke(() => ActiveTransfers.Remove(item));
        }
    }

    private void OnReceiveProgress(ReceiveProgress p)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var item = ActiveTransfers.FirstOrDefault(x => !x.IsSending);
            if (item == null)
            {
                item = new TransferItem { Title = "接收文件", IsSending = false };
                ActiveTransfers.Add(item);
            }
            item.Phase = "正在接收";
            item.Bytes = p.Bytes;
            item.Total = p.Total;
            item.Speed = p.SpeedMBps;
            item.Progress = p.Total <= 0 ? 0 : p.Bytes * 100.0 / p.Total;
            item.Detail = p.CurrentFile ?? "";
        });
    }

    private void OnReceiveCompleted(ReceiveOutcome outcome)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var item = ActiveTransfers.FirstOrDefault(x => !x.IsSending);
            if (item != null) ActiveTransfers.Remove(item);
            History.Add(new TransferRecord
            {
                Direction = "receive", Peer = outcome.PeerIp, Files = outcome.Files,
                Bytes = outcome.Bytes, Seconds = 0, Success = outcome.Success,
                Error = outcome.Error, Folder = outcome.Destination,
            });
            ReloadHistory();
            if (outcome.Success)
            {
                var name = Discovery?.Peers.FirstOrDefault(p => p.Ip == outcome.PeerIp)?.Name ?? outcome.PeerIp;
                Trust.AddOrUpdate(outcome.Fingerprint, name, outcome.PeerIp, true);
                ReloadTrusted();
                Toast("接收完成", $"收到 {outcome.Files} 个文件 · {outcome.Bytes / 1048576.0:F1} MB · 来自 {name}");
            }
            else if (outcome.Error != null)
            {
                Toast("接收失败", outcome.Error);
            }
        });
    }

    private Task<ReceiveDecision> PromptConsentAsync(IncomingOffer offer, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<ReceiveDecision>();
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                var dlg = new ReceiveDialog(offer, Settings.ReceiveDirectory)
                {
                    Owner = Application.Current.MainWindow is { IsVisible: true } w ? w : null,
                };
                var ok = dlg.ShowDialog() == true;
                tcs.TrySetResult(new ReceiveDecision(ok, ok ? dlg.SelectedFolder : null));
            }
            catch (Exception ex)
            {
                Log($"[接收] 确认框失败：{ex.Message}");
                tcs.TrySetResult(new ReceiveDecision(false));
            }
        });
        return tcs.Task;
    }

    public async Task ToggleDirectAsync()
    {
        if (Direct == null) return;
        if (Direct.State.IsActive)
        {
            await Direct.StopAsync();
            DirectMode = "未开启";
            DirectSsid = null;
            DirectPsk = null;
        }
        else
        {
            var state = await Direct.StartAsync();
            DirectMode = state.Mode switch
            {
                DirectLinkMode.WiFiDirect => "Wi-Fi Direct",
                DirectLinkMode.SoftAp => "移动热点",
                _ => "不可用",
            };
            DirectSsid = state.Ssid;
            DirectPsk = state.Passphrase;
            if (state.Error != null) Toast("直连不可用", state.Error);
        }
    }

    public void ApplySettings()
    {
        Settings.Save();
        Discovery?.UpdateEndpoint(Receiver?.Port ?? 5684, Settings.DisplayName);
        Ble?.UpdateEndpoint(Settings.DisplayName, Receiver?.Port ?? 5684);
        OnPropertyChanged(nameof(LocalName));
        OnPropertyChanged(nameof(ReceiveDirectory));
    }

    public async Task SetBleEnabledAsync(bool enabled)
    {
        Settings.EnableBle = enabled;
        Settings.Save();
        if (!enabled)
        {
            try { Ble?.Dispose(); } catch { }
            Ble = null;
            return;
        }
        if (Ble != null) return;
        try
        {
            Ble = new BleShareService(Identity, Settings.DisplayName, Receiver?.Port ?? 5684, Log);
            Ble.PhoneSeen += p => Dispatcher.BeginInvoke(() =>
            {
                var existing = BlePeers.FirstOrDefault(x => x.Address == p.Address);
                if (existing != null) BlePeers.Remove(existing);
                BlePeers.Insert(0, p);
                while (BlePeers.Count > 24) BlePeers.RemoveAt(BlePeers.Count - 1);
            });
            await Ble.StartAsync();
        }
        catch (Exception ex) { Log($"[BLE] {ex.Message}"); }
    }

    public async Task RestartReceiverAsync()
    {
        if (Receiver == null) return;
        var port = Receiver.Port;
        try { await Receiver.DisposeAsync(); } catch { }
        Receiver = new ShareReceiver(Identity, Settings.DisplayName, new ShareReceiverOptions
        {
            ReceiveDirectory = Settings.ReceiveDirectory,
            AllowAll = Settings.AllowAll,
            AutoAcceptTrusted = false,
            IdleTimeout = TimeSpan.FromSeconds(25),
            RejectAccountAuth = false,
        }, PromptConsentAsync, fp => Trust.NameFor(fp), Log, OnReceiveProgress);
        Receiver.Completed += OnReceiveCompleted;
        Receiver.Start(port);
        Discovery?.UpdateEndpoint(Receiver.Port, Settings.DisplayName);
        Ble?.UpdateEndpoint(Settings.DisplayName, Receiver.Port);
    }

    public void SetStartWithWindows(bool enabled)
    {
        Autostart.Set(enabled);
        Settings.StartWithWindows = enabled;
        Settings.Save();
    }

    public void OpenReceiveFolder()
    {
        try
        {
            Directory.CreateDirectory(Settings.ReceiveDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Settings.ReceiveDirectory}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { Toast("无法打开文件夹", ex.Message); }
    }

    public void Toast(string title, string body) => ToastRequested?.Invoke(title, body);

    public void Log(string message)
    {
        lock (_logGate)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.LogDirectory);
                _logPath ??= Path.Combine(AppPaths.LogDirectory, $"huaweishare-{DateTime.Now:yyyyMMdd}.log");
                File.AppendAllText(_logPath, $"{DateTime.Now:HH:mm:ss.fff} {message}\n");
            }
            catch { }
        }
        Dispatcher.BeginInvoke(() =>
        {
            LogLines.Add($"{DateTime.Now:HH:mm:ss} {message}");
            while (LogLines.Count > 200) LogLines.RemoveAt(0);
        });
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Shutdown()
    {
        try { _peerTimer?.Stop(); } catch { }
        try { Ble?.Dispose(); } catch { }
        try { Direct?.Dispose(); } catch { }
        try { Receiver?.DisposeAsync().AsTask().Wait(800); } catch { }
        try { Discovery?.DisposeAsync().AsTask().Wait(800); } catch { }
    }
}
