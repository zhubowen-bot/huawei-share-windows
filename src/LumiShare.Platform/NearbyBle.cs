using System.Text;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Parameters;

namespace LumiShare.Platform;

/// <summary>
/// Huawei Nearby BLE discovery wire format, recovered from Nearby.dll
/// (PCManager 14.0.7.310) static analysis:
///
/// - Advertisements travel as raw payloads: AdvA in manufacturer data
///   0x027D, AdvB/AdvC in FE35 service data. Three payloads are published
///   for discovery. Each serialized payload is at most 27 bytes.
/// - TLV encoding: one header byte (tag &lt;&lt; 5) | (len &amp; 0x1F), then value.
/// - AdvA header (official PC receiver mode, captured over the air):
///   [0x0E][0x50][0xF8][senderType][senderBID BE u16][receiverType]
///   [receiverBID BE u16][0x00][0x01], then optional TLV1 (account hash,
///   7 bytes), then TLV0 = deviceId (6 bytes, BT MAC encrypted below).
/// - AdvB: header 0x0F, TLV2 = nickName (UTF-8), TLV3 = btName (UTF-8).
/// - AdvC: header 0x1E, TLV7 = HMAC-SHA256(pubDER[0:16], pubDER)[0:20].
///
/// The dynamic AES (DoDynamicAesEnc / IotAuth::P2PAESEncrypt,
/// AES-128-CFB128) uses, verified byte-for-byte against the official
/// library and live captures on this machine:
///   rootKey[i] = b1[(i+14)%16] ^ b2[(i+11)%16] ^ b3[i]
///   hmac = HMAC-SHA256(rootKey, nonce); key = hmac[0:16], iv = hmac[16:32]
/// For the device summary the nonce is the base64-decoded global string
/// "P8lNNVJgEOyTILz+AHoeVQ==" (16 bytes, nonceLen = 16). KEY1/KEY2 are the
/// 32-char hex constants in Nearby.dll .rdata; KEY3 is Auth3 from
/// table3.key next to HiConnectivityService.exe (64 hex chars), loaded as
/// 32 raw bytes and hex-decoded again (as ASCII) inside GenerateRootKey.
/// See docs/跨网BLE.md for the remaining transport blocker (scan-response
/// pairing requires Intel vendor HCI, not available to unprivileged apps).
/// </summary>
public static class NearbyBle
{
    private const string Key1Hex = "02722AA7E390FB1E68995638F41D5AD7";
    private const string Key2Hex = "57F6B9D905EF238BA31438BEAD22A248";
    private const string Key3Hex64 = "3334433744304431414630383233313036393033413644414231433330333944";
    private const string GlobalB64 = "P8lNNVJgEOyTILz+AHoeVQ==";

    public const ushort CompanyId = 0x027D;

    private static readonly byte[] RootKey = ComputeRootKey();
    private static readonly byte[] GlobalNonce = Convert.FromBase64String(GlobalB64); // 16 bytes

    private static byte[] ComputeRootKey()
    {
        // GenerateRootKey (verified against Nearby.dll behavior): each input
        // buffer is hex-decoded to 16 bytes (b1, b2, b3), then
        //   root[i] = b1[(i+14)%16] ^ b2[(i+11)%16] ^ b3[i]
        // (the rotations come from its 5/11-byte memcpy split).
        // b3's source is the raw 32 bytes loaded from table3.key Auth3,
        // themselves treated as ASCII hex and decoded a second time.
        var b1 = Convert.FromHexString(Key1Hex);
        var b2 = Convert.FromHexString(Key2Hex);
        var raw3 = Convert.FromHexString(Key3Hex64); // 32 bytes
        Span<byte> b3 = stackalloc byte[16];
        for (int i = 0; i < 16; i++)
        {
            int hi = HexVal(raw3[i * 2]);
            int lo = HexVal(raw3[i * 2 + 1]);
            b3[i] = (byte)(((hi < 0 ? 0 : hi) << 4) | (lo < 0 ? 0 : lo));
        }
        var root = new byte[16];
        for (int i = 0; i < 16; i++)
            root[i] = (byte)(b1[(i + 14) % 16] ^ b2[(i + 11) % 16] ^ b3[i]);
        return root;
    }

