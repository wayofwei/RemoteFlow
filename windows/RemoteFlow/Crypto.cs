using System.Security.Cryptography;
using System.Text;

namespace RemoteFlow;

/// <summary>
/// 协议 v2 的端到端加密（E2E）工具箱。
/// 握手：PBKDF2-HMAC-SHA256(密码, 随机盐) 派生主密钥 → 双方各算一个 HMAC「暗号」互相证明知道密码
/// （密码本身不在网络上传输）→ 从主密钥派生两个方向的会话密钥。
/// 传输：每一帧用 AES-256-GCM 加密，nonce 每次随机，帧类型作为附加认证数据（AAD）参与校验，
/// 中继即使转发或篡改任何字节，接收方校验都会失败。
/// </summary>
public static class FrameCrypto
{
    public const int Pbkdf2Iterations = 120_000;
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int SaltSize = 16;

    public sealed class SessionKeys
    {
        public required byte[] ViewerToHost { get; init; }
        public required byte[] HostToViewer { get; init; }
    }

    public static byte[] RandomBytes(int n)
    {
        var b = new byte[n];
        RandomNumberGenerator.Fill(b);
        return b;
    }

    public static string B64(byte[] b) => Convert.ToBase64String(b);

    public static byte[] FromB64(string s)
    {
        if (string.IsNullOrEmpty(s)) return Array.Empty<byte>();
        try { return Convert.FromBase64String(s); }
        catch { return Array.Empty<byte>(); }
    }

    public static byte[] DeriveMasterKey(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeySize);

    public static byte[] Hmac(byte[] key, byte[] data) => HMACSHA256.HashData(key, data);

    /// <summary>挑战应答暗号：HMAC(K, "RF2-&lt;label&gt;|" || viewerNonce || "|" || hostNonce)。label 取 "viewer" 或 "host"。</summary>
    public static byte[] Proof(byte[] masterKey, string label, byte[] viewerNonce, byte[] hostNonce)
    {
        var prefix = Encoding.ASCII.GetBytes("RF2-" + label + "|");
        var buf = new byte[prefix.Length + viewerNonce.Length + 1 + hostNonce.Length];
        int o = 0;
        Buffer.BlockCopy(prefix, 0, buf, o, prefix.Length); o += prefix.Length;
        Buffer.BlockCopy(viewerNonce, 0, buf, o, viewerNonce.Length); o += viewerNonce.Length;
        buf[o++] = (byte)'|';
        Buffer.BlockCopy(hostNonce, 0, buf, o, hostNonce.Length);
        return Hmac(masterKey, buf);
    }

    public static SessionKeys DeriveSessionKeys(byte[] masterKey) => new()
    {
        ViewerToHost = Hmac(masterKey, Encoding.ASCII.GetBytes("RF2-c2h")),
        HostToViewer = Hmac(masterKey, Encoding.ASCII.GetBytes("RF2-h2c")),
    };

    /// <summary>恒定时间比较，防止时序侧信道。</summary>
    public static bool Verify(byte[] expected, byte[] actual) =>
        expected.Length > 0 && actual.Length == expected.Length && CryptographicOperations.FixedTimeEquals(expected, actual);

    /// <summary>加密一帧：nonce(12) || ciphertext || tag(16)；AAD = 帧类型。</summary>
    public static byte[] Seal(byte[] key, byte frameType, ReadOnlySpan<byte> plaintext)
    {
        var nonce = new byte[NonceSize];
        RandomNumberGenerator.Fill(nonce);
        var output = new byte[NonceSize + plaintext.Length + TagSize];
        Buffer.BlockCopy(nonce, 0, output, 0, NonceSize);
        var cipher = output.AsSpan(NonceSize, plaintext.Length);
        var tag = output.AsSpan(NonceSize + plaintext.Length, TagSize);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext, cipher, tag, stackalloc byte[] { frameType });
        return output;
    }

    /// <summary>解密一帧；长度不对、被篡改或密钥不对时返回 null。</summary>
    public static byte[]? Open(byte[] key, byte frameType, ReadOnlySpan<byte> envelope)
    {
        if (envelope.Length < NonceSize + TagSize) return null;
        try
        {
            var nonce = envelope[..NonceSize];
            int ctLen = envelope.Length - NonceSize - TagSize;
            var cipher = envelope.Slice(NonceSize, ctLen);
            var tag = envelope.Slice(NonceSize + ctLen, TagSize);
            var plain = new byte[ctLen];
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipher, tag, plain, stackalloc byte[] { frameType });
            return plain;
        }
        catch
        {
            return null;
        }
    }
}