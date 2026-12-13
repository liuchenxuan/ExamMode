using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace ExamMode.Services;

/// <summary>旧日志按月压缩归档为 zip；设置了密码时整个 zip 再用 AES-256-GCM 加密（.zip.enc）。</summary>
public static class LogArchive
{
    private static readonly byte[] Magic = "EXM1"u8.ToArray();

    public static int ArchiveOld(string logFolder, int olderThanDays, string password)
    {
        if (!Directory.Exists(logFolder)) return 0;
        var limit = DateTime.Now.Date.AddDays(-olderThanDays);
        var old = Directory.EnumerateFiles(logFolder, "exam-*.log")
            .Select(f => (File: f, Date: DateTime.TryParseExact(Path.GetFileNameWithoutExtension(f)[5..], "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var d) ? d : DateTime.MaxValue))
            .Where(x => x.Date < limit).ToList();
        if (old.Count == 0) return 0;
        var folder = Path.Combine(logFolder, "archive");
        Directory.CreateDirectory(folder);
        var count = 0;
        foreach (var month in old.GroupBy(x => x.Date.ToString("yyyyMM")))
        {
            var encrypted = password.Length > 0;
            var path = Path.Combine(folder, $"exam-{month.Key}.zip" + (encrypted ? ".enc" : ""));
            var plainPath = Path.Combine(folder, $"exam-{month.Key}.zip");
            using var ms = new MemoryStream();
            if (File.Exists(path)) ms.Write(encrypted ? DecryptBytes(File.ReadAllBytes(path), password) : File.ReadAllBytes(path));
            else if (encrypted && File.Exists(plainPath)) ms.Write(File.ReadAllBytes(plainPath));
            ms.Position = 0;
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Update, leaveOpen: true))
            {
                foreach (var (file, _) in month)
                {
                    var name = Path.GetFileName(file);
                    zip.GetEntry(name)?.Delete();
                    zip.CreateEntryFromFile(file, name, CompressionLevel.Optimal);
                }
            }
            var bytes = ms.ToArray();
            File.WriteAllBytes(path, encrypted ? EncryptBytes(bytes, password) : bytes);
            if (encrypted && File.Exists(plainPath)) File.Delete(plainPath);
            foreach (var (file, _) in month) { File.Delete(file); count++; }
        }
        return count;
    }

    public static byte[] EncryptBytes(byte[] plain, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 100_000, HashAlgorithmName.SHA256, 32);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plain, cipher, tag);
        return [.. Magic, .. salt, .. nonce, .. tag, .. cipher];
    }

    public static byte[] DecryptBytes(byte[] data, string password)
    {
        if (data.Length < 48 || !data.AsSpan(0, 4).SequenceEqual(Magic)) throw new InvalidDataException("不是考试模式加密归档");
        var salt = data[4..20]; var nonce = data[20..32]; var tag = data[32..48]; var cipher = data[48..];
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 100_000, HashAlgorithmName.SHA256, 32);
        var plain = new byte[cipher.Length];
        try { using var aes = new AesGcm(key, 16); aes.Decrypt(nonce, cipher, tag, plain); }
        catch (CryptographicException) { throw new InvalidDataException("密码不正确或归档已损坏"); }
        return plain;
    }

    /// <summary>把 .zip.enc 解密为同目录的 .zip，返回输出路径。</summary>
    public static string DecryptFile(string encPath, string password)
    {
        var plain = DecryptBytes(File.ReadAllBytes(encPath), password);
        var output = encPath.EndsWith(".enc", StringComparison.OrdinalIgnoreCase) ? encPath[..^4] : encPath + ".zip";
        File.WriteAllBytes(output, plain);
        return output;
    }
}
