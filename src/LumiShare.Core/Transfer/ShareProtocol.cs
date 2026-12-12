using System.Text;
using System.Text.Json;
using LumiShare.Core.Protocol;

namespace LumiShare.Core.Transfer;

public static class ShareProtocol
{
    public const string PackageName = "ohos.InterConnection.iShare";
    public const string AuthBus = "IShareEcologyAuthSession";
    public const string ReceiverBytesBus = "IShareReceiverBytesSession";
    public const string SenderBytesBus = "IShareSenderBytesSession";
    public const string ReceiverFileBus = "IShareReceiverFileSession";
    public const string SenderFileBus = "IShareSenderFileSession";
    public const uint SenderByteFlags = 0x94;

    public static byte[] Opening(DeviceIdentity id) => FrameJson(8, 1, 0,
        $$"""{"CODE":4,"DEVICE_ID":"{{id.Identity}}","PEER_NETWORK_ID":"{{id.Identity}}","PKG_NAME":"{{PackageName}}","SRC_BUS_NAME":"{{AuthBus}}","DST_BUS_NAME":"{{AuthBus}}","REQ_ID":"0","API_VERSION":2,"MTU_SIZE":39968,"ROUTE_TYPE":2}""");

    public static byte[] FrameJson(uint module, ulong seq, uint flags, string json)
    {
        var body = Encoding.UTF8.GetBytes(json + "\0");
        return Wire.Frame(module, seq, flags, body);
    }

    public static byte[] Capability(DeviceIdentity id, bool apple, string osVersion = "10.0", string machine = "AMD64")
    {
        byte[] fields;
        if (apple)
        {
            fields = Concat(
                Wire.Tlv(1, ReadOnlySpan<byte>.Empty),
                Wire.Tlv(5, "TRUE"u8),
                Wire.Tlv(6, "ENABLE"u8));
        }
        else
        {
            fields = Concat(
                Wire.Tlv(1, "1"u8),
                Wire.Tlv(2, "1.0.0"u8),
                Wire.Tlv(3, Encoding.UTF8.GetBytes(osVersion)),
                Wire.Tlv(4, Encoding.UTF8.GetBytes(machine)));
        }
        var payload = Wire.Tlv(2, fields);
        return Wire.Frame(9, 2, 0, Wire.SealEnvelope(id.DeviceHashAscii, 0, ReadOnlySpan<byte>.Empty, payload));
    }

    public static byte[] PublicKeyFrame(DeviceIdentity id, ulong seq = 3)
    {
        var inner = Wire.Tlv(1, id.PublicDer);
        var body = Wire.Tlv(6, inner);
        return Wire.Frame(9, seq, 0, Wire.SealEnvelope(id.DeviceHashAscii, 0, ReadOnlySpan<byte>.Empty, body));
    }

    public static byte[] ReplyCapability(DeviceIdentity id)
    {
        var fields = Wire.Tlv(1, ReadOnlySpan<byte>.Empty);
        var body = Wire.Tlv(3, fields);
        return Wire.Frame(9, 0, 0, Wire.SealEnvelope(id.DeviceHashAscii, 0, ReadOnlySpan<byte>.Empty, body));
    }

    public static byte[] ReplyPublicKey(DeviceIdentity id)
    {
        var inner = Wire.Tlv(2, id.PublicDer);
        var body = Wire.Tlv(6, inner);
        return Wire.Frame(9, 0, 0, Wire.SealEnvelope(id.DeviceHashAscii, 0, ReadOnlySpan<byte>.Empty, body));
    }

    public static byte[] Challenge(DeviceIdentity id, byte[] peerPublicDer, out byte[] sessionKey,
        out byte[] nonce, out byte[] tempKey, bool mgfSha1, ulong seq = 4)
    {
        var peerKey = Crypto.PublicFromDer(peerPublicDer) ?? throw new InvalidDataException("bad peer public key");
        nonce = Crypto.RandomBytes(16);
        tempKey = Crypto.RandomBytes(32);
        sessionKey = Crypto.RandomBytes(32);
        var inner = Concat(nonce, tempKey);
        var plain = Wire.Tlv(6, Wire.Tlv(3, inner));
        var cipher = Crypto.RsaEncrypt(peerKey, plain, mgfSha1);
        var metadata = Wire.Tlv(1, Crypto.RandomBytes(8));
        using var ms = new MemoryStream(128 + cipher.Length);
        ms.Write(id.DeviceHashAscii);
        ms.Write(Wire.Varint(1)); ms.Write(Wire.Varint(101)); ms.Write(Wire.Varint(3));
        ms.Write(Wire.Varint((ulong)metadata.Length)); ms.Write(metadata);
        ms.Write(Wire.Varint((ulong)cipher.Length)); ms.Write(cipher);
        return Wire.Frame(9, seq, 0, ms.ToArray());
    }

