using ExamMode.Models;

namespace ExamMode.Services;

public sealed record ExamConflict(string Severity, string Kind, DateTime Date, string Message, string ExamA, string ExamB);

/// <summary>考试冲突检测：时间重叠、同一考场双排、间隔过短（同一课表拆分组的无缝衔接不视为冲突）。</summary>
public static class ConflictDetector
{
    public static List<ExamConflict> Detect(IEnumerable<ExamDefinition> exams, int minGapMinutes, string defaultRoom = "")
    {
        var list = exams.OrderBy(x => x.Start).ThenBy(x => x.End).ToList();
        var conflicts = new List<ExamConflict>();
        var minGap = TimeSpan.FromMinutes(Math.Max(0, minGapMinutes));

        for (var i = 0; i < list.Count; i++)
        {
            var a = list[i];
            var roomA = string.IsNullOrWhiteSpace(a.Room) ? defaultRoom.Trim() : a.Room.Trim();
            for (var j = i + 1; j < list.Count; j++)
            {
                var b = list[j];
                if (b.Start.Date != a.Start.Date) break;
                var sameSplit = !string.IsNullOrEmpty(a.SplitGroupId) && a.SplitGroupId == b.SplitGroupId;
                var roomB = string.IsNullOrWhiteSpace(b.Room) ? defaultRoom.Trim() : b.Room.Trim();
                var sameRoom = roomA.Length > 0 && roomB.Length > 0 && string.Equals(roomA, roomB, StringComparison.OrdinalIgnoreCase);

                if (b.Start < a.End)
                {
                    if (sameRoom)
                        conflicts.Add(new("error", "room-overlap", a.Start.Date,
                            $"{a.Start:MM-dd} 同一考场「{roomA}」双排：{a.Subject}（{a.Start:HH:mm}—{a.End:HH:mm}）与 {b.Subject}（{b.Start:HH:mm}—{b.End:HH:mm}）时间重叠",
                            a.Id, b.Id));
                    else
                        conflicts.Add(new("error", "overlap", a.Start.Date,
                            $"{a.Start:MM-dd} 时间重叠：{a.Subject}（{a.Start:HH:mm}—{a.End:HH:mm}）与 {b.Subject}（{b.Start:HH:mm}—{b.End:HH:mm}）",
                            a.Id, b.Id));
                }
                else
                {
                    var gap = b.Start - a.End;
                    if (!sameSplit && minGap > TimeSpan.Zero && gap < minGap)
                    {
                        conflicts.Add(new("warn", "tight-gap", a.Start.Date,
                            $"{a.Start:MM-dd} 间隔过短（仅 {gap.TotalMinutes:0} 分钟）：{a.Subject}（{a.End:HH:mm} 结束）→ {b.Subject}（{b.Start:HH:mm} 开始）",
                            a.Id, b.Id));
                    }
                    if (gap >= minGap) break;
                }
            }
        }
        return conflicts;
    }
}
