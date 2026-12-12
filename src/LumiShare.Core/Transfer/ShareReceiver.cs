using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LumiShare.Core.Network;
using LumiShare.Core.Protocol;

namespace LumiShare.Core.Transfer;

public sealed record IncomingOffer(
    string PeerIp,
    int FileCount,
    int Folders,
    long TotalBytes,
    int SendType,
    string PublicFingerprint,
    string? KnownName,
    bool IsApple,
    bool IsTrusted,
    bool AlreadyApproved);

public sealed record ReceiveProgress(
    long Bytes,
    long Total,
    double SpeedMBps,
    string? CurrentFile,
    int FilesDone,
    int FilesTotal,
    string? Note = null);

public sealed record ReceiveResult(
    bool Success,
    long Bytes,
    int Files,
    IReadOnlyList<string> Saved,
    string? Error,
    bool Cancelled);

public sealed record ReceiveOutcome(
    string PeerIp,
    string Fingerprint,
    int Files,
    long Bytes,
    bool Success,
    string? Error,
    IReadOnlyList<string> Saved,
    string Destination);

public sealed record ReceiveDecision(bool Accept, string? Directory = null);

public sealed class ShareReceiverOptions
{
    public required string ReceiveDirectory { get; set; }
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(25);
    public TimeSpan ConsentTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan OpeningTimeout { get; set; } = TimeSpan.FromSeconds(45);
    public bool AllowAll { get; set; }
    public bool AutoAcceptTrusted { get; set; } = true;
    public int MaxConcurrentSessions { get; set; } = 32;
    public bool RejectAccountAuth { get; set; } = true;
    public int ReceiveChunkLimit { get; set; } = Wire.DfileMaxContent;
}

/// <summary>
/// Receives Huawei Share sessions. The phone may arrive over any IP transport
/// (LAN, USB tethering, SoftAP, Wi-Fi Direct); the protocol is identical.
/// </summary>
public sealed class ShareReceiver : IAsyncDisposable
{
    private readonly DeviceIdentity _identity;
    private readonly string _displayName;
    private readonly ShareReceiverOptions _options;
    private readonly Func<IncomingOffer, CancellationToken, Task<ReceiveDecision>> _consent;
    private readonly Func<string, string?>? _trustLookup;
    private readonly Action<string>? _log;
    private readonly Action<ReceiveProgress>? _progress;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private int _activeSessions;
    private readonly ConcurrentDictionary<string, byte> _activePeers = new();

    public ushort Port { get; private set; }

    public void UpdatePolicy(bool allowAll, bool autoAcceptTrusted)
    {
        _options.AllowAll = allowAll;
        _options.AutoAcceptTrusted = autoAcceptTrusted;
    }

    public event Action<ReceiveOutcome>? Completed;

    public ShareReceiver(DeviceIdentity identity, string displayName, ShareReceiverOptions options,
        Func<IncomingOffer, CancellationToken, Task<ReceiveDecision>> consent,
        Func<string, string?>? trustLookup = null,
        Action<string>? log = null,
        Action<ReceiveProgress>? progress = null)
    {
        _identity = identity;
        _displayName = displayName;
        _options = options;
        _consent = consent;
        _trustLookup = trustLookup;
        _log = log;
        _progress = progress;
    }

    public void Start(ushort preferredPort = 5684)
    {
        if (_cts != null) return;
        Directory.CreateDirectory(_options.ReceiveDirectory);
        _listener = TryBind(preferredPort) ?? TryBind(0)
            ?? throw new IOException("无法监听接收端口");
        Port = (ushort)((IPEndPoint)_listener.LocalEndpoint).Port;
        _cts = new CancellationTokenSource();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _log?.Invoke($"[接收] 监听 TCP {Port}，保存到 {_options.ReceiveDirectory}");
    }