    public static byte[] ChallengeReply(DeviceIdentity id, byte[] peerPublicDer, byte[] challengePayload,
        out byte[] sessionKey)
    {
        var decrypted = Crypto.RsaDecrypt(id.Private, challengePayload, false);
        var inner = Wire.TlvGet(decrypted, 6) ?? throw new InvalidDataException("challenge tlv6");
        var challenge = Wire.TlvGet(inner, 3) ?? throw new InvalidDataException("challenge tlv3");
        if (challenge.Length != 48) throw new InvalidDataException("challenge length");
        var nonce = challenge.AsSpan(0, 16).ToArray();
        var tempKey = challenge.AsSpan(16, 32).ToArray();
        sessionKey = Crypto.RandomBytes(32);
        var encrypted = Crypto.AesGcmEncrypt(tempKey, nonce, sessionKey);
        var peerKey = Crypto.PublicFromDer(peerPublicDer) ?? throw new InvalidDataException("bad peer key");
        var wrapped = Crypto.RsaEncrypt(peerKey, Wire.Tlv(6, Wire.Tlv(4, encrypted)), false);
        var metadata = Wire.Tlv(1, Crypto.RandomBytes(8));
        using var ms = new MemoryStream(128 + wrapped.Length);
        ms.Write(id.DeviceHashAscii);
        ms.Write(Wire.Varint(1)); ms.Write(Wire.Varint(101)); ms.Write(Wire.Varint(3));
        ms.Write(Wire.Varint((ulong)metadata.Length)); ms.Write(metadata);
        ms.Write(Wire.Varint((ulong)wrapped.Length)); ms.Write(wrapped);
        return Wire.Frame(9, 0, 0, ms.ToArray());
    }

    public static byte[] EncryptedFrame(DeviceIdentity id, byte[] sessionKey, ReadOnlySpan<byte> body, ulong seq)
        => Wire.Frame(9, seq, 0, Wire.SealEncryptedEnvelope(id.DeviceHashAscii, sessionKey, body));

    public static byte[] Offer(IReadOnlyList<string> names, ulong total, string displayName,
        bool apple, int folders)
    {
        var count = names.Count;
        var sendType = folders > 0 ? "4" :
            names.All(IsGalleryExtension) ? "0" : "3";
        var fields = new List<byte>();
        void Add(ulong tag, string value) => fields.AddRange(Wire.Tlv(tag, Encoding.UTF8.GetBytes(value)));
        Add(1, sendType);
        Add(2, displayName);
        Add(3, count.ToString());
        Add(4, total.ToString());
        Add(5, folders.ToString());
        Add(6, count.ToString());
        Add(7, Histogram(names, apple));
        Add(16, apple ? "1" : "0");
        return Wire.Tlv(7, fields.ToArray());
    }

    public static (int Count, int Folders, ulong Total, int SendType) ParseOffer(byte[] tlv)
    {
        int count = 0, folders = 0, sendType = 0;
        ulong total = 0;
        var tag3 = 0;
        var tag6 = 0;
        foreach (var (tag, value) in Wire.ReadTlv(tlv))
        {
            var text = Encoding.UTF8.GetString(value);
            _ = int.TryParse(text, out var num);
            switch (tag)
            {
                case 1: sendType = num; break;
                case 3: tag3 = num; break;
                case 4: _ = ulong.TryParse(text, out total); break;
                case 5: folders = num; break;
                case 6: tag6 = num; break;
            }
        }
        count = Math.Max(tag3, tag6);
        return (count, folders, total, sendType);
    }

    public static bool IsGalleryExtension(string name)
    {
        var ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        return ext is "jpg" or "jpeg" or "png" or "gif" or "webp" or "bmp" or "heic" or "heif"
            or "dng" or "tif" or "tiff" or "avif" or "mp4" or "mov" or "mkv" or "avi" or "3gp"
            or "m4v" or "webm" or "flv" or "wmv" or "mpg" or "mpeg" or "ts";
    }

