using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ExamMode.Models;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

public enum ImportStatus { Ok, OkUnsigned, Tampered }
public sealed record ImportOutcome(ImportStatus Status, string Message);

public sealed class SettingsStore
{
    private readonly string _path;
    private readonly ILogger<SettingsStore> _logger;
    private readonly object _saveGate = new();
    private readonly List<string> _migrationNotes = [];
    private CancellationTokenSource? _saveCts;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };
    private static readonly JsonSerializerOptions CompactOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    public ExamSettings Settings { get; }
    public string ConfigFolder { get; }
    public SettingsHistory History { get; }

    /// <summary>设置被「设置页以外」的入口（可视化工作室、遥控页等）修改后触发；设置页据此刷新自己的控件，保证两边数据一致。</summary>
    public event Action<string>? ExternalChanged;
    private long _revision;
    /// <summary>设置修订号：任何属性变化都会递增；可视化工作室轮询它，发现设置页改了数据时自动刷新。</summary>
    public long Revision => Interlocked.Read(ref _revision);

    public void NotifyExternalChange(string source)
    {
        try { ExternalChanged?.Invoke(source); }
        catch (Exception ex) { _logger.LogDebug(ex, "通知设置页刷新失败"); }
    }
    private string _pendingReason = "修改设置";
    private bool _suppressSave;

    public SettingsStore(string configFolder, ILogger<SettingsStore> logger)
    {
        ConfigFolder = configFolder;
        _logger = logger;
        _path = Path.Combine(configFolder, "Settings.json");
        Directory.CreateDirectory(configFolder);
        PinCrypto.Configure(configFolder);
        History = new SettingsHistory(configFolder);
        Settings = Load();
        if (ProtectSecrets(Settings))
        {
            try { File.WriteAllText(_path, JsonSerializer.Serialize(Settings, JsonOptions)); } catch { /* ignored */ }
        }
        History.Seed(JsonSerializer.Serialize(Settings, JsonOptions));
        SpeechControl.Settings = Settings;
        SpeechControl.CacheFolder = Path.Combine(configFolder, "Speech");
        Settings.PropertyChanged += (_, e) =>
        {
            Interlocked.Increment(ref _revision);
            if (_suppressSave) return;
            _pendingReason = string.IsNullOrEmpty(e.PropertyName) ? "修改设置" : $"修改 {e.PropertyName}";
            RequestSave();
        };
    }

    /// <summary>确保所有 PIN / 口令已使用 PBKDF2 + 随机盐或本地加密封装，返回是否有字段被转换。</summary>
    public static bool ProtectSecrets(ExamSettings s)
    {
        var changed = false;
        void HashPin(Func<string> get, Action<string> set)
        {
            var v = get();
            if (v.Length > 0 && !PinCrypto.IsHashed(v)) { set(PinCrypto.Hash(v)); changed = true; }
        }
        HashPin(() => s.StopPin, v => s.StopPin = v);
        HashPin(() => s.AcademicPin, v => s.AcademicPin = v);
        HashPin(() => s.AdminPin, v => s.AdminPin = v);
        HashPin(() => s.RemotePin, v => s.RemotePin = v);
        HashPin(() => s.ExtendConfirmCode, v => s.ExtendConfirmCode = v);
        HashPin(() => s.OverviewToken, v => s.OverviewToken = v);
        if (s.SignPassphrase.Length > 0 && !PinCrypto.IsSignKey(s.SignPassphrase))
        { s.SignPassphrase = PinCrypto.ProtectSignPassphrase(s.SignPassphrase); changed = true; }
        if (s.LogArchivePassword.Length > 0 && !PinCrypto.IsProtected(s.LogArchivePassword))
        { s.LogArchivePassword = PinCrypto.ProtectSecret(s.LogArchivePassword); changed = true; }
        if (s.SmtpPassword.Length > 0 && !PinCrypto.IsProtected(s.SmtpPassword))
        { s.SmtpPassword = PinCrypto.ProtectSecret(s.SmtpPassword); changed = true; }
        return changed;
    }

    /// <summary>读取并清空升级时产生的迁移说明（引擎启动后写入日志）。</summary>
    public IReadOnlyList<string> TakeMigrationNotes()
    {
        lock (_saveGate) { var copy = _migrationNotes.ToList(); _migrationNotes.Clear(); return copy; }
    }

    private ExamSettings Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var text = File.ReadAllText(_path);
                var node = JsonNode.Parse(text) as JsonObject;
                var from = node?["schemaVersion"]?.GetValue<int>() ?? node?["SchemaVersion"]?.GetValue<int>() ?? 1;
                var settings = JsonSerializer.Deserialize<ExamSettings>(text, JsonOptions) ?? new ExamSettings();
                if (from < ExamSettings.CurrentSchema)
                {
                    var backup = Path.Combine(ConfigFolder, $"Settings.v{from}.bak.json");
                    try { File.Copy(_path, backup, true); } catch { /* ignored */ }
                    Migrate(settings, from, backup);
                    settings.SchemaVersion = ExamSettings.CurrentSchema;
                    try { File.WriteAllText(_path, JsonSerializer.Serialize(settings, JsonOptions)); } catch { /* ignored */ }
                }
                return settings;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "考试模式配置读取失败，保留损坏文件并使用默认配置");
            try { File.Copy(_path, _path + ".broken", true); } catch { /* ignored */ }
        }
        return new ExamSettings { SetupDone = false };
    }

    /// <summary>逐版本迁移旧配置。新增字段会自动取默认值，这里只处理需要改写或补充语义的部分。</summary>
    private void Migrate(ExamSettings s, int from, string backup)
    {
        if (from < 2)
        {
            s.SetupDone = true;   // 老用户不再弹出首次使用向导
            if (s.StopPin.Length > 0)
                _migrationNotes.Add("旧版停止 PIN 已沿用为「监考员 / 教务 / 管理员」三级共用 PIN，可在设置页分别设置。");
        }
        if (from < 3)
        {
            if (ProtectSecrets(s))
                _migrationNotes.Add("安全升级：所有 PIN / 确认码已自动升级为 PBKDF2-SHA256 + 随机盐哈希存储，口令已加密，不再保留明文。");
        }
        _migrationNotes.Add($"配置已从 v{from} 迁移到 v{ExamSettings.CurrentSchema}，旧配置已备份：{Path.GetFileName(backup)}");
    }

    public void RequestSave()
    {
        CancellationTokenSource cts;
        lock (_saveGate)
        {
            _saveCts?.Cancel();
            cts = _saveCts = new CancellationTokenSource();
        }
        _ = Task.Delay(500, cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) Flush();
        }, TaskScheduler.Default);
    }

    public void Flush(string? reason = null)
    {
        try
        {
            lock (_saveGate)
            {
                _suppressSave = true;
                try { ProtectSecrets(Settings); } finally { _suppressSave = false; }
                Directory.CreateDirectory(ConfigFolder);
                var json = JsonSerializer.Serialize(Settings, JsonOptions);
                var temp = _path + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, _path, true);
                History.RecordIfChanged(json, reason ?? _pendingReason);
                RotateBackup(json);
                _pendingReason = "修改设置";
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "考试模式配置保存失败"); }
    }

    public bool Rollback(string revisionId)
    {
        var snap = History.LoadSnapshot(revisionId);
        if (snap is null) return false;
        lock (_saveGate)
        {
            _suppressSave = true;
            try
            {
                Settings.CopyFrom(snap);
                Settings.SchemaVersion = ExamSettings.CurrentSchema;
            }
            finally { _suppressSave = false; }
        }
        Flush($"回滚到 {revisionId}");
        return true;
    }

    // —— 带签名的导入 / 导出 ——

    private static byte[] SigningKey(string passphrase) => PinCrypto.ResolveSignKey(passphrase);

    private static string Sign(ExamSettings settings, string passphrase) =>
        Convert.ToBase64String(HMACSHA256.HashData(SigningKey(passphrase), Encoding.UTF8.GetBytes(JsonSerializer.Serialize(settings, CompactOptions))));

    /// <summary>导出为带 HMAC 签名的配置包。若设置了「签名口令」，则只有知道口令的人才能生成有效签名。</summary>
    /// <summary>含口令哈希 / 密码的敏感字段：导出默认不包含，导入时保留本机原值（SEC-06）。</summary>
    public static readonly string[] SecretNames =
    [
        nameof(ExamSettings.StopPin), nameof(ExamSettings.AcademicPin), nameof(ExamSettings.AdminPin), nameof(ExamSettings.ExtendConfirmCode),
        nameof(ExamSettings.SignPassphrase), nameof(ExamSettings.RemotePin), nameof(ExamSettings.OverviewToken),
        nameof(ExamSettings.SmtpPassword), nameof(ExamSettings.LogArchivePassword)
    ];

    private ExamSettings CloneWithoutSecrets()
    {
        var clone = new ExamSettings();
        clone.CopyFrom(Settings);
        foreach (var n in SecretNames) typeof(ExamSettings).GetProperty(n)?.SetValue(clone, "");
        return clone;
    }

    private DateTime _lastBackup = DateTime.MinValue;

    /// <summary>配置按数量轮转备份（REL-07）：至多每 10 分钟一份，保留最近 BackupKeep 份。</summary>
    private void RotateBackup(string json)
    {
        try
        {
            if ((DateTime.Now - _lastBackup).TotalMinutes < 10) return;
            _lastBackup = DateTime.Now;
            var dir = Path.Combine(ConfigFolder, "Backups");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, $"Settings-{DateTime.Now:yyyyMMdd-HHmmss}.json"), json);
            foreach (var old in Directory.GetFiles(dir, "Settings-*.json").OrderByDescending(x => x).Skip(Math.Max(3, Settings.BackupKeep)))
                File.Delete(old);
        }
        catch { /* 备份失败不影响主流程 */ }
    }

    public void Export(string path, bool includeSecrets = false)
    {
        Flush();
        var exported = includeSecrets ? Settings : CloneWithoutSecrets();
        var envelope = new JsonObject
        {
            ["format"] = "exammode-config",
            ["pluginVersion"] = typeof(SettingsStore).Assembly.GetName().Version?.ToString(3),
            ["exportedAt"] = DateTime.Now.ToString("O"),
            ["settings"] = JsonNode.Parse(JsonSerializer.Serialize(exported, CompactOptions)),
            ["signature"] = Sign(exported, Settings.SignPassphrase),
            ["includesSecrets"] = includeSecrets
        };
        File.WriteAllText(path, envelope.ToJsonString(JsonOptions));
    }

    /// <summary>导入配置。签名不符（被篡改或口令不同）时默认拒绝，传入 allowTampered 才会强制导入。格式错误时抛出异常且不改动当前配置。</summary>
    public ImportOutcome Import(string path, bool allowTampered = false)
    {
        var text = File.ReadAllText(path);
        var node = JsonNode.Parse(text) as JsonObject ?? throw new InvalidDataException("配置文件格式不正确");
        ExamSettings loaded;
        ImportStatus status;
        string message;
        if (node["format"]?.GetValue<string>() == "exammode-config" && node["settings"] is { } inner)
        {
            loaded = inner.Deserialize<ExamSettings>(JsonOptions) ?? throw new InvalidDataException("配置文件为空");
            var expected = Sign(loaded, Settings.SignPassphrase);
            var given = node["signature"]?.GetValue<string>() ?? "";
            if (CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given)))
            { status = ImportStatus.Ok; message = "签名校验通过"; }
            else
            {
                if (!allowTampered) return new ImportOutcome(ImportStatus.Tampered, "配置签名校验失败：文件可能被修改过，或导出时使用了不同的「签名口令」。未导入。");
                status = ImportStatus.Tampered; message = "签名校验失败，已按你的确认强制导入";
            }
        }
        else
        {
            loaded = JsonSerializer.Deserialize<ExamSettings>(text, JsonOptions) ?? throw new InvalidDataException("配置文件为空");
            status = ImportStatus.OkUnsigned; message = "这是没有签名的旧格式配置，无法校验是否被篡改";
        }
        try { File.Copy(_path, Path.Combine(ConfigFolder, "Settings.before-import.json"), true); } catch { /* first run */ }
        var keepSecrets = SecretNames.ToDictionary(n => n, n => typeof(ExamSettings).GetProperty(n)?.GetValue(Settings) as string ?? "");
        Settings.CopyFrom(loaded);
        foreach (var (n, v) in keepSecrets)
            if (n == nameof(ExamSettings.SignPassphrase) || string.IsNullOrEmpty(typeof(ExamSettings).GetProperty(n)?.GetValue(Settings) as string))
                typeof(ExamSettings).GetProperty(n)?.SetValue(Settings, v);
        Settings.SchemaVersion = ExamSettings.CurrentSchema;
        Settings.SetupDone = true;
        Flush("导入配置");
        return new ImportOutcome(status, message);
    }

    public void ResetToDefaults()
    {
        try { File.Copy(_path, Path.Combine(ConfigFolder, "Settings.before-reset.json"), true); } catch { /* first run */ }
        Settings.CopyFrom(new ExamSettings());
        Settings.SetupDone = true;
        Flush("恢复默认设置");
    }
}
