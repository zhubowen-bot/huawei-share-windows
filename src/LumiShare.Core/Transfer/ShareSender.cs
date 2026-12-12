using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Net;
using System.Net.Sockets;
using LumiShare.Core.Network;
using LumiShare.Core.Protocol;

namespace LumiShare.Core.Transfer;

public enum SendPhase
{
    Connecting,
    Handshaking,
    WaitingApproval,
    PreparingChannels,
    Transferring,
    Completed,
    Failed,
    Cancelled,
}

public sealed record SendProgress(
    SendPhase Phase,
    long Bytes,
    long Total,
    double SpeedMBps,
    string? CurrentFile,
    int FileIndex,
    int FileCount,
    double? PeerPercent,
    string? Note = null);

public sealed record SendResult(
    bool Success,
    long Bytes,
    int Files,
    TimeSpan Duration,
    string? Error,
    bool Cancelled);

public sealed class ShareSenderOptions
{
    public int ChunkSize { get; set; } = Wire.DfileMaxContent;
    public int BatchBytes { get; set; } = 256 * 1024;
    public int FileChannels { get; set; } = 2;
    public int MaxFilesPerTransaction { get; set; } = 100;
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(8);
    public TimeSpan ApprovalTimeout { get; set; } = TimeSpan.FromSeconds(120);
    public TimeSpan PreviewTimeout { get; set; } = TimeSpan.FromSeconds(15);
    public bool AutoRetry { get; set; } = true;
    public int MaxRetries { get; set; } = 2;
    public string? BindLocalIp { get; set; }
}

public sealed class OutgoingFile
{
    public ushort Id { get; set; }
    public required string Name { get; init; }
    public required string RelativePath { get; init; }
    public long Size { get; init; }
    public required string FullPath { get; init; }
}

/// <summary>
/// Sends files to a Huawei phone using the iShare/SoftBus control channel,
/// a preview (byte) channel, and one or more DFile data channels. The protocol
/// is transport agnostic: it runs over Wi-Fi LAN, Ethernet, USB tethering,
/// SoftAP or Wi-Fi Direct as long as the peer advertises a reachable IP/port.
/// </summary>
public sealed class ShareSender
{
    private readonly DeviceIdentity _identity;
    private readonly string _displayName;
    private readonly ShareSenderOptions _options;
    private readonly Action<string>? _log;

    private readonly SemaphoreSlim _controlLock = new(1, 1);
    private readonly SemaphoreSlim _byteLock = new(1, 1);
    private TcpChannel? _control;
    private TcpChannel? _byte;
    private byte[] _sessionKey = Array.Empty<byte>();
    private byte[] _byteKey = Array.Empty<byte>();
    private byte[] _fileKey = Array.Empty<byte>();
    private byte[] _deviceHash = Array.Empty<byte>();
    private long _controlSeq = 6;
    private uint _byteSeq = 1;
    private bool _peerApple;
    private volatile bool _peerCancelled;
    private volatile bool _controlClosed;
    private ulong _peerPercentBits = ulong.MaxValue;
    private CancellationTokenSource? _sessionCts;
    private Task? _controlWatch;
    private Task? _byteWatch;
    private long _currentSent;

    public ShareSender(DeviceIdentity identity, string displayName,
        ShareSenderOptions? options = null, Action<string>? log = null)
    {
        _identity = identity;
        _displayName = displayName;
        _options = options ?? new ShareSenderOptions();
        _log = log;
    }

    public async Task<SendResult> SendAsync(Peer peer, IReadOnlyList<string> paths,
        Action<SendProgress>? progress, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        Collected collected;
        try { collected = Collect(paths); }
        catch (Exception ex) { return new SendResult(false, 0, 0, TimeSpan.Zero, ex.Message, false); }
        if (collected.Files.Count == 0)
            return new SendResult(false, 0, 0, TimeSpan.Zero, "没有可发送的文件", false);
        var total = collected.Files.Sum(f => f.Size);

        for (var attempt = 0; ; attempt++)
        {
            var result = await SendOnceAsync(peer, collected, total, progress, started, ct).ConfigureAwait(false);
            if (result.Success || result.Cancelled || !_options.AutoRetry || attempt >= _options.MaxRetries ||
                result.Bytes > 0)
                return result;
            _log?.Invoke($"[发送] {result.Error}；{2 * (attempt + 1)} 秒后重试");
            await Task.Delay(TimeSpan.FromSeconds(2 * (attempt + 1)), ct).ConfigureAwait(false);
        }
    }

