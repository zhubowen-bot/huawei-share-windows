using System.Security.Cryptography;
using LumiShare.Core;
using LumiShare.Core.Network;
using LumiShare.Core.Transfer;
using Xunit.Abstractions;

namespace LumiShare.Tests;

public class LoopbackTests
{
    private readonly ITestOutputHelper _out;
    public LoopbackTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task Sender_And_Receiver_Transfer_Mixed_Files()
    {
        var log = new List<string>();
        void Log(string s) { lock (log) log.Add(s); _out.WriteLine(s); }

        var root = Path.Combine(Path.GetTempPath(), "lumishare-loop-" + Guid.NewGuid().ToString("N"));
        var sendDir = Path.Combine(root, "send");
        var recvDir = Path.Combine(root, "recv");
        Directory.CreateDirectory(Path.Combine(sendDir, "相册", "子目录"));
        Directory.CreateDirectory(recvDir);

        var big = Path.Combine(sendDir, "大文件.bin");
        var data = RandomNumberGenerator.GetBytes(5 * 1024 * 1024 + 123);
        await File.WriteAllBytesAsync(big, data);
        var empty = Path.Combine(sendDir, "空文件.txt");
        await File.WriteAllBytesAsync(empty, Array.Empty<byte>());
        var nested = Path.Combine(sendDir, "相册", "子目录", "photo.jpg");
        await File.WriteAllBytesAsync(nested, RandomNumberGenerator.GetBytes(64 * 1024));

        var identity = DeviceIdentity.LoadOrCreate(Path.Combine(root, "identity.pem"));
        await using var receiver = new ShareReceiver(identity, "测试电脑",
            new ShareReceiverOptions
            {
                ReceiveDirectory = recvDir,
                AllowAll = true,
                IdleTimeout = TimeSpan.FromSeconds(15),
            },
            (offer, _) => { Log($"CONSENT count={offer.FileCount} total={offer.TotalBytes}"); return Task.FromResult(new ReceiveDecision(true)); },
            log: Log,
            progress: p => Log($"RECV {p.Bytes}/{p.Total} {p.CurrentFile}"));
        receiver.Start(0);
        Log($"receiver port {receiver.Port}");

        var peer = new Peer
        {
            Id = "peer-test",
            Name = "测试手机",
            Ip = "127.0.0.1",
            Port = receiver.Port,
            Kind = PeerKind.Phone,
            Accepts = true,
        };
        var sender = new ShareSender(identity, "测试电脑",
            new ShareSenderOptions { FileChannels = 1, PreviewTimeout = TimeSpan.FromSeconds(5) },
            Log);

        var result = await sender.SendAsync(peer, new[] { big, empty, Path.Combine(sendDir, "相册") },
            p => Log($"SEND {p.Phase} {p.Bytes}/{p.Total} {p.CurrentFile}"), CancellationToken.None);

        Assert.True(result.Success, result.Error + "\n" + string.Join("\n", log.TakeLast(80)));
        var received = Directory.GetFiles(recvDir, "*", SearchOption.AllDirectories);
        Assert.Contains(received, p => p.EndsWith("大文件.bin"));
        var gotBig = received.First(p => p.EndsWith("大文件.bin"));
        Assert.Equal(data, await File.ReadAllBytesAsync(gotBig));
        Assert.Contains(received, p => p.EndsWith("空文件.txt"));
        Assert.Contains(received, p => p.EndsWith("photo.jpg"));
    }
}
