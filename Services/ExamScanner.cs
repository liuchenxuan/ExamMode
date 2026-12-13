using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared.Models.Profile;
using ExamMode.Models;

namespace ExamMode.Services;

public class ExamScanner(ILessonsService lessons, IProfileService profile, SettingsStore store)
{
    /// <summary>计算指定日期的单双周（"odd" / "even"）。优先读取 ClassIsland 多周轮换，失败或自定义时按基准日 / ISO 周计算。</summary>
    public virtual string GetWeekParity(DateTime date)
    {
        var s = store.Settings;
        if (s.WeekParitySource == "classisland")
        {
            try
            {
                var positions = lessons.GetCyclePositionsByDate(date);
                if (positions is { Count: > 0 })
                    return positions[0] % 2 == 1 ? "odd" : "even";
            }
            catch { /* fallback */ }
        }
        var baseText = !string.IsNullOrWhiteSpace(s.WeekParityBaseDate) ? s.WeekParityBaseDate : s.SemesterStart;
        if (DateTime.TryParse(baseText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var baseDate))
        {
            var baseMonday = baseDate.Date.AddDays(-(((int)baseDate.DayOfWeek + 6) % 7));
            var curMonday = date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
            var weeks = (int)Math.Floor((curMonday - baseMonday).TotalDays / 7.0);
            return ((weeks % 2) + 2) % 2 == 0 ? "odd" : "even";
        }
        var iso = ISOWeek.GetWeekOfYear(date);
        return iso % 2 == 1 ? "odd" : "even";
    }

    public string GetWeekParityText(DateTime date) => GetWeekParity(date) == "odd" ? "单周" : "双周";

    /// <summary>读取指定日期的全部考试：课表识别 + 手动考试计划，已应用星期、单双周、排除词、最短时长、别名与课表拆分。</summary>
    public IReadOnlyList<ExamDefinition> Scan(DateTime date)
    {
        var s = store.Settings;
        var result = new List<ExamDefinition>();
        var weekdays = Parsing.Weekdays(s.ActiveWeekdays);
        var weekdayOk = weekdays.Contains(date.DayOfWeek);
        var parity = GetWeekParity(date);
        var globalParityOk = s.WeekParityMode == "all" || s.WeekParityMode == parity;
        var aliases = Parsing.Aliases(s.SubjectAliases);
        var splitRules = Parsing.SplitRules(s.SplitRules);

        if (weekdayOk && globalParityOk)
        {
            foreach (var raw in ScanLessons(date, s, aliases))
                result.AddRange(ApplySplit(raw, splitRules, parity, aliases));
        }

        foreach (var m in Parsing.ManualExams(s.ManualExams))
        {
            if (m.Date is { } d ? d.Date != date.Date : !weekdayOk) continue;
            if (m.Parity != "all" && m.Parity != parity) continue;
            var start = date.Date + m.Start;
            var end = date.Date + m.End;
            var subj = aliases.TryGetValue(m.Subject, out var alias) ? alias : m.Subject;
            if (result.Any(x => Math.Abs((x.Start - start).TotalMinutes) < 1 && x.Subject == subj && x.Room == m.Room)) continue;
            var def = new ExamDefinition
            {
                Id = $"manual-{start:yyyyMMddHHmm}-{Hash(m.Subject + "|" + m.Room)}",
                Subject = subj,
                Start = start, End = end, PlanName = "手动考试计划", IsManual = true, Room = m.Room
            };
            result.AddRange(ApplySplit(def, splitRules, parity, aliases));
        }
        // v1.4：可视化每周周测计划（星期 × 节次），含单双周、例外日期与强制启用。
        foreach (var slot in WeeklyPlanner.Occurrences(WeeklyPlanner.Load(s), date, parity))
        {
            var start = date.Date + WeeklyPlanner.StartOf(slot);
            var end = date.Date + WeeklyPlanner.EndOf(slot);
            var subj = aliases.TryGetValue(slot.Subject, out var al) ? al : slot.Subject;
            if (result.Any(x => Math.Abs((x.Start - start).TotalMinutes) < 1 && x.Subject == subj && x.Room == slot.Room)) continue;
            var def = new ExamDefinition
            {
                Id = $"weekly-{slot.Id}-{start:yyyyMMddHHmm}", Subject = subj, Start = start, End = end,
                PlanName = string.IsNullOrWhiteSpace(slot.Title) ? "每周周测" : slot.Title, IsManual = true, Room = slot.Room,
                SlotId = slot.Id, StageTemplate = slot.StageTemplate, ReminderPlan = slot.ReminderPlan
            };
            result.AddRange(ApplySplit(def, splitRules, parity, aliases));
        }
        return result.OrderBy(x => x.Start).ThenBy(x => x.SplitIndex).ToList();
    }

    /// <summary>扫描一段日期范围内的全部考试（用于冲突检测与 iCal 日历导出）。</summary>
    public List<ExamDefinition> ScanRange(DateTime from, int days)
    {
        var all = new List<ExamDefinition>();
        for (var i = 0; i < days; i++)
            all.AddRange(Scan(from.Date.AddDays(i)));
        // 补充超出范围但写了明确日期的未来手动考试
        var cutoff = from.Date.AddDays(days);
        var aliases = Parsing.Aliases(store.Settings.SubjectAliases);
        foreach (var m in Parsing.ManualExams(store.Settings.ManualExams))
        {
            if (m.Date is not { } d || d.Date < cutoff) continue;
            var start = d.Date + m.Start; var end = d.Date + m.End;
            all.Add(new ExamDefinition
            {
                Id = $"manual-{start:yyyyMMddHHmm}-{Hash(m.Subject + "|" + m.Room)}",
                Subject = aliases.TryGetValue(m.Subject, out var a) ? a : m.Subject,
                Start = start, End = end, PlanName = "手动考试计划", IsManual = true, Room = m.Room
            });
        }
        return all.OrderBy(x => x.Start).ToList();
    }