    private static int HexVal(byte c) => c switch
    {
        >= (byte)'0' and <= (byte)'9' => c - (byte)'0',
        >= (byte)'A' and <= (byte)'F' => c - (byte)'A' + 10,
        >= (byte)'a' and <= (byte)'f' => c - (byte)'a' + 10,
        _ => -1,
    };

    // Summary nonce length (P2PEncryptSenderData.nonceLen), verified against
    // the official library: 16 (the full base64-decoded global string).
    private const int SummaryNonceLen = 16;

    private static byte[] AesCfb128(bool encrypt, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> data)
    {
        // AES-128-CFB128 (Nearby::IotAuth::AESEncryptCFBForLink):
        //   hmac = HMAC-SHA256(rootKey, nonce[0:nonceLen])
        //   key = hmac[0:16], iv = hmac[16:32]
        byte[] hmac;
        using (var h = new System.Security.Cryptography.HMACSHA256(RootKey))
            hmac = h.ComputeHash(nonce[..SummaryNonceLen].ToArray());
        var aes = new AesEngine();
        aes.Init(true, new KeyParameter(hmac.AsSpan(0, 16).ToArray()));
        var outBuf = new byte[data.Length];
        var feedback = new byte[16];
        hmac.AsSpan(16, 16).CopyTo(feedback); // IV = hmac[16:32]
        var streamBlock = new byte[16];
        for (int off = 0; off < data.Length; off += 16)
        {
            int n = Math.Min(16, data.Length - off);
            aes.ProcessBlock(feedback, 0, streamBlock, 0);
            for (int i = 0; i < n; i++)
                outBuf[off + i] = (byte)(data[off + i] ^ streamBlock[i]);
            if (encrypt)
                Array.Copy(outBuf, off, feedback, 0, n);
            else
                data.Slice(off, n).CopyTo(feedback.AsSpan(0, n));
            if (n < 16) break;
        }
        return outBuf;
    }

    /// <summary>Encrypts the 6-byte BT MAC (display order) into the AdvA deviceId value.</summary>
    public static byte[] EncryptDeviceId(ReadOnlySpan<byte> mac6DisplayOrder)
    {
        if (mac6DisplayOrder.Length != 6) throw new ArgumentException("need 6-byte MAC", nameof(mac6DisplayOrder));
        return AesCfb128(true, GlobalNonce, mac6DisplayOrder);
    }

    /// <summary>Recovers the BT MAC from an AdvA deviceId value.</summary>
    public static byte[] DecryptDeviceId(ReadOnlySpan<byte> enc6)
    {
        if (enc6.Length != 6) throw new ArgumentException("need 6-byte value", nameof(enc6));
        return AesCfb128(false, GlobalNonce, enc6);
    }

    /// <summary>The 12-char uppercase hex summary (GetLocalSummary).</summary>
    public static string SummaryHex(ReadOnlySpan<byte> mac6DisplayOrder) =>
        Convert.ToHexString(EncryptDeviceId(mac6DisplayOrder));

    public static byte[] MacToDisplayBytes(ulong bluetoothAddress)
    {
        var b = new byte[6];
        for (int i = 0; i < 6; i++) b[i] = (byte)(bluetoothAddress >> (40 - 8 * i));
        return b;
    }

    public static byte[] Tlv(byte tag, ReadOnlySpan<byte> value)
    {
        var outBuf = new byte[1 + value.Length];
        outBuf[0] = (byte)(((tag & 7) << 5) | (value.Length & 0x1F));
        value.CopyTo(outBuf.AsSpan(1));
        return outBuf;
    }

    public static byte[] BuildAdvA(byte senderType, ushort senderBid, byte receiverType, ushort receiverBid,
        ReadOnlySpan<byte> deviceIdEnc6, byte[]? hwIdHash7 = null)
    {
        // Official PC receiver-mode AdvA (captured over the air): 11-byte
        // header [0E 50 F8][senderType][senderBID BE][receiverType]
        // [receiverBID BE][00 01], then optional TLV1 (account hash),
        // then TLV0 (deviceId).
        using var ms = new MemoryStream(26);
        ms.WriteByte(0x0E);
        ms.WriteByte(0x50);
        ms.WriteByte(0xF8);
        ms.WriteByte(senderType);
        ms.WriteByte((byte)(senderBid >> 8));
        ms.WriteByte((byte)senderBid);
        ms.WriteByte(receiverType);
        ms.WriteByte((byte)(receiverBid >> 8));
        ms.WriteByte((byte)receiverBid);
        ms.WriteByte(0x00);
        ms.WriteByte(0x01);
        if (hwIdHash7 != null && hwIdHash7.Length == 7)
            ms.Write(Tlv(1, hwIdHash7));
        ms.Write(Tlv(0, deviceIdEnc6));
        return ms.ToArray();
    }

