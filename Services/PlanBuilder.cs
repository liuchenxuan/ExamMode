using ExamMode.Models;

namespace ExamMode.Services;

/// <summary>一条提醒计划。Key 与引擎的去重键一致；Offset / Text 用于重新构造提醒。</summary>
public sealed record PlanEntry(DateTime At, string Kind, string Label, string Key = "", TimeSpan Offset = default, string? Text = null);

/// <summary>把设置展开成一场考试的完整提醒时间表：设置页预览、网页进度条刻度、提醒预演与引擎触发都用它。</summary>
public static class PlanBuilder
{
    public static List<PlanEntry> Build(DateTime start, DateTime end,
        IReadOnlyList<TimeSpan> before, IReadOnlyList<TimeSpan> during,
        TimeSpan prebell, TimeSpan lateEntry, TimeSpan earliestLeave, IReadOnlyList<PacingPoint> pacing,
        TimeSpan notice = default, TimeSpan paused = default, IReadOnlyList<RuleEngine.Rule>? rules = null, string? subject = null)
    {
        var list = new List<PlanEntry>();
        foreach (var o in before) list.Add(new PlanEntry(start - o, "before", $"考前提醒 · 还剩 {Parsing.FormatOffset(o)}", $"before:{o}", o));
        if (prebell > TimeSpan.Zero) list.Add(new PlanEntry(start - prebell, "prebell", "预备铃", "prebell", prebell));
        if (notice > TimeSpan.Zero) list.Add(new PlanEntry(start - notice, "notice", "考生须知朗读", "notice", notice));
        list.Add(new PlanEntry(start, "start", "开考铃 + 开考提示", "start"));
        foreach (var o in during)
        {
            var at = end - o;
            if (at >= start) list.Add(new PlanEntry(at, "during", $"考试中提醒 · 距结束 {Parsing.FormatOffset(o)}", $"during:{o}", o));
        }
        foreach (var p in pacing)
        {
            var at = start + paused + p.At;
            if (at < end) list.Add(new PlanEntry(at, "pacing", $"节奏提示 · {p.Text}", $"pacing:{p.At}", p.At, p.Text));
        }
        if (lateEntry > TimeSpan.Zero && start + paused + lateEntry < end) list.Add(new PlanEntry(start + paused + lateEntry, "late", "迟到入场截止", "late", lateEntry));
        if (earliestLeave > TimeSpan.Zero && start + paused + earliestLeave < end) list.Add(new PlanEntry(start + paused + earliestLeave, "leave", "允许交卷离场", "leave", earliestLeave));
        if (rules is not null)
        {
            foreach (var r in rules)
            {
                if (!RuleEngine.MatchesSubject(r, subject ?? "")) continue;
                if (RuleEngine.EstimateAt(r, start, end, paused) is { } at)
                    list.Add(new PlanEntry(at, "rule", $"规则 · {r.ConditionText} → {r.Message}", r.Id, TimeSpan.Zero, r.Message));
            }
        }
        list.Add(new PlanEntry(end, "end", "结束铃 + 结束提示", "end"));
        return list.OrderBy(x => x.At).ThenBy(x => x.Kind == "end" ? 1 : 0).ToList();
    }

    public static List<PlanEntry> FromSettings(ExamSettings s, DateTime start, DateTime end, string? subject = null)
    {
        var o = Offsets.For(s, subject);
        return Build(start, end, o.Before, o.During, o.Prebell, o.Late, o.Leave, Parsing.Pacing(s.PacingPlan),
            s.NoticeEnabled ? TimeSpan.FromSeconds(s.NoticeLeadSeconds) : TimeSpan.Zero,
            TimeSpan.Zero, RuleEngine.Parse(s.ReminderRules), subject);
    }

    public static List<PlanEntry> FromSession(ExamSession s, string? reminderRules = null) =>
        Build(s.Exam.Start, s.Exam.End, s.BeforeOffsets, s.DuringOffsets, s.PrebellOffset, s.LateEntryOffset, s.EarliestLeaveOffset, s.Pacing, s.NoticeLead,
            s.TotalPaused, reminderRules is null ? null : RuleEngine.Parse(reminderRules), s.Subject);
}

