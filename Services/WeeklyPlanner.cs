using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using ExamMode.Models;

namespace ExamMode.Services;

/// <summary>每周固定周测的一个槽位：星期 × 时间段。可视化周计划（SCHED-01）的最小单元。</summary>
public sealed class WeekSlot
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    /// <summary>1=周一 … 7=周日</summary>
    public int Weekday { get; set; } = 1;
    public string Start { get; set; } = "14:00";
    public int Duration { get; set; } = 45;
    public string Subject { get; set; } = "";
    public string Title { get; set; } = "";
    public string Room { get; set; } = "";
    public string Keywords { get; set; } = "";
    /// <summary>all / odd / even</summary>
    public string Parity { get; set; } = "all";
    public string ReminderPlan { get; set; } = "";
    public string StageTemplate { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>例外日期（yyyy-MM-dd）：这些日期不启用（调休、运动会等）。</summary>
    public List<string> SkipDates { get; set; } = [];
    /// <summary>强制启用日期：即使星期、单双周或停用状态不匹配，也在这些日期启用。</summary>
    public List<string> ForceDates { get; set; } = [];
    public string Note { get; set; } = "";
    public string Kind { get; set; } = "周测";
}

public sealed class SlotTemplate
{
    public string Name { get; set; } = "";
    public string Subject { get; set; } = "";
    public int Duration { get; set; } = 45;
    public string Kind { get; set; } = "周测";
    public string Parity { get; set; } = "all";
    public string ReminderPlan { get; set; } = "";
    public string StageTemplate { get; set; } = "";
    public bool Favorite { get; set; }
}

public sealed class WeeklyPlanDoc
{
    public int Version { get; set; } = 1;
    public List<WeekSlot> Slots { get; set; } = [];
    public List<SlotTemplate> Templates { get; set; } = [];
    public string MigratedAt { get; set; } = "";
}

public sealed record PlanIssue(string Level, string SlotId, string Message, string FixKind = "", string FixArg = "");
public sealed record ImportRow(int Line, string Status, string Message, WeekSlot? Slot);
public sealed record MigrationReport(int Created, int KeptLines, int Errors, List<string> Notes, bool Applied);

