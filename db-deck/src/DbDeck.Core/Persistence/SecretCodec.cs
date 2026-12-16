using System.Security.Cryptography;
using System.Text;

namespace DbDeck.Core.Persistence;

/// <summary>
/// 凭据编码（对应 dbx <c>persistence/secret_codec.rs</c>）：
/// 当前实现使用本机数据目录内的随机密钥做 AES-256-GCM 加密，避免密码明文落在配置库中。
/// 密钥文件权限由操作系统用户目录隔离；不引入外部密钥链依赖以保持 AOT 单文件简单。
/// </summary>
public sealed class SecretCodec
{
    private readonly byte[] _key;

    public byte[]? Key { get; }

    public SecretCodec(byte[] key)
    {
        if (key.Length != 32) throw new ArgumentException("密钥长度必须为 32 字节。", nameof(key));
        _key = key;
    }

    public static SecretCodec FromKeyFile(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(path))
        {
            byte[] existing = File.ReadAllBytes(path);
            if (existing.Length == 32) return new SecretCodec(existing);
        }
        byte[] key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(path, key);
        return new SecretCodec(key);
    }

    public string Encrypt(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] plainBytes = Encoding.UTF8.GetBytes(plain);
        byte[] cipher = new byte[plainBytes.Length];
        byte[] tag = new byte[16];
        using (var aes = new AesGcm(_key, 16))
            aes.Encrypt(nonce, plainBytes, cipher, tag);
        byte[] output = new byte[nonce.Length + tag.Length + cipher.Length];
        Buffer.BlockCopy(nonce, 0, output, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, output, nonce.Length, tag.Length);
        Buffer.BlockCopy(cipher, 0, output, nonce.Length + tag.Length, cipher.Length);
        return "v1:" + Convert.ToBase64String(output);
    }

    public string Decrypt(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        if (!stored.StartsWith("v1:", StringComparison.Ordinal)) return stored;
        byte[] data = Convert.FromBase64String(stored[3..]);
        if (data.Length < 28) return "";
        byte[] nonce = data[..12];
        byte[] tag = data[12..28];
        byte[] cipher = data[28..];
        byte[] plain = new byte[cipher.Length];
        using (var aes = new AesGcm(_key, 16))
            aes.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }
}