    private TcpListener? TryBind(ushort port)
    {
        try
        {
            var l = new TcpListener(IPAddress.Any, port);
            l.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            l.Start(32);
            return l;
        }
        catch { return null; }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var socket = await _listener!.AcceptSocketAsync(ct).ConfigureAwait(false);
                var peerIp = ((IPEndPoint)socket.RemoteEndPoint!).Address.ToString();
                if (!Wire.IsPrivateIpv4(peerIp))
                {
                    socket.Dispose();
                    continue;
                }
                if (Interlocked.Increment(ref _activeSessions) > _options.MaxConcurrentSessions)
                {
                    Interlocked.Decrement(ref _activeSessions);
                    socket.Dispose();
                    continue;
                }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var channel = TcpChannel.FromAccepted(socket, peerIp);
                        await HandleConnectionAsync(channel, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"[接收] 会话失败：{ex.Message}");
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _activeSessions);
                    }
                }, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log?.Invoke($"[接收] accept 异常：{ex.Message}");
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleConnectionAsync(TcpChannel control, CancellationToken outerCt)
    {
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        var ct = sessionCts.Token;
        var localIp = control.LocalIp ?? "0.0.0.0";
        TcpChannel? byteChannel = null;
        TcpChannel? fileChannel = null;
        var listeners = new List<TcpListener>();

        try
        {
            // Some phones first send an account/HiChain frame (module 1). This
            // implementation does not claim Huawei-issued account credentials;
            // the phone then falls back to the standard iShare offer.
            byte[]? opening = null;
            for (var i = 0; i < 20; i++)
            {
                var frame = await control.ReadFrameAsync(_options.OpeningTimeout, ct).ConfigureAwait(false);
                var header = Wire.ParseFrame(frame);
                if (header.Module == 1)
                {
                    var preview = Encoding.UTF8.GetString(frame, Wire.FrameHeaderSize,
                        Math.Min((int)header.Length, 160)).Replace('\0', ' ');
                    _log?.Invoke($"[接收] 认证帧 len={header.Length}: {preview}");
                    if (i == 0)
                        _log?.Invoke("[接收] 手机正在尝试同账号认证；若一直循环，请在手机取消本次发送后重新从分享面板选择本机");
                    continue;
                }
                if (header.Module == 8)
                {
                    var text = Encoding.UTF8.GetString(frame, Wire.FrameHeaderSize, (int)header.Length).TrimEnd('\0');
                    if (text.Contains("\"CODE\":4")) { opening = frame; break; }
                }
            }
            if (opening == null) throw new ProtocolException("未收到华为分享开场请求");

            var openingText = Encoding.UTF8.GetString(opening, Wire.FrameHeaderSize,
                (int)Wire.ParseFrame(opening).Length).TrimEnd('\0');
            var apple = openingText.Contains("\"PKG_NAME\":\"com.huawei.nearby\"");
            _log?.Invoke($"[接收] 来自 {control.PeerIp} 的华为分享请求（{(apple ? "Apple" : "Harmony")}）");

            var ackJson = $$"""{"CODE":4,"DEVICE_ID":"{{_identity.Identity.ToLowerInvariant()}}","PEER_NETWORK_ID":"{{_identity.Identity.ToLowerInvariant()}}","API_VERSION":2,"PKG_NAME":"{{ShareProtocol.PackageName}}","SRC_BUS_NAME":"ohos.InterConnection.iShare","DST_BUS_NAME":"{{ShareProtocol.AuthBus}}","REQ_ID":"0","MTU_SIZE":39968,"ROUTE_TYPE":2}""";
            await control.WriteAsync(ShareProtocol.FrameJson(8, 0, 1, ackJson),
                TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);

            // capability
            await control.ReadFrameAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            await control.WriteAsync(ShareProtocol.ReplyCapability(_identity),
                TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);

            // peer public key
            var pubFrame = await control.ReadFrameAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            var (pubMode, pubBody) = Wire.OpenEnvelope(pubFrame.AsSpan(Wire.FrameHeaderSize));
            if (pubMode != 0) throw new ProtocolException("公钥帧异常");
            var peerDer = Wire.TlvGet(Wire.TlvGet(pubBody, 6) ?? throw new InvalidDataException("pub tlv6"), 1)
                          ?? throw new InvalidDataException("pub tlv1");
            var peerFingerprint = Crypto.HexLower(Crypto.Sha256(peerDer));
            await control.WriteAsync(ShareProtocol.ReplyPublicKey(_identity),
                TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);

            // challenge
            var challengeFrame = await control.ReadFrameAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            var (challengeMode, challengeCipher) = Wire.OpenEnvelope(challengeFrame.AsSpan(Wire.FrameHeaderSize));
            if (challengeMode != 3) throw new ProtocolException("挑战帧异常");
            var reply = ShareProtocol.ChallengeReply(_identity, peerDer, challengeCipher, out var sessionKey);
            await control.WriteAsync(reply, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);

            // offer
            var offerFrame = await control.ReadFrameAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            var offerPlain = Wire.OpenEncryptedEnvelope(offerFrame, sessionKey, out _);
            var offerTlv = Wire.TlvGet(offerPlain, 7) ?? throw new InvalidDataException("offer tlv7");
            var (count, folders, total, sendType) = ShareProtocol.ParseOffer(offerTlv);

            var trustedName = _trustLookup?.Invoke(peerFingerprint);
            var isTrusted = !string.IsNullOrEmpty(trustedName);
            var auto = _options.AllowAll || (isTrusted && _options.AutoAcceptTrusted);
            var offer = new IncomingOffer(control.PeerIp, count, folders, (long)total, sendType,
                peerFingerprint, trustedName, apple, isTrusted, auto);
            var accepted = auto;
            string? chosenDirectory = null;
            if (!auto)
            {
                using var consentCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                consentCts.CancelAfter(_options.ConsentTimeout);
                try
                {
                    var decision = await _consent(offer, consentCts.Token).ConfigureAwait(false);
                    accepted = decision.Accept;
                    chosenDirectory = decision.Directory;
                }
                catch (OperationCanceledException)
                {
                    accepted = false;
                }
            }

            if (!accepted)
            {
                await control.WriteAsync(ShareProtocol.EncryptedFrame(_identity, sessionKey,
                    ShareProtocol.Command("user_reject"), 6), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                _log?.Invoke($"[接收] 已拒绝来自 {control.PeerIp} 的 {count} 个文件");
                return;
            }

            var destination = string.IsNullOrWhiteSpace(chosenDirectory)
                ? _options.ReceiveDirectory
                : chosenDirectory!;
            Directory.CreateDirectory(destination);

            await control.WriteAsync(ShareProtocol.EncryptedFrame(_identity, sessionKey,
                ShareProtocol.Command("user_confirm"), 6), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            _log?.Invoke($"[接收] 已接受 {count} 个文件，共 {total / 1048576.0:F1} MB → {destination}");

            var ctlLock = new SemaphoreSlim(1, 1);
            var ctlSeq = 10L;
            Task WriteControlAsync(byte[] data) => WriteLockedAsync(control, ctlLock, data, ct);
            async Task SendEncryptedAsync(byte[] body)
            {
                var seq = (ulong)Interlocked.Increment(ref ctlSeq);
                await WriteControlAsync(ShareProtocol.EncryptedFrame(_identity, sessionKey, body, seq)).ConfigureAwait(false);
            }
            async Task SendChannelAsync(ChannelHeader header, byte[] plain)
            {
                var outer = (ulong)Interlocked.Increment(ref ctlSeq);
                await WriteControlAsync(Wire.BuildChannelFrame(sessionKey, header, plain, outer)).ConfigureAwait(false);
            }

            var state = new ReceiveState(_identity, _options, sessionKey, peerFingerprint, control.PeerIp, count, destination);
            var byteLock = new SemaphoreSlim(1, 1);
            var byteKey = Array.Empty<byte>();
            var previewAcked = false;
            var lastProgress = DateTimeOffset.MinValue;
            var byteSeq = 1u;
            var stopped = false;
            var byteStarted = 0;

            async Task StartByteChannelAsync(TcpChannel ch)
            {
                if (Interlocked.CompareExchange(ref byteStarted, 1, 0) != 0)
                {
                    ch.Dispose();
                    return;
                }
                ch.Label = "byte";
                byteChannel = ch;
                _log?.Invoke($"[接收] 预览通道已连接 {ch.PeerIp}:{ch.RemotePort}");
                await ByteLoopAsync(ch, sessionKey, state, apple,
                    () => byteKey, k => byteKey = k,
                    async () => { previewAcked = true; await SendEncryptedAsync(ShareProtocol.PreviewOk()).ConfigureAwait(false); },
                    async (pkt) => { await WriteLockedAsync(ch, byteLock, pkt, ct).ConfigureAwait(false); },
                    () => previewAcked,
                    () => { byteSeq++; return byteSeq; },
                    SendEncryptedAsync, ct).ConfigureAwait(false);
            }

            // control pump: handles P2P/file channel requests, netinfo, meta, cancel
            var controlTask = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && !stopped)
                {
                    try
                    {
                        var frame = await control.TryReadFrameAsync(TimeSpan.FromMilliseconds(200), ct).ConfigureAwait(false);
                        if (frame == null)
                        {
                            if (control.CloseReason == "eof") break;
                            continue;
                        }
                        var module = Wire.ParseFrame(frame).Module;
                        if (module == 9)
                        {
                            var body = Wire.OpenEncryptedEnvelope(frame, sessionKey, out _);
                            foreach (var (tag, value) in Wire.ReadTlv(body))
                            {
                                if (tag == 1)
                                {
                                    var cmd = ShareProtocol.ParseCommand(Wire.Tlv(1, value));
                                    if (cmd is "senderCancel" or "user_reject")
                                    {
                                        stopped = true;
                                        state.Cancel();
                                    }
                                }
                                else if (tag == 4)
                                {
                                    await SendEncryptedAsync(ShareProtocol.NetInfoReply(localIp)).ConfigureAwait(false);
                                }
                                else if (tag == 10)
                                {
                                    await SendEncryptedAsync(ShareProtocol.LogicalAddress(localIp)).ConfigureAwait(false);
                                }
                            }
                            continue;
                        }

                        var (header, plain) = Wire.ParseChannelFrame(frame, sessionKey);
                        _log?.Invoke($"[接收] 通道帧 type=0x{header.Type:X8} sub={header.Sub} flags={header.Flags} len={plain.Length}");
                        if (header.Type == Wire.PeerMetaFrame)
                        {
                            await SendMetaAsync(sessionKey, _displayName, _identity.NodeId, apple,
                                SendChannelAsync).ConfigureAwait(false);
                            continue;
                        }
                        if (header.Type == Wire.PeerMetaAckFrame) continue;

                        if (header.Type == Wire.ChannelBytes && header.Sub == 16 && header.Flags == 0)
                        {
                            var reqJson = JsonDocument.Parse(Encoding.UTF8.GetString(plain).TrimEnd('\0'));
                            var reqIp = reqJson.RootElement.TryGetProperty("P2P_IP", out var rip) ? rip.GetString() ?? "" : "";
                            var reqPort = reqJson.RootElement.TryGetProperty("P2P_PORT", out var rpt) ? rpt.GetUInt16() : (ushort)0;
                            var listener = BindListener(localIp);
                            listeners.Add(listener);
                            var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
                            var reply = Wire.BuildP2PReply(localIp, port);
                            await SendChannelAsync(new ChannelHeader(header.Type, 16, header.Seq, 1, 0), reply).ConfigureAwait(false);
                            _log?.Invoke($"[接收] P2P 应答 {localIp}:{port}（请求 {reqIp}:{reqPort}）");
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    var socket = await listener.AcceptSocketAsync(ct).ConfigureAwait(false);
                                    var ch = TcpChannel.FromAccepted(socket, control.PeerIp);
                                    await StartByteChannelAsync(ch).ConfigureAwait(false);
                                }
                                catch (Exception ex) { _log?.Invoke($"[接收] 预览通道：{ex.Message}"); }
                            }, ct);
                            // Some HarmonyOS builds expect the receiver to connect
                            // back to the P2P endpoint carried in the request.
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    await Task.Delay(700, ct).ConfigureAwait(false);
                                    if (byteStarted != 0 || !Wire.IsPrivateIpv4(reqIp) || reqPort == 0) return;
                                    _log?.Invoke($"[接收] 反向连接预览通道 {reqIp}:{reqPort}");
                                    var ch = await TcpChannel.ConnectAsync(reqIp, reqPort, TimeSpan.FromSeconds(3), null, ct).ConfigureAwait(false);
                                    await StartByteChannelAsync(ch).ConfigureAwait(false);
                                }
                                catch (Exception ex) { _log?.Invoke($"[接收] 反向预览连接失败：{ex.Message}"); }
                            }, ct);
                            continue;
                        }

                        if (header.Type == Wire.ChannelBytes && header.Sub == 17 && header.Flags == 0)
                        {
                            var json = JsonDocument.Parse(Encoding.UTF8.GetString(plain).TrimEnd('\0'));
                            var keyB64 = json.RootElement.TryGetProperty("SESSION_KEY", out var k) ? k.GetString() : null;
                            var fkey = keyB64 == null ? null : Convert.FromBase64String(keyB64);
                            if (fkey == null || fkey.Length != 32) throw new ProtocolException("文件通道密钥异常");
                            var listener = BindListener(localIp);
                            listeners.Add(listener);
                            var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
                            var replyJson = $$"""{"MY_CHANNEL_ID":1,"P2P_PORT":{{port}},"MY_IP":"{{localIp}}","CODE":1538,"STREAM_TYPE":255,"PKG_NAME":"{{ShareProtocol.PackageName}}","BUSINESS_TYPE":3,"API_VERSION":0,"TRANS_CAPABILITY":0,"UDP_CHANNEL_CAPABILITY":0}""";
                            await SendChannelAsync(new ChannelHeader(header.Type, 17, header.Seq, 1, 0),
                                Encoding.UTF8.GetBytes(replyJson + "\0")).ConfigureAwait(false);
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    var socket = await listener.AcceptSocketAsync(ct).ConfigureAwait(false);
                                    var ch = TcpChannel.FromAccepted(socket, control.PeerIp);
                                    ch.Label = "file#1";
                                    fileChannel = ch;
                                    await FileLoopAsync(ch, fkey!, sessionKey, state,
                                        () => previewAcked, SendEncryptedAsync,
                                        async pkt => { await WriteLockedAsync(ch, byteLock, pkt, ct).ConfigureAwait(false); },
                                        ct).ConfigureAwait(false);
                                }
                                catch (Exception ex) { _log?.Invoke($"[接收] 文件通道：{ex.Message}"); }
                            }, ct);
                            continue;
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        if (control.CloseReason == "eof") break;
                        _log?.Invoke($"[接收] 控制通道：{ex.Message}");
                    }
                }
            }, ct);

            // progress heartbeat and completion
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(30);
            while (!ct.IsCancellationRequested && !state.Completed)
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
                if (state.Failed != null) break;
                if (state.CancelRequested) break;
                if (DateTimeOffset.UtcNow > deadline) { state.Fail("接收超时"); break; }
                if (state.IdleElapsed > _options.IdleTimeout)
                {
                    state.Fail($"传输中断：{_options.IdleTimeout.TotalSeconds:F0} 秒没有收到数据");
                    break;
                }
                if (previewAcked && byteChannel != null && (DateTimeOffset.UtcNow - lastProgress).TotalSeconds >= 1)
                {
                    lastProgress = DateTimeOffset.UtcNow;
                    try
                    {
                        var pct = state.TotalBytes <= 0 ? 0 : state.Bytes * 100.0 / state.TotalBytes;
                        if (pct > 100) pct = 100;
                        var body = Wire.Tlv(1, Wire.Tlv(9, Encoding.UTF8.GetBytes($"dfileRecvPercent#{pct:F6}")));
                        var env = Wire.SealEncryptedEnvelope(_identity.DeviceHashAscii, sessionKey, body);
                        var pkt = Wire.BuildBytesFrame(byteKey, env, byteSeq++);
                        await WriteLockedAsync(byteChannel, byteLock, pkt, ct).ConfigureAwait(false);
                    }
                    catch { }
                }
            }

            stopped = true;
            try { await controlTask.ConfigureAwait(false); } catch { }
            Completed?.Invoke(new ReceiveOutcome(control.PeerIp, peerFingerprint, state.FilesDone,
                state.Bytes, state.Completed && state.Failed == null, state.Failed, state.SavedPaths, destination));
            if (state.Failed != null) throw new ProtocolException(state.Failed);
            if (state.CancelRequested) throw new OperationCanceledException("已取消接收");
            if (!state.Completed) throw new ProtocolException("接收未完成");
        }
        finally
        {
            foreach (var l in listeners) { try { l.Stop(); } catch { } }
            try { byteChannel?.Dispose(); } catch { }
            try { fileChannel?.Dispose(); } catch { }
            control.Dispose();
        }
    }

    private static async Task WriteLockedAsync(TcpChannel ch, SemaphoreSlim gate, byte[] data, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { await ch.WriteAsync(data, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private static TcpListener BindListener(string localIp)
    {
        try
        {
            var l = new TcpListener(IPAddress.Parse(localIp), 0);
            l.Start(4);
            return l;
        }
        catch
        {
            var l = new TcpListener(IPAddress.Any, 0);
            l.Start(4);
            return l;
        }
    }

    private static async Task SendMetaAsync(byte[] sessionKey, string name, string nodeId, bool apple,
        Func<ChannelHeader, byte[], Task> send)
    {
        var seq = BitConverter.ToUInt64(Crypto.RandomBytes(8));
        var meta = Wire.BuildMetaInfo(name, nodeId, apple);
        await send(new ChannelHeader(Wire.PeerMetaFrame, 5, seq, 0, 0), meta).ConfigureAwait(false);
        await send(new ChannelHeader(Wire.PeerMetaAckFrame, 5, seq, 0, 0), Wire.PeerMetaAck).ConfigureAwait(false);
    }

    private async Task ByteLoopAsync(TcpChannel ch, byte[] sessionKey, ReceiveState state, bool apple,
        Func<byte[]> getKey, Action<byte[]> setKey,
        Func<Task> onPreview, Func<byte[], Task> sendRaw,
        Func<bool> previewAcked, Func<uint> nextSeq,
        Func<byte[], Task> sendEncrypted, CancellationToken ct)
    {
        byte[]? key = null;
        var errors = 0;
        _log?.Invoke("[接收] 预览通道已接入");
        while (!ct.IsCancellationRequested && !state.Completed)
        {
            try
            {
                if (key == null)
                {
                    var inner = await ch.ReadInnerFrameAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                    var (header, plain) = Wire.ParseInnerChannelFrame(inner, sessionKey);
                    _log?.Invoke($"[接收] 预览握手帧 type=0x{header.Type:X8} flags=0x{header.Flags:X} len={plain.Length}");
                    using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(plain).TrimEnd('\0'));
                    var keyB64 = doc.RootElement.GetProperty("SESSION_KEY").GetString() ?? "";
                    key = Convert.FromBase64String(keyB64);
                    if (key.Length != 32) throw new ProtocolException("预览通道密钥长度异常");
                    setKey(key);
                    var node = Crypto.HexLower(Crypto.Sha256(state.DeviceHash));
                    var ackBody = Wire.BuildByteHandshakeAck(ShareProtocol.PackageName, node, apple);
                    var ack = Wire.BuildInnerChannelFrame(sessionKey,
                        new ChannelHeader(header.Type, 6, header.Seq, header.Flags | 1, 0), ackBody);
                    await ch.WriteAsync(ack, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                    _log?.Invoke("[接收] 预览握手已应答");
                    continue;
                }

                var b = await ch.TryReadBytesFrameAsync(TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false);
                if (b == null) continue;
                var (seq, plainBytes) = Wire.ParseBytesFrame(b, key);
                _log?.Invoke($"[接收] 预览帧 seq={seq} len={plainBytes.Length}");
                var env = Wire.Frame(9, 0, 0, plainBytes);
                var body = Wire.OpenEncryptedEnvelope(env, sessionKey, out _);
                try
                {
                    var tags = Wire.ReadTlv(body).Select(x => $"{x.Tag}:{x.Value.Length}");
                    _log?.Invoke($"[接收] 预览 TLV {string.Join(",", tags)}");
                }
                catch { }
                if (!previewAcked())
                {
                    await onPreview().ConfigureAwait(false);
                    _log?.Invoke("[接收] 已回 previewOK");
                }
                errors = 0;
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                errors++;
                _log?.Invoke($"[接收] 预览通道异常 #{errors}: {ex.Message}");
                if (errors >= 8) { _log?.Invoke($"[接收] 预览通道关闭：{ex.Message}"); break; }
            }
        }
    }

    private async Task FileLoopAsync(TcpChannel ch, byte[] fileKey, byte[] sessionKey, ReceiveState state,
        Func<bool> previewAcked, Func<byte[], Task> sendEncrypted, Func<byte[], Task> sendRaw,
        CancellationToken ct)
    {
        DfileCipher cipher = DfileCipher.Aes128Gcm;
        var settingsSeen = false;
        var headerSeen = false;
        var manifestCount = 0;
        ushort transaction = 0;
        var expected = new Dictionary<ushort, ManifestEntry>();
        var done = new HashSet<ushort>();
        var doneSent = false;
        DateTimeOffset? doneAt = null;
        var lastData = DateTimeOffset.UtcNow;

        async Task SendDoneAsync()
        {
            var ids = done.OrderBy(x => x).ToArray();
            var donePkt = Wire.DfilePacket(6, 0, 0, transaction, IdsBytes(ids));
            await ch.WriteAsync(Wire.DfileSealControl(fileKey, donePkt, cipher, UnixMicros()),
                TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            doneSent = true;
            doneAt = DateTimeOffset.UtcNow;
        }

        void ResetTransaction()
        {
            expected.Clear();
            done.Clear();
            headerSeen = false;
            doneSent = false;
            doneAt = null;
            manifestCount = 0;
            transaction = 0;
            state.BeginTransaction();
        }

        while (!ct.IsCancellationRequested && !state.Completed)
        {
            var frame = await ch.TryReadDfileAsync(TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false);
            if (frame == null)
            {
                if (ch.CloseReason == "eof")
                {
                    if (state.Completed) break;
                    throw new EndOfStreamException("手机关闭了文件通道");
                }
                if (doneSent && doneAt.HasValue && (DateTimeOffset.UtcNow - doneAt.Value) > TimeSpan.FromSeconds(2))
                {
                    if (state.FilesDone >= state.ExpectedTotal) { state.Complete(); break; }
                    ResetTransaction();
                }
                if (state.IdleElapsed > TimeSpan.FromSeconds(90)) throw new TimeoutException("文件通道长时间无数据");
                continue;
            }
            var header = Wire.ParseDfileHeader(frame);
            var payload = frame[8..(8 + header.Size)];
            if (header.Kind != 4)
                _log?.Invoke($"[接收] DFile kind={header.Kind} flags={header.Flags} trans={header.Transaction} size={header.Size}");
            switch (header.Kind)
            {
                case 8 when !settingsSeen:
                {
                    var peerCaps = Wire.SettingsCipherCaps(payload);
                    cipher = Wire.NegotiateCipher(peerCaps);
                    var mine = Wire.BuildSettings(true, 1472, (uint)_options.ReceiveChunkLimit,
                        phoneProfile: false, Wire.OurCipherCaps);
                    await ch.WriteAsync(mine, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                    await ch.WriteAsync(Wire.BuildCongest(), TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                    settingsSeen = true;
                    _log?.Invoke($"[接收] DFile 设置完成，密码 {cipher}");
                    break;
                }
                case 11:
                    break;
                case 1 when settingsSeen:
                {
                    var inner = Wire.DfileOpenControl(fileKey, header, payload, cipher);
                    var (added, count) = MergeManifest(expected, inner);
                    manifestCount = count;
                    transaction = header.Transaction;
                    headerSeen = true;
                    if (expected.Count >= manifestCount && manifestCount > 0)
                    {
                        var ids = expected.Keys.OrderBy(x => x).ToArray();
                        var ack = Wire.DfilePacket(2, 0, 0, transaction, IdsBytes(ids));
                        await ch.WriteAsync(Wire.DfileSealControl(fileKey, ack, cipher, UnixMicros()),
                            TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                        state.SetTotal(manifestCount, expected.Values.Sum(e => (long)e.Size));
                        _log?.Invoke($"[接收] 清单确认：{manifestCount} 个文件，{state.TotalBytes / 1048576.0:F1} MB");                        foreach (var entry in expected.Values.Where(e => e.Size == 0 && !done.Contains(e.Id)).ToList())
                        {
                            state.CreateEmpty(entry);
                            done.Add(entry.Id);
                        }
                        if (done.Count >= expected.Count) await SendDoneAsync().ConfigureAwait(false);
                    }
                    break;
                }
                case 4 when headerSeen:
                {
                    lastData = DateTimeOffset.UtcNow;
                    state.Touch();
                    var (fid, seq, content) = Wire.ParseDataBlock(fileKey, payload, cipher);
                    if (!expected.TryGetValue(fid, out var entry))
                        throw new ProtocolException($"收到未声明文件 id={fid}");
                    state.WriteChunk(entry, fid, seq, content, header.Flags == 3);
                    _progress?.Invoke(new ReceiveProgress(state.Bytes, state.TotalBytes,
                        state.SpeedMBps, entry.DisplayName, state.FilesDone, state.ManifestCount, null));
                    if (header.Flags == 3)
                    {
                        done.Add(fid);
                        if (done.Count >= expected.Count && !doneSent)
                            await SendDoneAsync().ConfigureAwait(false);
                    }
                    break;
                }
                case 6:
                {
                    // Sender-side DONE (rare for a phone receiver path); ack it.
                    var ack = Wire.DfilePacket(7, 0, 0, header.Transaction, Array.Empty<byte>());
                    await ch.WriteAsync(Wire.DfileSealControl(fileKey, ack, cipher, UnixMicros()),
                        TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                    break;
                }
                case 7:
                    if (doneSent)
                    {
                        if (state.FilesDone >= state.ExpectedTotal || state.ExpectedTotal == 0)
                        {
                            // Keep the file channel open briefly so the sender's
                            // final DONE_ACK burst does not hit a reset.
                            await Task.Delay(800, ct).ConfigureAwait(false);
                            state.Complete();
                            _log?.Invoke($"[接收] 完成：{state.FilesDone} 个文件，{state.Bytes / 1048576.0:F1} MB");
                        }
                        else
                        {
                            ResetTransaction();
                        }
                    }
                    break;
                case 9:
                    throw new ProtocolException("手机中止了本次传输");
                case 13:
                    await Task.Delay(50, ct).ConfigureAwait(false);
                    break;
                case 5:
                    break;
            }
        }
    }

    private static (int Added, int Count) MergeManifest(Dictionary<ushort, ManifestEntry> expected, byte[] inner)
    {
        if (inner.Length < 10) return (0, 0);
        var count = inner[8] << 8 | inner[9];
        var off = 10;
        var added = 0;
        while (off + 12 <= inner.Length)
        {
            var id = (ushort)(inner[off] << 8 | inner[off + 1]);
            var size = 0UL;
            for (var i = 0; i < 8; i++) size = (size << 8) | inner[off + 2 + i];
            var nameLen = inner[off + 10] << 8 | inner[off + 11];
            off += 12;
            if (off + nameLen > inner.Length) break;
            var name = Encoding.UTF8.GetString(inner, off, nameLen);
            off += nameLen;
            if (expected.TryGetValue(id, out var old))
            {
                if (old.Size == 0 && size == 0) continue;
                continue;
            }
            expected[id] = new ManifestEntry(id, (long)size, name);
            added++;
        }
        return (added, count);
    }

    private static byte[] IdsBytes(IEnumerable<ushort> ids)
    {
        var list = ids.ToArray();
        var b = new byte[list.Length * 2];
        for (var i = 0; i < list.Length; i++)
        {
            b[i * 2] = (byte)(list[i] >> 8);
            b[i * 2 + 1] = (byte)list[i];
        }
        return b;
    }

    private static long UnixMicros() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;

    public async ValueTask DisposeAsync()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        if (_acceptTask != null) try { await _acceptTask.ConfigureAwait(false); } catch { }
        _cts?.Dispose();
    }
}

public sealed record ManifestEntry(ushort Id, long Size, string RawName)
{
    public string DisplayName => Path.GetFileName(RawName.Replace('\\', '/'));
}

/// <summary>Thread-safe receiver state: manifest, partial files, byte counts.</summary>
internal sealed class ReceiveState
{
    private readonly DeviceIdentity _identity;
    private readonly ShareReceiverOptions _options;
    private readonly byte[] _sessionKey;
    private readonly object _gate = new();
    private readonly Dictionary<ushort, FileSlot> _slots = new();
    private DateTimeOffset _lastActivity = DateTimeOffset.UtcNow;
    private DateTimeOffset _started = DateTimeOffset.UtcNow;
    private long _bytes;
    private volatile bool _completed;
    private volatile bool _cancel;
    private string? _failed;
    private int _manifestCount;

    public ReceiveState(DeviceIdentity identity, ShareReceiverOptions options, byte[] sessionKey,
        string peerFingerprint, string peerIp, int expectedTotal, string destination)
    {
        _identity = identity;
        _options = options;
        _sessionKey = sessionKey;
        PeerFingerprint = peerFingerprint;
        PeerIp = peerIp;
        ExpectedTotal = expectedTotal;
        _destination = destination;
    }

    private readonly string _destination;

    public string PeerFingerprint { get; }
    public string PeerIp { get; }
    public int ExpectedTotal { get; }
    public byte[] DeviceHash => _identity.DeviceHashAscii;
    public long Bytes => Interlocked.Read(ref _bytes);
    public long TotalBytes { get; private set; }
    public int ManifestCount => _manifestCount;
    public int FilesDone { get; private set; }
    public List<string> SavedPaths { get; } = new();
    public bool Completed => _completed;
    public bool CancelRequested => _cancel;
    public string? Failed => _failed;
    public TimeSpan IdleElapsed { get { lock (_gate) return DateTimeOffset.UtcNow - _lastActivity; } }
    public double SpeedMBps
    {
        get
        {
            var secs = Math.Max(0.2, (DateTimeOffset.UtcNow - _started).TotalSeconds);
            return Bytes / 1048576.0 / secs;
        }
    }

    public void Touch() { lock (_gate) _lastActivity = DateTimeOffset.UtcNow; }
    public void SetTotal(int count, long total) { lock (_gate) { _manifestCount = count; TotalBytes = total; } }
    public void Cancel() => _cancel = true;
    public void Fail(string reason) => _failed = reason;
    public void Complete() => _completed = true;

    public void CreateEmpty(ManifestEntry entry)
    {
        lock (_gate)
        {
            var path = SafePaths.UniquePath(_destination, entry.RawName);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (File.Create(path)) { }
            SavedPaths.Add(path);
            FilesDone++;
            _lastActivity = DateTimeOffset.UtcNow;
        }
    }

    public void BeginTransaction()
    {
        lock (_gate) { _slots.Clear(); _manifestCount = 0; }
    }

    public void WriteChunk(ManifestEntry entry, ushort id, uint seq, byte[] content, bool last)
    {
        lock (_gate)
        {
            if (!_slots.TryGetValue(id, out var slot))
            {
                slot = new FileSlot(_destination, entry);
                _slots[id] = slot;
            }
            slot.Write(seq, content, last);
            Interlocked.Add(ref _bytes, content.Length);
            _lastActivity = DateTimeOffset.UtcNow;
            if (last) { slot.CommitFinal(); SavedPaths.Add(slot.FinalPath); FilesDone++; }
        }
    }
}

internal sealed class FileSlot
{
    private string _finalPath;
    private readonly string _partPath;
    private readonly FileStream _stream;
    private readonly long _declared;
    private long _written;
    private uint _expectedSeq;

    public FileSlot(string root, ManifestEntry entry)
    {
        _finalPath = SafePaths.UniquePath(root, entry.RawName);
        _partPath = _finalPath + ".huaweishare.part";
        _declared = entry.Size;
        Directory.CreateDirectory(Path.GetDirectoryName(_finalPath)!);
        _stream = new FileStream(_partPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20,
            FileOptions.SequentialScan);
    }

    public void Write(uint seq, byte[] content, bool last)
    {
        if (seq != _expectedSeq) throw new InvalidDataException($"文件 {Path.GetFileName(_finalPath)} 序号不连续");
        _expectedSeq++;
        _stream.Write(content);
        _written += content.Length;
    }

    public void CommitFinal()
    {
        _stream.Flush(true);
        _stream.Dispose();
        if (_written != _declared)
            throw new InvalidDataException($"文件 {Path.GetFileName(_finalPath)} 不完整（{_written}/{_declared} 字节）");
        if (File.Exists(_finalPath)) _finalPath = SafePaths.UniquePath(Path.GetDirectoryName(_finalPath)!, Path.GetFileName(_finalPath));
        File.Move(_partPath, _finalPath);
    }

    public long Written => _written;
    public string FinalPath => _finalPath;
}

internal static class SafePaths
{
    private static readonly char[] Invalid = Path.GetInvalidFileNameChars();
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON","PRN","AUX","NUL","COM1","COM2","COM3","COM4","COM5","COM6","COM7","COM8","COM9",
        "LPT1","LPT2","LPT3","LPT4","LPT5","LPT6","LPT7","LPT8","LPT9"
    };

    public static string UniquePath(string rootDir, string relative)
    {
        var segments = SafeSegments(relative);
        if (segments.Count == 0) segments.Add("received.bin");
        var name = segments[^1];
        var dir = Path.Combine(new[] { rootDir }.Concat(segments.Take(segments.Count - 1)).ToArray());
        Directory.CreateDirectory(dir);
        var candidate = Path.Combine(dir, name);
        if (!File.Exists(candidate) && !File.Exists(candidate + ".huaweishare.part")) return candidate;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var i = 1; i < 10000; i++)
        {
            candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate) && !File.Exists(candidate + ".huaweishare.part")) return candidate;
        }
        return Path.Combine(dir, $"{stem}-{Guid.NewGuid():N}{ext}");
    }

    public static List<string> SafeSegments(string relative)
    {
        var result = new List<string>();
        foreach (var raw in relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw is "." or "..") continue;
            var name = raw.Trim();
            if (name.Length == 0) continue;
            foreach (var c in Invalid) name = name.Replace(c, '_');
            name = name.TrimEnd('.', ' ');
            if (name.Length == 0) continue;
            var stem = Path.GetFileNameWithoutExtension(name);
            if (Reserved.Contains(stem)) name = "_" + name;
            if (name.Length > 120) name = name[..120];
            result.Add(name);
        }
        return result;
    }
}