    private async Task<SendResult> SendOnceAsync(Peer peer, Collected collected, long total,
        Action<SendProgress>? progress, DateTimeOffset started, CancellationToken outerCt)
    {
        _currentSent = 0;
        _peerCancelled = false;
        _controlClosed = false;
        _peerPercentBits = ulong.MaxValue;
        _metaSent = false;
        _metaSent = false;
        _sessionCts?.Dispose();
        _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        var ct = _sessionCts.Token;
        var timer = Stopwatch.StartNew();

        void Report(SendPhase phase, long bytes, string? file, int index, string? note = null)
        {
            var speed = bytes / 1048576.0 / Math.Max(0.001, timer.Elapsed.TotalSeconds);
            progress?.Invoke(new SendProgress(phase, bytes, total, speed, file, index,
                collected.Files.Count, PeerPercent(), note));
        }

        try
        {
            Report(SendPhase.Connecting, 0, null, 0);
            _control = await TcpChannel.ConnectAsync(peer.Ip, peer.Port, _options.ConnectTimeout,
                _options.BindLocalIp, ct).ConfigureAwait(false);
            _control.Label = "control";
            var localIp = _control.LocalIp ?? NetworkInterfaces.LocalAddressFor(peer.Ip)?.ToString() ?? "0.0.0.0";

            Report(SendPhase.Handshaking, 0, null, 0);
            await ControlWriteAsync(ShareProtocol.Opening(_identity), TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            var openingAck = await _control.ReadFrameAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            var oh = Wire.ParseFrame(openingAck);
            if (oh.Module != 8 || oh.Flags != 1)
                throw new ProtocolException("对方拒绝建立认证通道（可能正忙）");
            var ackText = Encoding.UTF8.GetString(openingAck, Wire.FrameHeaderSize, (int)oh.Length).TrimEnd('\0');
            var routeType = ExtractInt(ackText, "\"ROUTE_TYPE\":");
            _peerApple = routeType == 2;
            _log?.Invoke($"[发送] 建链 {timer.ElapsedMilliseconds} ms，对端 {(_peerApple ? "Apple" : "Harmony")}");

            await ControlWriteAsync(ShareProtocol.Capability(_identity, _peerApple),
                TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            var capResp = await _control.ReadFrameAsync(TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
            var mgfSha1 = !_peerApple && SecureVersion(capResp);
            if (Wire.EnvelopeMode(capResp) != 2 && IsNextRecv(capResp))
            {
                var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(8);
                var got = false;
                while (DateTimeOffset.UtcNow < deadline)
                {
                    var f = await _control.TryReadFrameAsync(TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false);
                    if (f == null) continue;
                    if (Wire.EnvelopeMode(f) == 2) { got = true; break; }
                }
                if (!got) throw new ProtocolException("对方正忙（未进入预交换探针）");
            }

            await ControlWriteAsync(ShareProtocol.PublicKeyFrame(_identity),
                TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            byte[] peerPub;
            while (true)
            {
                var f = await _control.ReadFrameAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                if (Wire.EnvelopeMode(f) == 2) continue;
                var (mode, body) = Wire.OpenEnvelope(f.AsSpan(Wire.FrameHeaderSize));
                if (mode != 0) throw new ProtocolException("对方公钥帧格式异常");
                var inner = Wire.TlvGet(body, 6) ?? throw new InvalidDataException("公钥 TLV6");
                peerPub = Wire.TlvGet(inner, 2) ?? throw new InvalidDataException("公钥 TLV2");
                break;
            }

            var challengeFrame = ShareProtocol.Challenge(_identity, peerPub, out var generatedKey,
                out var challengeNonce, out var tempKey, mgfSha1);
            await ControlWriteAsync(challengeFrame, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            var challengeReply = await _control.ReadFrameAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            var (cmode, cbody) = Wire.OpenEnvelope(challengeReply.AsSpan(Wire.FrameHeaderSize));
            if (cmode != 3) throw new ProtocolException("对方未回应密钥挑战");
            var decrypted = Crypto.RsaDecrypt(_identity.Private, cbody, mgfSha1);
            var enc = Wire.TlvGet(Wire.TlvGet(decrypted, 6) ?? throw new InvalidDataException("挑战 TLV6"), 4)
                      ?? throw new InvalidDataException("挑战 TLV4");
            var session = Crypto.AesGcmDecrypt(tempKey, challengeNonce, enc);
            _sessionKey = session;
            _deviceHash = _identity.DeviceHashAscii;
            _log?.Invoke("[发送] 会话密钥已协商");

            var offerBody = ShareProtocol.Offer(collected.Files.Select(f => f.RelativePath).ToList(),
                (ulong)total, _displayName, _peerApple, collected.TopDirs);
            await SendEncryptedAsync(offerBody, ct).ConfigureAwait(false);

            Report(SendPhase.WaitingApproval, 0, null, 0);
            var approved = await WaitForApprovalAsync(localIp, ct).ConfigureAwait(false);
            if (!approved) throw new OperationCanceledException("对方拒绝了本次分享");
            _log?.Invoke("[发送] 对方已接受，发送网络信息");

            await SendEncryptedAsync(ShareProtocol.NetInfoOffer(localIp), ct).ConfigureAwait(false);
            await SendEncryptedAsync(ShareProtocol.LogicalAddress(localIp), ct).ConfigureAwait(false);
            if (_peerApple) await SendMetaAsync(ct).ConfigureAwait(false);
            _log?.Invoke("[发送] 网络信息已发送，等待 META/P2P 通道");

            Report(SendPhase.PreparingChannels, 0, null, 0);
            var (byteIp, bytePort) = await WaitForP2PAsync(localIp, ct).ConfigureAwait(false);
            _byte = await TcpChannel.ConnectAsync(byteIp, bytePort, TimeSpan.FromSeconds(8),
                _options.BindLocalIp, ct).ConfigureAwait(false);
            _byte.Label = "byte";
            _byteKey = Crypto.RandomBytes(32);
            await _byte.WriteAsync(ShareProtocol.ByteHandshake(_identity, _sessionKey, _byteKey, _peerApple, 0),
                TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            var ackInner = await _byte.ReadInnerFrameAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            var (ackHeader, ackPlain) = Wire.ParseInnerChannelFrame(ackInner, _sessionKey);
            if (ackHeader.Sub != 6 || (ackHeader.Flags != 0x95 && ackHeader.Flags != 0x91))
                throw new ProtocolException($"预览通道握手被拒绝（flags=0x{ackHeader.Flags:X}）");
            if (ackPlain.Length > 0 && ackPlain[0] == (byte)'{')
            {
                using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(ackPlain).TrimEnd('\0'));
                if (doc.RootElement.TryGetProperty("ERR_CODE", out _))
                    throw new ProtocolException("预览通道返回错误");
            }
            _log?.Invoke($"[发送] 预览通道已建立");

            var previewSent = false;
            if (_peerApple)
            {
                await SendPreviewAsync(collected, ct).ConfigureAwait(false);
                previewSent = true;
            }

            await SendFileChannelRequestAsync(localIp, ct).ConfigureAwait(false);
            var (fileIp, filePort) = await WaitForFileChannelAsync(localIp, ct).ConfigureAwait(false);
            var file = await TcpChannel.ConnectAsync(fileIp, filePort, TimeSpan.FromSeconds(8),
                _options.BindLocalIp, ct).ConfigureAwait(false);
            file.Label = "file#1";
            var cipher = await EstablishDfileAsync(file, ct).ConfigureAwait(false);
            _log?.Invoke($"[发送] 文件通道已建立，密码 {cipher}");

            if (!previewSent)
            {
                await SendPreviewAsync(collected, ct).ConfigureAwait(false);
                var strict = collected.Files.Any(f => ShareProtocol.IsGalleryExtension(f.Name));
                var previewOk = await WaitForPreviewAckAsync(
                    _peerApple ? TimeSpan.FromMilliseconds(800) : _options.PreviewTimeout, ct).ConfigureAwait(false);
                if (!previewOk && strict)
                    throw new ProtocolException("预览未获确认（请保持手机分享页打开）");
                if (!previewOk) _log?.Invoke("[发送] 未收到 previewOK，继续发送非媒体文件");
            }

            StartWatchers(ct);
            Report(SendPhase.Transferring, 0, null, 0);
            var written = await TransferBatchesAsync(file, cipher, collected, total, Report, ct).ConfigureAwait(false);
            _currentSent = written;

            try { await file.GracefulCloseAsync(TimeSpan.FromMilliseconds(1200), CancellationToken.None).ConfigureAwait(false); } catch { }
            _byte?.Shutdown();
            _control?.Shutdown();

            Report(SendPhase.Completed, written, null, collected.Files.Count);
            return new SendResult(true, written, collected.Files.Count, timer.Elapsed, null, false);
        }
        catch (OperationCanceledException) when (_peerCancelled)
        {
            return new SendResult(false, _currentSent, 0, timer.Elapsed, "对方取消了本次分享", true);
        }
        catch (OperationCanceledException)
        {
            return new SendResult(false, _currentSent, 0, timer.Elapsed, "已取消", true);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[发送] 失败：{ex.Message}");
            Report(SendPhase.Failed, _currentSent, null, 0, ex.Message);
            return new SendResult(false, _currentSent, 0, timer.Elapsed, Friendly(ex), false);
        }
        finally
        {
            try { _sessionCts?.Cancel(); } catch { }
            try { if (_controlWatch != null) await _controlWatch.ConfigureAwait(false); } catch { }
            try { if (_byteWatch != null) await _byteWatch.ConfigureAwait(false); } catch { }
            _control?.Dispose();
            _byte?.Dispose();
            _control = null;
            _byte = null;
        }
    }

    private static string Friendly(Exception ex) => ex switch
    {
        ProtocolException => ex.Message,
        System.Net.Sockets.SocketException se => se.SocketErrorCode switch
        {
            System.Net.Sockets.SocketError.ConnectionRefused => "对方拒绝连接（请打开华为分享）",
            System.Net.Sockets.SocketError.TimedOut => "连接超时（检查是否同一网络）",
            System.Net.Sockets.SocketError.HostUnreachable => "网络不可达",
            _ => $"网络连接失败（{se.SocketErrorCode}）",
        },
        TimeoutException => "等待对方响应超时",
        EndOfStreamException => "对方中断了连接",
        _ => ex.Message,
    };

    // ------------------------------------------------------------- handshake helpers

    private static int ExtractInt(string text, string key)
    {
        var i = text.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return 0;
        i += key.Length;
        var start = i;
        while (i < text.Length && char.IsDigit(text[i])) i++;
        return int.TryParse(text[start..i], out var v) ? v : 0;
    }

    private static bool SecureVersion(byte[] frame)
    {
        try
        {
            var (mode, body) = Wire.OpenEnvelope(frame.AsSpan(Wire.FrameHeaderSize));
            if (mode != 0) return false;
            var fields = Wire.TlvGet(body, 3);
            if (fields == null) return false;
            var text = Wire.TlvGet(fields, 1);
            if (text == null || text.Length == 0) return false;
            return int.TryParse(Encoding.UTF8.GetString(text), out var v) && (v & 1) != 0;
        }
        catch { return false; }
    }

    private static bool IsNextRecv(byte[] frame)
    {
        try
        {
            var (_, body) = Wire.OpenEnvelope(frame.AsSpan(Wire.FrameHeaderSize));
            foreach (var (tag, value) in Wire.ReadTlv(body))
                if (tag == 1 && Encoding.UTF8.GetString(value).Contains("next_recv")) return true;
        }
        catch { }
        return false;
    }

    private async Task ControlWriteAsync(byte[] data, TimeSpan timeout, CancellationToken ct)
    {
        var ch = _control ?? throw new InvalidOperationException("control channel not open");
        await _controlLock.WaitAsync(ct).ConfigureAwait(false);
        try { await ch.WriteAsync(data, timeout, ct).ConfigureAwait(false); }
        finally { _controlLock.Release(); }
    }

    private async Task SendEncryptedAsync(byte[] body, CancellationToken ct)
    {
        var seq = (ulong)Interlocked.Increment(ref _controlSeq);
        await ControlWriteAsync(ShareProtocol.EncryptedFrame(_identity, _sessionKey, body, seq),
            TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
    }

    private async Task SendChannelAsync(ChannelHeader header, byte[] plain, CancellationToken ct)
    {
        var outer = (ulong)Interlocked.Increment(ref _controlSeq);
        await ControlWriteAsync(Wire.BuildChannelFrame(_sessionKey, header, plain, outer),
            TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
    }

    private async Task SendByteAsync(byte[] plain, CancellationToken ct)
    {
        var ch = _byte ?? throw new InvalidOperationException("byte channel not open");
        await _byteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ch.WriteAsync(Wire.BuildBytesFrame(_byteKey, plain, _byteSeq++),
                TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        }
        finally { _byteLock.Release(); }
    }

    private async Task<bool> WaitForApprovalAsync(string localIp, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + _options.ApprovalTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (_peerCancelled) return false;
            var frame = await _control!.TryReadFrameAsync(TimeSpan.FromMilliseconds(400), ct).ConfigureAwait(false);
            if (frame == null) continue;
            var h = Wire.ParseFrame(frame);
            _log?.Invoke($"[发送] 审批帧 module={h.Module} flags={h.Flags} len={h.Length}");
            if (h.Module == 9)
            {
                var body = Wire.OpenEncryptedEnvelope(frame, _sessionKey, out _);
                var cmd = ShareProtocol.ParseCommand(body);
                if (cmd != null) _log?.Invoke($"[发送] 控制命令：{cmd}");
                if (cmd == "user_confirm") return true;
                if (cmd is "user_reject" or "receiverCancel") return false;
                foreach (var (tag, _) in Wire.ReadTlv(body))
                {
                    if (tag == 4)
                        await SendEncryptedAsync(ShareProtocol.NetInfoReply(localIp), ct).ConfigureAwait(false);
                    else if (tag == 10)
                        await SendEncryptedAsync(ShareProtocol.LogicalAddress(localIp), ct).ConfigureAwait(false);
                }
                continue;
            }
            try
            {
                var (header, plain) = Wire.ParseChannelFrame(frame, _sessionKey);
                var cmd = ShareProtocol.ParseCommand(plain);
                if (cmd != null) _log?.Invoke($"[发送] 通道命令：{cmd}");
                if (cmd == "user_confirm") return true;
                if (cmd is "user_reject" or "receiverCancel") return false;
                if (header.Type == Wire.PeerMetaFrame) { await SendMetaAsync(ct).ConfigureAwait(false); continue; }
            }
            catch { }
            await HandleAuxFrameAsync(frame, localIp, ct).ConfigureAwait(false);
        }
        throw new TimeoutException("等待手机确认超时");
    }

    private async Task HandleAuxFrameAsync(byte[] frame, string localIp, CancellationToken ct)
    {
        var module = Wire.ParseFrame(frame).Module;
        if (module == 9)
        {
            try
            {
                var body = Wire.OpenEncryptedEnvelope(frame, _sessionKey, out _);
                var cmd = ShareProtocol.ParseCommand(body);
                if (cmd is "user_reject" or "receiverCancel" or "senderCancel")
                {
                    _peerCancelled = true;
                    return;
                }
                if (cmd != null && cmd.StartsWith("dfileRecvPercent#", StringComparison.Ordinal))
                {
                    var text = cmd[18..];
                    if (double.TryParse(text, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var d))
                        _peerPercentBits = BitConverter.DoubleToUInt64Bits(d);
                }
                foreach (var (tag, _) in Wire.ReadTlv(body))
                {
                    if (tag == 4)
                        await SendEncryptedAsync(ShareProtocol.NetInfoReply(localIp), ct).ConfigureAwait(false);
                    else if (tag == 10)
                        await SendEncryptedAsync(ShareProtocol.LogicalAddress(localIp), ct).ConfigureAwait(false);
                }
            }
            catch { }
            return;
        }

        try
        {
            var (header, plain) = Wire.ParseChannelFrame(frame, _sessionKey);
            if (header.Type == Wire.PeerMetaFrame)
            {
                await SendMetaReplyAsync(header, ct).ConfigureAwait(false);
                return;
            }
            if (header.Type == Wire.PeerMetaAckFrame) return;
            foreach (var (tag, _) in Wire.ReadTlv(plain))
            {
                if (tag == 4)
                    await SendEncryptedAsync(ShareProtocol.NetInfoReply(localIp), ct).ConfigureAwait(false);
                else if (tag == 10)
                    await SendEncryptedAsync(ShareProtocol.LogicalAddress(localIp), ct).ConfigureAwait(false);
            }
        }
        catch { }
    }

    private async Task SendMetaAsync(CancellationToken ct)
    {
        var meta = Wire.BuildMetaInfo(_displayName, _identity.NodeId, _peerApple);
        var seq = RandomU64();
        if (!_metaSent)
        {
            _metaSent = true;
            await SendChannelAsync(new ChannelHeader(Wire.PeerMetaFrame, 5, seq, 0, 0), meta, ct).ConfigureAwait(false);
        }
        await SendChannelAsync(new ChannelHeader(Wire.PeerMetaAckFrame, 5, seq, 0, 0),
            Wire.PeerMetaAck, ct).ConfigureAwait(false);
    }

    private bool _metaSent;

    private async Task SendP2PRequestAsync(string localIp, CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start(2);
        var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while (!cts.IsCancellationRequested)
                {
                    var s = await listener.AcceptSocketAsync(cts.Token).ConfigureAwait(false);
                    s.Dispose();
                }
            }
            catch { }
            finally { try { listener.Stop(); } catch { } }
        });
        var json = $$"""{"CODE":3,"P2P_IP":"{{localIp}}","P2P_PORT":{{port}},"PROTOCOL_TYPE":4}""";
        _log?.Invoke($"[发送] 发送预览通道请求 {localIp}:{port}");
        await SendChannelAsync(new ChannelHeader(Wire.ChannelBytes, 16, RandomU64(), 0, 0),
            Encoding.UTF8.GetBytes(json + "\0"), ct).ConfigureAwait(false);
    }

    private async Task<(string Ip, ushort Port)> WaitForP2PAsync(string localIp, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        var started = DateTimeOffset.UtcNow;
        var p2pSent = false;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var frame = await _control!.TryReadFrameAsync(TimeSpan.FromMilliseconds(400), ct).ConfigureAwait(false);
            if (frame == null)
            {
                if (!p2pSent && (DateTimeOffset.UtcNow - started) > TimeSpan.FromMilliseconds(1500))
                {
                    await SendP2PRequestAsync(localIp, ct).ConfigureAwait(false);
                    p2pSent = true;
                }
                continue;
            }
            if (Wire.ParseFrame(frame).Module == 9)
            {
                await HandleAuxFrameAsync(frame, localIp, ct).ConfigureAwait(false);
                continue;
            }
            try
            {
                var (header, plain) = Wire.ParseChannelFrame(frame, _sessionKey);
                _log?.Invoke($"[发送] 通道帧 type=0x{header.Type:X8} sub={header.Sub} flags={header.Flags} seq={header.Seq}");
                if (header.Type == Wire.PeerMetaFrame)
                {
                    await SendMetaReplyAsync(header, ct).ConfigureAwait(false);
                    continue;
                }
                if (header.Type == Wire.PeerMetaAckFrame)
                {
                    if (!p2pSent)
                    {
                        await SendP2PRequestAsync(localIp, ct).ConfigureAwait(false);
                        p2pSent = true;
                    }
                    continue;
                }
                if (header.Type == Wire.ChannelBytes && header.Sub == 16 && header.Flags == 1)
                {
                    using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(plain).TrimEnd('\0'));
                    var ip = doc.RootElement.GetProperty("P2P_IP").GetString() ?? "";
                    var port = (ushort)doc.RootElement.GetProperty("P2P_PORT").GetUInt16();
                    if (!Wire.IsPrivateIpv4(ip) || port == 0) throw new ProtocolException("对端预览通道地址不可用");
                    _log?.Invoke($"[发送] 预览通道地址 {ip}:{port}");
                    return (ip, port);
                }
            }
            catch (JsonException) { }
            catch (InvalidDataException) { }
        }
        throw new TimeoutException("等待对端建立预览通道超时（手机可能退出了分享页）");
    }

    private async Task SendMetaReplyAsync(ChannelHeader peerHeader, CancellationToken ct)
    {
        if (!_metaSent)
        {
            _metaSent = true;
            var meta = Wire.BuildMetaInfo(_displayName, _identity.NodeId, _peerApple);
            await SendChannelAsync(new ChannelHeader(Wire.PeerMetaFrame, 5, peerHeader.Seq, 0, 0),
                meta, ct).ConfigureAwait(false);
        }
        await SendChannelAsync(new ChannelHeader(Wire.PeerMetaAckFrame, 5, peerHeader.Seq, 0, 0),
            Wire.PeerMetaAck, ct).ConfigureAwait(false);
    }

    private async Task SendFileChannelRequestAsync(string localIp, CancellationToken ct)
    {
        _fileKey = Crypto.RandomBytes(32);
        var outer = (ulong)Interlocked.Increment(ref _controlSeq);
        var body = ShareProtocol.FileChannelRequest(_identity, localIp, _fileKey, _peerApple, _sessionKey, outer);
        await SendChannelAsync(new ChannelHeader(Wire.ChannelBytes, 17, outer, 0, 0), body, ct).ConfigureAwait(false);
    }

    private async Task<(string Ip, ushort Port)> WaitForFileChannelAsync(string localIp, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var frame = await _control!.TryReadFrameAsync(TimeSpan.FromMilliseconds(400), ct).ConfigureAwait(false);
            if (frame == null) continue;
            if (Wire.ParseFrame(frame).Module == 9)
            {
                await HandleAuxFrameAsync(frame, localIp, ct).ConfigureAwait(false);
                continue;
            }
            try
            {
                var (header, plain) = Wire.ParseChannelFrame(frame, _sessionKey);
                _log?.Invoke($"[发送] 等待文件通道帧 type=0x{header.Type:X8} sub={header.Sub} flags={header.Flags}");
                if (header.Type == Wire.PeerMetaFrame) { await SendMetaAsync(ct).ConfigureAwait(false); continue; }
                if (header.Type == Wire.ChannelBytes && header.Sub == 17 && header.Flags == 1)
                {
                    using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(plain).TrimEnd('\0'));
                    var ip = doc.RootElement.GetProperty("MY_IP").GetString() ?? "";
                    var port = (ushort)doc.RootElement.GetProperty("P2P_PORT").GetUInt16();
                    if (!Wire.IsPrivateIpv4(ip) || port == 0) throw new ProtocolException("文件通道地址不可用");
                    _log?.Invoke($"[发送] 文件通道地址 {ip}:{port}");
                    return (ip, port);
                }
            }
            catch (JsonException) { }
            catch (InvalidDataException) { }
        }
        throw new TimeoutException("等待文件通道超时");
    }

    private async Task<DfileCipher> EstablishDfileAsync(TcpChannel file, CancellationToken ct)
    {
        var frameSize = (ushort)Math.Min(ushort.MaxValue, _options.ChunkSize + Wire.DframeOverhead);
        var settings = Wire.BuildSettings(true, 1472, frameSize, _peerApple,
            Wire.OurCipherCaps, "unknown", senderBaseline: !_peerApple);
        await file.WriteAsync(settings, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);

        var reply = await file.TryReadDfileAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false)
                    ?? throw new TimeoutException("对端未回应 DFile settings");
        var header = Wire.ParseDfileHeader(reply);
        if (header.Kind != 8) throw new ProtocolException("DFile settings 应答异常");
        var payload = reply[8..(8 + header.Size)];
        if (payload.Length < 100 || (payload[2] << 8 | payload[3]) != 2)
            throw new ProtocolException("对端 DFile settings 不兼容");
        var caps = Wire.SettingsCipherCaps(payload);
        _log?.Invoke($"[发送] DFile settings 应答 len={payload.Length} ctype={(payload[2] << 8 | payload[3])} caps=0x{caps:X}");
        return Wire.NegotiateCipher(caps);
    }

    private async Task SendPreviewAsync(Collected collected, CancellationToken ct)
    {
        var names = collected.Files.Select(f => f.RelativePath).ToList();
        var times = collected.Files.Select(f =>
        {
            try { return new DateTimeOffset(File.GetLastWriteTimeUtc(f.FullPath)).ToUnixTimeMilliseconds(); }
            catch { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }
        }).ToList();
        var body = ShareProtocol.PreviewBody(names, times);
        var envelope = Wire.SealEncryptedEnvelope(_deviceHash, _sessionKey, body);
        await SendByteAsync(envelope, ct).ConfigureAwait(false);
        _log?.Invoke($"[发送] 预览已发送（{names.Count} 个文件）");
    }

    private async Task<bool> WaitForPreviewAckAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (_peerCancelled) throw new OperationCanceledException("对方取消");
            var frame = await _control!.TryReadFrameAsync(TimeSpan.FromMilliseconds(200), ct).ConfigureAwait(false);
            if (frame != null)
            {
                if (Wire.ParseFrame(frame).Module == 9)
                {
                    try
                    {
                        var body = Wire.OpenEncryptedEnvelope(frame, _sessionKey, out _);
                        var cmd = ShareProtocol.ParseCommand(body);
                        if (cmd == "previewOK") return true;
                        if (cmd is "user_reject" or "receiverCancel") { _peerCancelled = true; return false; }
                        if (cmd != null) _log?.Invoke($"[发送] 预览阶段命令：{cmd}");
                    }
                    catch { }
                }
                else
                {
                    await HandleAuxFrameAsync(frame, _control.LocalIp ?? "0.0.0.0", ct).ConfigureAwait(false);
                }
            }

            var b = await _byte!.TryReadBytesFrameAsync(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
            if (b != null)
            {
                try
                {
                    var (_, plain) = Wire.ParseBytesFrame(b, _byteKey);
                    var inner = Wire.Frame(9, 0, 0, plain);
                    var body = Wire.OpenEncryptedEnvelope(inner, _sessionKey, out _);
                    if (ShareProtocol.ParseCommand(body) == "previewOK") return true;
                }
                catch { }
            }
        }
        return false;
    }

    private void StartWatchers(CancellationToken ct)
    {
        var control = _control!;
        var byteCh = _byte!;
        _controlWatch = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested && !_controlClosed)
            {
                try
                {
                    var frame = await control.TryReadFrameAsync(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
                    if (frame == null)
                    {
                        if (control.CloseReason == "eof") { _controlClosed = true; break; }
                        continue;
                    }
                    await HandleAuxFrameAsync(frame, control.LocalIp ?? "0.0.0.0", ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch { if (control.CloseReason == "eof") { _controlClosed = true; break; } }
            }
        }, ct);

        _byteWatch = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var b = await byteCh.TryReadBytesFrameAsync(TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false);
                    if (b == null) continue;
                    var (_, plain) = Wire.ParseBytesFrame(b, _byteKey);
                    var inner = Wire.Frame(9, 0, 0, plain);
                    _ = Wire.OpenEncryptedEnvelope(inner, _sessionKey, out _);
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
        }, ct);
    }

    // ------------------------------------------------------------- file transfer

    private async Task<long> TransferBatchesAsync(TcpChannel file, DfileCipher cipher,
        Collected collected, long total, Action<SendPhase, long, string?, int, string?> report, CancellationToken ct)
    {
        long written = 0;
        var batchIndex = 0;
        foreach (var batch in collected.Files.Chunk(_options.MaxFilesPerTransaction))
        {
            var trans = (ushort)(batchIndex + 1);
            if (batchIndex > 0) await Task.Delay(500, ct).ConfigureAwait(false);
            batchIndex++;

            if (_peerApple)
                await file.WriteAsync(Wire.BuildCongest(), TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);

            var entries = batch.Select(f => (f.Id, (ulong)f.Size, Encoding.UTF8.GetBytes(f.RelativePath))).ToList();
            foreach (var packet in Wire.BuildManifest(entries, trans))
            {
                var sealedPacket = Wire.DfileSealControl(_fileKey, packet, cipher, UnixMicros());
                await file.WriteAsync(sealedPacket, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            }
            _log?.Invoke($"[发送] 清单已发：{batch.Length} 个文件（事务 {trans}）");

            var sent = new HashSet<ushort>();
            var done = new HashSet<ushort>();
            var lastActivity = DateTimeOffset.UtcNow;
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromHours(4);

            while (DateTimeOffset.UtcNow < deadline)
            {
                if (_peerCancelled) throw new OperationCanceledException("对方取消");
                if (_controlClosed) throw new ProtocolException("对方关闭了控制通道");

                var frame = await file.TryReadDfileAsync(TimeSpan.FromMilliseconds(20), ct).ConfigureAwait(false);
                if (frame == null)
                {
                    if (file.CloseReason == "eof") throw new EndOfStreamException("对方关闭了文件通道");
                    await Task.Delay(5, ct).ConfigureAwait(false);
                    if ((DateTimeOffset.UtcNow - lastActivity) > TimeSpan.FromSeconds(90))
                        throw new TimeoutException($"等待接收端响应超时（已发 {sent.Count}/{batch.Length} 个文件）");
                    continue;
                }
                var header = Wire.ParseDfileHeader(frame);
                var payload = frame[8..(8 + header.Size)];
                switch (header.Kind)
                {
                    case 1:
                    case 11:
                        break;
                    case 2:
                    case 3:
                    {
                        var inner = Wire.DfileOpenControl(_fileKey, header, payload, cipher);
                        foreach (var id in ReadIds(inner))
                        {
                            if (!sent.Add(id)) continue;
                            var item = batch.FirstOrDefault(f => f.Id == id);
                            if (item == null) continue;
                            var idx = collected.Files.IndexOf(item);
                            report(SendPhase.Transferring, written, item.RelativePath, idx + 1,
                                $"{idx + 1}/{collected.Files.Count}");
                            written = await SendFileAsync(file, cipher, item, trans, written, report, ct).ConfigureAwait(false);
                            lastActivity = DateTimeOffset.UtcNow;
                        }
                        break;
                    }
                    case 6:
                    {
                        var inner = Wire.DfileOpenControl(_fileKey, header, payload, cipher);
                        foreach (var id in ReadIds(inner)) done.Add(id);
                        var ack = Wire.DfilePacket(7, 0, 0, header.Transaction, Array.Empty<byte>());
                        await file.WriteAsync(Wire.DfileSealControl(_fileKey, ack, cipher, UnixMicros()),
                            TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                        lastActivity = DateTimeOffset.UtcNow;
                        if (done.Count >= batch.Length)
                        {
                            for (var i = 0; i < 3; i++)
                            {
                                await file.WriteAsync(Wire.DfileSealControl(_fileKey, ack, cipher, UnixMicros()),
                                    TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                                await Task.Delay(15, ct).ConfigureAwait(false);
                            }
                            goto BatchDone;
                        }
                        break;
                    }
                    case 7:
                    case 5:
                        break;
                    case 9:
                        throw new ProtocolException("接收端中止了本次传输");
                    case 13:
                        await Task.Delay(50, ct).ConfigureAwait(false);
                        break;
                }
            }
            throw new TimeoutException("批量传输超时");
        BatchDone:
            _log?.Invoke($"[发送] 事务 {trans} 完成，累计 {written / 1048576.0:F1} MB");
        }
        return written;
    }

    private async Task<long> SendFileAsync(TcpChannel file, DfileCipher cipher, OutgoingFile item,
        ushort trans, long written, Action<SendPhase, long, string?, int, string?> report, CancellationToken ct)
    {
        await using var fs = new FileStream(item.FullPath, FileMode.Open, FileAccess.Read,
            FileShare.Read, 1 << 20, FileOptions.SequentialScan | FileOptions.Asynchronous);
        var buffer = new byte[_options.ChunkSize];
        var batch = new MemoryStream(_options.BatchBytes + _options.ChunkSize + 128);
        uint seq = 0;
        long offset = 0;
        while (true)
        {
            if (_peerCancelled) throw new OperationCanceledException("对方取消");
            var read = await fs.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0) break;
            offset += read;
            var last = offset >= item.Size;
            var flags = last ? (byte)3 : seq == 0 ? (byte)0 : (byte)1;
            var block = Wire.BuildDataBlock(_fileKey, buffer.AsSpan(0, read), seq, flags,
                item.Id, trans, cipher);
            batch.Write(block);
            if (batch.Length >= _options.BatchBytes || last)
            {
                await file.WriteAsync(batch.ToArray(), TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                batch.SetLength(0);
                written += read;
                _currentSent = written;
                report(SendPhase.Transferring, written, item.RelativePath, 0, null);
            }
            seq++;
            if (last) break;
        }
        return written;
    }

    private static IEnumerable<ushort> ReadIds(byte[] inner)
    {
        if (inner.Length < 8) yield break;
        for (var i = 8; i + 2 <= inner.Length; i += 2)
            yield return (ushort)(inner[i] << 8 | inner[i + 1]);
    }

    private double? PeerPercent()
    {
        var bits = _peerPercentBits;
        if (bits == ulong.MaxValue) return null;
        var d = BitConverter.UInt64BitsToDouble(bits);
        return double.IsFinite(d) ? d : null;
    }

    public void Cancel() => _sessionCts?.Cancel();

    private static ulong RandomU64() => BitConverter.ToUInt64(Crypto.RandomBytes(8));

    private static long UnixMicros() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;

    // ------------------------------------------------------------- collection

    public sealed record Collected(List<OutgoingFile> Files, int TopDirs, int EmptyDirs);

    public static Collected Collect(IReadOnlyList<string> paths)
    {
        var files = new List<OutgoingFile>();
        var topDirs = 0;
        var emptyDirs = 0;
        var id = 1;

        void Walk(string dir, string prefix, int depth)
        {
            if (depth > 32) return;
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir).OrderBy(x => x, StringComparer.Ordinal); }
            catch { return; }
            foreach (var p in entries)
            {
                var name = Path.GetFileName(p);
                var rel = prefix + "/" + name;
                try
                {
                    if (Directory.Exists(p))
                    {
                        var before = files.Count;
                        Walk(p, rel, depth + 1);
                        if (files.Count == before) emptyDirs++;
                    }
                    else if (File.Exists(p))
                    {
                        var fi = new FileInfo(p);
                        files.Add(new OutgoingFile
                        {
                            Id = (ushort)id++,
                            Name = name,
                            RelativePath = rel,
                            Size = fi.Length,
                            FullPath = p,
                        });
                    }
                }
                catch { }
            }
        }

        foreach (var path in paths)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    var baseName = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                    if (string.IsNullOrEmpty(baseName)) baseName = "Share";
                    var before = files.Count;
                    Walk(path, baseName, 0);
                    if (files.Count == before) emptyDirs++;
                    else topDirs++;
                }
                else if (File.Exists(path))
                {
                    var fi = new FileInfo(path);
                    files.Add(new OutgoingFile
                    {
                        Id = (ushort)id++,
                        Name = fi.Name,
                        RelativePath = fi.Name,
                        Size = fi.Length,
                        FullPath = path,
                    });
                }
            }
            catch { }
        }
        if (files.Count > Wire.MaxManifestEntries)
            throw new ProtocolException($"一次最多发送 {Wire.MaxManifestEntries} 个文件");
        return new Collected(files, topDirs, emptyDirs);
    }
}

public sealed class ProtocolException : Exception
{
    public ProtocolException(string message) : base(message) { }
}