    public static byte[] BuildAdvB(string nickName, string btName)
    {
        // Official AdjustNameDataLen keeps nick+bt within a 27-byte AdvB
        // (nick capped at 15, bt gets the remaining budget up to 24 total).
        // Legacy ADV PDU budget (flags + svcdata section) caps the total
        // value bytes at 21 so AdvB fits a standalone advertisement.
        var nick = TruncateUtf8(Encoding.UTF8.GetBytes(nickName ?? ""), 15);
        int btBudget = Math.Max(0, 21 - nick.Length);
        var bt = TruncateUtf8(Encoding.UTF8.GetBytes(btName ?? ""), btBudget);
        using var ms = new MemoryStream(24);
        ms.WriteByte(0x0F);
        ms.Write(Tlv(2, nick));
        ms.Write(Tlv(3, bt));
        return ms.ToArray();
    }

    public static byte[] BuildAdvC(ReadOnlySpan<byte> publicKeyDer)
    {
        byte[] mac;
        using (var h = new System.Security.Cryptography.HMACSHA256(publicKeyDer[..16].ToArray()))
            mac = h.ComputeHash(publicKeyDer.ToArray());
        using var ms = new MemoryStream(22);
        ms.WriteByte(0x1E);
        ms.Write(Tlv(7, mac.AsSpan(0, 20)));
        return ms.ToArray();
    }

    private static byte[] TruncateUtf8(byte[] bytes, int max)
    {
        if (bytes.Length <= max) return bytes;
        int n = max;
        while (n > 0 && (bytes[n] & 0xC0) == 0x80) n--; // don't split a UTF-8 sequence
        if (n > 0 && (bytes[n] & 0xC0) != 0x80 && n < bytes.Length && (bytes[n] & 0xE0) == 0xC0) { /* lead byte of cut char: drop it */ }
        return bytes[..n];
    }

    public sealed record AdvAInfo(byte SenderType, ushort SenderBid, byte ReceiverType, ushort ReceiverBid,
        byte[] DeviceIdEnc, byte[]? HwIdHash, byte[] DecryptedMac, bool MacMatchesAddress);

    /// <summary>Parses a Nearby AdvA payload (manufacturer data after company id).</summary>
    public static AdvAInfo? TryParseAdvA(ReadOnlySpan<byte> payload, ulong bluetoothAddress)
    {
        if (payload.Length < 16 || payload[0] != 0x0E) return null;
        var senderType = payload[3];
        var senderBid = (ushort)((payload[4] << 8) | payload[5]);
        var receiverType = payload[6];
        var receiverBid = (ushort)((payload[7] << 8) | payload[8]);
        byte[]? deviceId = null;
        byte[]? hwId = null;
        // Phone AdvA uses a 9-byte header; official PC receiver-mode AdvA
        // carries two extra header bytes (00 01) before the TLVs.
        int off = payload.Length >= 11 && payload[9] == 0x00 && payload[10] == 0x01 ? 11 : 9;
        while (off < payload.Length)
        {
            byte hdr = payload[off++];
            int tag = hdr >> 5;
            int len = hdr & 0x1F;
            if (off + len > payload.Length) return null;
            var val = payload.Slice(off, len).ToArray();
            off += len;
            if (tag == 0 && len == 6) deviceId = val;
            else if (tag == 1 && len == 7) hwId = val;
        }
        if (deviceId == null) return null;
        var mac = DecryptDeviceId(deviceId);
        var expect = MacToDisplayBytes(bluetoothAddress);
        return new AdvAInfo(senderType, senderBid, receiverType, receiverBid, deviceId, hwId, mac,
            mac.AsSpan().SequenceEqual(expect));
    }
}
