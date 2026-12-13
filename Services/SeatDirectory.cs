using System.Text;
using ExamMode.Models;

namespace ExamMode.Services;

public sealed record SeatEntry(string StudentId, string Name, string Room, string Seat, string Route, string ClassName, string Subject);

/// <summary>考场查询与导航页数据源：支持 CSV / XLSX 文件或内联文本，按学号或姓名查询考场、座位与路线。</summary>
public static class SeatDirectory
{
    public static List<SeatEntry> Load(ExamSettings s)
    {
        var routes = Parsing.Aliases(s.RoomRoutes);
        var list = new List<SeatEntry>();

        if (!string.IsNullOrWhiteSpace(s.SeatDirectoryPath) && File.Exists(s.SeatDirectoryPath))
        {
            try
            {
                var bytes = File.ReadAllBytes(s.SeatDirectoryPath);
                var rows = s.SeatDirectoryPath.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)
                    ? ScheduleImporter.ReadXlsx(bytes)
                    : ScheduleImporter.ReadCsv(bytes);
                list.AddRange(ParseRows(rows, routes));
            }
            catch { /* ignored */ }
        }

        if (!string.IsNullOrWhiteSpace(s.SeatDirectoryData))
        {
            var rows = ScheduleImporter.ReadCsv(Encoding.UTF8.GetBytes(s.SeatDirectoryData));
            list.AddRange(ParseRows(rows, routes));
        }

        return list;
    }

    public static List<SeatEntry> Search(ExamSettings s, string query, int limit = 20)
    {
        query = (query ?? "").Trim();
        if (query.Length == 0) return [];
        var all = Load(s);
        var hits = all
            .Where(e => e.StudentId.Equals(query, StringComparison.OrdinalIgnoreCase)
                        || e.StudentId.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || e.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.StudentId.Equals(query, StringComparison.OrdinalIgnoreCase))
            .ThenBy(e => e.StudentId)
            .Take(limit)
            .Select(e => s.LookupMaskName ? e with { Name = MaskName(e.Name) } : e)
            .ToList();
        return hits;
    }

    public static List<object> Rooms(ExamSettings s)
    {
        var routes = Parsing.Aliases(s.RoomRoutes);
        var all = Load(s);
        var grouped = all.GroupBy(e => e.Room, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                room = g.Key,
                count = g.Count(),
                route = g.Select(x => x.Route).FirstOrDefault(x => x.Length > 0)
                        ?? (routes.TryGetValue(g.Key, out var r) ? r : "")
            })
            .ToList<object>();
        foreach (var kv in routes)
        {
            if (!all.Any(e => e.Room.Equals(kv.Key, StringComparison.OrdinalIgnoreCase)))
                grouped.Add(new { room = kv.Key, count = 0, route = kv.Value });
        }
        return grouped;
    }

    public static byte[] TemplateCsv()
    {
        var sb = new StringBuilder();
        sb.AppendLine("学号,姓名,考场,座位,班级,路线,科目");
        sb.AppendLine("20260101,张三,第1考场,01,高二(1)班,教学楼A栋2楼东侧第1间,全科");
        sb.AppendLine("20260102,李四,第1考场,02,高二(1)班,教学楼A栋2楼东侧第1间,全科");
        sb.AppendLine("20260103,王小明,第2考场,15,高二(2)班,教学楼A栋2楼东侧第2间,全科");
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    private static string MaskName(string name) => name.Length switch
    {
        <= 1 => name,
        2 => name[0] + "*",
        _ => name[0] + new string('*', name.Length - 2) + name[^1]
    };

    private static IEnumerable<SeatEntry> ParseRows(List<string[]> rows, Dictionary<string, string> routes)
    {
        if (rows.Count == 0) yield break;
        var header = rows[0].Select(h => (h ?? "").Trim().TrimStart('\uFEFF').ToLowerInvariant()).ToArray();
        int Find(params string[] keys)
        {
            for (var i = 0; i < header.Length; i++)
                if (keys.Any(k => header[i].Contains(k, StringComparison.OrdinalIgnoreCase))) return i;
            return -1;
        }
        var cId = Find("学号", "考号", "准考证", "id", "no");
        var cName = Find("姓名", "name");
        var cRoom = Find("考场", "教室", "room");
        var cSeat = Find("座位", "座号", "seat");
        var cClass = Find("班级", "class");
        var cRoute = Find("路线", "导航", "位置", "route");
        var cSubj = Find("科目", "subject");
        var hasHeader = cId >= 0 && cRoom >= 0;
        var start = hasHeader ? 1 : 0;
        if (!hasHeader) { cId = 0; cName = 1; cRoom = 2; cSeat = 3; cClass = 4; cRoute = 5; cSubj = 6; }

        for (var i = start; i < rows.Count; i++)
        {
            var r = rows[i];
            string Get(int idx) => idx >= 0 && idx < r.Length ? (r[idx] ?? "").Trim() : "";
            var id = Get(cId);
            var room = Get(cRoom);
            if (id.Length == 0 || room.Length == 0) continue;
            var route = Get(cRoute);
            if (route.Length == 0 && routes.TryGetValue(room, out var mapped)) route = mapped;
            yield return new SeatEntry(id, Get(cName), room, Get(cSeat), route, Get(cClass), Get(cSubj));
        }
    }
}
