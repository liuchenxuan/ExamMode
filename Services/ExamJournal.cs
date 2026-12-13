using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using ExamMode.Models;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

public sealed class HistoryRecord
{
    public string Id { get; set; } = "";
    public string Subject { get; set; } = "";
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public DateTime FinishedAt { get; set; }
    /// <summary>正常结束 / 提前结束 / 手动终止 / 课表移除 / 演练 / 进行中</summary>
    public string Result { get; set; } = "";
    public int ExtendedMinutes { get; set; }
    public int RemindersFired { get; set; }

    // —— v1.2 ——
    public string Title { get; set; } = "";
    public string Room { get; set; } = "";
    public string Invigilator { get; set; } = "";
    public double ActualMinutes { get; set; }
    public int BellOk { get; set; }
    public int BellFail { get; set; }
    public int BannerOk { get; set; }
    public int BannerFail { get; set; }
    public int SpeechCount { get; set; }
    public List<IncidentRecord> Incidents { get; set; } = [];
    public List<CorrectionRecord> Corrections { get; set; } = [];
    public List<TimelineEntry> Timeline { get; set; } = [];

    // —— v1.3 ——
    public int PauseCount { get; set; }
    public int PausedSeconds { get; set; }
    public List<PauseRecord> Pauses { get; set; } = [];
    public double PlannedMinutes { get; set; }
}

public sealed record StatsSummary(int Count, double AvgMinutes, int ExtendedCount, int TerminatedCount, int EarlyCount,
    int BellOk, int BellFail, int BannerOk, int BannerFail, int IncidentCount, DateTime Since,
    Dictionary<string, int> IncidentByType, int PausedExams, int TotalPausedSeconds, double OnTimeRate)
{
    public double BellRate => BellOk + BellFail == 0 ? 1 : (double)BellOk / (BellOk + BellFail);
    public double BannerRate => BannerOk + BannerFail == 0 ? 1 : (double)BannerOk / (BannerOk + BannerFail);
}

public sealed record LogLine(string Time, string Level, string Text, string Raw);