public static class WeeklyPlanner
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string? _cacheKey;
    private static WeeklyPlanDoc? _cacheDoc;
    private static readonly object CacheGate = new();
    private static readonly Regex FreeLine = new(@"^\s*(周[一二三四五六日天]|星期[一二三四五六日天]|[1-7])\s+(\d{1,2})[:：](\d{2})\s*[-—–~～至]\s*(\d{1,2})[:：](\d{2})\s+(\S+)(?:\s+@(\S+))?\s*$", RegexOptions.Compiled);

    public static IReadOnlyList<SlotTemplate> DefaultTemplates { get; } =
    [
        new() { Name = "周测 45 分钟", Kind = "周测", Duration = 45, Favorite = true },
        new() { Name = "周测 60 分钟", Kind = "周测", Duration = 60 },
        new() { Name = "月考 90 分钟", Kind = "月考", Duration = 90 },
        new() { Name = "随堂测 15 分钟", Kind = "随堂测", Duration = 15, Favorite = true },
        new() { Name = "听写 15 分钟", Kind = "听写", Duration = 15 },
        new() { Name = "限时练 30 分钟", Kind = "限时练", Duration = 30, Favorite = true },
        new() { Name = "限时练 40 分钟", Kind = "限时练", Duration = 40 }
    ];

    public static WeeklyPlanDoc Load(ExamSettings s)
    {
        var raw = s.WeeklyPlanJson ?? "";
        lock (CacheGate)
        {
            if (_cacheDoc is not null && raw == _cacheKey) return _cacheDoc;
            WeeklyPlanDoc doc;
            try { doc = raw.Trim().Length == 0 ? new WeeklyPlanDoc() : JsonSerializer.Deserialize<WeeklyPlanDoc>(raw, Json) ?? new WeeklyPlanDoc(); }
            catch { doc = new WeeklyPlanDoc(); }
            Normalize(doc);
            _cacheKey = raw; _cacheDoc = doc;
            return doc;
        }
    }

    public static void Save(ExamSettings s, WeeklyPlanDoc doc)
    {
        Normalize(doc);
        s.WeeklyPlanJson = JsonSerializer.Serialize(doc, Json);
    }

    public static void Normalize(WeeklyPlanDoc doc)
    {
        doc.Slots ??= [];
        doc.Templates ??= [];
        var ids = new HashSet<string>();
        foreach (var x in doc.Slots)
        {
            x.Weekday = Math.Clamp(x.Weekday, 1, 7);
            x.Duration = Math.Clamp(x.Duration, 1, 600);
            x.Subject = (x.Subject ?? "").Trim();
            x.Title = (x.Title ?? "").Trim();
            x.Parity = x.Parity is "odd" or "even" ? x.Parity : "all";
            x.SkipDates ??= []; x.ForceDates ??= [];
            if (string.IsNullOrWhiteSpace(x.Id) || !ids.Add(x.Id)) { x.Id = Guid.NewGuid().ToString("N")[..8]; ids.Add(x.Id); }
            if (!TimeSpan.TryParse(x.Start, CultureInfo.InvariantCulture, out var t) || t < TimeSpan.Zero || t >= TimeSpan.FromDays(1)) x.Start = "14:00";
            else x.Start = Fmt(t);
        }
        if (doc.Templates.Count == 0) doc.Templates = DefaultTemplates.Select(t => new SlotTemplate
        { Name = t.Name, Kind = t.Kind, Duration = t.Duration, Favorite = t.Favorite }).ToList();
    }

    public static TimeSpan StartOf(WeekSlot x) => TimeSpan.TryParse(x.Start, CultureInfo.InvariantCulture, out var t) ? t : TimeSpan.FromHours(14);
    public static TimeSpan EndOf(WeekSlot x) => StartOf(x) + TimeSpan.FromMinutes(x.Duration);

    /// <summary>指定日期实际生效的槽位。优先级：例外日期（停用）&gt; 强制启用 &gt; 星期 / 单双周 / 启用状态。</summary>
    public static IEnumerable<WeekSlot> Occurrences(WeeklyPlanDoc doc, DateTime date, string parity)
    {
        var key = date.ToString("yyyy-MM-dd");
        foreach (var x in doc.Slots)
        {
            if (x.Subject.Length == 0) continue;
            if (x.SkipDates.Contains(key)) continue;
            if (x.ForceDates.Contains(key)) { yield return x; continue; }
            if (!x.Enabled) continue;
            if (x.Weekday != ((int)date.DayOfWeek + 6) % 7 + 1) continue;
            if (x.Parity != "all" && x.Parity != parity) continue;
            yield return x;
        }
    }

    // ───────────────────────── 校验与修正建议 ─────────────────────────

    public static List<PlanIssue> Validate(WeeklyPlanDoc doc, int minGapMinutes = 0)
    {
        var issues = new List<PlanIssue>();
        foreach (var x in doc.Slots)
        {
            if (x.Subject.Length == 0) issues.Add(new("error", x.Id, "未填写科目，无法识别（该槽位不会触发考试模式）", "delete"));
            if (EndOf(x) > TimeSpan.FromDays(1)) issues.Add(new("error", x.Id, $"{Name(x.Weekday)} {x.Start} 起 {x.Duration} 分钟会跨过午夜", "trim", ((int)(TimeSpan.FromDays(1) - StartOf(x)).TotalMinutes).ToString()));
        }
        var live = doc.Slots.Where(x => x.Enabled && x.Subject.Length > 0).ToList();
        for (var i = 0; i < live.Count; i++)
            for (var j = i + 1; j < live.Count; j++)
            {
                var a = live[i]; var b = live[j];
                if (a.Weekday != b.Weekday) continue;
                if (a.Parity != "all" && b.Parity != "all" && a.Parity != b.Parity) continue;
                if (a.Start == b.Start && a.Subject == b.Subject && a.Duration == b.Duration)
                { issues.Add(new("warn", b.Id, $"{Name(a.Weekday)} {a.Start} 的「{a.Subject}」重复安排", "delete")); continue; }
                var (first, second) = StartOf(a) <= StartOf(b) ? (a, b) : (b, a);
                if (EndOf(first) > StartOf(second))
                    issues.Add(new("error", second.Id, $"{Name(a.Weekday)} 「{first.Subject}」({first.Start}-{Fmt(EndOf(first))}) 与「{second.Subject}」({second.Start}) 时间重叠", "shift", Fmt(EndOf(first))));
                else if (minGapMinutes > 0 && (StartOf(second) - EndOf(first)).TotalMinutes < minGapMinutes)
                    issues.Add(new("warn", second.Id, $"{Name(a.Weekday)} 「{first.Subject}」与「{second.Subject}」间隔不足 {minGapMinutes} 分钟"));
            }
        return issues;
    }

    public static string Name(int weekday) => "周" + "一二三四五六日"[Math.Clamp(weekday, 1, 7) - 1];
    private static string Fmt(TimeSpan t) => $"{(int)t.TotalHours:00}:{t.Minutes:00}";

    // ───────────────────────── 迁移旧配置 ─────────────────────────

    /// <summary>把「每天重复」的旧手动计划行迁移成周计划槽位；带明确日期的单次考试保留在原处。迁移前自动备份，可回退。</summary>
    public static MigrationReport Migrate(ExamSettings s, bool apply)
    {
        var notes = new List<string>();
        var doc = Load(s);
        var copy = JsonSerializer.Deserialize<WeeklyPlanDoc>(JsonSerializer.Serialize(doc, Json), Json) ?? new WeeklyPlanDoc();
        var weekdays = Parsing.Weekdays(s.ActiveWeekdays);
        var kept = new List<string>();
        var created = 0; var errors = 0;
        var all = Parsing.Lines(s.ManualExams);
        foreach (var line in all)
        {
            var errs = new List<string>();
            var parsed = Parsing.ManualExams(line, errs);
            if (errs.Count > 0 || parsed.Count != 1) { kept.Add(line); errors++; notes.Add($"保留无法解析的行：{line}"); continue; }
            var m = parsed[0];
            if (m.Date is not null) { kept.Add(line); continue; }
            foreach (var d in weekdays.OrderBy(x => ((int)x + 6) % 7))
            {
                var wd = ((int)d + 6) % 7 + 1;
                if (copy.Slots.Any(x => x.Weekday == wd && x.Subject == m.Subject && x.Start == Fmt(m.Start) && x.Duration == (int)(m.End - m.Start).TotalMinutes)) continue;
                copy.Slots.Add(new WeekSlot
                {
                    Weekday = wd, Start = Fmt(m.Start), Duration = Math.Max(1, (int)(m.End - m.Start).TotalMinutes),
                    Subject = m.Subject, Room = m.Room, Parity = m.Parity, Kind = "周测", Note = "由旧手动计划迁移"
                });
                created++;
            }
            notes.Add($"迁移：{line} → {weekdays.Count} 个星期槽位");
        }
        if (apply)
        {
            if (created > 0 || kept.Count != all.Length)
            {
                s.WeeklyPlanBackup = JsonSerializer.Serialize(new { at = DateTime.Now.ToString("s"), manualExams = s.ManualExams, activeWeekdays = s.ActiveWeekdays, plan = s.WeeklyPlanJson }, Json);
                copy.MigratedAt = DateTime.Now.ToString("s");
                s.ManualExams = string.Join("\n", kept);
                Save(s, copy);
            }
            s.PlannerMigrated = true;
        }
        return new MigrationReport(created, kept.Count, errors, notes, apply);
    }

    public static bool Rollback(ExamSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.WeeklyPlanBackup)) return false;
        try
        {
            using var doc = JsonDocument.Parse(s.WeeklyPlanBackup);
            var r = doc.RootElement;
            s.ManualExams = r.TryGetProperty("manualExams", out var m) ? m.GetString() ?? "" : s.ManualExams;
            s.WeeklyPlanJson = r.TryGetProperty("plan", out var p) ? p.GetString() ?? "" : "";
            s.WeeklyPlanBackup = "";
            s.PlannerMigrated = false;
            return true;
        }
        catch { return false; }
    }

    // ───────────────────────── CSV / 粘贴解析 ─────────────────────────

    public const string CsvHeader = "星期,开始,时长(分钟),科目,名称,考场,单双周,启用,关键词,提醒方案,阶段模板";

    public static string ToCsv(WeeklyPlanDoc doc)
    {
        var sb = new StringBuilder("\uFEFF").AppendLine(CsvHeader);
        foreach (var x in doc.Slots.OrderBy(x => x.Weekday).ThenBy(x => x.Start))
            sb.AppendLine(string.Join(",", new[] { Name(x.Weekday), x.Start, x.Duration.ToString(), x.Subject, x.Title, x.Room,
                x.Parity switch { "odd" => "单", "even" => "双", _ => "全" }, x.Enabled ? "是" : "否", x.Keywords, x.ReminderPlan, x.StageTemplate }.Select(Q)));
        return sb.ToString();
    }

    public static string CsvTemplate() =>
        "\uFEFF" + CsvHeader + "\n周三,14:00,45,数学,数学周测,,全,是,数学;周测,默认,\n周五,15:30,30,英语,英语限时练,,单,是,,,\n";

    private static string Q(string? v)
    {
        v ??= "";
        return v.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    private static List<string> SplitCsv(string line, char sep)
    {
        var cols = new List<string>(); var sb = new StringBuilder(); var q = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (q) { if (c == '"') { if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; } else q = false; } else sb.Append(c); }
            else if (c == '"') q = true;
            else if (c == sep) { cols.Add(sb.ToString().Trim()); sb.Clear(); }
            else sb.Append(c);
        }
        cols.Add(sb.ToString().Trim());
        return cols;
    }

    private static int ParseWeekday(string t)
    {
        t = t.Trim().Replace("星期", "周");
        if (int.TryParse(t, out var n) && n is >= 1 and <= 7) return n;
        if (t.StartsWith('周') && t.Length >= 2) { var i = "一二三四五六日天".IndexOf(t[1]); if (i >= 0) return i >= 6 ? 7 : i + 1; }
        return 0;
    }

    /// <summary>解析 CSV / 制表符 / 自由文本行（「周三 14:00-14:45 数学 @高二3班」）。仅预览，不写入。</summary>
    public static List<ImportRow> ParseText(string text, WeeklyPlanDoc existing)
    {
        var rows = new List<ImportRow>();
        var lines = (text ?? "").Replace("\uFEFF", "").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith('#')) continue;
            if (raw.StartsWith("星期") && raw.Contains("开始")) continue;
            var free = FreeLine.Match(raw);
            WeekSlot? slot = null; var err = "";
            if (free.Success)
            {
                var wd = ParseWeekday(free.Groups[1].Value);
                var st = new TimeSpan(int.Parse(free.Groups[2].Value), int.Parse(free.Groups[3].Value), 0);
                var en = new TimeSpan(int.Parse(free.Groups[4].Value), int.Parse(free.Groups[5].Value), 0);
                if (wd == 0 || en <= st) err = "星期或时间不合法";
                else slot = new WeekSlot { Weekday = wd, Start = Fmt(st), Duration = (int)(en - st).TotalMinutes, Subject = free.Groups[6].Value, Room = free.Groups[7].Value };
            }
            else
            {
                var sep = raw.Contains('\t') ? '\t' : raw.Contains(',') ? ',' : raw.Contains('，') ? '，' : ';';
                var c = SplitCsv(raw, sep);
                if (c.Count < 4) err = "列数不足（至少需要：星期、开始、时长、科目）";
                else
                {
                    var wd = ParseWeekday(c[0]);
                    if (wd == 0) err = $"无法识别星期「{c[0]}」";
                    else if (!TimeSpan.TryParse(c[1].Replace('：', ':'), CultureInfo.InvariantCulture, out var st)) err = $"开始时间「{c[1]}」格式应为 HH:mm";
                    else if (!int.TryParse(c[2], out var dur) || dur is < 1 or > 600) err = "时长应为 1—600 分钟";
                    else
                    {
                        string Col(int k) => k < c.Count ? c[k] : "";
                        slot = new WeekSlot
                        {
                            Weekday = wd, Start = Fmt(st), Duration = dur, Subject = Col(3), Title = Col(4), Room = Col(5),
                            Parity = Col(6) is "单" or "odd" ? "odd" : Col(6) is "双" or "even" ? "even" : "all",
                            Enabled = Col(7) is not ("否" or "0" or "false" or "停用"),
                            Keywords = Col(8), ReminderPlan = Col(9), StageTemplate = Col(10)
                        };
                        if (slot.Subject.Length == 0) { err = "科目不能为空"; slot = null; }
                    }
                }
            }
            if (slot is null) { rows.Add(new ImportRow(i + 1, "error", err, null)); continue; }
            var dup = existing.Slots.Any(x => x.Weekday == slot.Weekday && x.Start == slot.Start && x.Subject == slot.Subject && x.Duration == slot.Duration);
            rows.Add(dup ? new ImportRow(i + 1, "skip", "已存在相同安排，跳过", slot) : new ImportRow(i + 1, "ok", "可导入", slot));
        }
        return rows;
    }

    // ───────────────────────── 周视图数据 ─────────────────────────

    public static object WeekView(WeeklyPlanDoc doc, DateTime anyDayInWeek, Func<DateTime, string> parityOf)
    {
        var monday = anyDayInWeek.Date.AddDays(-(((int)anyDayInWeek.DayOfWeek + 6) % 7));
        var days = new List<object>();
        for (var i = 0; i < 7; i++)
        {
            var d = monday.AddDays(i);
            var key = d.ToString("yyyy-MM-dd");
            var parity = parityOf(d);
            var items = Occurrences(doc, d, parity).OrderBy(x => x.Start)
                .Select(x => new { x.Id, x.Subject, x.Title, x.Start, end = Fmt(EndOf(x)), x.Duration, x.Room, x.Kind, forced = x.ForceDates.Contains(key) }).ToList();
            var skipped = doc.Slots.Where(x => x.SkipDates.Contains(key)).Select(x => new { x.Id, x.Subject, x.Start }).ToList();
            days.Add(new { date = key, weekday = i + 1, parity, parityText = parity == "odd" ? "单周" : "双周", items, skipped });
        }
        return new { monday = monday.ToString("yyyy-MM-dd"), days };
    }
}
