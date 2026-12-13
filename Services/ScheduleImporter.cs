using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ExamMode.Services;

public sealed record ScheduleImportResult(int Imported, int Skipped, List<string> Lines, List<string> Errors);

/// <summary>
/// 考试安排批量导入：支持 CSV 与 Excel（.xlsx），零第三方依赖。
/// 表头支持中英文：日期/Date、科目/Subject、开始/Start、结束/End（或 时间/起止/Time）、考场/Room（可选）、单双周/Week（可选）。
/// </summary>
public static partial class ScheduleImporter
{
    public static ScheduleImportResult ImportFile(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var rows = ext == ".xlsx" ? ReadXlsx(File.ReadAllBytes(path)) : ReadCsv(File.ReadAllBytes(path));
        return ParseRows(rows);
    }

    public static ScheduleImportResult ImportBytes(byte[] data, string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var rows = ext == ".xlsx" ? ReadXlsx(data) : ReadCsv(data);
        return ParseRows(rows);
    }

    /// <summary>合并到现有手动考试计划文本（按 日期+起止+科目+考场 去重）。</summary>
    public static string Merge(string existing, IEnumerable<string> incoming, bool replace = false)
    {
        var lines = replace ? new List<string>() : Parsing.Lines(existing).ToList();
        var seen = new HashSet<string>(lines.Select(x => x.Trim()), StringComparer.OrdinalIgnoreCase);
        foreach (var line in incoming)
        {
            var t = line.Trim();
            if (t.Length > 0 && seen.Add(t)) lines.Add(t);
        }
        return string.Join(Environment.NewLine, lines);
    }

