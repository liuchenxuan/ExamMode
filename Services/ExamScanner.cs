using System.Security.Cryptography;
using System.Text;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared.Models.Profile;
using ExamMode.Models;

namespace ExamMode.Services;

public class ExamScanner(ILessonsService lessons, IProfileService profile, SettingsStore store)
{
    /// <summary>读取指定日期的全部考试：课表识别 + 手动考试计划，已应用星期、排除词、最短时长与别名。</summary>
    public IReadOnlyList<ExamDefinition> Scan(DateTime date)
    {
        var s = store.Settings;
        var result = new List<ExamDefinition>();
        var weekdays = Parsing.Weekdays(s.ActiveWeekdays);
        var weekdayOk = weekdays.Contains(date.DayOfWeek);
        var aliases = Parsing.Aliases(s.SubjectAliases);

        if (weekdayOk) result.AddRange(ScanLessons(date, s, aliases));

        foreach (var m in Parsing.ManualExams(s.ManualExams))
        {
            if (m.Date is { } d ? d.Date != date.Date : !weekdayOk) continue;
            var start = date.Date + m.Start;
            var end = date.Date + m.End;
            if (result.Any(x => Math.Abs((x.Start - start).TotalMinutes) < 1 && x.Subject == m.Subject)) continue;
            result.Add(new ExamDefinition
            {
                Id = $"manual-{start:yyyyMMddHHmm}-{Hash(m.Subject)}",
                Subject = aliases.TryGetValue(m.Subject, out var alias) ? alias : m.Subject,
                Start = start, End = end, PlanName = "手动考试计划", IsManual = true
            });
        }
        return result.OrderBy(x => x.Start).ToList();
    }

    protected virtual IEnumerable<ExamDefinition> ScanLessons(DateTime date, ExamSettings s, Dictionary<string, string> aliases)
    {
        var terms = Parsing.Terms(s.Keywords);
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
