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
    // 自由文本：周三 14:00-14:45 数学 @高二3班 [单]；考场与单双周标签均可省略。
    private static readonly Regex FreeLine = new(@"^\s*(周[一二三四五六日天]|星期[一二三四五六日天]|[1-7])\s+(\d{1,2})[:：](\d{2})\s*[-—–~～至]\s*(\d{1,2})[:：](\d{2})\s+([^\s@\[]+)(?:\s*@([^\s\[]+))?\s*(?:\[([^\]]+)\])?\s*$", RegexOptions.Compiled);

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

    /// <summary>把各种写法（单 / 单周 / odd / 1 …）统一成 all / odd / even。</summary>
    public static string NormalizeParity(string? raw)
    {
        var t = (raw ?? "").Trim().ToLowerInvariant();
        if (t is "单" or "单周" or "odd" or "o" or "1") return "odd";
        if (t is "双" or "双周" or "even" or "e" or "2") return "even";
        return "all";
    }

    public static string ParityLabel(string parity) => parity switch { "odd" => "单周", "even" => "双周", _ => "每周" };
    public static string Opposite(string parity) => parity switch { "odd" => "even", "even" => "odd", _ => "all" };

    private static List<string> CleanDates(List<string>? dates) => (dates ?? [])
        .Select(d => d?.Trim() ?? "")
        .Where(d => DateTime.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        .Distinct().OrderBy(d => d, StringComparer.Ordinal).ToList();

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
            x.Room = (x.Room ?? "").Trim();
            x.Parity = NormalizeParity(x.Parity);
            x.SkipDates = CleanDates(x.SkipDates);
            x.ForceDates = CleanDates(x.ForceDates);
            if (string.IsNullOrWhiteSpace(x.Id) || !ids.Add(x.Id)) { x.Id = Guid.NewGuid().ToString("N")[..8]; ids.Add(x.Id); }
            if (!TimeSpan.TryParse(x.Start, CultureInfo.InvariantCulture, out var t) || t < TimeSpan.Zero || t >= TimeSpan.FromDays(1)) x.Start = "14:00";
            else x.Start = Fmt(t);
        }
        foreach (var t in doc.Templates) t.Parity = NormalizeParity(t.Parity);
        if (doc.Templates.Count == 0) doc.Templates = DefaultTemplates.Select(t => new SlotTemplate
        { Name = t.Name, Kind = t.Kind, Duration = t.Duration, Favorite = t.Favorite }).ToList();
    }

    public static TimeSpan StartOf(WeekSlot x) => TimeSpan.TryParse(x.Start, CultureInfo.InvariantCulture, out var t) ? t : TimeSpan.FromHours(14);
    public static TimeSpan EndOf(WeekSlot x) => StartOf(x) + TimeSpan.FromMinutes(x.Duration);

    public static int WeekdayOf(DateTime date) => ((int)date.DayOfWeek + 6) % 7 + 1;

    /// <summary>某槽位在某天的状态：skip 例外停用 / force 强制启用 / off 已停用 / weekday 星期不符 / parity 单双周不符 / on 正常生效。</summary>
    public static string StatusOn(WeekSlot x, DateTime date, string parity)
    {
        var key = date.ToString("yyyy-MM-dd");
        if (x.SkipDates.Contains(key)) return "skip";
        if (x.ForceDates.Contains(key)) return "force";
        if (!x.Enabled) return "off";
        if (x.Weekday != WeekdayOf(date)) return "weekday";
        if (x.Parity != "all" && x.Parity != parity) return "parity";
        return "on";
    }

    /// <summary>指定日期实际生效的槽位。优先级：例外日期（停用）&gt; 强制启用 &gt; 星期 / 单双周 / 启用状态。未填科目的槽位始终忽略。</summary>
    public static IEnumerable<WeekSlot> Occurrences(WeeklyPlanDoc doc, DateTime date, string parity)
    {
        foreach (var x in doc.Slots)
        {
            if (x.Subject.Length == 0) continue;
            if (StatusOn(x, date, parity) is "on" or "force") yield return x;
        }
    }

    // ───────────────────────── 校验与修正建议 ─────────────────────────

    private static bool Overlap(WeekSlot a, WeekSlot b) => StartOf(a) < EndOf(b) && StartOf(b) < EndOf(a);

    /// <summary>
    /// 校验周计划。<paramref name="parityOf"/> 提供时，还会检查「强制启用日期」与当天其他安排的冲突，
    /// 以及例外日期自相矛盾 / 长期过期的问题。
    /// </summary>
    public static List<PlanIssue> Validate(WeeklyPlanDoc doc, int minGapMinutes = 0, Func<DateTime, string>? parityOf = null, DateTime? today = null)
    {
        var issues = new List<PlanIssue>();
        foreach (var x in doc.Slots)
        {
            if (x.Subject.Length == 0) issues.Add(new("error", x.Id, "未填写科目，无法识别（该槽位不会触发考试模式）", "delete"));
            if (EndOf(x) > TimeSpan.FromDays(1)) issues.Add(new("error", x.Id, $"{Name(x.Weekday)} {x.Start} 起 {x.Duration} 分钟会跨过午夜", "trim", ((int)(TimeSpan.FromDays(1) - StartOf(x)).TotalMinutes).ToString()));
            var both = x.SkipDates.Intersect(x.ForceDates).ToList();
            if (both.Count > 0) issues.Add(new("warn", x.Id, $"「{x.Subject}」的 {string.Join("、", both)} 同时被设为停用与强制启用（停用优先）", "dropforce", string.Join(",", both)));
        }

        var live = doc.Slots.Where(x => x.Enabled && x.Subject.Length > 0).ToList();
        for (var i = 0; i < live.Count; i++)
            for (var j = i + 1; j < live.Count; j++)
            {
                var a = live[i]; var b = live[j];
                if (a.Weekday != b.Weekday) continue;
                if (a.Parity != "all" && b.Parity != "all" && a.Parity != b.Parity) continue;
                var scope = a.Parity == "all" && b.Parity == "all" ? "" : $"（{ParityLabel(a.Parity != "all" ? a.Parity : b.Parity)}）";
                if (a.Start == b.Start && a.Subject == b.Subject && a.Duration == b.Duration)
                { issues.Add(new("warn", b.Id, $"{Name(a.Weekday)} {a.Start} 的「{a.Subject}」重复安排{scope}", "delete")); continue; }
                var (first, second) = StartOf(a) <= StartOf(b) ? (a, b) : (b, a);
                if (EndOf(first) > StartOf(second))
                    issues.Add(new("error", second.Id, $"{Name(a.Weekday)}{scope} 「{first.Subject}」({first.Start}-{Fmt(EndOf(first))}) 与「{second.Subject}」({second.Start}) 时间重叠", "shift", Fmt(EndOf(first))));
                else if (minGapMinutes > 0 && (StartOf(second) - EndOf(first)).TotalMinutes < minGapMinutes)
                    issues.Add(new("warn", second.Id, $"{Name(a.Weekday)}{scope} 「{first.Subject}」与「{second.Subject}」间隔不足 {minGapMinutes} 分钟"));
            }

        // 单周与双周安排完全相同 → 可以合并成「每周」，计划更简洁。
        foreach (var odd in live.Where(x => x.Parity == "odd"))
        {
            var twin = live.FirstOrDefault(y => y.Parity == "even" && y.Weekday == odd.Weekday && y.Start == odd.Start && y.Duration == odd.Duration
                                                && y.Subject == odd.Subject && y.Room == odd.Room && y.Keywords == odd.Keywords);
            if (twin is not null)
                issues.Add(new("info", odd.Id, $"{Name(odd.Weekday)} {odd.Start} 的「{odd.Subject}」单周、双周安排完全相同，可合并为「每周」", "merge", twin.Id));
        }

        // 强制启用日期：当天是否与其他安排重叠（常规重叠已在上面报告，这里只补「非常规生效」的组合）。
        if (parityOf is not null)
        {
            var forceDays = doc.Slots.Where(x => x.Subject.Length > 0).SelectMany(x => x.ForceDates).Distinct().Take(120).ToList();
            foreach (var key in forceDays)
            {
                if (!DateTime.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) continue;
                var parity = parityOf(day);
                var occ = Occurrences(doc, day, parity).ToList();
                for (var i = 0; i < occ.Count; i++)
                    for (var j = i + 1; j < occ.Count; j++)
                    {
                        var a = occ[i]; var b = occ[j];
                        var aForced = StatusOn(a, day, parity) == "force" && !(a.Enabled && a.Weekday == WeekdayOf(day) && (a.Parity == "all" || a.Parity == parity));
                        var bForced = StatusOn(b, day, parity) == "force" && !(b.Enabled && b.Weekday == WeekdayOf(day) && (b.Parity == "all" || b.Parity == parity));
                        if ((!aForced && !bForced) || !Overlap(a, b)) continue;
                        var forced = aForced ? a : b; var other = aForced ? b : a;
                        issues.Add(new("error", forced.Id, $"{key} 强制启用的「{forced.Subject}」({forced.Start}) 与当天「{other.Subject}」({other.Start}) 时间重叠", "dropforce", key));
                    }
            }
        }

        // 长期过期的例外日期（已过去 30 天以上）建议清理，保持计划清爽。
        var now = (today ?? DateTime.Now).Date;
        var stale = doc.Slots.Sum(x => x.SkipDates.Concat(x.ForceDates).Count(d => DateTime.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dd) && dd < now.AddDays(-30)));
        if (stale > 0) issues.Add(new("info", "", $"有 {stale} 个已过去 30 天以上的例外日期，可以清理", "prune", "30"));
        return issues;
    }

    /// <summary>
    /// 一键校准单双周：把 <paramref name="anchor"/> 所在的周标记为 <paramref name="kind"/>（odd / even）。
    /// 做法是把「基准日」设为某个单周的周一，并切换到自定义基准日来源；设置页与工作室共用，保证两边行为一致。
    /// </summary>
    public static string CalibrateParity(ExamSettings s, DateTime anchor, string kind)
    {
        if (kind is not ("odd" or "even")) throw new ArgumentException("kind 必须是 odd 或 even");
        var monday = anchor.Date.AddDays(-(((int)anchor.DayOfWeek + 6) % 7));
        s.WeekParitySource = "custom";
        s.WeekParityBaseDate = (kind == "odd" ? monday : monday.AddDays(-7)).ToString("yyyy-MM-dd");
        return $"{monday:MM-dd} 起的一周校准为{(kind == "odd" ? "单周" : "双周")}";
    }

    /// <summary>周计划的文字概览（设置页展示）：同一时间段单周、双周考不同科目时并排显示。</summary>
    public static string Summarize(WeeklyPlanDoc doc)
    {
        var live = doc.Slots.Where(x => x.Subject.Length > 0).ToList();
        if (live.Count == 0) return "还没有安排每周周测。可在「可视化工作室」的周计划里添加。";
        static string Desc(WeekSlot x) => x.Subject + (x.Room.Length > 0 ? "@" + x.Room : "") + (x.Enabled ? "" : "（已停用）");
        var sb = new StringBuilder();
        foreach (var day in live.GroupBy(x => x.Weekday).OrderBy(g => g.Key))
            foreach (var cluster in day.GroupBy(x => (x.Start, x.Duration)).OrderBy(g => g.Key.Start))
            {
                var items = cluster.ToList();
                var span = $"{cluster.Key.Start}–{Fmt(StartOf(items[0]) + TimeSpan.FromMinutes(cluster.Key.Duration))}";
                var text = items.Count == 1 && items[0].Parity == "all"
                    ? Desc(items[0])
                    : string.Join(" ｜ ", items.OrderBy(x => x.Parity == "odd" ? 0 : x.Parity == "even" ? 1 : 2).Select(x => $"{ParityLabel(x.Parity)}：{Desc(x)}"));
                sb.AppendLine($"{Name(day.Key)}  {span}  {text}");
            }
        return sb.ToString().TrimEnd();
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
                if (copy.Slots.Any(x => x.Weekday == wd && x.Subject == m.Subject && x.Start == Fmt(m.Start) && x.Duration == (int)(m.End - m.Start).TotalMinutes && x.Parity == NormalizeParity(m.Parity))) continue;
                copy.Slots.Add(new WeekSlot
                {
                    Weekday = wd, Start = Fmt(m.Start), Duration = Math.Max(1, (int)(m.End - m.Start).TotalMinutes),
                    Subject = m.Subject, Room = m.Room, Parity = NormalizeParity(m.Parity), Kind = "周测", Note = "由旧手动计划迁移"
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

    private static bool SameSlot(WeekSlot a, WeekSlot b) =>
        a.Weekday == b.Weekday && a.Start == b.Start && a.Subject == b.Subject && a.Duration == b.Duration && a.Parity == b.Parity;

    /// <summary>
    /// 解析 CSV / 制表符 / 自由文本行（「周三 14:00-14:45 数学 @高二3班 [单]」）。仅预览，不写入。
    /// <paramref name="defaultParity"/>：行内没有明确写单双周时采用的默认值（all / odd / even）。
    /// 同一时间的「单周」与「双周」安排视为两条不同的计划，不会被当作重复。
    /// </summary>
    public static List<ImportRow> ParseText(string text, WeeklyPlanDoc existing, string defaultParity = "all")
    {
        var rows = new List<ImportRow>();
        var fallback = NormalizeParity(defaultParity);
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
                var tag = free.Groups[8].Success ? free.Groups[8].Value : "";
                if (wd == 0 || en <= st || st.TotalHours >= 24 || en.TotalHours > 24 || st.Minutes > 59 || en.Minutes > 59) err = "星期或时间不合法";
                else slot = new WeekSlot
                {
                    Weekday = wd, Start = Fmt(st), Duration = (int)(en - st).TotalMinutes, Subject = free.Groups[6].Value, Room = free.Groups[7].Value,
                    Parity = tag.Length > 0 ? NormalizeParity(tag) : fallback
                };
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
                    else if (!TimeSpan.TryParse(c[1].Replace('：', ':'), CultureInfo.InvariantCulture, out var st) || st < TimeSpan.Zero || st >= TimeSpan.FromDays(1)) err = $"开始时间「{c[1]}」格式应为 HH:mm";
                    else if (!int.TryParse(c[2], out var dur) || dur is < 1 or > 600) err = "时长应为 1—600 分钟";
                    else
                    {
                        string Col(int k) => k < c.Count ? c[k] : "";
                        var p = Col(6).Trim();
                        slot = new WeekSlot
                        {
                            Weekday = wd, Start = Fmt(st), Duration = dur, Subject = Col(3), Title = Col(4), Room = Col(5),
                            Parity = p.Length == 0 ? fallback : NormalizeParity(p),
                            Enabled = Col(7) is not ("否" or "0" or "false" or "停用"),
                            Keywords = Col(8), ReminderPlan = Col(9), StageTemplate = Col(10)
                        };
                        if (slot.Subject.Length == 0) { err = "科目不能为空"; slot = null; }
                    }
                }
            }
            if (slot is null) { rows.Add(new ImportRow(i + 1, "error", err, null)); continue; }
            var dup = existing.Slots.Any(x => SameSlot(x, slot)) || rows.Any(r => r.Status == "ok" && r.Slot is not null && SameSlot(r.Slot, slot));
            rows.Add(dup ? new ImportRow(i + 1, "skip", "已存在相同安排，跳过", slot) : new ImportRow(i + 1, "ok", "可导入", slot));
        }
        return rows;
    }

    // ───────────────────────── 周视图数据 ─────────────────────────

    /// <summary>
    /// 一周的视图数据：每天的单双周 / 周次、实际生效的安排、被例外停用的安排（只统计「本来会生效」的），
    /// 以及每个槽位当天的状态（用于界面区分「单双周不符」「已停用」「强制启用」等）。
    /// </summary>
    public static object WeekView(WeeklyPlanDoc doc, DateTime anyDayInWeek, Func<DateTime, ParityInfo> infoOf)
    {
        var monday = anyDayInWeek.Date.AddDays(-(((int)anyDayInWeek.DayOfWeek + 6) % 7));
        var days = new List<object>();
        var weekParities = new List<string>();
        for (var i = 0; i < 7; i++)
        {
            var d = monday.AddDays(i);
            var key = d.ToString("yyyy-MM-dd");
            var info = infoOf(d);
            var parity = info.Parity;
            weekParities.Add(parity);
            var items = Occurrences(doc, d, parity).OrderBy(x => x.Start)
                .Select(x => new { x.Id, x.Subject, x.Title, x.Start, end = Fmt(EndOf(x)), x.Duration, x.Room, x.Kind, forced = x.ForceDates.Contains(key) && StatusOn(x, d, parity) == "force" }).ToList();
            var states = doc.Slots.Where(x => x.Weekday == i + 1 || x.ForceDates.Contains(key) || x.SkipDates.Contains(key))
                .ToDictionary(x => x.Id, x => StatusOn(x, d, parity));
            // 被例外停用：必须是「不被例外时本来会生效」的安排，否则不算影响。
            var skipped = doc.Slots.Where(x => x.SkipDates.Contains(key) && x.Enabled && x.Weekday == i + 1 && (x.Parity == "all" || x.Parity == parity))
                .Select(x => new { x.Id, x.Subject, x.Start }).ToList();
            days.Add(new { date = key, weekday = i + 1, parity, parityText = parity == "odd" ? "单周" : "双周", weekNo = info.WeekNo, items, skipped, states });
        }
        var first = infoOf(monday);
        return new { monday = monday.ToString("yyyy-MM-dd"), mixed = weekParities.Distinct().Count() > 1, parity = first.Parity, parityText = ParityLabel(first.Parity), weekNo = first.WeekNo, source = first.Source, reliable = first.Reliable, days };
    }
}
