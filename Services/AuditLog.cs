using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ExamMode.Services;

/// <summary>操作审计日志：只追加、带哈希链。每一行包含上一行的哈希，事后修改、删除或插入任何一行都会被 <see cref="Verify"/> 发现。</summary>
public sealed class AuditLog(SettingsStore store)
{
    private sealed class Entry
    {
        public long Seq { get; set; }
        public string Time { get; set; } = "";
        public string Actor { get; set; } = "";
        public string Action { get; set; } = "";
        public string Detail { get; set; } = "";
        public string Prev { get; set; } = "";
        public string Hash { get; set; } = "";
    }

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly object _gate = new();
    private string Folder => Path.Combine(store.ConfigFolder, "Audit");
    public string FilePath => Path.Combine(Folder, "audit.log");

    public void Write(string actor, string action, string detail = "")
    {
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(Folder);
                var (seq, prev) = Tail();
                var entry = new Entry { Seq = seq + 1, Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), Actor = actor, Action = action, Detail = detail, Prev = prev };
                entry.Hash = Compute(entry);
                using var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.Read);
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, Json) + "\n");
                stream.Write(bytes);
            }
        }
        catch { /* 审计失败不能影响考试 */ }
    }

    private static string Compute(Entry e) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{e.Prev}|{e.Seq}|{e.Time}|{e.Actor}|{e.Action}|{e.Detail}")));

    private (long Seq, string Hash) Tail()
    {
        if (!File.Exists(FilePath)) return (0, new string('0', 64));
        var last = File.ReadLines(FilePath, Encoding.UTF8).LastOrDefault(l => l.Length > 0);
        if (last is null) return (0, new string('0', 64));
        var e = JsonSerializer.Deserialize<Entry>(last, Json);
        return e is null ? (0, new string('0', 64)) : (e.Seq, e.Hash);
    }

    /// <summary>校验整条哈希链；返回 (是否完整, 记录条数, 说明)。</summary>
    public (bool Ok, int Count, string Message) Verify()
    {
        try
        {
            lock (_gate)
            {
                if (!File.Exists(FilePath)) return (true, 0, "审计日志尚无记录");
                var prev = new string('0', 64);
                var count = 0;
                long seq = 0;
                foreach (var line in File.ReadLines(FilePath, Encoding.UTF8))
                {
                    if (line.Length == 0) continue;
                    var e = JsonSerializer.Deserialize<Entry>(line, Json);
                    if (e is null || e.Prev != prev || e.Seq != seq + 1 || e.Hash != Compute(e))
                        return (false, count, $"第 {count + 1} 条记录与哈希链不符，审计日志可能被修改");
                    prev = e.Hash; seq = e.Seq; count++;
                }
                return (true, count, $"审计日志完整，共 {count} 条记录");
            }
        }
        catch (Exception ex) { return (false, 0, "审计日志无法读取：" + ex.Message); }
    }

    public IReadOnlyList<string> Tail(int count)
    {
        try
        {
            lock (_gate)
            {
                if (!File.Exists(FilePath)) return [];
                return File.ReadLines(FilePath, Encoding.UTF8).Where(l => l.Length > 0).TakeLast(count).Select(l =>
                {
                    var e = JsonSerializer.Deserialize<Entry>(l, Json);
                    return e is null ? l : $"{e.Time}  [{e.Actor}] {e.Action}  {e.Detail}";
                }).ToList();
            }
        }
        catch { return []; }
    }
}
