using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using LumiShare.Core.Protocol;

namespace LumiShare.Core.Transfer;

/// <summary>
/// A tuned TCP channel. Huawei Share multiplexes control, byte-preview and one
/// or more file channels over separate TCP connections; this type is the shared
/// framing transport for all of them.
/// </summary>
public sealed class TcpChannel : IDisposable
{
    private readonly Socket _socket;
    private readonly byte[] _header = new byte[Wire.FrameHeaderSize];

    public string PeerIp { get; }
    public string? LocalIp { get; }
    public ushort LocalPort { get; }
    public ushort RemotePort { get; }
    public string Label { get; set; } = "chan";
    public long BytesSent { get; private set; }
    public long BytesReceived { get; private set; }
    public DateTimeOffset OpenedAt { get; } = DateTimeOffset.UtcNow;
    public string CloseReason { get; private set; } = "open";

    private TcpChannel(Socket socket, string peerIp)
    {
        _socket = socket;
        PeerIp = peerIp;
        try
        {
            var local = (IPEndPoint?)socket.LocalEndPoint;
            var remote = (IPEndPoint?)socket.RemoteEndPoint;
            LocalIp = local?.Address.ToString();
            LocalPort = (ushort)(local?.Port ?? 0);
            RemotePort = (ushort)(remote?.Port ?? 0);
        }
        catch { }
        Tune(socket);
    }

    public static async Task<TcpChannel> ConnectAsync(string ip, ushort port, TimeSpan timeout,
        string? bindLocalIp = null, CancellationToken ct = default)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (!string.IsNullOrEmpty(bindLocalIp) && IPAddress.TryParse(bindLocalIp, out var local))
                socket.Bind(new IPEndPoint(local, 0));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Parse(ip), port), cts.Token).ConfigureAwait(false);
            return new TcpChannel(socket, ip);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static TcpChannel FromAccepted(Socket socket, string peerIp) => new(socket, peerIp);

    private static void Tune(Socket socket)
    {
        try { socket.NoDelay = true; } catch { }
        try { socket.SendBufferSize = 4 * 1024 * 1024; } catch { }
        try { socket.ReceiveBufferSize = 4 * 1024 * 1024; } catch { }
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            // Windows keepalive: 20s idle, 5s interval
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 20);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch { }
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> data, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var sent = 0;
        while (sent < data.Length)
        {
            var n = await _socket.SendAsync(data[sent..], SocketFlags.None, cts.Token).ConfigureAwait(false);
            if (n <= 0) throw new IOException("socket closed while writing");
            sent += n;
        }
        BytesSent += sent;
    }

    public async Task<byte[]> ReadExactAsync(int count, TimeSpan timeout, CancellationToken ct)
    {
        var buf = new byte[count];
        await ReadExactIntoAsync(buf, timeout, ct).ConfigureAwait(false);
        return buf;
    }

    public async Task ReadExactIntoAsync(Memory<byte> buffer, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await _socket.ReceiveAsync(buffer[read..], SocketFlags.None, cts.Token).ConfigureAwait(false);
            if (n <= 0)
            {
                CloseReason = "eof";
                throw new EndOfStreamException("peer closed the channel");
            }
            read += n;
            BytesReceived += n;
        }
    }

    /// <summary>Reads one 24-byte framed message; null on timeout.</summary>
    public async Task<byte[]?> TryReadFrameAsync(TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await ReadExactIntoAsync(_header, timeout, ct).ConfigureAwait(false);
            var h = Wire.ParseFrameHeader(_header);
            var total = checked((int)h.Length);
            var data = new byte[Wire.FrameHeaderSize + total];
            _header.CopyTo(data, 0);
            if (total > 0)
                await ReadExactIntoAsync(data.AsMemory(Wire.FrameHeaderSize), timeout, ct).ConfigureAwait(false);
            return data;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public async Task<byte[]> ReadFrameAsync(TimeSpan timeout, CancellationToken ct)
    {
        var f = await TryReadFrameAsync(timeout, ct).ConfigureAwait(false);
        if (f == null) throw new TimeoutException("timed out waiting for frame");
        return f;
    }

    /// <summary>Reads a raw 24-byte inner channel header + payload (BLE-style byte channel).</summary>
    public async Task<byte[]> ReadRawAsync(int count, TimeSpan timeout, CancellationToken ct) =>
        await ReadExactAsync(count, timeout, ct).ConfigureAwait(false);

    /// <summary>
    /// Reads a channel frame that was sent without the outer 24-byte SoftBus
    /// wrapper. Huawei's byte channel uses this layout on its own TCP socket.
    /// </summary>
    public async Task<byte[]> ReadInnerFrameAsync(TimeSpan timeout, CancellationToken ct)
    {
        var head = await ReadExactAsync(Wire.FrameHeaderSize, timeout, ct).ConfigureAwait(false);
        var len = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(20));
        if (len > 16 * 1024 * 1024) throw new InvalidDataException("inner frame too large");
        var data = new byte[Wire.FrameHeaderSize + len];
        head.CopyTo(data, 0);
        if (len > 0)
            await ReadExactIntoAsync(data.AsMemory(Wire.FrameHeaderSize), timeout, ct).ConfigureAwait(false);
        return data;
    }

    public async Task<byte[]?> TryReadDfileAsync(TimeSpan timeout, CancellationToken ct)
    {
        var head = new byte[8];
        try { await ReadExactIntoAsync(head, timeout, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
        var size = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(6));
        var total = 8 + size;
        var data = new byte[total];
        head.CopyTo(data, 0);
        if (size > 0)
            await ReadExactIntoAsync(data.AsMemory(8), timeout, ct).ConfigureAwait(false);
        return data;
    }

    public async Task<byte[]?> TryReadBytesFrameAsync(TimeSpan timeout, CancellationToken ct)
    {
        var head = new byte[16];
        try { await ReadExactIntoAsync(head, timeout, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
        var size = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12));
        if (size < 28 || size > 16 * 1024 * 1024) throw new InvalidDataException("bad bytes frame size");
        var data = new byte[16 + size];
        head.CopyTo(data, 0);
        await ReadExactIntoAsync(data.AsMemory(16), timeout, ct).ConfigureAwait(false);
        return data;
    }

    public void Shutdown()
    {
        try { _socket.Shutdown(SocketShutdown.Both); } catch { }
        try { _socket.Close(); } catch { }
        CloseReason = "shutdown";
    }

    public async Task GracefulCloseAsync(TimeSpan drain, CancellationToken ct)
    {
        CloseReason = "closed";
        try { _socket.Shutdown(SocketShutdown.Send); } catch { }
        try { _socket.Close(0); } catch { }
    }

    public void Dispose()
    {
        if (CloseReason == "open") CloseReason = "disposed";
        try { _socket.Dispose(); } catch { }
    }
}
