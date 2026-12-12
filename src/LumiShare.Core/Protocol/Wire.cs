using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace LumiShare.Core.Protocol;

public readonly record struct FrameHeader(uint Magic, uint Module, ulong Sequence, uint Flags, uint Length);
public readonly record struct ChannelHeader(uint Type, uint Sub, ulong Seq, uint Flags, uint Length);
public readonly record struct DfileHeader(byte Kind, byte Flags, ushort Session, ushort Transaction, ushort Size);

public enum DfileCipher
{
    Clear,
    Aes128Gcm,
    ChaCha20Poly1305,
}

public static class Wire
{
    public const uint FrameMagic = 0xBABEFACE;
    public const int FrameHeaderSize = 24;
    public const uint EnvelopeModule = 9;
    public const uint ChannelModule = 21;
    public const uint BytesMagic = 0xBABEFACE;

    public const uint PeerMetaFrame = 0xFFFF0002;
    public const uint ChannelBytes = 0xFFFF0004;
    public const uint PeerMetaAckFrame = 0xFFFF0008;

    public static readonly byte[] PeerMetaAck = "META_DEVICE_INFO_ACK\0"u8.ToArray();

    public const uint CipherClear = 0x1;
    public const uint CipherChaCha = 0x2;
    public const uint CipherAes = 0x4;
    public const uint OurCipherCaps = CipherClear | CipherChaCha | CipherAes;

    public const int MaxFramePayload = 65536;
    public const int MaxEnvelope = 16 * 1024 * 1024;
    public const int DframeOverhead = 50;
    public const int DfileMaxContent = ushort.MaxValue - DframeOverhead;
    public const int MaxManifestEntries = 4096;

    // ---------------------------------------------------------------- varint

    /// <summary>Huawei's varint: low 7 bits, final byte has bit 0x80 set.</summary>
    public static byte[] Varint(ulong value)
    {
        if (value > (1UL << 28) - 1) throw new ArgumentOutOfRangeException(nameof(value));
        var outp = new List<byte>(4);
        var v = value;
        while (v >= 128)
        {
            outp.Add((byte)(v & 0x7F));
            v >>= 7;
        }
        outp.Add((byte)(v | 0x80));
        return outp.ToArray();
    }

