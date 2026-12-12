using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

public sealed class HistoryRecord
{
    public string Subject { get; set; } = "";
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public DateTime FinishedAt { get; set; }
    /// <summary>正常结束 / 提前结束 / 手动终止 / 课表移除 / 演练</summary>
    public string Result { get; set; } = "";
    public int ExtendedMinutes { get; set; }
    public int RemindersFired { get; set; }
}

/// <summary>每日日志文件、考试历史记录，以及「手动终止后不再触发」的当日名单。</summary>
public sealed class ExamJournal
{
    private sealed class DismissedFile
    {
        public string Date { get; set; } = "";
        public List<string> Ids { get; set; } = [];
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    private readonly SettingsStore _store;
    private readonly ILogger<ExamJournal> _logger;
    private readonly object _gate = new();
    private readonly HashSet<string> _dismissed = new(StringComparer.Ordinal);
    private List<HistoryRecord> _history = [];
    private string _dismissedDate = "";

    public string LogFolder { get; }
    private string DismissedPath => Path.Combine(_store.ConfigFolder, "Dismissed.json");
    private string HistoryPath => Path.Combine(_store.ConfigFolder, "History.json");

    public ExamJournal(SettingsStore store, ILogger<ExamJournal> logger)
    {
        _store = store; _logger = logger;
        LogFolder = Path.Combine(store.ConfigFolder, "Logs");
        LoadDismissed();
        LoadHistory();
        CleanOldLogs();
    }

    // —— 手动终止名单 ——

    public bool IsDismissed(string examId)
    {
        lock (_gate)
        {
            RollDate();
            return _dismissed.Contains(examId);
        }
    }

    public void Dismiss(string examId)
    {
        lock (_gate)
        {
            RollDate();
            if (_dismissed.Add(examId)) SaveDismissed();
        }
    }

    public int ClearDismissed()
    {
        lock (_gate)
        {
            var n = _dismissed.Count;
            _dismissed.Clear();
            SaveDismissed();
            return n;
        }
    }

    private void RollDate()
    {
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        if (_dismissedDate == today) return;
        _dismissedDate = today;
        _dismissed.Clear();
        SaveDismissed();
    }

    private void LoadDismissed()
    {
        try
        {
            if (!File.Exists(DismissedPath)) return;
            var file = JsonSerializer.Deserialize<DismissedFile>(File.ReadAllText(DismissedPath), JsonOptions);
            if (file is null || file.Date != DateTime.Now.ToString("yyyy-MM-dd")) return;
            _dismissedDate = file.Date;
            foreach (var id in file.Ids) _dismissed.Add(id);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "读取手动终止名单失败"); }
    }

    private void SaveDismissed()
    {
        try
        {
            File.WriteAllText(DismissedPath, JsonSerializer.Serialize(new DismissedFile { Date = _dismissedDate, Ids = _dismissed.ToList() }, JsonOptions));
        }
        catch (Exception ex) { _logger.LogWarning(ex, "保存手动终止名单失败"); }
    }

    // —— 历史记录 ——

    public void AddHistory(HistoryRecord record)
    {
        lock (_gate)
        {
            _history.Add(record);
            if (_history.Count > 100) _history = _history.TakeLast(100).ToList();
            try { File.WriteAllText(HistoryPath, JsonSerializer.Serialize(_history, JsonOptions)); }
            catch (Exception ex) { _logger.LogWarning(ex, "保存考试历史失败"); }
        }
    }

    public IReadOnlyList<HistoryRecord> Recent(int count)
    {
        lock (_gate) return _history.TakeLast(count).Reverse().ToList();
    }

    private void LoadHistory()
    {
        try
        {
            if (File.Exists(HistoryPath))
                _history = JsonSerializer.Deserialize<List<HistoryRecord>>(File.ReadAllText(HistoryPath), JsonOptions) ?? [];
        }
        catch (Exception ex) { _logger.LogWarning(ex, "读取考试历史失败"); _history = []; }
    }

    // —— 日志文件 ——

    private string TodayLogPath => Path.Combine(LogFolder, $"exam-{DateTime.Now:yyyyMMdd}.log");

    public void Write(string line)
    {
        if (!_store.Settings.LogToFile) return;
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(LogFolder);
                File.AppendAllText(TodayLogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch { /* logging must never break an exam */ }
    }

    public string ReadTodayLog()
    {
        try
        {
            lock (_gate) return File.Exists(TodayLogPath) ? File.ReadAllText(TodayLogPath, Encoding.UTF8) : "今日暂无考试日志。";
        }
        catch (Exception ex) { return "读取日志失败：" + ex.Message; }
    }

    private void CleanOldLogs()
    {
        try
        {
            if (!Directory.Exists(LogFolder)) return;
            var limit = DateTime.Now.AddDays(-_store.Settings.KeepLogDays);
            foreach (var file in Directory.EnumerateFiles(LogFolder, "exam-*.log"))
                if (File.GetLastWriteTime(file) < limit) File.Delete(file);
        }
        catch { /* ignored */ }
    }
}
