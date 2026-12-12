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
}
