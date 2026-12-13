using System.Globalization;
using System.Text.RegularExpressions;
using ExamMode.Models;

namespace ExamMode.Services;

/// <summary>设置项文本解析：关键词、分钟列表、星期、别名、节奏提示、手动考试。</summary>
public static partial class Parsing
{
    private static readonly char[] ListSeparators = [',', '，', ';', '；', '|', ' ', '\n', '\r', '、'];
    private static readonly string[] WeekdayNames = ["一", "二", "三", "四", "五", "六", "日"];

    public static string[] Terms(string? text) =>
        (text ?? "").Split(ListSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static string[] Lines(string? text) =>
        (text ?? "").Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static List<TimeSpan> Minutes(string? text)
    {
        var values = new SortedSet<double>();
        foreach (var part in Terms(text))
            if (double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n > 0 && n <= 1440)
                values.Add(n);
        return values.Select(TimeSpan.FromMinutes).ToList();
    }

    /// <summary>"1,2,3,4,5" → 周一至周五（7 表示周日）。空字符串视为每天。</summary>
    public static HashSet<DayOfWeek> Weekdays(string? text)
    {
        var set = new HashSet<DayOfWeek>();
        foreach (var part in Terms(text))
            if (int.TryParse(part, out var n) && n is >= 1 and <= 7) set.Add(n == 7 ? DayOfWeek.Sunday : (DayOfWeek)n);
        if (set.Count == 0) foreach (var d in Enum.GetValues<DayOfWeek>()) set.Add(d);
        return set;
    }

    public static string WeekdaysToText(IEnumerable<int> isoDays) => string.Join(",", isoDays.OrderBy(x => x));
    public static string WeekdayName(DayOfWeek d) => "周" + WeekdayNames[((int)d + 6) % 7];

    public static Dictionary<string, string> Aliases(string? text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in Lines(text))
        {
            var i = line.IndexOfAny(['=', '＝', '→']);
            if (i <= 0 || i >= line.Length - 1) continue;
            var key = line[..i].Trim();
            var value = line[(i + 1)..].Trim();
            if (key.Length > 0 && value.Length > 0) map[key] = value;
        }
        return map;
    }

    /// <summary>每行 "30:选择题应完成"，表示开考后 30 分钟提示。</summary>
    public static List<PacingPoint> Pacing(string? text)
    {
        var list = new List<PacingPoint>();
        foreach (var line in Lines(text))
        {
            var i = line.IndexOfAny([':', '：', '=', '＝']);
            if (i <= 0 || i >= line.Length - 1) continue;
            if (double.TryParse(line[..i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var m) && m > 0 && m <= 1440)
                list.Add(new PacingPoint(TimeSpan.FromMinutes(m), line[(i + 1)..].Trim()));
        }
        return list.OrderBy(x => x.At).ToList();
    }

    public sealed record ManualExam(DateTime? Date, TimeSpan Start, TimeSpan End, string Subject);

    [GeneratedRegex(@"^\s*(?:(\d{4})[-/.](\d{1,2})[-/.](\d{1,2})\s+)?(\d{1,2})[:：](\d{2})\s*[-—–~～至]\s*(\d{1,2})[:：](\d{2})\s+(.+?)\s*$")]
    private static partial Regex ManualLine();

    /// <summary>每行 "2025-06-07 09:00-11:30 语文"；省略日期表示每天（仍受星期限制）。</summary>
    public static List<ManualExam> ManualExams(string? text, List<string>? errors = null)
    {
        var list = new List<ManualExam>();
        foreach (var line in Lines(text))
        {
            var m = ManualLine().Match(line);
            if (!m.Success) { errors?.Add(line); continue; }
            try
            {
                DateTime? date = m.Groups[1].Success
                    ? new DateTime(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value))
                    : null;
                var start = new TimeSpan(int.Parse(m.Groups[4].Value), int.Parse(m.Groups[5].Value), 0);
                var end = new TimeSpan(int.Parse(m.Groups[6].Value), int.Parse(m.Groups[7].Value), 0);
                if (end <= start) { errors?.Add(line); continue; }
                list.Add(new ManualExam(date, start, end, m.Groups[8].Value.Trim()));
            }
            catch { errors?.Add(line); }
        }
        return list;
    }