    public static byte[] TemplateCsv()
    {
        var sb = new StringBuilder();
        sb.AppendLine("日期,科目,开始时间,结束时间,考场,单双周");
        sb.AppendLine("2026-06-07,语文,09:00,11:30,第1考场,");
        sb.AppendLine("2026-06-07,数学,15:00,17:00,第1考场,");
        sb.AppendLine("2026-06-08,英语,09:00,11:00,第2考场,");
        sb.AppendLine(",物理周测,18:30,19:30,本班教室,单");
        sb.AppendLine(",化学周测,18:30,19:30,本班教室,双");
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    public static byte[] TemplateXlsx()
    {
        string[][] rows =
        [
            ["日期", "科目", "开始时间", "结束时间", "考场", "单双周"],
            ["2026-06-07", "语文", "09:00", "11:30", "第1考场", ""],
            ["2026-06-07", "数学", "15:00", "17:00", "第1考场", ""],
            ["2026-06-08", "英语", "09:00", "11:00", "第2考场", ""],
            ["", "物理周测", "18:30", "19:30", "本班教室", "单"],
            ["", "化学周测", "18:30", "19:30", "本班教室", "双"]
        ];
        return BuildSimpleXlsx("考试安排模板", rows);
    }

    internal static byte[] BuildSimpleXlsx(string sheetName, IEnumerable<string[]> rows)
    {
        static string Xml(string? t) => System.Security.SecurityElement.Escape(t ?? "") ?? "";
        static string Col(int i)
        {
            var s = "";
            i++;
            while (i > 0) { var rem = (i - 1) % 26; s = (char)('A' + rem) + s; i = (i - 1) / 26; }
            return s;
        }
        var sheet = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        var r = 0;
        foreach (var row in rows)
        {
            r++;
            sheet.Append($"<row r=\"{r}\">");
            for (var c = 0; c < row.Length; c++)
                sheet.Append($"<c r=\"{Col(c)}{r}\" t=\"inlineStr\"><is><t>{Xml(row[c])}</t></is></c>");
            sheet.Append("</row>");
        }
        sheet.Append("</sheetData></worksheet>");
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            void Add(string n, string content)
            {
                using var w = new StreamWriter(zip.CreateEntry(n, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
                w.Write(content);
            }
            Add("[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
            Add("_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
            Add("xl/workbook.xml", $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"{Xml(sheetName)}\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            Add("xl/_rels/workbook.xml.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
            Add("xl/worksheets/sheet1.xml", sheet.ToString());
        }
        return ms.ToArray();
    }

    private static ScheduleImportResult ParseRows(List<string[]> rows)
    {
        var lines = new List<string>();
        var errors = new List<string>();
        var skipped = 0;
        if (rows.Count == 0) return new(0, 0, lines, ["文件为空"]);

        var header = rows[0].Select(h => (h ?? "").Trim().TrimStart('\uFEFF').ToLowerInvariant()).ToArray();
        int Find(params string[] names)
        {
            for (var i = 0; i < header.Length; i++)
                if (names.Any(n => header[i].Contains(n, StringComparison.OrdinalIgnoreCase))) return i;
            return -1;
        }

        var cDate = Find("日期", "date", "day");
        var cSubj = Find("科目", "课程", "学科", "subject", "name");
        var cStart = Find("开始", "开考", "start", "from");
        var cEnd = Find("结束", "收卷", "end", "to");
        var cRange = Find("起止", "时段", "时间", "time", "range");
        var cRoom = Find("考场", "教室", "地点", "room", "location");
        var cWeek = Find("单双", "周次", "parity", "week");

        var hasHeader = cSubj >= 0 && (cStart >= 0 || cRange >= 0);
        var startRow = hasHeader ? 1 : 0;
        if (!hasHeader)
        {
            // 无表头回退：日期, 科目, 开始, 结束, [考场], [单双周]
            cDate = 0; cSubj = 1; cStart = 2; cEnd = 3; cRoom = 4; cWeek = 5; cRange = -1;
        }

        for (var r = startRow; r < rows.Count; r++)
        {
            var row = rows[r];
            string Get(int idx) => idx >= 0 && idx < row.Length ? (row[idx] ?? "").Trim() : "";
            if (row.All(string.IsNullOrWhiteSpace)) { skipped++; continue; }

            var subj = Get(cSubj);
            if (subj.Length == 0) { errors.Add($"第 {r + 1} 行：缺少科目"); continue; }

            var dateRaw = Get(cDate);
            string datePart = "";
            if (dateRaw.Length > 0)
            {
                if (TryParseDate(dateRaw, out var d)) datePart = d.ToString("yyyy-MM-dd") + " ";
                else { errors.Add($"第 {r + 1} 行：日期无法解析「{dateRaw}」"); continue; }
            }

            TimeSpan start, end;
            if (cStart >= 0 && cEnd >= 0 && (Get(cStart).Length > 0 || Get(cEnd).Length > 0))
            {
                if (!TryParseTime(Get(cStart), out start) || !TryParseTime(Get(cEnd), out end))
                { errors.Add($"第 {r + 1} 行：起止时间无法解析「{Get(cStart)} / {Get(cEnd)}」"); continue; }
            }
            else if (cRange >= 0 && TryParseRange(Get(cRange), out start, out end)) { }
            else { errors.Add($"第 {r + 1} 行：缺少有效的开始/结束时间"); continue; }

            if (end <= start) { errors.Add($"第 {r + 1} 行：结束时间必须晚于开始时间"); continue; }

            var room = Get(cRoom);
            var week = NormalizeParity(Get(cWeek));
            var sb = new StringBuilder();
            sb.Append($"{datePart}{start:hh\\:mm}-{end:hh\\:mm} {subj}");
            if (room.Length > 0) sb.Append($" @{room}");
            if (week.Length > 0) sb.Append($" [{week}]");
            lines.Add(sb.ToString());
        }

        return new(lines.Count, skipped, lines, errors);
    }

    private static string NormalizeParity(string raw)
    {
        raw = raw.Trim().ToLowerInvariant();
        if (raw is "单" or "单周" or "odd" or "1") return "单";
        if (raw is "双" or "双周" or "even" or "2") return "双";
        return "";
    }

    private static bool TryParseDate(string raw, out DateTime date)
    {
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial) && serial is > 20000 and < 80000)
        { date = DateTime.FromOADate(serial).Date; return true; }
        string[] fmts = ["yyyy-MM-dd", "yyyy/M/d", "yyyy.M.d", "yyyy年M月d日", "yyyy-M-d", "yyyyMMdd"];
        if (DateTime.TryParseExact(raw, fmts, CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) { date = date.Date; return true; }
        return DateTime.TryParse(raw, new CultureInfo("zh-CN"), DateTimeStyles.None, out date) && (date = date.Date) != default;
    }

    private static bool TryParseTime(string raw, out TimeSpan time)
    {
        raw = raw.Replace('：', ':').Trim();
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial) && serial is >= 0 and < 1)
        { time = TimeSpan.FromDays(serial); time = new TimeSpan(time.Hours, time.Minutes, 0); return true; }
        if (TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out time)) return true;
        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) { time = dt.TimeOfDay; return true; }
        return false;
    }

