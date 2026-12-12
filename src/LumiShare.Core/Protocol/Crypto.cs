using System.Security.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Encodings;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Utilities;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;

namespace LumiShare.Core.Protocol;

/// <summary>
/// Cryptographic primitives used by the Huawei Share LAN protocol.
/// The handshake uses RSA-2048 OAEP. Session envelopes use AES-256-GCM with a
/// 16-byte nonce; DFile payloads use AES-128-GCM (or ChaCha20-Poly1305) with a
/// 12-byte nonce and a 64-byte 'A' AAD.
/// </summary>
public static class Crypto
{
    public static readonly byte[] DFileAad = System.Text.Encoding.ASCII.GetBytes(new string('A', 64));

    public static (RsaPrivateCrtKeyParameters Private, RsaKeyParameters Public) GenerateRsa()
    {
        var gen = new RsaKeyPairGenerator();
        gen.Init(new RsaKeyGenerationParameters(
            Org.BouncyCastle.Math.BigInteger.ValueOf(65537), new SecureRandom(), 2048, 112));
        var pair = gen.GenerateKeyPair();
        return ((RsaPrivateCrtKeyParameters)pair.Private, (RsaKeyParameters)pair.Public);
    }

    public static string ExportPrivatePem(RsaPrivateCrtKeyParameters key)
    {
        using var sw = new StringWriter();
        var pw = new Org.BouncyCastle.OpenSsl.PemWriter(sw);
        pw.WriteObject(key);
        pw.Writer.Flush();
        return sw.ToString();
    }

    public static RsaPrivateCrtKeyParameters? ImportPrivatePem(string pem)
    {
        try
        {
            using var reader = new StringReader(pem);
            var obj = new Org.BouncyCastle.OpenSsl.PemReader(reader).ReadObject();
            return obj switch
            {
                AsymmetricCipherKeyPair pair => pair.Private as RsaPrivateCrtKeyParameters,
                RsaPrivateCrtKeyParameters k => k,
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    public static RsaKeyParameters PublicFromPrivate(RsaPrivateCrtKeyParameters key) =>
        new(false, key.Modulus, key.PublicExponent);

    public static byte[] PublicDer(RsaKeyParameters publicKey) =>
        SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(publicKey).GetDerEncoded();

    public static RsaKeyParameters? PublicFromDer(ReadOnlySpan<byte> der)
    {
        try
        {
            return PublicKeyFactory.CreateKey(der.ToArray()) as RsaKeyParameters;
        }
        catch
        {
            return null;
        }
    }

    public static byte[] RsaEncrypt(RsaKeyParameters key, ReadOnlySpan<byte> plain, bool mgfSha1)
    {
        var eng = new OaepEncoding(new RsaEngine(), new Sha256Digest(),
            mgfSha1 ? new Sha1Digest() : new Sha256Digest(), null);
        eng.Init(true, key);
        return eng.ProcessBlock(plain.ToArray(), 0, plain.Length);
    }

    public static byte[] RsaDecrypt(RsaPrivateCrtKeyParameters key, ReadOnlySpan<byte> cipher, bool mgfSha1)
    {
        var eng = new OaepEncoding(new RsaEngine(), new Sha256Digest(),
            mgfSha1 ? new Sha1Digest() : new Sha256Digest(), null);
        eng.Init(false, key);
        return eng.ProcessBlock(cipher.ToArray(), 0, cipher.Length);
    }

    public static byte[] AesGcmEncrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> plain, ReadOnlySpan<byte> aad = default)
    {
        if (nonce.Length == 12)
        {
            var ct = new byte[plain.Length];
            var tag = new byte[16];
            using var gcm = new AesGcm(key, 16);
            gcm.Encrypt(nonce, plain, ct, tag, aad);
            var result = new byte[ct.Length + 16];
            ct.CopyTo(result, 0);
            tag.CopyTo(result, ct.Length);
            return result;
        }

        if (nonce.Length == 16)
            return BcGcm(true, key, nonce, plain, aad);

        throw new ArgumentException("unsupported GCM nonce length", nameof(nonce));
    }

    public static byte[] AesGcmDecrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> aad = default)
    {
        if (sealedData.Length < 16) throw new CryptographicException("ciphertext too short");
        if (nonce.Length == 12)
        {
            var ct = sealedData[..^16];
            var tag = sealedData[^16..];
            var pt = new byte[ct.Length];
            using var gcm = new AesGcm(key, 16);
            gcm.Decrypt(nonce, ct, tag, pt, aad);
            return pt;
        }

        if (nonce.Length == 16)
            return BcGcm(false, key, nonce, sealedData, aad);

        throw new ArgumentException("unsupported GCM nonce length", nameof(nonce));
    }

    private static byte[] BcGcm(bool encrypt, ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> input, ReadOnlySpan<byte> aad)
    {
        var cipher = new GcmBlockCipher(new AesEngine());
        var parameters = new AeadParameters(new KeyParameter(key.ToArray()), 128,
            nonce.ToArray(), aad.Length == 0 ? null : aad.ToArray());
        cipher.Init(encrypt, parameters);
        var output = new byte[cipher.GetOutputSize(input.Length)];
        var len = cipher.ProcessBytes(input.ToArray(), 0, input.Length, output, 0);
        cipher.DoFinal(output, len);
        return output;
    }

    public static byte[] ChaChaEncrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> plain, ReadOnlySpan<byte> aad)
    {
        var ct = new byte[plain.Length];
        var tag = new byte[16];
        using var chacha = new System.Security.Cryptography.ChaCha20Poly1305(key);
        chacha.Encrypt(nonce, plain, ct, tag, aad);
        var result = new byte[ct.Length + 16];
        ct.CopyTo(result, 0);
        tag.CopyTo(result, ct.Length);
        return result;
    }

    public static byte[] ChaChaDecrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> aad)
    {
        if (sealedData.Length < 16) throw new CryptographicException("ciphertext too short");
        var ct = sealedData[..^16];
        var tag = sealedData[^16..];
        var pt = new byte[ct.Length];
        using var chacha = new System.Security.Cryptography.ChaCha20Poly1305(key);
        chacha.Decrypt(nonce, ct, tag, pt, aad);
        return pt;
    }

    public static byte[] HmacSha256(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
    {
        return HMACSHA256.HashData(key, data);
    }

    public static byte[] Sha256(ReadOnlySpan<byte> data) => SHA256.HashData(data);

    public static byte[] Sha1(ReadOnlySpan<byte> data) => SHA1.HashData(data);

    public static string HexUpper(ReadOnlySpan<byte> data) => Convert.ToHexString(data);

    public static string HexLower(ReadOnlySpan<byte> data) => Convert.ToHexString(data).ToLowerInvariant();

    public static byte[] RandomBytes(int count)
    {
        var b = new byte[count];
        RandomNumberGenerator.Fill(b);
        return b;
    }

    public static bool ConstantTimeEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
        CryptographicOperations.FixedTimeEquals(a, b);
}