/// <summary>每日日志文件（带级别）、考试历史记录（含考场记录与提醒回放），以及「手动终止后不再触发」的当日名单。</summary>
public sealed partial class ExamJournal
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

    private const int MaxHistory = 1000;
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
        try { LogArchive.ArchiveOld(LogFolder, store.Settings.ArchiveLogDays, PinCrypto.UnprotectSecret(store.Settings.LogArchivePassword)); }
        catch (Exception ex) { _logger.LogDebug(ex, "归档旧日志失败"); }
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
            if (_history.Count > MaxHistory) _history = _history.TakeLast(MaxHistory).ToList();
            try { File.WriteAllText(HistoryPath, JsonSerializer.Serialize(_history, JsonOptions)); }
            catch (Exception ex) { _logger.LogWarning(ex, "保存考试历史失败"); }
        }
    }

    /// <summary>按日期范围删除历史记录，返回删除条数（隐私清理使用）。</summary>
    public int PurgeHistory(DateTime from, DateTime to)
    {
        lock (_gate)
        {
            var n = _history.RemoveAll(h => h.Start.Date >= from.Date && h.Start.Date <= to.Date);
            try { File.WriteAllText(HistoryPath, JsonSerializer.Serialize(_history, JsonOptions)); }
            catch (Exception ex) { _logger.LogWarning(ex, "保存考试历史失败"); }
            return n;
        }
    }

    public IReadOnlyList<HistoryRecord> Recent(int count)
    {
        lock (_gate) return _history.TakeLast(count).Reverse().ToList();
    }

    public IReadOnlyList<HistoryRecord> All()
    {
        lock (_gate) return _history.AsEnumerable().Reverse().ToList();
    }

    /// <summary>按科目 / 标题关键字、结果与日期范围筛选，最新的在前。</summary>
    public IReadOnlyList<HistoryRecord> Query(string? text = null, string? result = null, DateTime? from = null, DateTime? to = null)
    {
        lock (_gate)
        {
            IEnumerable<HistoryRecord> q = _history;
            if (!string.IsNullOrWhiteSpace(text))
                q = q.Where(h => h.Subject.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase) || h.Title.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase) || h.Room.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(result) && result != "全部") q = q.Where(h => h.Result == result);
            if (from is { } f) q = q.Where(h => h.Start.Date >= f.Date);
            if (to is { } t) q = q.Where(h => h.Start.Date <= t.Date);
            return q.Reverse().ToList();
        }
    }

    public StatsSummary Stats(DateTime? since = null)
    {
        var from = since ?? SemesterStart();
        List<HistoryRecord> list;
        lock (_gate) list = _history.Where(h => h.Result != "演练" && h.Start >= from).ToList();
        var finished = list.Where(h => h.Result is "正常结束" or "提前结束").ToList();
        var avg = finished.Count == 0 ? 0 : finished.Average(h => h.ActualMinutes > 0 ? h.ActualMinutes : (h.End - h.Start).TotalMinutes);
        var byType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in list)
            foreach (var inc in h.Incidents)
            {
                var k = string.IsNullOrWhiteSpace(inc.Type) ? "其他" : inc.Type.Trim();
                byType[k] = byType.TryGetValue(k, out var n) ? n + 1 : 1;
            }
        var onTime = list.Count == 0 ? 1.0 : (double)list.Count(h => h.Result == "正常结束" && h.ExtendedMinutes == 0 && h.PauseCount == 0) / list.Count;
        return new StatsSummary(list.Count, avg, list.Count(h => h.ExtendedMinutes > 0), list.Count(h => h.Result == "手动终止"), list.Count(h => h.Result == "提前结束"),
            list.Sum(h => h.BellOk), list.Sum(h => h.BellFail), list.Sum(h => h.BannerOk), list.Sum(h => h.BannerFail), list.Sum(h => h.Incidents.Count), from,
            byType, list.Count(h => h.PauseCount > 0), list.Sum(h => h.PausedSeconds), onTime);
    }

    private DateTime SemesterStart() =>
        DateTime.TryParse(_store.Settings.SemesterStart, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d.Date : DateTime.Now.Date.AddDays(-180);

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

    private string LogPath(DateTime date) => Path.Combine(LogFolder, $"exam-{date:yyyyMMdd}.log");
    private string TodayLogPath => LogPath(DateTime.Now);

    public void Write(string line, string level = "INFO")
    {
        if (!_store.Settings.LogToFile) return;
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(LogFolder);
                File.AppendAllText(TodayLogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  [{level}] {line}{Environment.NewLine}", Encoding.UTF8);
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

    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\s+(?:\[(INFO|WARN|ERROR)\]\s)?(.*)$")]
    private static partial Regex LogRegex();

    /// <summary>读取某天日志并按级别 / 关键字过滤，最多返回最近 maxLines 行（旧格式日志按 INFO 处理）。</summary>
    public IReadOnlyList<LogLine> ReadLog(DateTime date, string? level = null, string? query = null, int maxLines = 500)
    {
        var result = new List<LogLine>();
        try
        {
            string[] lines;
            lock (_gate) lines = File.Exists(LogPath(date)) ? File.ReadAllLines(LogPath(date), Encoding.UTF8) : [];
            foreach (var raw in lines)
            {
                var m = LogRegex().Match(raw);
                var line = m.Success ? new LogLine(m.Groups[1].Value, m.Groups[2].Success ? m.Groups[2].Value : "INFO", m.Groups[3].Value, raw) : new LogLine("", "INFO", raw, raw);
                if (!string.IsNullOrWhiteSpace(level) && level != "全部" && !LevelMatches(line.Level, level)) continue;
                if (!string.IsNullOrWhiteSpace(query) && !line.Raw.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(line);
            }
        }
        catch { /* ignored */ }
        return result.TakeLast(maxLines).ToList();
    }

    private static bool LevelMatches(string actual, string wanted) => wanted switch
    {
        "WARN" or "警告" => actual is "WARN" or "ERROR",
        "ERROR" or "错误" => actual == "ERROR",
        "INFO" or "信息" => actual == "INFO",
        _ => true
    };

    public IReadOnlyList<DateTime> LogDates()
    {
        try
        {
            if (!Directory.Exists(LogFolder)) return [];
            return Directory.EnumerateFiles(LogFolder, "exam-*.log")
                .Select(f => DateTime.TryParseExact(Path.GetFileNameWithoutExtension(f)[5..], "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var d) ? d : (DateTime?)null)
                .Where(d => d.HasValue).Select(d => d!.Value).OrderByDescending(d => d).ToList();
        }
        catch { return []; }
    }

    private void CleanOldLogs()
    {
        try
        {
            if (!Directory.Exists(LogFolder)) return;
            var limit = DateTime.Now.AddDays(-_store.Settings.KeepLogDays);
            foreach (var file in Directory.EnumerateFiles(LogFolder, "exam-*.log"))
                if (File.GetLastWriteTime(file) < limit) File.Delete(file);
            var archive = Path.Combine(LogFolder, "archive");
            if (Directory.Exists(archive))
                foreach (var file in Directory.EnumerateFiles(archive))
                    if (File.GetLastWriteTime(file) < limit.AddDays(-_store.Settings.KeepLogDays * 2)) File.Delete(file);
        }
        catch { /* ignored */ }
    }
}
