using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared.Models.Profile;
using ExamMode.Models;

namespace ExamMode.Services;

public sealed class ExamScanner(ILessonsService lessons, IProfileService profile)
{
    public IReadOnlyList<ExamDefinition> Scan(DateTime date, string keywords)
    {
        var result = new List<ExamDefinition>();
        var terms = keywords.Split([',', '，', ';', '；', '|', ' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length == 0) terms = ["周测", "考试"];
        var plan = lessons.GetClassPlanByDate(date, out _);
        if (plan is null) return result;

        foreach (var item in plan.Classes)
        {
            if (!item.IsEnabled || item.IsEmpty || item.CurrentTimeLayoutItem is not { TimeType: 0 } point) continue;
            if (!profile.Profile.Subjects.TryGetValue(item.SubjectId, out Subject? subject) || subject is null) continue;
            var name = subject.Name?.Trim() ?? "";
            if (name.Length == 0 || !terms.Any(term => name.Contains(term, StringComparison.OrdinalIgnoreCase))) continue;
            var start = date.Date + point.StartTime;
            var end = date.Date + point.EndTime;
            if (end <= start) continue;
            result.Add(new ExamDefinition
            {
                Id = $"{start:yyyyMMddHHmmss}-{item.SubjectId:N}",
                Subject = name,
                Start = start,
                End = end,
                PlanName = plan.Name
            });
        }
        return result.OrderBy(x => x.Start).ToList();
    }

    public string[] GetSubjects(string? detected = null)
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
