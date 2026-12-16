using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ExamMode.Models;

namespace ExamMode.Services;

public sealed class TagInfo
{
    public List<string> Tags { get; set; } = [];
    public string Note { get; set; } = "";
    public bool Archived { get; set; }
}

/// <summary>启动阶段耗时（REL-09）。</summary>
public static class StartupTimings
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly List<(string Name, long Ms)> Marks = [];
    public static void Mark(string name) { lock (Marks) Marks.Add((name, Clock.ElapsedMilliseconds)); }
    public static IReadOnlyList<(string Name, long Ms)> All() { lock (Marks) return Marks.ToList(); }
}

/// <summary>更新前备份与恢复（REL-07）：压缩配置、历史与周计划；更新失败时可一键恢复。</summary>
public static class UpdateGuard
{
    private static readonly string[] Files = ["Settings.json", "History.json", "Tags.json"];

    public static string Backup(SettingsStore store, string tag)
    {
        var dir = Path.Combine(store.ConfigFolder, "Backups");
        Directory.CreateDirectory(dir);
        store.Flush();
        var name = $"pre-update-{(string.IsNullOrWhiteSpace(tag) ? "manual" : tag.Trim('v', 'V'))}-{DateTime.Now:yyyyMMdd-HHmmss}.zip";
        var path = Path.Combine(dir, name);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var f in Files)
            {
                var full = Path.Combine(store.ConfigFolder, f);
                if (File.Exists(full)) zip.CreateEntryFromFile(full, f, CompressionLevel.Optimal);
            }
            foreach (var sub in new[] { "Snapshots" })
            {
                var d = Path.Combine(store.ConfigFolder, sub);
                if (Directory.Exists(d)) foreach (var file in Directory.GetFiles(d)) zip.CreateEntryFromFile(file, sub + "/" + Path.GetFileName(file));
            }
        }
        foreach (var old in Directory.GetFiles(dir, "pre-update-*.zip").OrderByDescending(x => x).Skip(5)) File.Delete(old);
        return name;
    }

    public static IEnumerable<object> List(SettingsStore store)
    {
        var dir = Path.Combine(store.ConfigFolder, "Backups");
        return !Directory.Exists(dir) ? [] : Directory.GetFiles(dir, "pre-update-*.zip").OrderByDescending(x => x).Select(f => new { name = Path.GetFileName(f), bytes = new FileInfo(f).Length, at = File.GetLastWriteTime(f).ToString("s") }).ToList();
    }

    /// <summary>恢复前先做一次当前状态备份；只恢复配置文件，不触碰日志与审计。</summary>
    public static void Restore(SettingsStore store, string name)
    {
        var path = Path.Combine(store.ConfigFolder, "Backups", Path.GetFileName(name));
        if (!File.Exists(path)) throw new ArgumentException("找不到该备份");
        Backup(store, "before-restore");
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("Settings.json") ?? throw new ArgumentException("备份中没有 Settings.json");
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        var loaded = JsonSerializer.Deserialize<ExamSettings>(reader.ReadToEnd(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new ArgumentException("备份文件已损坏");
        var secrets = SettingsStore.SecretNames.ToDictionary(n => n, n => typeof(ExamSettings).GetProperty(n)?.GetValue(store.Settings) as string ?? "");
        store.Settings.CopyFrom(loaded);
        foreach (var (n, v) in secrets) if (string.IsNullOrEmpty(typeof(ExamSettings).GetProperty(n)?.GetValue(store.Settings) as string)) typeof(ExamSettings).GetProperty(n)?.SetValue(store.Settings, v);
        store.Flush("从更新前备份恢复");
    }

    /// <summary>校验更新包的 SHA-256（十六进制，不区分大小写）。</summary>
    public static bool VerifySha256(string file, string expectedHex)
    {
        using var fs = File.OpenRead(file);
        var actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
        return string.Equals(actual, (expectedHex ?? "").Trim().Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>统计、复盘、数据体检、自检与诊断包。</summary>
public sealed class StudioData(SettingsStore store, ExamScanner scanner, ExamJournal journal, AuditLog audit)
{
    private ExamSettings S => store.Settings;
    private string TagPath => Path.Combine(store.ConfigFolder, "Tags.json");

    // ───────────────────────── 标签 / 归档（DATA-05） ─────────────────────────

    private Dictionary<string, TagInfo> LoadTags()
    {
        try { return File.Exists(TagPath) ? JsonSerializer.Deserialize<Dictionary<string, TagInfo>>(File.ReadAllText(TagPath)) ?? [] : []; }
        catch { return []; }
    }

    public List<string> SetTag(string id, JsonElement root)
    {
        var all = LoadTags();
        var t = all.TryGetValue(id, out var x) ? x : new TagInfo();
        if (root.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
            t.Tags = tags.EnumerateArray().Select(e => (e.GetString() ?? "").Trim()).Where(e => e.Length is > 0 and <= 12).Distinct().Take(8).ToList();
        if (root.TryGetProperty("note", out var note) && note.ValueKind == JsonValueKind.String) t.Note = (note.GetString() ?? "")[..Math.Min(200, (note.GetString() ?? "").Length)];
        if (root.TryGetProperty("archived", out var ar)) t.Archived = ar.ValueKind == JsonValueKind.True;
        all[id] = t;
        File.WriteAllText(TagPath, JsonSerializer.Serialize(all));
        return t.Tags;
    }

    private static bool Real(HistoryRecord h) => h.Result is not ("演练" or "已取消" or "进行中");

    private static double Planned(HistoryRecord h) => h.PlannedMinutes > 0 ? h.PlannedMinutes : (h.End - h.Start).TotalMinutes - h.ExtendedMinutes;

    private static DateTime Monday(DateTime d) => d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7));

    private static DateTime? FirstAt(HistoryRecord h, params string[] keys) =>
        h.Timeline.Where(t => keys.Any(k => t.Kind.Contains(k, StringComparison.OrdinalIgnoreCase) || t.Text.Contains(k))).Select(t => (DateTime?)t.At).FirstOrDefault();

    /// <summary>准点：开考铃 / 结束铃实际响起时间与计划相差不超过 tol 分钟；计划与实际用时亦按同一阈值判断。</summary>
    private static (bool? start, bool? end, bool? duration) Punctual(HistoryRecord h, double tol)
    {
        var st = FirstAt(h, "start", "开考");
        var en = h.Timeline.Where(t => t.Kind.Contains("end", StringComparison.OrdinalIgnoreCase) || t.Text.Contains("结束铃") || t.Text.Contains("考试结束")).Select(t => (DateTime?)t.At).LastOrDefault();
        bool? a = st is null ? null : Math.Abs((st.Value - h.Start).TotalMinutes) <= tol;
        bool? b = en is null ? null : Math.Abs((en.Value - h.End).TotalMinutes) <= tol;
        bool? c = h.ActualMinutes > 0 ? Math.Abs(h.ActualMinutes - Planned(h) - h.ExtendedMinutes + h.PausedSeconds / 60.0 - 0) <= tol + h.ExtendedMinutes : null;
        return (a, b, c);
    }

    private static double Rate(IEnumerable<bool?> xs) { var l = xs.Where(x => x.HasValue).ToList(); return l.Count == 0 ? 1 : l.Count(x => x == true) / (double)l.Count; }

    public object Stats(Dictionary<string, string> q)
    {
        var tol = q.TryGetValue("tol", out var t) && double.TryParse(t, out var tv) ? Math.Clamp(tv, 0, 10) : S.PunctualToleranceMinutes;
        var from = q.TryGetValue("from", out var f) && DateTime.TryParse(f, out var fd) ? fd : DateTime.Now.AddDays(-120);
        var list = journal.All().Where(h => Real(h) && h.Start >= from).OrderBy(h => h.Start).ToList();
        var weekly = list.GroupBy(h => (Monday(h.Start), h.Subject)).OrderBy(g => g.Key.Item1).Select(g => new
        {
            week = g.Key.Item1.ToString("yyyy-MM-dd"), subject = g.Key.Subject, count = g.Count(),
            avgMinutes = Math.Round(g.Average(h => h.ActualMinutes > 0 ? h.ActualMinutes : (h.End - h.Start).TotalMinutes), 1),
            punctual = Math.Round(Rate(g.Select(h => Punctual(h, tol).start)) * 100),
            extended = g.Count(h => h.ExtendedMinutes > 0), incidents = g.Sum(h => h.Incidents.Count), pauses = g.Sum(h => h.PauseCount)
        }).ToList();
        var bySubject = list.GroupBy(h => h.Subject).Select(g => new
        {
            subject = g.Key, count = g.Count(), avgMinutes = Math.Round(g.Average(h => h.ActualMinutes > 0 ? h.ActualMinutes : (h.End - h.Start).TotalMinutes), 1),
            startPunctual = Math.Round(Rate(g.Select(h => Punctual(h, tol).start)) * 100), endPunctual = Math.Round(Rate(g.Select(h => Punctual(h, tol).end)) * 100),
            extended = g.Count(h => h.ExtendedMinutes > 0), incidents = g.Sum(h => h.Incidents.Count)
        }).OrderByDescending(x => x.count).ToList();
        var incTypes = list.SelectMany(h => h.Incidents).GroupBy(i => i.Type).Select(g => new { type = g.Key, count = g.Count() }).OrderByDescending(x => x.count).ToList();
        var delivery = new
        {
            bell = Math.Round(100.0 * list.Sum(h => h.BellOk) / Math.Max(1, list.Sum(h => h.BellOk + h.BellFail))),
            banner = Math.Round(100.0 * list.Sum(h => h.BannerOk) / Math.Max(1, list.Sum(h => h.BannerOk + h.BannerFail)))
        };
        return new
        {
            tolerance = tol, total = list.Count, weekly, bySubject, incTypes, delivery,
            startPunctual = Math.Round(Rate(list.Select(h => Punctual(h, tol).start)) * 100), endPunctual = Math.Round(Rate(list.Select(h => Punctual(h, tol).end)) * 100)
        };
    }

    public object HistoryList(Dictionary<string, string> q)
    {
        var tags = LoadTags();
        var from = q.TryGetValue("from", out var f) && DateTime.TryParse(f, out var fd) ? fd : (DateTime?)null;
        var to = q.TryGetValue("to", out var t) && DateTime.TryParse(t, out var td) ? td : (DateTime?)null;
        var tag = q.GetValueOrDefault("tag") ?? "";
        var showArchived = q.GetValueOrDefault("archived") == "1";
        var items = journal.Query(q.GetValueOrDefault("q"), q.GetValueOrDefault("result"), from, to).Select((h, i) =>
        {
            var info = tags.TryGetValue(h.Id, out var x) ? x : new TagInfo();
            return new
            {
                h.Id, h.Subject, start = h.Start.ToString("s"), h.Result, minutes = Math.Round(h.ActualMinutes > 0 ? h.ActualMinutes : (h.End - h.Start).TotalMinutes, 1),
                h.ExtendedMinutes, incidents = h.Incidents.Count, pauses = h.PauseCount, h.Title, h.Room, tags = info.Tags, note = info.Note, archived = info.Archived,
                shot = FindShot(h)
            };
        }).Where(x => (showArchived || !x.archived) && (tag.Length == 0 || x.tags.Contains(tag))).Take(300).ToList();
        var allTags = tags.Values.SelectMany(v => v.Tags).Distinct().OrderBy(x => x).ToList();
        return new { items, allTags, suggested = new[] { "难度高", "需复查", "时间紧", "节奏好", "设备问题" } };
    }

    private string FindShot(HistoryRecord h)
    {
        try
        {
            var dir = Path.Combine(store.ConfigFolder, "Archive");
            if (!Directory.Exists(dir)) return "";
            var key = h.Start.ToString("yyyyMMdd-HHmm");
            return Directory.EnumerateFiles(dir).Select(Path.GetFileName).FirstOrDefault(n => n is not null && n.Contains(key)) ?? "";
        }
        catch { return ""; }
    }

    public object Compare(string subject)
    {
        var list = journal.All().Where(h => Real(h) && h.Subject == subject).Take(2).ToList();
        if (list.Count < 2) return new { ok = false, message = "同科目至少需要两场记录才能对比" };
        var (a, b) = (list[0], list[1]);
        object Row(HistoryRecord h) => new
        {
            date = h.Start.ToString("MM-dd HH:mm"), planned = Math.Round(Planned(h), 1), actual = Math.Round(h.ActualMinutes > 0 ? h.ActualMinutes : (h.End - h.Start).TotalMinutes, 1),
            h.ExtendedMinutes, pauses = h.PauseCount, pausedMinutes = Math.Round(h.PausedSeconds / 60.0, 1), reminders = h.RemindersFired, incidents = h.Incidents.Count,
            timeline = h.Timeline.Select(t => new { min = Math.Round((t.At - h.Start).TotalMinutes, 1), t.Kind }).ToList()
        };
        return new { ok = true, subject, latest = Row(a), previous = Row(b) };
    }

    // ───────────────────────── 复盘卡 / 导出（DATA-01 / 06 / 07） ─────────────────────────

    private HistoryRecord? Pick(Dictionary<string, string> q)
    {
        var all = journal.All();
        if (q.TryGetValue("id", out var id) && all.FirstOrDefault(h => h.Id == id) is { } byId) return byId;
        var i = q.TryGetValue("i", out var iv) && int.TryParse(iv, out var n) ? n : -1;
        var real = all.Where(Real).ToList();
        return real.Count == 0 ? null : (i < 0 ? real[0] : real.ElementAtOrDefault(i));
    }

    private object Card(HistoryRecord h)
    {
        var inc = h.Incidents.GroupBy(x => x.Type).ToDictionary(g => g.Key, g => g.Count());
        return new
        {
            h.Id, h.Subject, date = h.Start.ToString("yyyy-MM-dd"), time = $"{h.Start:HH:mm}—{h.End:HH:mm}", h.Result, h.Room, h.Title,
            planned = Math.Round(Planned(h), 1), actual = Math.Round(h.ActualMinutes > 0 ? h.ActualMinutes : (h.End - h.Start).TotalMinutes, 1), h.ExtendedMinutes,
            pauses = h.PauseCount, pausedMinutes = Math.Round(h.PausedSeconds / 60.0, 1), reminders = h.RemindersFired, h.BellOk, h.BellFail, h.BannerOk, h.BannerFail,
            incidents = inc, incidentTotal = h.Incidents.Count, late = inc.Where(k => k.Key.Contains("迟到")).Sum(k => k.Value), absent = inc.Where(k => k.Key.Contains("缺考")).Sum(k => k.Value),
            corrections = h.Corrections.Count(c => !c.Revoked)
        };
    }

    public ApiResult Review(Dictionary<string, string> q)
    {
        var h = Pick(q);
        if (h is null) return ApiResult.Err("没有可导出的考试记录", 404);
        var fmt = q.GetValueOrDefault("fmt") ?? "json";
        var title = $"{S.SchoolName}{(S.ClassName.Length > 0 ? " " + S.ClassName : "")} {h.Subject} 复盘卡 {h.Start:yyyy-MM-dd}".Trim();
        var file = $"{(S.SemesterStart.Length >= 4 ? S.SemesterStart[..4] : h.Start.Year.ToString())}_{(S.ClassName.Length > 0 ? S.ClassName + "_" : "")}{h.Subject}_{h.Start:yyyyMMdd}";
        dynamic c = Card(h);
        switch (fmt)
        {
            case "md":
            case "txt":
            {
                var sb = new StringBuilder();
                var md = fmt == "md";
                if (S.ExportHeader.Length > 0) sb.AppendLine(S.ExportHeader).AppendLine();
                sb.AppendLine(md ? $"# {title}" : title).AppendLine();
                void Row(string k, object v) => sb.AppendLine(md ? $"- **{k}**：{v}" : $"{k}：{v}");
                Row("时间", $"{c.date} {c.time}（{h.Result}）"); Row("计划用时", $"{c.planned} 分钟"); Row("实际用时", $"{c.actual} 分钟");
                Row("延时 / 暂停", $"{c.ExtendedMinutes} 分钟 / {c.pauses} 次（共 {c.pausedMinutes} 分钟）"); Row("提醒", $"{c.reminders} 条，铃声 {c.BellOk}/{c.BellOk + c.BellFail}，横幅 {c.BannerOk}/{c.BannerOk + c.BannerFail}");
                Row("考场事件", $"{c.incidentTotal} 条（迟到 {c.late}，缺考 {c.absent}）"); Row("试题更正", $"{c.corrections} 条");
                if (h.Incidents.Count > 0) { sb.AppendLine().AppendLine(md ? "## 事件明细" : "事件明细"); foreach (var i in h.Incidents) sb.AppendLine($"{(md ? "- " : "")}{i.At:HH:mm:ss} {i.Type} {i.Seat} {i.Note}".TrimEnd()); }
                if (S.ExportFooter.Length > 0) sb.AppendLine().AppendLine(S.ExportFooter);
                return ApiResult.Text(sb.ToString(), md ? "text/markdown; charset=utf-8" : "text/plain; charset=utf-8", file + (md ? ".md" : ".txt"));
            }
            case "csv":
            {
                var sb = new StringBuilder("\uFEFF项目,内容\n");
                void Row(string k, object v) => sb.AppendLine($"{k},\"{v.ToString()!.Replace("\"", "\"\"")}\"");
                Row("科目", h.Subject); Row("日期", c.date); Row("时间", c.time); Row("结果", h.Result); Row("计划用时(分)", c.planned); Row("实际用时(分)", c.actual);
                Row("延时(分)", c.ExtendedMinutes); Row("暂停次数", c.pauses); Row("提醒数", c.reminders); Row("事件数", c.incidentTotal); Row("迟到", c.late); Row("缺考", c.absent);
                return ApiResult.Text(sb.ToString(), "text/csv; charset=utf-8", file + ".csv");
            }
            case "html":
            {
                var paper = q.GetValueOrDefault("paper") ?? S.PaperSize;
                var size = paper == "A5" ? "A5" : "A4";
                var fs = paper == "compact" ? "12px" : paper == "A5" ? "13px" : "15px";
                string E(object? o) => System.Net.WebUtility.HtmlEncode(o?.ToString() ?? "");
                var sb = new StringBuilder($"<!doctype html><meta charset=utf-8><title>{E(title)}</title><style>@page{{size:{size};margin:{(paper == "compact" ? "8mm" : "14mm")}}}body{{font:{fs}/1.7 'Microsoft YaHei',sans-serif;color:#17201c;max-width:{(paper == "compact" ? "80mm" : "720px")};margin:0 auto;padding:12px}}h1{{font-size:1.4em;margin:.2em 0}}table{{width:100%;border-collapse:collapse}}td,th{{border-bottom:1px solid #ccd;padding:4px 6px;text-align:left}}th{{width:30%;color:#52615a;font-weight:600}}.hd,.ft{{color:#7a8982;font-size:.85em}}.ft{{margin-top:1.4em;border-top:1px solid #ccd;padding-top:6px}}@media print{{.np{{display:none}}}}</style>");
                sb.Append($"<div class=hd>{E(S.ExportHeader)}</div><h1>{E(title)}</h1><button class=np onclick=print()>打印 / 另存为 PDF</button><table>");
                void R(string k, object v) => sb.Append($"<tr><th>{E(k)}</th><td>{E(v)}</td></tr>");
                R("时间", $"{c.date} {c.time}（{h.Result}）"); R("考场", h.Room); R("计划 / 实际用时", $"{c.planned} / {c.actual} 分钟"); R("延时 / 暂停", $"{c.ExtendedMinutes} 分钟 / {c.pauses} 次");
                R("提醒送达", $"铃声 {c.BellOk}/{c.BellOk + c.BellFail} · 横幅 {c.BannerOk}/{c.BannerOk + c.BannerFail}"); R("考场事件", $"{c.incidentTotal} 条（迟到 {c.late}，缺考 {c.absent}）"); R("试题更正", c.corrections);
                sb.Append("</table>");
                if (h.Incidents.Count > 0) { sb.Append("<h3>事件明细</h3><table>"); foreach (var i in h.Incidents) sb.Append($"<tr><td>{i.At:HH:mm:ss}</td><td>{E(i.Type)}</td><td>{E(i.Seat)}</td><td>{E(i.Note)}</td></tr>"); sb.Append("</table>"); }
                sb.Append($"<div class=ft>{E(S.ExportFooter)} · 由考试模式生成 {DateTime.Now:yyyy-MM-dd HH:mm}</div>");
                return ApiResult.Text(sb.ToString(), "text/html; charset=utf-8");
            }
            default: return ApiResult.Json(new { card = c, tags = LoadTags().GetValueOrDefault(h.Id) });
        }
    }

    public ApiResult Timeline(Dictionary<string, string> q)
    {
        var h = Pick(q);
        if (h is null) return ApiResult.Err("没有记录", 404);
        var fmt = q.GetValueOrDefault("fmt") ?? "json";
        var mask = q.GetValueOrDefault("mask") != "0";
        var rows = h.Timeline.Select(t => (t.At, Kind: t.Kind, Text: t.Text, Ok: t.BellOk && t.BannerOk))
            .Concat(h.Incidents.Select(i => (i.At, Kind: "incident", Text: $"{i.Type} {(mask ? "" : i.Seat + " ")}{(mask ? "" : i.Note)}".Trim(), Ok: true)))
            .Concat(h.Corrections.Select(c => (c.At, Kind: "correction", Text: c.Text, Ok: true)))
            .OrderBy(x => x.At).ToList();
        var name = $"时间线_{h.Subject}_{h.Start:yyyyMMdd}";
        if (fmt == "csv")
        {
            var sb = new StringBuilder("\uFEFF时间,距开考(分),类型,内容,送达\n");
            foreach (var r in rows) sb.AppendLine($"{r.At:HH:mm:ss},{Math.Round((r.At - h.Start).TotalMinutes, 1)},{r.Kind},\"{r.Text.Replace("\"", "\"\"")}\",{(r.Ok ? "成功" : "失败")}");
            return ApiResult.Text(sb.ToString(), "text/csv; charset=utf-8", name + ".csv");
        }
        if (fmt == "md")
        {
            var sb = new StringBuilder($"# {h.Subject} 时间线 {h.Start:yyyy-MM-dd}\n\n| 时间 | 类型 | 内容 | 送达 |\n|---|---|---|---|\n");
            foreach (var r in rows) sb.AppendLine($"| {r.At:HH:mm:ss} | {r.Kind} | {r.Text.Replace("|", "\\|")} | {(r.Ok ? "✓" : "✗")} |");
            return ApiResult.Text(sb.ToString(), "text/markdown; charset=utf-8", name + ".md");
        }
        return ApiResult.Json(new { subject = h.Subject, start = h.Start, rows = rows.Select(r => new { at = r.At, r.Kind, r.Text, r.Ok }) });
    }

    // ───────────────────────── 数据体检与清理（DATA-08 / SEC-07） ─────────────────────────

    private static long DirSize(string p) { try { return Directory.Exists(p) ? new DirectoryInfo(p).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0; } catch { return 0; } }
    private static int DirCount(string p) { try { return Directory.Exists(p) ? new DirectoryInfo(p).EnumerateFiles("*", SearchOption.AllDirectories).Count() : 0; } catch { return 0; } }

    private (string key, string label, string path, string retention)[] Folders() =>
    [
        ("logs", "运行日志", Path.Combine(store.ConfigFolder, "Logs"), $"保留 {S.KeepLogDays} 天，{S.ArchiveLogDays} 天前自动归档"),
        ("archive", "看板截图存档", Path.Combine(store.ConfigFolder, "Archive"), "手动清理"),
        ("crash", "崩溃报告", Path.Combine(store.ConfigFolder, "Crash"), "手动清理"),
        ("backups", "配置备份", Path.Combine(store.ConfigFolder, "Backups"), $"自动轮转，保留 {S.BackupKeep} 份"),
        ("snapshots", "命名快照", Path.Combine(store.ConfigFolder, "Snapshots"), "手动管理"),
        ("history", "设置变更历史", Path.Combine(store.ConfigFolder, "SettingsHistory"), "最近 50 份"),
        ("audit", "操作审计", Path.Combine(store.ConfigFolder, "Audit"), "不可修改；仅毕业清除时删除")
    ];

    public object Health()
    {
        var items = Folders().Select(f => new { f.key, f.label, f.retention, bytes = DirSize(f.path), files = DirCount(f.path) }).ToList();
        var histFile = Path.Combine(store.ConfigFolder, "History.json");
        var records = journal.All();
        long free = 0;
        try { free = new DriveInfo(Path.GetPathRoot(store.ConfigFolder)!).AvailableFreeSpace; } catch { /* ignored */ }
        return new
        {
            items, historyBytes = File.Exists(histFile) ? new FileInfo(histFile).Length : 0, historyCount = records.Count,
            oldest = records.Count > 0 ? records[^1].Start.ToString("yyyy-MM-dd") : "", freeBytes = free,
            totalBytes = items.Sum(i => i.bytes), advice = items.Where(i => i.bytes > 200L * 1024 * 1024).Select(i => $"「{i.label}」已超过 200MB，建议清理").ToList()
        };
    }

    public object Purge(string from, string to, string[] kinds, string actor)
    {
        if (!DateTime.TryParse(from, out var f) || !DateTime.TryParse(to, out var t) || t < f) throw new ArgumentException("请选择有效的起止日期");
        t = t.Date.AddDays(1);
        var report = new List<string> { $"清理报告 {DateTime.Now:yyyy-MM-dd HH:mm}（操作者：{actor}）", $"范围：{f:yyyy-MM-dd} ~ {t.AddDays(-1):yyyy-MM-dd}" };
        foreach (var kind in kinds)
        {
            if (kind == "history")
            {
                var n = journal.PurgeHistory(f, t.AddDays(-1));
                report.Add($"考试历史：删除 {n} 条"); continue;
            }
            if (kind == "audit") continue;
            var dir = Folders().FirstOrDefault(x => x.key == kind).path;
            if (dir is null || !Directory.Exists(dir)) continue;
            int cnt = 0; long bytes = 0;
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                var info = new FileInfo(file);
                if (info.LastWriteTime < f || info.LastWriteTime >= t) continue;
                bytes += info.Length; cnt++;
                try { info.Delete(); } catch { cnt--; bytes -= info.Length; }
            }
            report.Add($"{Folders().First(x => x.key == kind).label}：删除 {cnt} 个文件（{bytes / 1024.0 / 1024:F1} MB）");
        }
        return SaveReport(report, actor, "清理数据");
    }

    /// <summary>毕业 / 换班一键隐私清除：历史、日志、截图、崩溃报告、备份、标签、考生名单与审计；设置与周计划保留。</summary>
    public object Graduate(string actor)
    {
        var report = new List<string> { $"毕业 / 换班隐私清除报告 {DateTime.Now:yyyy-MM-dd HH:mm}（操作者：{actor}）" };
        foreach (var f in Folders().Where(x => x.key is not "snapshots"))
        {
            if (!Directory.Exists(f.path)) continue;
            var n = DirCount(f.path);
            try { foreach (var file in Directory.EnumerateFiles(f.path, "*", SearchOption.AllDirectories)) try { File.Delete(file); } catch { /* ignored */ } } catch { /* ignored */ }
            report.Add($"{f.label}：清除 {n} 个文件");
        }
        report.Add($"考试历史：清除 {journal.PurgeHistory(DateTime.MinValue, DateTime.MaxValue)} 条");
        foreach (var n in new[] { "Tags.json", "Dismissed.json" }) { var p = Path.Combine(store.ConfigFolder, n); if (File.Exists(p)) { File.Delete(p); report.Add($"已删除 {n}"); } }
        S.SeatDirectoryData = ""; S.SeatDirectoryPath = ""; S.StudentDataConsent = false;
        store.Flush("毕业清除");
        report.Add("考生名单 / 速查数据：已清空");
        return SaveReport(report, actor, "毕业隐私清除");
    }

    private object SaveReport(List<string> report, string actor, string action)
    {
        var dir = Path.Combine(store.ConfigFolder, "Purge");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"purge-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        File.WriteAllLines(path, report, Encoding.UTF8);
        audit.Write(actor, action, string.Join("；", report.Skip(1).Take(4)));
        return new { lines = report, path };
    }

    // ───────────────────────── 自检（FLOW-10 / AUDIO-04 / REL-05） ─────────────────────────

    public sealed record Check(string Id, string Title, string Status, string Detail, long Ms, string Fix = "");

    public object Preflight(ExamEngine? engine)
    {
        var s = S;
        var tasks = new List<Task<Check>>
        {
            Task.Run(() => Timed("time", "时间源", () =>
            {
                var off = HostClockInfo.ReadTimeOffsetSeconds();
                return off is { } o && Math.Abs(o) > 3 ? ("warn", $"ClassIsland 已应用 {o:+0.#;-0.#} 秒偏移，请确认校时是否正确", "在 ClassIsland 设置 → 时间 中校准") : ("ok", $"使用 ClassIsland 精确时间，当前 {DateTime.Now:HH:mm:ss}", "");
            })),
            Task.Run(() => Timed("schedule", "课表与周计划", () =>
            {
                var exams = scanner.Scan(DateTime.Now.Date);
                var issues = WeeklyPlanner.Validate(WeeklyPlanner.Load(s), s.ConflictMinGapMinutes).Count(i => i.Level == "error");
                return issues > 0 ? ("fail", $"周计划存在 {issues} 处错误", "打开「周测计划」按建议修正") : ("ok", $"今天识别到 {exams.Count} 场考试", "");
            })),
            Task.Run(() => Timed("board", "看板服务", () => ("ok", engine is null ? "引擎未就绪" : $"本地看板运行中；全屏方式：{(s.BrowserKiosk ? "Kiosk" : "app 全屏")}", ""))),
            Task.Run(() => Timed("host", "宿主 API", () => { var c = HostCompat.Detect(); return (c.HasCompletedToken && c.HasSourceGuid ? "ok" : "warn", $"ClassIsland {c.Version}：{c.Summary}", "部分能力将自动降级"); })),
            Task.Run(() => Timed("audio", "铃声与语音配置", () =>
            {
                var missing = new[] { s.StartBellPath, s.EndBellPath, s.PrebellBellPath }.Where(p => p.Length > 0 && !File.Exists(p)).ToList();
                if (missing.Count > 0) return ("fail", $"自定义铃声文件不存在：{Path.GetFileName(missing[0])}", "重新选择铃声，或改回内置铃声");
                if (s.BellVolume < 0.05f) return ("warn", "铃声音量接近静音", "在「声音」中调高音量");
                return ("ok", $"铃声音量 {s.BellVolume:P0}，语音{(s.SpeechEnabled ? "已启用" : "已关闭")}", "");
            })),
            Task.Run(() => Timed("disk", "数据目录", () =>
            {
                var probe = Path.Combine(store.ConfigFolder, ".probe");
                File.WriteAllText(probe, "ok"); File.Delete(probe);
                var free = new DriveInfo(Path.GetPathRoot(store.ConfigFolder)!).AvailableFreeSpace;
                return free < 200L * 1024 * 1024 ? ("warn", $"磁盘剩余 {free / 1024 / 1024} MB", "清理数据或更换目录") : ("ok", $"可写，剩余 {free / 1024 / 1024 / 1024.0:F1} GB", "");
            })),
            Task.Run(() => Timed("config", "配置与安全", () =>
            {
                var notes = new List<string>();
                if (!Access.AnyPin(s)) notes.Add("未设置 PIN，任何人都能终止考试");
                if (!s.SuppressOtherNotifications) notes.Add("未屏蔽其他提醒");
                try { if (s.V14Json.Length > 0) JsonNode.Parse(s.V14Json); } catch { notes.Add("看板设计配置损坏"); }
                return notes.Count == 0 ? ("ok", "配置有效，PIN 已设置", "") : ("warn", string.Join("；", notes), "在「安全」中处理");
            })),
            Task.Run(() => Timed("sleep", "系统联动", () => OperatingSystem.IsWindows() ? (s.PreventSleep ? "ok" : "warn", s.PreventSleep ? "考试期间将阻止休眠 / 屏保" : "未开启阻止休眠", "") : ("warn", "非 Windows 系统，休眠抑制、通知屏蔽、压低其他音量不可用（已自动降级）", ""))),
        };
        Task.WaitAll(tasks.ToArray(), TimeSpan.FromSeconds(8));
        var items = tasks.Where(t => t.IsCompletedSuccessfully).Select(t => t.Result).ToList();
        var manual = new[]
        {
            new Check("m-screen", "屏幕", "manual", "确认看板显示在正确的屏幕上，边缘无遮挡、后排能看清", 0),
            new Check("m-volume", "系统音量", "manual", "确认系统未静音、扬声器 / 耳机输出选择正确（点击「试音」验证）", 0),
            new Check("m-device", "音频设备", "manual", "系统无法可靠读取外接音箱状态，请实际听一次铃声", 0)
        };
        return new { items, manual, timings = StartupTimings.All().Select(x => new { x.Name, x.Ms }), ok = items.All(i => i.Status != "fail") };
    }

    private static Check Timed(string id, string title, Func<(string st, string detail, string fix)> f)
    {
        var sw = Stopwatch.StartNew();
        try { var (st, d, fix) = f(); return new Check(id, title, st, d, sw.ElapsedMilliseconds, fix); }
        catch (Exception ex) { return new Check(id, title, "fail", "检查失败：" + ex.Message, sw.ElapsedMilliseconds, "查看日志"); }
    }

    // ───────────────────────── 能力检测与降级说明（REL-06 / SEC-08） ─────────────────────────

    public object Capabilities()
    {
        var win = OperatingSystem.IsWindows();
        var c = HostCompat.Detect();
        bool Exists(params string[] ps) => ps.Any(p => File.Exists(Environment.ExpandEnvironmentVariables(p)));
        var edge = Exists(@"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe", @"%ProgramFiles%\Microsoft\Edge\Application\msedge.exe");
        var chrome = Exists(@"%ProgramFiles%\Google\Chrome\Application\chrome.exe", @"%ProgramFiles(x86)%\Google\Chrome\Application\chrome.exe");
        var webview2 = win && Directory.Exists(Environment.ExpandEnvironmentVariables(@"%ProgramFiles(x86)%\Microsoft\EdgeWebView\Application"));
        object Cap(string name, bool ok, string okText, string reason) => new { name, supported = ok, detail = ok ? okText : reason };
        return new
        {
            os = System.Runtime.InteropServices.RuntimeInformation.OSDescription, host = c.Version,
            items = new[]
            {
                Cap("独立 app 全屏窗口", edge || chrome, edge ? "使用 Edge --app 全屏" : "使用 Chrome --app 全屏", "未找到 Edge / Chrome，将回退到系统默认浏览器（需手动 F11）"),
                Cap("原生 WebView2 窗口", webview2, "已安装 WebView2 运行时", "未检测到 WebView2，使用浏览器窗口代替"),
                Cap("阻止休眠 / 屏保", win, "SetThreadExecutionState", "仅 Windows 支持；已降级为只提示"),
                Cap("屏蔽系统弹窗", win, "写入通知设置并在结束后还原", "仅 Windows 支持；系统级拦截受限，无法保证"),
                Cap("压低其他应用音量", win, "Core Audio 会话音量", "仅 Windows 支持"),
                Cap("内置 EdgeTTS 在线语音", true, "WebSocket 合成 + 本地缓存", "需要联网；断网时自动降级"),
                Cap("本地语音朗读（SAPI）", win, "System.Speech", "仅 Windows 支持；已降级为 ClassIsland 语音或仅横幅"),
                Cap("多显示器定位", ScreenInfo.List().Count > 1, $"检测到 {ScreenInfo.List().Count} 块屏幕", "只有一块屏幕"),
                Cap("事件驱动课表联动", c.HasLifetime, "订阅换课 / 调休事件", "宿主版本较旧，回退到定时轮询"),
                Cap("提醒完成令牌", c.HasCompletedToken, "铃声播完再发横幅", "宿主不支持，铃声与横幅同时发出"),
                Cap("局域网 HTTPS", true, "自签名证书", "")
            },
            note = "受操作系统、宿主与权限限制，系统级防干扰只能尽力而为，不保证拦截所有弹窗。"
        };
    }

    // ───────────────────────── 诊断包（REL-09 / DATA-07） ─────────────────────────

    public ApiResult Diag(Dictionary<string, string> q, ExamEngine? engine)
    {
        var withShots = q.GetValueOrDefault("shots") == "1";
        var s = S;
        var files = new List<(string name, byte[] data)>();
        var clone = new ExamSettings(); clone.CopyFrom(s);
        foreach (var n in SettingsStore.SecretNames) typeof(ExamSettings).GetProperty(n)?.SetValue(clone, "");
        clone.SeatDirectoryData = ""; clone.SmtpTo = Mask(clone.SmtpTo); clone.SmtpUser = Mask(clone.SmtpUser); clone.SmtpFrom = Mask(clone.SmtpFrom);
        files.Add(("settings.redacted.json", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(clone, new JsonSerializerOptions { WriteIndented = true }))));
        files.Add(("preflight.json", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Preflight(engine), WeeklyPlanner.Json))));
        files.Add(("capabilities.json", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Capabilities(), WeeklyPlanner.Json))));
        files.Add(("startup-timings.txt", Encoding.UTF8.GetBytes(string.Join("\n", StartupTimings.All().Select(x => $"{x.Ms,6} ms  {x.Name}")))));
        try { files.Add(("today.log", Encoding.UTF8.GetBytes(MaskText(journal.ReadTodayLog())))); } catch { /* ignored */ }
        var recent = journal.Recent(5).Select(h => new { h.Subject, h.Start, h.Result, h.ActualMinutes, h.ExtendedMinutes, incidents = h.Incidents.Count, h.BellOk, h.BellFail }).ToList();
        files.Add(("recent-sessions.json", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(recent, new JsonSerializerOptions { WriteIndented = true }))));
        if (withShots)
        {
            var dir = Path.Combine(store.ConfigFolder, "Archive");
            if (Directory.Exists(dir))
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles().OrderByDescending(x => x.LastWriteTime).Take(3))
                    files.Add(("shots/" + f.Name, File.ReadAllBytes(f.FullName)));
        }
        if (q.GetValueOrDefault("preview") == "1")
            return ApiResult.Json(new { files = files.Select(f => new { f.name, bytes = f.data.Length }), note = "导出前已脱敏：口令、考生名单、邮箱、座号与数字串均已处理" });
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (name, data) in files) { var e = zip.CreateEntry(name, CompressionLevel.Optimal); using var es = e.Open(); es.Write(data); }
        return ApiResult.Bytes(ms.ToArray(), "application/zip", $"ExamMode-diag-{DateTime.Now:yyyyMMdd-HHmm}.zip");
    }

    private static string Mask(string v) => v.Length <= 2 ? v : v[0] + new string('*', Math.Min(6, v.Length - 2)) + v[^1];
    private static string MaskText(string t) => Regex.Replace(Regex.Replace(t, @"座位\s*\S+", "座位 ***"), @"\d{6,}", "******");
}