    private static bool TryParseRange(string raw, out TimeSpan start, out TimeSpan end)
    {
        start = end = default;
        var parts = raw.Split(['-', '—', '–', '~', '～', '至'], 2, StringSplitOptions.TrimEntries);
        return parts.Length == 2 && TryParseTime(parts[0], out start) && TryParseTime(parts[1], out end);
    }

    internal static List<string[]> ReadCsv(byte[] bytes)
    {
        var text = DecodeText(bytes);
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var inQuote = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuote)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (ch == '"') inQuote = false;
                else cell.Append(ch);
            }
            else if (ch == '"') inQuote = true;
            else if (ch == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (ch == '\r') { if (i + 1 < text.Length && text[i + 1] == '\n') i++; row.Add(cell.ToString()); cell.Clear(); rows.Add(row.ToArray()); row.Clear(); }
            else if (ch == '\n') { row.Add(cell.ToString()); cell.Clear(); rows.Add(row.ToArray()); row.Clear(); }
            else cell.Append(ch);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row.ToArray()); }
        return rows;
    }

    private static string DecodeText(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        try
        {
            var strict = new UTF8Encoding(false, true);
            return strict.GetString(bytes);
        }
        catch
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding("GB18030").GetString(bytes);
            }
            catch { return Encoding.UTF8.GetString(bytes); }
        }
    }

    [GeneratedRegex(@"^([A-Z]+)(\d+)$")]
    private static partial Regex CellRef();

    internal static List<string[]> ReadXlsx(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        var shared = new List<string>();
        var ss = zip.GetEntry("xl/sharedStrings.xml");
        if (ss is not null)
        {
            using var s = ss.Open();
            var doc = XDocument.Load(s);
            XNamespace ns = doc.Root?.Name.Namespace ?? XNamespace.None;
            foreach (var si in doc.Descendants(ns + "si"))
                shared.Add(string.Concat(si.Descendants(ns + "t").Select(t => t.Value)));
        }
        var sheetEntry = zip.GetEntry("xl/worksheets/sheet1.xml")
                         ?? zip.Entries.FirstOrDefault(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
        if (sheetEntry is null) return [];
        using var stream = sheetEntry.Open();
        var xdoc = XDocument.Load(stream);
        XNamespace sns = xdoc.Root?.Name.Namespace ?? XNamespace.None;
        var rows = new List<string[]>();
        foreach (var r in xdoc.Descendants(sns + "row"))
        {
            var cells = new SortedDictionary<int, string>();
            var max = -1;
            foreach (var c in r.Elements(sns + "c"))
            {
                var refAttr = c.Attribute("r")?.Value ?? "";
                var m = CellRef().Match(refAttr);
                var col = m.Success ? ColIndex(m.Groups[1].Value) : max + 1;
                if (col > max) max = col;
                var type = c.Attribute("t")?.Value ?? "";
                string val = type switch
                {
                    "s" => int.TryParse(c.Element(sns + "v")?.Value, out var idx) && idx >= 0 && idx < shared.Count ? shared[idx] : "",
                    "inlineStr" => string.Concat(c.Descendants(sns + "t").Select(t => t.Value)),
                    _ => c.Element(sns + "v")?.Value ?? ""
                };
                cells[col] = val;
            }
            if (max < 0) continue;
            var arr = new string[max + 1];
            for (var i = 0; i <= max; i++) arr[i] = cells.TryGetValue(i, out var v) ? v : "";
            rows.Add(arr);
        }
        return rows;
    }

    private static int ColIndex(string letters)
    {
        var n = 0;
        foreach (var ch in letters) n = n * 26 + (ch - 'A' + 1);
        return n - 1;
    }
}