/// <summary>全局设置 + 分科目覆盖（SubjectPlans）合成的提醒时间点。</summary>
public sealed record Offsets(List<TimeSpan> Before, List<TimeSpan> During, TimeSpan Prebell, TimeSpan Late, TimeSpan Leave)
{
    public static Offsets For(ExamSettings s, string? subject)
    {
        var o = new Offsets(Parsing.Minutes(s.BeforeMinutes), Parsing.Minutes(s.DuringMinutes),
            TimeSpan.FromMinutes(s.PrebellMinutes), TimeSpan.FromMinutes(s.LateEntryMinutes), TimeSpan.FromMinutes(s.EarliestLeaveMinutes));
        if (string.IsNullOrWhiteSpace(subject)) return o;
        if (!Parsing.SubjectPlans(s.SubjectPlans).TryGetValue(subject.Trim(), out var plan)) return o;
        if (plan.TryGetValue("before", out var b)) o = o with { Before = Parsing.Minutes(b) };
        if (plan.TryGetValue("during", out var d)) o = o with { During = Parsing.Minutes(d) };
        if (plan.TryGetValue("prebell", out var p) && Parsing.SingleMinutes(p) is { } pv) o = o with { Prebell = pv };
        if (plan.TryGetValue("late", out var l) && Parsing.SingleMinutes(l) is { } lv) o = o with { Late = lv };
        if (plan.TryGetValue("leave", out var e) && Parsing.SingleMinutes(e) is { } ev) o = o with { Leave = ev };
        return o;
    }
}

/// <summary>一键应用的常用考试预设。</summary>
public static class ExamPresets
{
    public static readonly string[] Names = ["周测", "月考", "期中 / 期末", "随堂小测"];

    public static void Apply(ExamSettings s, string name)
    {
        switch (name)
        {
            case "周测":
                s.Keywords = "周测,测验,考试"; s.ArmMinutes = 5; s.RecheckMinutes = 2; s.AutoCloseMinutes = 10;
                s.BeforeMinutes = "5,3,1"; s.DuringMinutes = "30,15,5";
                s.PrebellMinutes = 0; s.LateEntryMinutes = 0; s.EarliestLeaveMinutes = 0; s.BellStyle = "chime"; s.BellRepeat = 1;
                break;
            case "月考":
                s.Keywords = "月考,考试"; s.ArmMinutes = 8; s.RecheckMinutes = 3; s.AutoCloseMinutes = 10;
                s.BeforeMinutes = "10,5,2"; s.DuringMinutes = "60,30,15,5";
                s.PrebellMinutes = 2; s.LateEntryMinutes = 20; s.EarliestLeaveMinutes = 40; s.BellStyle = "school"; s.BellRepeat = 1;
                break;
            case "期中 / 期末":
                s.Keywords = "期中,期末,考试"; s.ArmMinutes = 15; s.RecheckMinutes = 3; s.AutoCloseMinutes = 15;
                s.BeforeMinutes = "15,10,5,2"; s.DuringMinutes = "60,30,15,5";
                s.PrebellMinutes = 2; s.LateEntryMinutes = 30; s.EarliestLeaveMinutes = 60; s.BellStyle = "school"; s.BellRepeat = 2;
                s.BrowserKiosk = true; s.SuppressDuringArmed = true;
                break;
            case "随堂小测":
                s.Keywords = "小测,测验,默写,听写"; s.ArmMinutes = 2; s.RecheckMinutes = 1; s.AutoCloseMinutes = 3;
                s.BeforeMinutes = "1"; s.DuringMinutes = "5,1";
                s.PrebellMinutes = 0; s.LateEntryMinutes = 0; s.EarliestLeaveMinutes = 0; s.BellStyle = "soft"; s.BellRepeat = 1;
                break;
        }
    }
}
