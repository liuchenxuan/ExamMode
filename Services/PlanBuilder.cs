using ExamMode.Models;

namespace ExamMode.Services;

public sealed record PlanEntry(DateTime At, string Kind, string Label);

/// <summary>把设置展开成一场考试的完整提醒时间表：用于设置页预览与网页进度条刻度。</summary>
public static class PlanBuilder
{
    public static List<PlanEntry> Build(DateTime start, DateTime end,
        IReadOnlyList<TimeSpan> before, IReadOnlyList<TimeSpan> during,
        TimeSpan prebell, TimeSpan lateEntry, TimeSpan earliestLeave, IReadOnlyList<PacingPoint> pacing)
    {
        var list = new List<PlanEntry>();
        foreach (var o in before) list.Add(new PlanEntry(start - o, "before", $"考前提醒 · 还剩 {Parsing.FormatOffset(o)}"));
        if (prebell > TimeSpan.Zero) list.Add(new PlanEntry(start - prebell, "prebell", "预备铃"));
        list.Add(new PlanEntry(start, "start", "开考铃 + 开考提示"));
        foreach (var o in during)
        {
            var at = end - o;
            if (at >= start) list.Add(new PlanEntry(at, "during", $"考试中提醒 · 距结束 {Parsing.FormatOffset(o)}"));
        }
        foreach (var p in pacing)
        {
            var at = start + p.At;
            if (at < end) list.Add(new PlanEntry(at, "pacing", $"节奏提示 · {p.Text}"));
        }
        if (lateEntry > TimeSpan.Zero && start + lateEntry < end) list.Add(new PlanEntry(start + lateEntry, "late", "迟到入场截止"));
        if (earliestLeave > TimeSpan.Zero && start + earliestLeave < end) list.Add(new PlanEntry(start + earliestLeave, "leave", "允许交卷离场"));
        list.Add(new PlanEntry(end, "end", "结束铃 + 结束提示"));
        return list.OrderBy(x => x.At).ThenBy(x => x.Kind == "end" ? 1 : 0).ToList();
    }

    public static List<PlanEntry> FromSettings(ExamSettings s, DateTime start, DateTime end) => Build(start, end,
        Parsing.Minutes(s.BeforeMinutes), Parsing.Minutes(s.DuringMinutes),
        TimeSpan.FromMinutes(s.PrebellMinutes), TimeSpan.FromMinutes(s.LateEntryMinutes),
        TimeSpan.FromMinutes(s.EarliestLeaveMinutes), Parsing.Pacing(s.PacingPlan));

    public static List<PlanEntry> FromSession(ExamSession s) =>
        Build(s.Exam.Start, s.Exam.End, s.BeforeOffsets, s.DuringOffsets, s.PrebellOffset, s.LateEntryOffset, s.EarliestLeaveOffset, s.Pacing);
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
