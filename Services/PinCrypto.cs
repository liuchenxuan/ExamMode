using System.Security.Cryptography;
using System.Text;

namespace ExamMode.Services;

/// <summary>
/// PIN / 口令安全存储：
/// 1. 所有校验型 PIN（监考员、教务、管理员、遥控、延时确认码）一律使用 PBKDF2-HMAC-SHA256 + 16 字节随机盐存储，
///    格式：<c>$pbkdf2-sha256$120000$&lt;saltBase64&gt;$&lt;hashBase64&gt;</c>，绝不落盘明文。
/// 2. 需要还原密钥的字段（日志归档密码、SMTP 密码）使用本机随机密钥文件 + AES-256-GCM 封装（<c>$enc-v1$...</c>），
///    配置 JSON 中同样不出现明文。
/// 3. 配置签名口令使用 PBKDF2 派生后的密钥摘要（<c>$sigkey-v1$...</c>），保证跨设备输入同一口令时仍能验签且不保存明文。
/// </summary>
public static class PinCrypto
{
    private const string Prefix = "$pbkdf2-sha256$";
    private const string EncPrefix = "$enc-v1$";
    private const string SigPrefix = "$sigkey-v1$";
    private const int Iterations = 120_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    private static string _keyFolder = "";
    private static byte[]? _localKey;
    private static readonly object KeyGate = new();

    public static void Configure(string configFolder)
    {
        lock (KeyGate)
        {
            _keyFolder = configFolder;
            _localKey = null;
        }
    }

    public static bool IsHashed(string? stored) =>
        !string.IsNullOrEmpty(stored) && stored.StartsWith(Prefix, StringComparison.Ordinal);

    public static bool IsProtected(string? stored) =>
        !string.IsNullOrEmpty(stored) && stored.StartsWith(EncPrefix, StringComparison.Ordinal);

    public static bool IsSignKey(string? stored) =>
        !string.IsNullOrEmpty(stored) && stored.StartsWith(SigPrefix, StringComparison.Ordinal);

    /// <summary>将明文 PIN 哈希为 PBKDF2 + 随机盐字符串；空值返回空字符串；已哈希值原样返回。</summary>
    public static string Hash(string? plain)
    {
        plain = (plain ?? "").Trim();
        if (plain.Length == 0) return "";
        if (IsHashed(plain)) return plain;
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(plain), salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
        return $"{Prefix}{Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>恒定时间校验输入 PIN 与存储的 PBKDF2 哈希（兼容尚未迁移的旧明文，避免升级瞬间失效）。</summary>
    public static bool Verify(string? stored, string? candidate)
    {
        if (string.IsNullOrEmpty(stored)) return false;
        candidate = (candidate ?? "").Trim();
        if (!IsHashed(stored))
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(stored), Encoding.UTF8.GetBytes(candidate));

        var parts = stored.Split('$', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4 || !int.TryParse(parts[1], out var iter) || iter < 10_000) return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(candidate), salt, iter, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch { return false; }
    }

    /// <summary>把签名口令转为 PBKDF2 派生密钥标记（不保存明文，同时支持跨机器使用相同口令验签）。</summary>
    public static string ProtectSignPassphrase(string? plain)
    {
        plain ??= "";
        if (plain.Length == 0) return "";
        if (IsSignKey(plain)) return plain;
        var salt = SHA256.HashData(Encoding.UTF8.GetBytes("ExamMode|sign-domain-salt|v3"));
        var derived = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(plain), salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
        return SigPrefix + Convert.ToBase64String(derived);
    }

    /// <summary>从存储的签名口令字段取得 HMAC 密钥字节。</summary>
    public static byte[] ResolveSignKey(string? stored)
    {
        if (string.IsNullOrEmpty(stored))
            return SHA256.HashData(Encoding.UTF8.GetBytes("ExamMode|config|"));
        if (IsSignKey(stored))
        {
            try { return Convert.FromBase64String(stored[SigPrefix.Length..]); }
            catch { /* fallback */ }
        }
        return SHA256.HashData(Encoding.UTF8.GetBytes("ExamMode|config|" + stored));
    }

    /// <summary>加密需还原的本地口令（如 SMTP / 归档密码），避免明文出现在 Settings.json 中。</summary>
    public static string ProtectSecret(string? plain)
    {
        plain ??= "";
        if (plain.Length == 0) return "";
        if (IsProtected(plain)) return plain;
        var key = GetLocalKey();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var bytes = Encoding.UTF8.GetBytes(plain);
        var cipher = new byte[bytes.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, bytes, cipher, tag);
        byte[] blob = [.. nonce, .. tag, .. cipher];
        return EncPrefix + Convert.ToBase64String(blob);
    }

    /// <summary>还原本地口令；若是旧明文则原样返回。</summary>
    public static string UnprotectSecret(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        if (!IsProtected(stored)) return stored;
        try
        {
            var blob = Convert.FromBase64String(stored[EncPrefix.Length..]);
            if (blob.Length < 28) return "";
            var nonce = blob[..12];
            var tag = blob[12..28];
            var cipher = blob[28..];
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(GetLocalKey(), 16);
            aes.Decrypt(nonce, cipher, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch { return ""; }
    }

    private static byte[] GetLocalKey()
    {
        lock (KeyGate)
        {
            if (_localKey is not null) return _localKey;
            var folder = string.IsNullOrEmpty(_keyFolder)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ExamMode")
                : _keyFolder;
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, ".keystore");
            byte[] seed;
            if (File.Exists(path))
            {
                seed = File.ReadAllBytes(path);
                if (seed.Length < 32) seed = CreateKeyFile(path);
            }
            else seed = CreateKeyFile(path);
            // 与当前机器名 / 用户名混合派生，拷贝配置到其他机器也无法直接解开本地口令。
            var ctx = Encoding.UTF8.GetBytes($"{Environment.MachineName}|{Environment.UserName}|ExamMode.v3");
            return _localKey = Rfc2898DeriveBytes.Pbkdf2(seed, ctx, 20_000, HashAlgorithmName.SHA256, 32);
        }
    }

    private static byte[] CreateKeyFile(string path)
    {
        var seed = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(path, seed);
        try { File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden); } catch { /* non-windows */ }
        return seed;
    }
}
