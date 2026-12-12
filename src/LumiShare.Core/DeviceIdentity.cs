using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using LumiShare.Core.Protocol;
using Org.BouncyCastle.Crypto.Parameters;

namespace LumiShare.Core;

/// <summary>
/// Persistent local device identity. The RSA-2048 key is the same identity
/// model used by Huawei Share: the phone remembers the public key, so keeping
/// it stable is what makes the PC a "known" device across restarts.
/// </summary>
public sealed class DeviceIdentity
{
    // The 20-byte domain separator observed in the node-id derivation. It is
    // an opaque protocol constant; changing it only changes the opaque node id.
    private static readonly byte[] MetaPrefix = Encoding.ASCII.GetBytes("anDrop META_NODE_ID\0");

    public RsaPrivateCrtKeyParameters Private { get; }
    public RsaKeyParameters Public { get; }
    public byte[] PublicDer { get; }
    public string Identity { get; }          // 12 uppercase hex
    public byte[] DeviceHashAscii { get; }   // 16 ASCII bytes
    public string NodeId { get; }            // 64 lowercase hex
    public string PublicFingerprint { get; } // SHA-256 of SPKI, lowercase hex
    public string Path { get; }

    private DeviceIdentity(RsaPrivateCrtKeyParameters priv, string path)
    {
        Private = priv;
        Public = Crypto.PublicFromPrivate(priv);
        PublicDer = Crypto.PublicDer(Public);
        Identity = Crypto.HexUpper(Crypto.HmacSha256(PublicDer.AsSpan(0, 16), PublicDer).AsSpan(0, 6));
        DeviceHashAscii = Encoding.ASCII.GetBytes(Crypto.HexUpper(
            Crypto.HmacSha256(PublicDer.AsSpan(0, 16), PublicDer).AsSpan(0, 8)));
        var msg = new byte[MetaPrefix.Length + PublicDer.Length];
        MetaPrefix.CopyTo(msg, 0);
        PublicDer.CopyTo(msg, MetaPrefix.Length);
        NodeId = Crypto.HexLower(Crypto.HmacSha256(PublicDer.AsSpan(0, 16), msg));
        PublicFingerprint = Crypto.HexLower(Crypto.Sha256(PublicDer));
        Path = path;
    }

    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HuaweiShare", "identity.pem");

    public static DeviceIdentity LoadOrCreate(string? path = null)
    {
        path ??= DefaultPath;
        var dir = System.IO.Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);

        if (File.Exists(path))
        {
            try
            {
                var pem = File.ReadAllText(path);
                var key = Crypto.ImportPrivatePem(pem);
                if (key is { Modulus.BitLength: 2048 })
                    return new DeviceIdentity(key, path);
            }
            catch
            {
                // fall through and back up the broken file
            }
            try { File.Move(path, path + ".bad", true); } catch { }
        }

        var (priv, _) = Crypto.GenerateRsa();
        var identity = new DeviceIdentity(priv, path);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, Crypto.ExportPrivatePem(priv));
        File.Move(tmp, path, true);
        TryRestrict(path);
        return identity;
    }

    private static void TryRestrict(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var sid = WindowsIdentity.GetCurrent().User!;
            var security = new FileSecurity();
            security.SetOwner(sid);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(sid,
                FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
        }
        catch
        {
            // best effort; identity still works
        }
    }
}
