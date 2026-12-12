using System.Text;
using LumiShare.Core;
using LumiShare.Core.Configuration;
using LumiShare.Core.Network;
using LumiShare.Core.Transfer;
using LumiShare.Platform;

Console.OutputEncoding = Encoding.UTF8;
var identity = DeviceIdentity.LoadOrCreate(AppPaths.IdentityPath);
var settings = AppSettings.Load();
var log = new Action<string>(s => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {s}"));

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine("""
LumiShare CLI
  identity                         显示本机设备身份
  official                         读取电脑管家已配对信息（只读）
  discover [--seconds N]           扫描附近华为设备
  send --to IP[:PORT] <paths...>    发送文件/文件夹
  serve [--dest DIR] [--port N]    常驻接收
  ble [--seconds N]                BLE 广播/GATT 测试
  direct [--seconds N]             Wi-Fi Direct/热点测试
  loopback [--mb N]                本机收发回归测试
""");
    return 0;
}

switch (args[0])
{
    case "identity":
        Console.WriteLine($"名称: {settings.DisplayName}");
        Console.WriteLine($"身份: {identity.Identity}");
        Console.WriteLine($"节点: {identity.NodeId}");
        Console.WriteLine($"指纹: {identity.PublicFingerprint}");
        Console.WriteLine($"密钥: {identity.Path}");
        foreach (var n in NetworkInterfaces.Snapshot())
            Console.WriteLine($"网卡: {n.Name} {n.Address} score={n.Score} virtual={n.IsVirtual}");
        return 0;

    case "official":
    {
        var info = OfficialPairingInfo.TryRead();
        if (info == null) { Console.WriteLine("未找到电脑管家配对信息"); return 1; }
        Console.WriteLine($"手机: {info.PhoneName}  id={info.PhoneDeviceId}");
        Console.WriteLine($"电脑蓝牙名: {info.PcBluetoothName}  类型: {info.PhoneType}");
        Console.WriteLine($"官方密钥存在: {info.HasOfficialKey}");
        Console.WriteLine($"账号: {info.AccountName}");
        return 0;
    }

    case "discover":
    {
        var seconds = ArgInt(args, "--seconds", 10);
        await using var discovery = new DiscoveryService(identity, 5684, settings.DisplayName, null, log);
        discovery.Start();
        var deadline = DateTime.Now.AddSeconds(seconds);
        while (DateTime.Now < deadline)
        {
            await Task.Delay(500);
            var peers = discovery.Peers;
            if (peers.Count > 0)
            {
                Console.WriteLine($"\n发现 {peers.Count} 台：");
                foreach (var p in peers)
                    Console.WriteLine($"  {p.Name} ({p.KindLabel}) {p.Endpoint} accepts={p.Accepts} online={p.IsOnline} id={p.ShortId}");
            }
        }
        return 0;
    }

    case "send":
    {
        var to = ArgValue(args, "--to") ?? throw new ArgumentException("需要 --to IP[:PORT]");
        var paths = args.SkipWhile(a => a != "--to").Skip(1).Where(a => !a.StartsWith("--")).ToList();
        if (paths.Count == 0) throw new ArgumentException("需要文件或文件夹");
        string ip;
        ushort port;
        if (to.Contains(':'))
        {
            var parts = to.Split(':');
            ip = parts[0];
            port = ushort.Parse(parts[1]);
        }
        else
        {
            ip = to;
            port = 5684;
            await using var d = new DiscoveryService(identity, 5684, settings.DisplayName, null, log);
            d.Start();
            var deadline = DateTime.Now.AddSeconds(8);
            while (DateTime.Now < deadline)
            {
                var p = d.Peers.FirstOrDefault(x => x.Ip == ip);
                if (p != null) { port = p.Port; break; }
                await Task.Delay(300);
            }
        }
        var peer = new Peer { Id = ip, Name = ip, Ip = ip, Port = port, Kind = PeerKind.Phone, Accepts = true };
        var sender = new ShareSender(identity, settings.DisplayName,
            new ShareSenderOptions { FileChannels = settings.FileChannels, ChunkSize = settings.ChunkSize }, log);
        var result = await sender.SendAsync(peer, paths,
            p => Console.WriteLine($"\r{p.Phase} {p.Bytes / 1048576.0:F1}/{p.Total / 1048576.0:F1} MB {p.SpeedMBps:F1} MB/s   "), default);
        Console.WriteLine();
        Console.WriteLine(result.Success ? $"发送完成 {result.Files} 个文件 / {result.Bytes / 1048576.0:F1} MB / {result.Duration.TotalSeconds:F1}s"
            : $"发送失败：{result.Error}");
        return result.Success ? 0 : 1;
    }

    case "serve":
    {
        var dest = ArgValue(args, "--dest") ?? settings.ReceiveDirectory;
        var port = (ushort)ArgInt(args, "--port", 5684);
        var auto = args.Contains("--auto", StringComparer.OrdinalIgnoreCase);
        await using var receiver = new ShareReceiver(identity, settings.DisplayName,
            new ShareReceiverOptions
            {
                ReceiveDirectory = dest,
                AllowAll = auto,
                AutoAcceptTrusted = true,
                RejectAccountAuth = false,
            },
            (offer, _) =>
            {
                if (auto) return Task.FromResult(new ReceiveDecision(true));
                Console.Write($"{offer.PeerIp} 想发送 {offer.FileCount} 个文件 / {offer.TotalBytes / 1048576.0:F1} MB，接受？(y/N) ");
                var line = Console.ReadLine();
                return Task.FromResult(new ReceiveDecision(line?.Trim().ToLowerInvariant() is "y" or "yes"));
            },
            fp => new TrustedDeviceStore().NameFor(fp),
            log,
            p => { });
        receiver.Completed += o => Console.WriteLine($"[完成] {o.Files} 个 / {o.Bytes / 1048576.0:F1} MB success={o.Success} {o.Error}");
        receiver.Start(port);
        await using var discovery = new DiscoveryService(identity, receiver.Port, settings.DisplayName, null, log);
        discovery.Start();
        Console.WriteLine("常驻接收中，Ctrl+C 退出");
        await Task.Delay(Timeout.Infinite);
        return 0;
    }

    case "ble":
    {
        var seconds = ArgInt(args, "--seconds", 10);
        using var ble = new BleShareService(identity, settings.DisplayName, 5684, log);
        ble.PhoneSeen += p => Console.WriteLine($"BLE: {p.Name} {p.Id} rssi={p.Rssi}");
        await ble.StartAsync();
        Console.WriteLine($"广告中={ble.Advertising} 扫描中={ble.Scanning} 错误={ble.LastError}");
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        return 0;
    }

    case "direct":
    {
        var seconds = ArgInt(args, "--seconds", 15);
        using var direct = new DirectLinkManager(log);
        direct.StateChanged += s => Console.WriteLine($"直连: {s.Mode} SSID={s.Ssid} PSK={s.Passphrase} {s.Error}");
        var state = await direct.StartAsync();
        Console.WriteLine($"结果: {state.Mode} {state.Ssid} {state.Passphrase}");
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        await direct.StopAsync();
        return state.IsActive ? 0 : 1;
    }

    case "loopback":
    {
        var mb = ArgInt(args, "--mb", 32);
        var root = Path.Combine(Path.GetTempPath(), "lumishare-cli-loop-" + Guid.NewGuid().ToString("N"));
        var recv = Path.Combine(root, "recv");
        Directory.CreateDirectory(recv);
        var file = Path.Combine(root, "test.bin");
        var data = new byte[mb * 1024 * 1024];
        Random.Shared.NextBytes(data);
        await File.WriteAllBytesAsync(file, data);
        await using var receiver = new ShareReceiver(identity, settings.DisplayName,
            new ShareReceiverOptions { ReceiveDirectory = recv, AllowAll = true, IdleTimeout = TimeSpan.FromSeconds(20) },
            (_, _) => Task.FromResult(new ReceiveDecision(true)), log: log);
        receiver.Start(0);
        var peer = new Peer { Id = "loop", Name = "loop", Ip = "127.0.0.1", Port = receiver.Port, Kind = PeerKind.Phone, Accepts = true };
        var sender = new ShareSender(identity, settings.DisplayName, new ShareSenderOptions { FileChannels = 1 }, log);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await sender.SendAsync(peer, new[] { file }, null, default);
        sw.Stop();
        var got = Directory.GetFiles(recv, "*.bin", SearchOption.AllDirectories).FirstOrDefault();
        var ok = result.Success && got != null && (await File.ReadAllBytesAsync(got)).AsSpan().SequenceEqual(data);
        Console.WriteLine($"{(ok ? "OK" : "FAIL")} {mb} MB / {sw.Elapsed.TotalSeconds:F2}s = {mb / sw.Elapsed.TotalSeconds:F1} MB/s {result.Error}");
        return ok ? 0 : 1;
    }

    default:
        Console.WriteLine("未知命令");
        return 2;
}

static string? ArgValue(string[] a, string name)
{
    var i = Array.IndexOf(a, name);
    return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
}

static int ArgInt(string[] a, string name, int fallback)
    => int.TryParse(ArgValue(a, name), out var v) ? v : fallback;