    public static string FormatOffset(TimeSpan offset) =>
        offset.TotalMinutes >= 1 ? $"{Math.Ceiling(offset.TotalMinutes):0} 分钟" : $"{offset.TotalSeconds:0} 秒";
    // ───────────── v1.2 ─────────────

    public sealed record SubjectTemplate(string Subject, string? Kind, string Text);

    private static readonly HashSet<string> TemplateKinds = new(StringComparer.OrdinalIgnoreCase)
        { "before", "prebell", "start", "during", "end", "late", "leave" };

    /// <summary>每行 "数学=请检查计算过程"（提示语，对应 {hint}）或 "数学.during=整句模板"（覆盖某类提醒）。</summary>
    public static List<SubjectTemplate> SubjectTemplates(string? text)
    {
        var list = new List<SubjectTemplate>();
        foreach (var line in Lines(text))
        {
            var i = line.IndexOfAny(['=', '＝']);
            if (i <= 0 || i >= line.Length - 1) continue;
            var key = line[..i].Trim();
            var value = line[(i + 1)..].Trim();
            if (value.Length == 0) continue;
            var dot = key.LastIndexOf('.');
            if (dot > 0 && TemplateKinds.Contains(key[(dot + 1)..]))
                list.Add(new SubjectTemplate(key[..dot].Trim(), key[(dot + 1)..].ToLowerInvariant(), value));
            else list.Add(new SubjectTemplate(key, null, value));
        }
        return list;
    }

    /// <summary>每行 "数学: before=10,5,1; during=60,30,15; prebell=2; late=20; leave=40"，覆盖该科目的提醒时间点。</summary>
    public static Dictionary<string, Dictionary<string, string>> SubjectPlans(string? text)
    {
        var map = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in Lines(text))
        {
            var i = line.IndexOfAny([':', '：']);
            if (i <= 0 || i >= line.Length - 1) continue;
            var subject = line[..i].Trim();
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in line[(i + 1)..].Split([';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = part.IndexOfAny(['=', '＝']);
                if (eq > 0) dict[part[..eq].Trim()] = part[(eq + 1)..].Trim();
            }
            if (subject.Length > 0 && dict.Count > 0) map[subject] = dict;
        }
        return map;
    }

    /// <summary>每行 "数学=20,8"：该科目的黄色 / 红色警示分钟数。</summary>
    public static Dictionary<string, (int Warn, int Danger)> Thresholds(string? text)
    {
        var map = new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in Lines(text))
        {
            var i = line.IndexOfAny(['=', '＝', ':', '：']);
            if (i <= 0) continue;
            var nums = Terms(line[(i + 1)..]);
            if (nums.Length >= 2 && int.TryParse(nums[0], out var w) && int.TryParse(nums[1], out var d))
                map[line[..i].Trim()] = (Math.Clamp(w, 0, 600), Math.Clamp(d, 0, 600));
        }
        return map;
    }

    /// <summary>每行 "2026-06-20 期末考试"，用于非考试日的倒计时提示。</summary>
    public static List<(DateTime Date, string Name)> ExamDays(string? text)
    {
        var list = new List<(DateTime, string)>();
        foreach (var line in Lines(text))
        {
            var parts = line.Split([' ', '\t', '　'], 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                list.Add((d.Date, parts[1]));
        }
        return list.OrderBy(x => x.Item1).ToList();
    }

    private static readonly string[] ModuleNames = ["schedule", "clock", "close", "rules", "today", "log"];
    public static string[] AllModules => ModuleNames;

    public static string[] Modules(string? text) =>
        Terms(text).Select(x => x.ToLowerInvariant()).Where(x => ModuleNames.Contains(x)).Distinct().ToArray();

    /// <summary>文案随机池：用 || 或换行分隔多条文案，随机选一条。</summary>
    public static string PickVariant(string? template, Random? random = null)
    {
        template ??= "";
        if (!template.Contains("||") && !template.Contains('\n')) return template;
        var options = template.Split(["||", "\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (options.Length == 0) return "";
        return options[(random ?? Random.Shared).Next(options.Length)];
    }

    public static TimeSpan? SingleMinutes(string? text) =>
        double.TryParse((text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n >= 0 && n <= 1440 ? TimeSpan.FromMinutes(n) : null;
}
