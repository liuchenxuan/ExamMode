using System.Text.Encodings.Web;
using System.Text.Json;
using ExamMode.Models;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

public sealed class SettingsStore
{
    private readonly string _path;
    private readonly ILogger<SettingsStore> _logger;
    private readonly object _saveGate = new();
    private CancellationTokenSource? _saveCts;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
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
        Settings.PropertyChanged += (_, _) => RequestSave();
    }

    private ExamSettings Load()
    {
        try
        {
            if (File.Exists(_path))
                return JsonSerializer.Deserialize<ExamSettings>(File.ReadAllText(_path), JsonOptions) ?? new ExamSettings();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "考试模式配置读取失败，保留损坏文件并使用默认配置");
            try { File.Copy(_path, _path + ".broken", true); } catch { /* ignored */ }
        }
        return new ExamSettings();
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

    /// <summary>导出当前配置到任意位置。</summary>
    public void Export(string path)
    {
        Flush();
        File.WriteAllText(path, JsonSerializer.Serialize(Settings, JsonOptions));
    }

    /// <summary>导入配置；格式错误时抛出异常且不改动当前配置。</summary>
    public void Import(string path)
    {
        var loaded = JsonSerializer.Deserialize<ExamSettings>(File.ReadAllText(path), JsonOptions)
                     ?? throw new InvalidDataException("配置文件为空");
        try { File.Copy(_path, Path.Combine(ConfigFolder, "Settings.before-import.json"), true); } catch { /* first run */ }
        Settings.CopyFrom(loaded);
        Flush();
    }

    public void ResetToDefaults()
    {
        try { File.Copy(_path, Path.Combine(ConfigFolder, "Settings.before-reset.json"), true); } catch { /* first run */ }
        Settings.CopyFrom(new ExamSettings());
        Flush();
    }
}