    public List<ExamConflict> DetectConflicts(DateTime from, int days = 14) =>
        ConflictDetector.Detect(ScanRange(from, days), store.Settings.ConflictMinGapMinutes, store.Settings.ExamRoom);

    private static IEnumerable<ExamDefinition> ApplySplit(ExamDefinition exam, List<Parsing.SplitRule> rules, string parity, Dictionary<string, string> aliases)
    {
        var rule = rules.FirstOrDefault(r =>
            (r.Parity == "all" || r.Parity == parity) &&
            (exam.Subject.Equals(r.MatchSubject, StringComparison.OrdinalIgnoreCase)
             || exam.Subject.Contains(r.MatchSubject, StringComparison.OrdinalIgnoreCase)));
        if (rule is null) return [exam];

        var totalSec = (exam.End - exam.Start).TotalSeconds;
        var built = new List<(string Subject, DateTime Start, DateTime End)>();
        var cursor = exam.Start;
        foreach (var p in rule.Parts)
        {
            if (p.Start is { } st && p.End is { } en)
            {
                var a = exam.Start.Date + st;
                var b = exam.Start.Date + en;
                if (b > a) built.Add((p.Subject, a, b));
                cursor = b;
                continue;
            }
            var dur = p.IsPercent ? TimeSpan.FromSeconds(totalSec * p.Value / 100.0) : TimeSpan.FromMinutes(p.Value);
            var segEnd = cursor + dur;
            if (!p.IsGap && segEnd > cursor) built.Add((p.Subject, cursor, segEnd));
            cursor = segEnd;
        }
        if (built.Count < 2) return [exam];

        var groupId = "split-" + exam.Id;
        var output = new List<ExamDefinition>();
        for (var i = 0; i < built.Count; i++)
        {
            var seg = built[i];
            var seamless = i < built.Count - 1 && (built[i + 1].Start - seg.End).TotalSeconds <= 5;
            var subj = aliases.TryGetValue(seg.Subject, out var alias) ? alias : seg.Subject;
            output.Add(exam with
            {
                Id = $"{exam.Id}#p{i + 1}",
                Subject = subj,
                Start = seg.Start,
                End = seg.End,
                PlanName = $"{exam.PlanName} · 拆分 {i + 1}/{built.Count}",
                SplitGroupId = groupId,
                SplitIndex = i + 1,
                SplitCount = built.Count,
                SeamlessNext = seamless
            });
        }
        return output;
    }

    protected virtual IEnumerable<ExamDefinition> ScanLessons(DateTime date, ExamSettings s, Dictionary<string, string> aliases)
    {
        var terms = Parsing.Terms(s.Keywords).Concat(WeeklyPlanner.Load(s).Slots.Where(x => x.Enabled).SelectMany(x => Parsing.Terms(x.Keywords))).Distinct().ToArray();
        if (terms.Length == 0) terms = ["周测", "考试"];
        var excludes = Parsing.Terms(s.ExcludeKeywords);
        var plan = lessons.GetClassPlanByDate(date, out _);
        if (plan is null) yield break;

        foreach (var item in plan.Classes)
        {
            if (!item.IsEnabled || item.IsEmpty || item.CurrentTimeLayoutItem is not { TimeType: 0 } point) continue;
            if (!profile.Profile.Subjects.TryGetValue(item.SubjectId, out Subject? subject) || subject is null) continue;
            var raw = subject.Name?.Trim() ?? "";
            if (raw.Length == 0 || !terms.Any(term => raw.Contains(term, StringComparison.OrdinalIgnoreCase))) continue;
            if (excludes.Any(term => raw.Contains(term, StringComparison.OrdinalIgnoreCase))) continue;
            var start = date.Date + point.StartTime;
            var end = date.Date + point.EndTime;
            if (end <= start) continue;
            if (s.MinDurationMinutes > 0 && (end - start).TotalMinutes < s.MinDurationMinutes) continue;
            yield return new ExamDefinition
            {
                Id = $"{start:yyyyMMddHHmmss}-{item.SubjectId:N}",
                Subject = aliases.TryGetValue(raw, out var alias) ? alias : raw,
                Start = start,
                End = end,
                PlanName = plan.Name
            };
        }
    }

    private static string Hash(string text) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text)))[..8];

    public virtual string[] GetSubjects(string? detected = null)
    {
        var names = profile.Profile.Subjects.Values.Select(x => x.Name?.Trim() ?? "")
            .Where(x => x.Length > 0).Distinct(StringComparer.CurrentCulture).OrderBy(x => x).ToList();
        if (!string.IsNullOrWhiteSpace(detected))
        {
            names.Remove(detected);
            names.Insert(0, detected);
        }
        if (!names.Contains("其他 / 自定义")) names.Add("其他 / 自定义");
        return names.ToArray();
    }
}
