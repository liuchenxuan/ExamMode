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

    public SettingsStore(string configFolder, ILogger<SettingsStore> logger)
    {
        ConfigFolder = configFolder;
        _logger = logger;
        _path = Path.Combine(configFolder, "Settings.json");
        Directory.CreateDirectory(configFolder);
        Settings = Load();
        SpeechControl.Settings = Settings;
        Settings.PropertyChanged += (_, _) => RequestSave();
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
            _migrationNotes.Add($"配置已从 v{from} 迁移到 v{ExamSettings.CurrentSchema}，旧配置已备份：{Path.GetFileName(backup)}");
        }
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

    public void Flush()
    {
        try
        {
            lock (_saveGate)
            {
                Directory.CreateDirectory(ConfigFolder);
                var temp = _path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(Settings, JsonOptions));
                File.Move(temp, _path, true);
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "考试模式配置保存失败"); }
    }

    // —— 带签名的导入 / 导出 ——

    private static byte[] SigningKey(string passphrase) => SHA256.HashData(Encoding.UTF8.GetBytes("ExamMode|config|" + passphrase));

    private static string Sign(ExamSettings settings, string passphrase) =>
        Convert.ToBase64String(HMACSHA256.HashData(SigningKey(passphrase), Encoding.UTF8.GetBytes(JsonSerializer.Serialize(settings, CompactOptions))));

    /// <summary>导出为带 HMAC 签名的配置包。若设置了「签名口令」，则只有知道口令的人才能生成有效签名。</summary>
    public void Export(string path)
    {
        Flush();
        var envelope = new JsonObject
        {
            ["format"] = "exammode-config",
            ["pluginVersion"] = typeof(SettingsStore).Assembly.GetName().Version?.ToString(3),
            ["exportedAt"] = DateTime.Now.ToString("O"),
            ["settings"] = JsonNode.Parse(JsonSerializer.Serialize(Settings, CompactOptions)),
            ["signature"] = Sign(Settings, Settings.SignPassphrase)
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
        var keepPassphrase = Settings.SignPassphrase;
        Settings.CopyFrom(loaded);
        Settings.SignPassphrase = keepPassphrase;
        Settings.SchemaVersion = ExamSettings.CurrentSchema;
        Settings.SetupDone = true;
        Flush();
        return new ImportOutcome(status, message);
    }

    public void ResetToDefaults()
    {
        try { File.Copy(_path, Path.Combine(ConfigFolder, "Settings.before-reset.json"), true); } catch { /* first run */ }
        Settings.CopyFrom(new ExamSettings());
        Settings.SetupDone = true;
        Flush();
    }
}
