using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ExamMode.Models;

namespace ExamMode.Services;

public sealed record SettingDiff(string Key, string OldValue, string NewValue);

public sealed class SettingsRevision
{
    public string Id { get; set; } = "";
    public DateTime At { get; set; }
    public string Reason { get; set; } = "";
    public int ChangedCount { get; set; }
    public List<SettingDiff> Diffs { get; set; } = [];
}

/// <summary>设置变更历史与回滚：保存最近 50 份配置快照，支持字段级差异对比与一键回滚（敏感字段在差异中自动脱敏）。</summary>
public sealed class SettingsHistory
{
    private const int MaxRevisions = 50;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _folder;
    private readonly string _indexPath;
    private readonly object _gate = new();
    private List<SettingsRevision> _index = [];
    private string _lastJson = "";

    public SettingsHistory(string configFolder)
    {
        _folder = Path.Combine(configFolder, "SettingsHistory");
        _indexPath = Path.Combine(_folder, "index.json");
        LoadIndex();
    }

    public void Seed(string currentJson)
    {
        lock (_gate) _lastJson = currentJson;
    }

    public SettingsRevision? RecordIfChanged(string newJson, string reason = "修改设置")
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(_lastJson)) { _lastJson = newJson; return null; }
            if (_lastJson == newJson) return null;
            var diffs = ComputeDiff(_lastJson, newJson);
            if (diffs.Count == 0) { _lastJson = newJson; return null; }

            Directory.CreateDirectory(_folder);
            var id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
            // 保存变更后的快照，方便随时回滚到任意历史版本；若首次变更，先补存一份基线快照。
            if (_index.Count == 0)
            {
                var baseId = $"{DateTime.Now:yyyyMMdd-HHmmss}-base";
                File.WriteAllText(SnapshotPath(baseId), _lastJson);
                _index.Add(new SettingsRevision { Id = baseId, At = DateTime.Now.AddSeconds(-1), Reason = "初始基线", ChangedCount = 0 });
            }
            File.WriteAllText(SnapshotPath(id), newJson);
            var rev = new SettingsRevision { Id = id, At = DateTime.Now, Reason = reason, ChangedCount = diffs.Count, Diffs = diffs };
            _index.Add(rev);
            while (_index.Count > MaxRevisions)
            {
                var oldest = _index[0];
                _index.RemoveAt(0);
                try { File.Delete(SnapshotPath(oldest.Id)); } catch { /* ignored */ }
            }
            SaveIndex();
            _lastJson = newJson;
            return rev;
        }
    }

    public IReadOnlyList<SettingsRevision> List()
    {
        lock (_gate) return _index.AsEnumerable().Reverse().ToList();
    }

    public List<SettingDiff> DiffAgainstCurrent(string id, ExamSettings current)
    {
        lock (_gate)
        {
            var path = SnapshotPath(id);
            if (!File.Exists(path)) return [];
            var snap = File.ReadAllText(path);
            var nowJson = JsonSerializer.Serialize(current, JsonOpts);
            return ComputeDiff(nowJson, snap);
        }
    }

    public ExamSettings? LoadSnapshot(string id)
    {
        lock (_gate)
        {
            var path = SnapshotPath(id);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<ExamSettings>(File.ReadAllText(path), JsonOpts);
        }
    }

    private string SnapshotPath(string id)
    {
        var safe = string.Concat(id.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
        return Path.Combine(_folder, safe + ".json");
    }

    private static bool IsSensitive(string key) =>
        key.Contains("Pin", StringComparison.OrdinalIgnoreCase)
        || key.Contains("Password", StringComparison.OrdinalIgnoreCase)
        || key.Contains("Passphrase", StringComparison.OrdinalIgnoreCase)
        || key.Contains("ConfirmCode", StringComparison.OrdinalIgnoreCase)
        || key.Contains("Token", StringComparison.OrdinalIgnoreCase);

    private static List<SettingDiff> ComputeDiff(string oldJson, string newJson)
    {
        var diffs = new List<SettingDiff>();
        var a = JsonNode.Parse(oldJson) as JsonObject ?? new JsonObject();
        var b = JsonNode.Parse(newJson) as JsonObject ?? new JsonObject();
        var keys = a.Select(x => x.Key).Union(b.Select(x => x.Key), StringComparer.OrdinalIgnoreCase).OrderBy(x => x);
        foreach (var k in keys)
        {
            if (k.Equals("LastSemesterReportKey", StringComparison.OrdinalIgnoreCase)) continue;
            var va = a[k]?.ToJsonString() ?? "";
            var vb = b[k]?.ToJsonString() ?? "";
            if (va == vb) continue;
            if (IsSensitive(k))
            {
                diffs.Add(new SettingDiff(k, va is "" or "\"\"" ? "（未设置）" : "（已加密 ***）", vb is "" or "\"\"" ? "（已清除）" : "（已更新 ***）"));
            }
            else
            {
                diffs.Add(new SettingDiff(k, Trim(a[k]?.ToString() ?? ""), Trim(b[k]?.ToString() ?? "")));
            }
        }
        return diffs;
    }

    private static string Trim(string s) => s.Length <= 80 ? s.Replace("\r", "").Replace("\n", " ↵ ") : s[..77].Replace("\r", "").Replace("\n", " ↵ ") + "…";

    private void LoadIndex()
    {
        try
        {
            if (File.Exists(_indexPath))
                _index = JsonSerializer.Deserialize<List<SettingsRevision>>(File.ReadAllText(_indexPath), JsonOpts) ?? [];
        }
        catch { _index = []; }
    }

    private void SaveIndex()
    {
        try { File.WriteAllText(_indexPath, JsonSerializer.Serialize(_index, JsonOpts)); } catch { /* ignored */ }
    }
}