    public static ulong ReadVarint(ReadOnlySpan<byte> data, ref int offset)
    {
        ulong acc = 0;
        var shift = 0;
        while (shift < 28)
        {
            if (offset >= data.Length) throw new InvalidDataException("truncated varint");
            var b = data[offset++];
            acc |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) != 0) return acc;
            shift += 7;
        }
        throw new InvalidDataException("bad varint");
    }

    // ------------------------------------------------------------------ TLV

    public static byte[] Tlv(ulong tag, ReadOnlySpan<byte> value)
    {
        var t = Varint(tag);
        var l = Varint((ulong)value.Length);
        var outp = new byte[t.Length + l.Length + value.Length];
        t.CopyTo(outp, 0);
        l.CopyTo(outp, t.Length);
        value.CopyTo(outp.AsSpan(t.Length + l.Length));
        return outp;
    }

    public static List<(ulong Tag, byte[] Value)> ReadTlv(ReadOnlySpan<byte> data, int maxItems = 64)
    {
        var list = new List<(ulong, byte[])>();
        var off = 0;
        while (off < data.Length)
        {
            if (list.Count >= maxItems) throw new InvalidDataException("too many TLV items");
            var tag = ReadVarint(data, ref off);
            var len = checked((int)ReadVarint(data, ref off));
            if (len < 0 || off + len > data.Length) throw new InvalidDataException("truncated TLV");
            list.Add((tag, data.Slice(off, len).ToArray()));
            off += len;
        }
        return list;
    }

    public static byte[]? TlvGet(ReadOnlySpan<byte> data, ulong tag)
    {
        foreach (var (t, v) in ReadTlv(data))
            if (t == tag) return v;
        return null;
    }

    // --------------------------------------------------------- basic frames

    public static byte[] Frame(uint module, ulong sequence, uint flags, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxEnvelope) throw new ArgumentOutOfRangeException(nameof(payload));
        var outp = new byte[FrameHeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(0), FrameMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(4), module);
        BinaryPrimitives.WriteUInt64LittleEndian(outp.AsSpan(8), sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(16), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(20), (uint)payload.Length);
        payload.CopyTo(outp.AsSpan(FrameHeaderSize));
        return outp;
    }

    public static FrameHeader ParseFrameHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < FrameHeaderSize) throw new InvalidDataException("short frame");
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (magic != FrameMagic) throw new InvalidDataException("bad frame magic");
        var module = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        var seq = BinaryPrimitives.ReadUInt64LittleEndian(data[8..]);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]);
        var len = BinaryPrimitives.ReadUInt32LittleEndian(data[20..]);
        if (len > MaxEnvelope) throw new InvalidDataException("frame too large");
        return new FrameHeader(magic, module, seq, flags, len);
    }

    public static FrameHeader ParseFrame(ReadOnlySpan<byte> data)
    {
        var header = ParseFrameHeader(data);
        if (data.Length < FrameHeaderSize + header.Length) throw new InvalidDataException("truncated frame");
        return header;
    }

    // ------------------------------------------------------------- envelope

    public static byte[] SealEnvelope(ReadOnlySpan<byte> deviceHashAscii, byte mode,
        ReadOnlySpan<byte> meta, ReadOnlySpan<byte> payload)
    {
        using var ms = new MemoryStream(64 + meta.Length + payload.Length);
        ms.Write(deviceHashAscii);
        ms.Write(Varint(1));
        ms.Write(Varint(101));
        ms.Write(Varint(mode));
        ms.Write(Varint((ulong)meta.Length));
        ms.Write(meta);
        ms.Write(Varint((ulong)payload.Length));
        ms.Write(payload);
        return ms.ToArray();
    }

    public static (byte Mode, byte[] Payload) OpenEnvelope(ReadOnlySpan<byte> framePayload)
    {
        if (framePayload.Length < 16 + 8) throw new InvalidDataException("short envelope");
        var off = 16;
        var magic = ReadVarint(framePayload, ref off);
        var version = ReadVarint(framePayload, ref off);
        var mode = ReadVarint(framePayload, ref off);
        var metaLen = checked((int)ReadVarint(framePayload, ref off));
        if (magic != 1 || version != 101) throw new InvalidDataException("bad envelope");
        if (off + metaLen > framePayload.Length) throw new InvalidDataException("bad envelope meta");
        off += metaLen;
        var size = checked((int)ReadVarint(framePayload, ref off));
        if (off + size != framePayload.Length) throw new InvalidDataException("bad envelope size");
        return ((byte)mode, framePayload.Slice(off, size).ToArray());
    }

    public static byte? EnvelopeMode(ReadOnlySpan<byte> wireFrame)
    {
        if (wireFrame.Length < FrameHeaderSize + 20) return null;
        if (BinaryPrimitives.ReadUInt32LittleEndian(wireFrame[4..]) != EnvelopeModule) return null;
        try
        {
            var payload = wireFrame[FrameHeaderSize..];
            var off = 16;
            var magic = ReadVarint(payload, ref off);
            var version = ReadVarint(payload, ref off);
            var mode = ReadVarint(payload, ref off);
            if (magic != 1 || version != 101) return null;
            return (byte)mode;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>mode 2 envelope carrying an AES-GCM(16-byte nonce) ciphertext.</summary>
    public static byte[] SealEncryptedEnvelope(ReadOnlySpan<byte> deviceHashAscii, ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> body)
    {
        var nonce = Crypto.RandomBytes(16);
        var meta = Tlv(1, nonce);
        var sealedData = Crypto.AesGcmEncrypt(key, nonce, body);
        return SealEnvelope(deviceHashAscii, 2, meta, sealedData);
    }

    public static byte[] OpenEncryptedEnvelope(ReadOnlySpan<byte> wireFrame, ReadOnlySpan<byte> key,
        out byte mode)
    {
        var (m, body) = OpenEnvelope(wireFrame[FrameHeaderSize..]);
        mode = m;
        if (m != 2) throw new InvalidDataException($"unexpected envelope mode {m}");
        var payload = wireFrame[FrameHeaderSize..];
        var off = 16;
        ReadVarint(payload, ref off);
        ReadVarint(payload, ref off);
        ReadVarint(payload, ref off);
        var metaLen = checked((int)ReadVarint(payload, ref off));
        var meta = payload.Slice(off, metaLen);
        var nonce = TlvGet(meta, 1) ?? throw new InvalidDataException("no nonce");
        return Crypto.AesGcmDecrypt(key, nonce, body);
    }

    // -------------------------------------------------------- channel frame

    public static byte[] BuildInnerChannelFrame(ReadOnlySpan<byte> key, ChannelHeader header,
        ReadOnlySpan<byte> plain)
    {
        var nonce = Crypto.RandomBytes(12);
        var sealedData = Crypto.AesGcmEncrypt(key, nonce, plain);
        var payloadLen = 12 + sealedData.Length;
        var outp = new byte[FrameHeaderSize + payloadLen];
        BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(0), header.Type);
        BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(4), header.Sub);
        BinaryPrimitives.WriteUInt64LittleEndian(outp.AsSpan(8), header.Seq);
        BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(16), header.Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(20), (uint)payloadLen);
        nonce.CopyTo(outp.AsSpan(24));
        sealedData.CopyTo(outp.AsSpan(36));
        return outp;
    }

    public static byte[] BuildChannelFrame(ReadOnlySpan<byte> key, ChannelHeader header,
        ReadOnlySpan<byte> plain, ulong outerSeq)
    {
        var inner = BuildInnerChannelFrame(key, header, plain);
        return Frame(ChannelModule, outerSeq, 0, inner);
    }

    public static (ChannelHeader Header, byte[] Plain) ParseChannelFrame(ReadOnlySpan<byte> wireFrame,
        ReadOnlySpan<byte> key)
    {
        var fh = ParseFrame(wireFrame);
        if (fh.Module != ChannelModule) throw new InvalidDataException("not a channel frame");
        if (fh.Length < FrameHeaderSize + 28) throw new InvalidDataException("short channel frame");
        var inner = wireFrame.Slice(FrameHeaderSize, (int)fh.Length);
        var header = new ChannelHeader(
            BinaryPrimitives.ReadUInt32LittleEndian(inner),
            BinaryPrimitives.ReadUInt32LittleEndian(inner[4..]),
            BinaryPrimitives.ReadUInt64LittleEndian(inner[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(inner[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(inner[20..]));
        if (header.Length != inner.Length - FrameHeaderSize) throw new InvalidDataException("bad channel length");
        var nonce = inner.Slice(FrameHeaderSize, 12);
        var sealedData = inner[(FrameHeaderSize + 12)..];
        return (header, Crypto.AesGcmDecrypt(key, nonce, sealedData));
    }

    public static (ChannelHeader Header, byte[] Plain) ParseInnerChannelFrame(ReadOnlySpan<byte> inner,
        ReadOnlySpan<byte> key)
    {
        if (inner.Length < FrameHeaderSize + 28) throw new InvalidDataException("short inner channel frame");
        var header = new ChannelHeader(
            BinaryPrimitives.ReadUInt32LittleEndian(inner),
            BinaryPrimitives.ReadUInt32LittleEndian(inner[4..]),
            BinaryPrimitives.ReadUInt64LittleEndian(inner[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(inner[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(inner[20..]));
        if (header.Length != inner.Length - FrameHeaderSize) throw new InvalidDataException("bad inner length");
        var nonce = inner.Slice(FrameHeaderSize, 12);
        var sealedData = inner[(FrameHeaderSize + 12)..];
        return (header, Crypto.AesGcmDecrypt(key, nonce, sealedData));
    }

    public static (ChannelHeader Header, byte[] Plain) ParseHeaderlessChannelFrame(ReadOnlySpan<byte> wireFrame,
        ReadOnlySpan<byte> key)
    {
        var fh = ParseFrame(wireFrame);
        if (fh.Module != ChannelModule) throw new InvalidDataException("not a channel frame");
        if (fh.Length < 12 + 17) throw new InvalidDataException("short headerless frame");
        var body = wireFrame.Slice(FrameHeaderSize, (int)fh.Length);
        var nonce = body[..12];
        var sealedData = body[12..];
        var plain = Crypto.AesGcmDecrypt(key, nonce, sealedData);
        return (new ChannelHeader(ChannelBytes, 16, 0, 0, (uint)plain.Length), plain);
    }

    // ---------------------------------------------------------- bytes frame

    public static byte[] BuildBytesFrame(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plain, uint sequence)
    {
        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(nonce, sequence);
        Crypto.RandomBytes(8).CopyTo(nonce, 4);
        var sealedData = Crypto.AesGcmEncrypt(key, nonce, plain);
        var payloadLen = 12 + sealedData.Length;
        var outp = new byte[16 + payloadLen];
        BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(0), BytesMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(4), sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(12), (uint)payloadLen);
        nonce.CopyTo(outp.AsSpan(16));
        sealedData.CopyTo(outp.AsSpan(28));
        return outp;
    }

    public static (uint Sequence, byte[] Plain) ParseBytesFrame(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> key)
    {
        if (frame.Length < 16 + 12 + 16) throw new InvalidDataException("short bytes frame");
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(frame);
        if (magic != BytesMagic) throw new InvalidDataException("bad bytes magic");
        var seq = BinaryPrimitives.ReadUInt32LittleEndian(frame[4..]);
        var size = BinaryPrimitives.ReadUInt32LittleEndian(frame[12..]);
        if (size < 28 || 16 + size > frame.Length) throw new InvalidDataException("bad bytes size");
        var nonce = frame.Slice(16, 12);
        var sealedData = frame.Slice(28, (int)size - 12);
        return (seq, Crypto.AesGcmDecrypt(key, nonce, sealedData));
    }

    // ----------------------------------------------------------- DFile wire

    public static byte[] DfilePacket(byte kind, byte flags, ushort session, ushort transaction,
        ReadOnlySpan<byte> payload)
    {
        var outp = new byte[8 + payload.Length];
        outp[0] = kind;
        outp[1] = flags;
        BinaryPrimitives.WriteUInt16BigEndian(outp.AsSpan(2), session);
        BinaryPrimitives.WriteUInt16BigEndian(outp.AsSpan(4), transaction);
        BinaryPrimitives.WriteUInt16BigEndian(outp.AsSpan(6), (ushort)payload.Length);
        payload.CopyTo(outp.AsSpan(8));
        return outp;
    }

    public static DfileHeader ParseDfileHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8) throw new InvalidDataException("short dfile header");
        var kind = data[0];
        if (kind < 1 || kind > 31) throw new InvalidDataException("bad dfile kind");
        return new DfileHeader(kind, data[1],
            BinaryPrimitives.ReadUInt16BigEndian(data[2..]),
            BinaryPrimitives.ReadUInt16BigEndian(data[4..]),
            BinaryPrimitives.ReadUInt16BigEndian(data[6..]));
    }

    public static byte[] DfileSealControl(ReadOnlySpan<byte> key, ReadOnlySpan<byte> packet,
        DfileCipher cipher, long stampMicros)
    {
        var header = ParseDfileHeader(packet);
        if (header.Size != packet.Length - 8) throw new InvalidDataException("bad packet size");
        if (cipher == DfileCipher.Clear) return packet.ToArray();

        var nonce = Crypto.RandomBytes(12);
        var plain = new byte[8 + packet.Length];
        BinaryPrimitives.WriteInt64BigEndian(plain, stampMicros);
        packet.CopyTo(plain.AsSpan(8));
        var sealedData = SealAead(key, nonce, plain, cipher);
        var outp = new byte[8 + sealedData.Length + 12];
        outp[0] = header.Kind;
        outp[1] = header.Flags;
        BinaryPrimitives.WriteUInt16BigEndian(outp.AsSpan(2), header.Session);
        BinaryPrimitives.WriteUInt16BigEndian(outp.AsSpan(4), header.Transaction);
        BinaryPrimitives.WriteUInt16BigEndian(outp.AsSpan(6), (ushort)(sealedData.Length + 12));
        sealedData.CopyTo(outp.AsSpan(8));
        nonce.CopyTo(outp.AsSpan(8 + sealedData.Length));
        return outp;
    }

    public static byte[] DfileOpenControl(ReadOnlySpan<byte> key, DfileHeader header,
        ReadOnlySpan<byte> payload, DfileCipher cipher)
    {
        if (cipher == DfileCipher.Clear)
        {
            var inner = ParseDfileHeader(payload);
            if (inner != header) throw new InvalidDataException("control header mismatch");
            return payload.ToArray();
        }

        if (payload.Length < 8 + 16 + 12) throw new InvalidDataException("short control");
        var split = payload.Length - 12;
        var nonce = payload[split..];
        var sealedData = payload[..split];
        var plain = OpenAead(key, nonce, sealedData, cipher);
        if (plain.Length < 16) throw new InvalidDataException("short control plain");
        var innerHeader = ParseDfileHeader(plain.AsSpan(8));
        if (innerHeader.Kind != header.Kind || innerHeader.Flags != header.Flags ||
            innerHeader.Session != header.Session || innerHeader.Transaction != header.Transaction ||
            innerHeader.Size != plain.Length - 16)
            throw new InvalidDataException("control header mismatch");
        return plain[8..];
    }

    public static byte[] BuildDataBlock(ReadOnlySpan<byte> key, ReadOnlySpan<byte> content,
        uint sequence, byte flags, ushort fileId, ushort transaction, DfileCipher cipher)
    {
        if (content.Length == 0 || content.Length > DfileMaxContent) throw new ArgumentOutOfRangeException(nameof(content));
        if (flags is not (0 or 1 or 3)) throw new ArgumentOutOfRangeException(nameof(flags));
        if (fileId == 0) throw new ArgumentOutOfRangeException(nameof(fileId));

        var nonce = Crypto.RandomBytes(12);
        var plain = new byte[8 + content.Length];
        BinaryPrimitives.WriteUInt16BigEndian(plain, fileId);
        BinaryPrimitives.WriteUInt32BigEndian(plain.AsSpan(2), sequence);
        BinaryPrimitives.WriteUInt16BigEndian(plain.AsSpan(6), transaction);
        content.CopyTo(plain.AsSpan(8));
        var sealedData = SealAead(key, nonce, plain, cipher);

        var payload = new byte[6 + sealedData.Length + 12];
        BinaryPrimitives.WriteUInt16BigEndian(payload, fileId);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(2), sequence);
        sealedData.CopyTo(payload.AsSpan(6));
        nonce.CopyTo(payload.AsSpan(6 + sealedData.Length));
        return DfilePacket(4, flags, 0, transaction, payload);
    }

    public static (ushort FileId, uint Sequence, byte[] Content) ParseDataBlock(ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> payload, DfileCipher cipher)
    {
        if (payload.Length < 6 + 16 + 12) throw new InvalidDataException("short data block");
        var fileId = BinaryPrimitives.ReadUInt16BigEndian(payload);
        var sequence = BinaryPrimitives.ReadUInt32BigEndian(payload[2..]);
        var rest = payload[6..];
        var split = rest.Length - 12;
        var nonce = rest[split..];
        var sealedData = rest[..split];
        var plain = OpenAead(key, nonce, sealedData, cipher);
        if (plain.Length < 8) throw new InvalidDataException("short data plain");
        var innerId = BinaryPrimitives.ReadUInt16BigEndian(plain);
        var innerSeq = BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(2));
        if (innerId != fileId || innerSeq != sequence) throw new InvalidDataException("data header mismatch");
        return (fileId, sequence, plain[8..]);
    }

    private static byte[] SealAead(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> plain, DfileCipher cipher) => cipher switch
    {
        DfileCipher.Aes128Gcm => Crypto.AesGcmEncrypt(key[..16], nonce, plain, Crypto.DFileAad),
        DfileCipher.ChaCha20Poly1305 => Crypto.ChaChaEncrypt(key[..32], nonce, plain, Crypto.DFileAad),
        _ => plain.ToArray(),
    };

    private static byte[] OpenAead(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> sealedData, DfileCipher cipher) => cipher switch
    {
        DfileCipher.Aes128Gcm => Crypto.AesGcmDecrypt(key[..16], nonce, sealedData, Crypto.DFileAad),
        DfileCipher.ChaCha20Poly1305 => Crypto.ChaChaDecrypt(key[..32], nonce, sealedData, Crypto.DFileAad),
        _ => sealedData.ToArray(),
    };

    public static DfileCipher NegotiateCipher(uint? peerCaps)
    {
        if (peerCaps is null) return DfileCipher.Aes128Gcm;
        var caps = peerCaps.Value;
        var hasAes = (caps & CipherAes) != 0;
        var hasChaCha = (caps & CipherChaCha) != 0;
        if (!hasAes && hasChaCha) return DfileCipher.ChaCha20Poly1305;
        if (hasAes) return DfileCipher.Aes128Gcm;
        if (hasChaCha) return DfileCipher.ChaCha20Poly1305;
        return DfileCipher.Clear;
    }

    public static uint? SettingsCipherCaps(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4) return null;
        var tail = payload[^4..];
        return payload.Length >= 103
            ? BinaryPrimitives.ReadUInt32LittleEndian(tail)
            : BinaryPrimitives.ReadUInt32BigEndian(tail);
    }

    /// <summary>
    /// Builds a DFile SETTINGS frame. "phoneProfile" is the byte-exact layout
    /// observed from a Huawei phone (103-byte payload); otherwise the normal
    /// 100-byte sender / receiver layout is used.
    /// </summary>
    public static byte[] BuildSettings(bool encryptHeaders, ushort mtu, uint dataFrameSize,
        bool phoneProfile, uint cipherCaps, string name = "unknown", bool senderBaseline = false)
    {
        var payload = new byte[phoneProfile ? 103 : 100];
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(0), mtu);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2), 2); // connection type
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4), 1); // version
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(8), 0); // abm
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(12), phoneProfile ? 0x40u : 0u);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(16), dataFrameSize);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(20),
            phoneProfile ? 0x36Cu : senderBaseline ? 0x144u : 0x100u);
        if (phoneProfile)
        {
            var nb = Encoding.UTF8.GetBytes(name);
            var n = Math.Min(nb.Length, 65);
            nb.AsSpan(0, n).CopyTo(payload.AsSpan(24));
            payload[89] = (byte)(encryptHeaders ? 1 : 0);
            payload[90] = 0;
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(91), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(95), 10);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(99), cipherCaps);
        }
        else
        {
            payload[91] = (byte)(encryptHeaders ? 1 : 0);
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(92), 0);
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(96), senderBaseline ? 1u : cipherCaps);
        }
        return DfilePacket(8, 0, 0, 0, payload);
    }

    public static byte[] BuildCongest()
    {
        var payload = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0), 0x1B0);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4), 0x1B0);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(8), 0xFFFFFFEA);
        return DfilePacket(11, 0, 0, 0, payload);
    }

    public static List<byte[]> BuildManifest(IReadOnlyList<(ushort Id, ulong Size, byte[] Name)> entries,
        ushort transaction)
    {
        if (entries.Count == 0 || entries.Count > MaxManifestEntries)
            throw new ArgumentException("invalid manifest entry count");
        const int budget = 1423;
        var frames = new List<byte[]>();
        var count = (ushort)entries.Count;
        var payload = new List<byte>(budget) { (byte)(count >> 8), (byte)count };
        var inFrame = 0;
        foreach (var (id, size, name) in entries)
        {
            if (id == 0 || name.Length == 0 || name.Length > 255)
                throw new ArgumentException("invalid manifest entry");
            var unit = new byte[12 + name.Length];
            BinaryPrimitives.WriteUInt16BigEndian(unit, id);
            BinaryPrimitives.WriteUInt64BigEndian(unit.AsSpan(2), size);
            BinaryPrimitives.WriteUInt16BigEndian(unit.AsSpan(10), (ushort)name.Length);
            name.CopyTo(unit.AsSpan(12));
            if (payload.Count + unit.Length > budget && inFrame > 0)
            {
                frames.Add(DfilePacket(1, 0, 0, transaction, payload.ToArray()));
                payload.Clear();
                payload.Add((byte)(count >> 8));
                payload.Add((byte)count);
                inFrame = 0;
            }
            if (payload.Count + unit.Length > budget)
                throw new ArgumentException("file name too long for manifest frame");
            payload.AddRange(unit);
            inFrame++;
        }
        if (inFrame > 0) frames.Add(DfilePacket(1, 0, 0, transaction, payload.ToArray()));
        return frames;
    }

    public static List<(ushort Id, ulong Size, string Name)> ParseManifest(ReadOnlySpan<byte> data,
        int maxEntries = MaxManifestEntries)
    {
        var list = new List<(ushort, ulong, string)>();
        if (data.Length < 2) return list;
        var off = 2;
        while (off + 12 <= data.Length && list.Count < maxEntries)
        {
            var id = BinaryPrimitives.ReadUInt16BigEndian(data[off..]);
            var size = BinaryPrimitives.ReadUInt64BigEndian(data[(off + 2)..]);
            var nameLen = BinaryPrimitives.ReadUInt16BigEndian(data[(off + 10)..]);
            off += 12;
            if (off + nameLen > data.Length) break;
            var name = Encoding.UTF8.GetString(data.Slice(off, nameLen));
            off += nameLen;
            list.Add((id, size, name));
        }
        return list;
    }

    public static byte[] BuildP2PReply(string localIp, ushort port)
    {
        var json = $$"""{"CODE":3,"P2P_IP":"{{localIp}}","P2P_PORT":{{port}},"PROTOCOL_TYPE":4}""";
        return Encoding.UTF8.GetBytes(json + "\0");
    }

    public static byte[] BuildByteHandshakeAck(string pkg, string nodeId, bool apple)
    {
        var json = apple
            ? $$"""{"API_VERSION":2,"CODE":1,"DEVICE_ID":"","MTU_SIZE":4194304,"PKG_NAME":"{{pkg}}","TRANS_CAPABILITY":0}"""
            : $$"""{"CODE":1,"API_VERSION":2,"MTU_SIZE":1048576,"DEVICE_ID":"{{nodeId}}","PKG_NAME":"{{pkg}}","TRANS_CAPABILITY":0,"AUTH_STATE":""}""";
        return Encoding.UTF8.GetBytes(json + "\0");
    }

    public static byte[] BuildMetaInfo(string displayName, string nodeId, bool apple)
    {
        var json = apple
            ? $$"""{"DEVICE_NAME":{{JsonSerializer.Serialize(displayName)}},"DEVICE_TYPE_ID":12,"FLAG":100,"META_AUTH_CAPA":1,"META_NODE_ID":"{{nodeId}}","TOKEN_ID":"0000000000000000000000000000000000000000000000000000000000000001"}"""
            : $$"""{"DEVICE_NAME":{{JsonSerializer.Serialize(displayName)}},"DEVICE_TYPE_ID":12,"META_NODE_ID":"{{nodeId}}","FLAG":100}""";
        return Encoding.UTF8.GetBytes(json);
    }

    public static byte[] BuildTag5Reply(string localIp)
    {
        using var ms = new MemoryStream();
        ms.Write(Tlv(1, ReadOnlySpan<byte>.Empty));
        ms.Write(Tlv(2, ReadOnlySpan<byte>.Empty));
        ms.Write(Tlv(3, "true"u8));
        if (!string.IsNullOrEmpty(localIp)) ms.Write(Tlv(4, Encoding.UTF8.GetBytes(localIp)));
        return Tlv(5, ms.ToArray());
    }

    public static bool IsPrivateIpv4(string ip)
    {
        if (!System.Net.IPAddress.TryParse(ip, out var addr)) return false;
        var o = addr.GetAddressBytes();
        if (o.Length != 4) return false;
        return o[0] == 10 || (o[0] == 172 && o[1] >= 16 && o[1] <= 31) ||
               (o[0] == 192 && o[1] == 168) || (o[0] == 169 && o[1] == 254) || o[0] == 127;
    }
}