    public static string Histogram(IReadOnlyList<string> names, bool apple)
    {
        var map = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
            map[ext] = map.GetValueOrDefault(ext) + 1;
        }
        if (!apple)
            return "{" + string.Join(",", map.Select(kv => $"\"{kv.Key}\":{kv.Value}")) + "}";
        return "{  " + string.Join(", ", map.Select(kv => $"\"{(kv.Key.Length == 0 ? "" : "." + kv.Key)}\" : {kv.Value}")) + "}";
    }

    public static byte[] ByteHandshake(DeviceIdentity id, byte[] sessionKey, byte[] byteKey,
        bool apple, ulong seq)
    {
        var deviceId = apple ? id.NodeId : id.Identity;
        var clientBus = apple ? $"{SenderBytesBus}_{id.Identity}" : SenderBytesBus;
        var tc = apple ? 19 : 0;
        var bt = apple ? 2 : 1;
        var flags = apple ? 0x90u : SenderByteFlags;
        var json = $$"""{"CODE":1,"API_VERSION":2,"BUS_NAME":"{{ReceiverBytesBus}}","CLIENT_BUS_NAME":"{{clientBus}}","PKG_NAME":"{{PackageName}}","MTU_SIZE":4194304,"TRANS_CAPABILITY":{{tc}},"ROUTE_TYPE":2,"DEVICE_ID":"{{deviceId}}","BUSINESS_TYPE":{{bt}},"TRANS_FLAGS":2,"SESSION_KEY":"{{Convert.ToBase64String(byteKey)}}"}""";
        var inner = Wire.BuildInnerChannelFrame(sessionKey,
            new ChannelHeader(Wire.FrameMagic, 6, seq, flags, 0),
            Encoding.UTF8.GetBytes(json + "\0"));
        return inner;
    }

    public static byte[] FileChannelRequest(DeviceIdentity id, string localIp, byte[] fileKey,
        bool apple, byte[] sessionKey, ulong seq)
    {
        var key = Convert.ToBase64String(fileKey);
        var deviceId = apple ? id.NodeId : id.Identity;
        var json = apple
            ? $$"""{"MY_CHANNEL_ID":2,"MY_IP":"{{localIp}}","DEVICE_ID":"{{deviceId}}","CODE":1538,"API_VERSION":2,"CHANNEL_TYPE":1,"STREAM_TYPE":0,"UDP_CONN_TYPE":1,"BUS_NAME":"{{ReceiverFileBus}}","BUSINESS_TYPE":3,"CLIENT_BUS_NAME":"{{SenderFileBus}}_{{id.Identity}}","PKG_NAME":"{{PackageName}}","TRANS_CAPABILITY":19,"UDP_CHANNEL_CAPABILITY":0,"SESSION_KEY":"{{key}}"}"""
            : $$"""{"MY_CHANNEL_ID":1,"MY_IP":"{{localIp}}","DEVICE_ID":"{{deviceId}}","CODE":1538,"API_VERSION":2,"BUSINESS_TYPE":3,"STREAM_TYPE":255,"CHANNEL_TYPE":1,"UDP_CONN_TYPE":1,"BUS_NAME":"{{ReceiverFileBus}}","CLIENT_BUS_NAME":"{{SenderFileBus}}","PKG_NAME":"{{PackageName}}","TRANS_CAPABILITY":0,"SESSION_KEY":"{{key}}"}""";
        return Encoding.UTF8.GetBytes(json + "\0");
    }

    public static byte[] PreviewBody(IReadOnlyList<string> names, IReadOnlyList<long> mtimesMs)
    {
        var joined = string.Join("|", names);
        var stamps = string.Join(",", mtimesMs);
        var details = string.Join(",", mtimesMs.Select(t => "\"" + DateTimeOffset.FromUnixTimeMilliseconds(t).ToString("yyyy-MM-dd HH:mm:ss") + "\""));
        var metadata = $$"""{"date_added":[{{stamps}}],"date_taken":[{{stamps}}],"detail_time":[{{details}}]}""";
        var inner = Concat(
            Wire.Tlv(11, Encoding.UTF8.GetBytes(joined)),
            Wire.Tlv(13, Encoding.UTF8.GetBytes(metadata)));
        return Wire.Tlv(8, inner);
    }

    public static byte[] NetInfoOffer(string localIp)
        => Wire.Tlv(4, Concat(
            Wire.Tlv(1, ReadOnlySpan<byte>.Empty),
            Wire.Tlv(2, ReadOnlySpan<byte>.Empty),
            Wire.Tlv(3, ReadOnlySpan<byte>.Empty),
            Wire.Tlv(4, Encoding.UTF8.GetBytes(localIp))));

    public static byte[] NetInfoReply(string localIp)
        => Wire.Tlv(5, Concat(
            Wire.Tlv(1, ReadOnlySpan<byte>.Empty),
            Wire.Tlv(2, ReadOnlySpan<byte>.Empty),
            Wire.Tlv(3, "true"u8),
            Wire.Tlv(4, Encoding.UTF8.GetBytes(localIp))));

    public static byte[] LogicalAddress(string localIp) => Wire.Tlv(10, Wire.Tlv(1, Encoding.UTF8.GetBytes(localIp)));

    public static byte[] Command(string command) => Wire.Tlv(1, Wire.Tlv(1, Encoding.UTF8.GetBytes(command)));

    public static byte[] PreviewOk() => Wire.Tlv(1, Wire.Tlv(8, "previewOK"u8));

    public static string? ParseCommand(byte[] body)
    {
        try
        {
            foreach (var (tag, value) in Wire.ReadTlv(body))
            {
                if (tag != 1) continue;
                foreach (var (ft, fv) in Wire.ReadTlv(value))
                    if (ft == 1 || ft == 3 || ft == 8)
                        return Encoding.UTF8.GetString(fv);
            }
        }
        catch { }
        return null;
    }

    public static byte[] Concat(params byte[][] parts)
    {
        var total = parts.Sum(p => p.Length);
        var outp = new byte[total];
        var o = 0;
        foreach (var p in parts) { p.CopyTo(outp, o); o += p.Length; }
        return outp;
    }
}
