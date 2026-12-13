using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ExamMode.Models;

namespace ExamMode.Services;

/// <summary>监考记录单（DOCX / 可打印 HTML）与历史导出（CSV / XLSX）。全部不依赖第三方库。</summary>
public static class Reports
{
    private static string Esc(string? t) => WebUtility.HtmlEncode(t ?? "");
    private static string Xml(string? t) => System.Security.SecurityElement.Escape(t ?? "") ?? "";

    private static IEnumerable<(string, string)> Fields(HistoryRecord r)
    {
        yield return ("考试科目", r.Subject);
        if (r.Title.Length > 0) yield return ("考试名称", r.Title);
        yield return ("考试日期", r.Start.ToString("yyyy年M月d日 dddd", new System.Globalization.CultureInfo("zh-CN")));
        yield return ("计划时间", $"{r.Start:HH:mm} — {r.End:HH:mm}");
        yield return ("实际用时", r.ActualMinutes > 0 ? $"{r.ActualMinutes:0} 分钟" : "—");
        yield return ("延时", r.ExtendedMinutes > 0 ? $"{r.ExtendedMinutes} 分钟" : "无");
        yield return ("考场", r.Room.Length > 0 ? r.Room : "—");
        yield return ("监考老师", r.Invigilator.Length > 0 ? r.Invigilator : "—");
        yield return ("考试结果", r.Result);
        yield return ("提醒触发", $"{r.RemindersFired} 次（铃声 成功 {r.BellOk} / 失败 {r.BellFail}，横幅 成功 {r.BannerOk} / 失败 {r.BannerFail}）");
    }

    public static string ToHtml(HistoryRecord r)
    {
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><title>监考记录单</title><style>");
        sb.Append("body{font-family:'Microsoft YaHei',sans-serif;max-width:780px;margin:2rem auto;color:#111}h1{text-align:center;letter-spacing:.2em}h2{border-bottom:2px solid #111;padding-bottom:.2rem;margin-top:1.6rem}");
        sb.Append("table{width:100%;border-collapse:collapse}td,th{border:1px solid #444;padding:.45rem .6rem;text-align:left;font-size:.95rem}th{background:#eee;width:9rem}.sign{margin-top:3rem;display:flex;justify-content:space-between}@media print{body{margin:0}}");
        sb.Append("</style></head><body><h1>监考记录单</h1><table>");
        foreach (var (k, v) in Fields(r)) sb.Append($"<tr><th>{Esc(k)}</th><td>{Esc(v)}</td></tr>");
        sb.Append("</table><h2>考场事件（缺考 / 迟到 / 违纪 / 异常）</h2>");
        if (r.Incidents.Count == 0) sb.Append("<p>无</p>");
        else
        {
            sb.Append("<table><tr><th>时间</th><th>类型</th><th>座位</th><th>说明</th><th>记录人</th></tr>");
            foreach (var i in r.Incidents) sb.Append($"<tr><td>{i.At:HH:mm:ss}</td><td>{Esc(i.Type)}</td><td>{Esc(i.Seat)}</td><td>{Esc(i.Note)}</td><td>{Esc(i.Actor)}</td></tr>");
            sb.Append("</table>");
        }
        sb.Append("<h2>试题更正 / 补充说明</h2>");
        if (r.Corrections.Count == 0) sb.Append("<p>无</p>");
        else { sb.Append("<table><tr><th>发布时间</th><th>内容</th></tr>"); foreach (var c in r.Corrections) sb.Append($"<tr><td>{c.At:HH:mm:ss}</td><td>{Esc(c.Text)}</td></tr>"); sb.Append("</table>"); }
        sb.Append("<h2>提醒时间线</h2>");
        if (r.Timeline.Count == 0) sb.Append("<p>无</p>");
        else { sb.Append("<table><tr><th>时间</th><th>内容</th></tr>"); foreach (var t in r.Timeline) sb.Append($"<tr><td>{t.At:HH:mm:ss}</td><td>{Esc(t.Text)}{(t.BellOk && t.BannerOk ? "" : "（送达异常）")}</td></tr>"); sb.Append("</table>"); }
        sb.Append($"<div class=\"sign\"><span>监考教师签字：__________</span><span>日期：{DateTime.Now:yyyy年M月d日}</span></div></body></html>");
        return sb.ToString();
    }

    // —— DOCX ——

    private static string P(string text, bool bold = false, int size = 22, string align = "left") =>
        $"<w:p><w:pPr><w:jc w:val=\"{align}\"/></w:pPr><w:r><w:rPr>{(bold ? "<w:b/>" : "")}<w:rFonts w:eastAsia=\"微软雅黑\" w:ascii=\"Microsoft YaHei\" w:hAnsi=\"Microsoft YaHei\"/><w:sz w:val=\"{size}\"/></w:rPr><w:t xml:space=\"preserve\">{Xml(text)}</w:t></w:r></w:p>";

    private static string Table(IEnumerable<string[]> rows)
    {
        var sb = new StringBuilder("<w:tbl><w:tblPr><w:tblW w:w=\"5000\" w:type=\"pct\"/><w:tblBorders>");
        foreach (var side in new[] { "top", "left", "bottom", "right", "insideH", "insideV" }) sb.Append($"<w:{side} w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"444444\"/>");
        sb.Append("</w:tblBorders></w:tblPr>");
        foreach (var row in rows)
        {
            sb.Append("<w:tr>");
            foreach (var cell in row) sb.Append($"<w:tc><w:tcPr><w:tcW w:w=\"0\" w:type=\"auto\"/></w:tcPr>{P(cell, size: 20)}</w:tc>");
            sb.Append("</w:tr>");
        }
        return sb.Append("</w:tbl>").ToString();
    }

    public static byte[] ToDocx(HistoryRecord r)
    {
        var body = new StringBuilder();
        body.Append(P("监考记录单", true, 36, "center"));
        body.Append(Table(Fields(r).Select(f => new[] { f.Item1, f.Item2 })));
        body.Append(P("考场事件", true, 26));
        body.Append(r.Incidents.Count == 0 ? P("无") : Table(new[] { new[] { "时间", "类型", "座位", "说明", "记录人" } }
            .Concat(r.Incidents.Select(i => new[] { i.At.ToString("HH:mm:ss"), i.Type, i.Seat, i.Note, i.Actor }))));
        body.Append(P("试题更正 / 补充说明", true, 26));
        body.Append(r.Corrections.Count == 0 ? P("无") : Table(new[] { new[] { "发布时间", "内容" } }.Concat(r.Corrections.Select(c => new[] { c.At.ToString("HH:mm:ss"), c.Text }))));
        body.Append(P("提醒时间线", true, 26));
        body.Append(r.Timeline.Count == 0 ? P("无") : Table(new[] { new[] { "时间", "内容" } }.Concat(r.Timeline.Select(t => new[] { t.At.ToString("HH:mm:ss"), t.Text + (t.BellOk && t.BannerOk ? "" : "（送达异常）") }))));
        body.Append(P(""));
        body.Append(P($"监考教师签字：______________        日期：{DateTime.Now:yyyy年M月d日}"));
        var document = $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>{body}<w:sectPr><w:pgSz w:w=\"11906\" w:h=\"16838\"/><w:pgMar w:top=\"1134\" w:right=\"1134\" w:bottom=\"1134\" w:left=\"1134\"/></w:sectPr></w:body></w:document>";
        return Zip(
            ("[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/></Types>"),
            ("_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>"),
            ("word/document.xml", document));
    }

    // —— CSV / XLSX ——

    private static readonly string[] HistoryHeader = ["日期", "科目", "考试名称", "考场", "监考老师", "开始", "结束", "实际用时(分)", "延时(分)", "结果", "提醒次数", "铃声成功", "铃声失败", "横幅成功", "横幅失败", "考场事件数"];

    private static IEnumerable<string[]> HistoryRows(IEnumerable<HistoryRecord> list) => list.Select(h => new[]
    {
        h.Start.ToString("yyyy-MM-dd"), h.Subject, h.Title, h.Room, h.Invigilator, h.Start.ToString("HH:mm"), h.End.ToString("HH:mm"),
        (h.ActualMinutes > 0 ? h.ActualMinutes : (h.End - h.Start).TotalMinutes).ToString("0"), h.ExtendedMinutes.ToString(), h.Result, h.RemindersFired.ToString(),
        h.BellOk.ToString(), h.BellFail.ToString(), h.BannerOk.ToString(), h.BannerFail.ToString(), h.Incidents.Count.ToString()
    });

    public static byte[] ToCsv(IEnumerable<HistoryRecord> list)
    {
        static string Cell(string v) => v.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        var sb = new StringBuilder();
        foreach (var row in new[] { HistoryHeader }.Concat(HistoryRows(list))) sb.AppendLine(string.Join(",", row.Select(Cell)));
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];   // 带 BOM，Excel 直接打开不乱码
    }

    public static byte[] ToXlsx(IEnumerable<HistoryRecord> list)
    {
        static string Col(int i) => ((char)('A' + i)).ToString();
        var sheet = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        var r = 0;
        foreach (var row in new[] { HistoryHeader }.Concat(HistoryRows(list)))
        {
            r++;
            sheet.Append($"<row r=\"{r}\">");
            for (var c = 0; c < row.Length; c++)
            {
                var numeric = r > 1 && c is 7 or 8 or 10 or 11 or 12 or 13 or 14 or 15 && double.TryParse(row[c], out _);
                sheet.Append(numeric ? $"<c r=\"{Col(c)}{r}\"><v>{row[c]}</v></c>" : $"<c r=\"{Col(c)}{r}\" t=\"inlineStr\"><is><t>{Xml(row[c])}</t></is></c>");
            }
            sheet.Append("</row>");
        }
        sheet.Append("</sheetData></worksheet>");
        return Zip(
            ("[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>"),
            ("_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>"),
            ("xl/workbook.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"考试历史\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>"),
            ("xl/worksheets/sheet1.xml", sheet.ToString()));
    }

    private static byte[] Zip(params (string Name, string Content)[] files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (name, content) in files)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                w.Write(content);
            }
        return ms.ToArray();
    }
}

/// <summary>诊断包：脱敏配置 + 最近日志 + 自检结果 + 历史摘要，便于求助。</summary>
public static class DiagnosticPack
{
    public static string Create(string path, SettingsStore store, ExamJournal journal, SelfCheck selfCheck, AuditLog audit, HostCompat.Info host)
    {
        var json = JsonNode.Parse(JsonSerializer.Serialize(store.Settings))!.AsObject();
        foreach (var key in json.Select(x => x.Key).ToList())
            if (key.Contains("Pin", StringComparison.OrdinalIgnoreCase) || key.Contains("Passphrase", StringComparison.OrdinalIgnoreCase)
                || key.Contains("Password", StringComparison.OrdinalIgnoreCase) || key.Contains("Code", StringComparison.OrdinalIgnoreCase))
                json[key] = string.IsNullOrEmpty(json[key]?.ToString()) ? "" : "***";
        foreach (var key in new[] { "LogoPath", "BackgroundPath", "StartBellPath", "EndBellPath", "PrebellBellPath" })
            if (json[key] is { } v && v.ToString().Length > 0) json[key] = Path.GetFileName(v.ToString());   // 路径只保留文件名

        using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        void Add(string name, string text)
        {
            using var w = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
            w.Write(text);
        }
        Add("settings.sanitized.json", json.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Add("selfcheck.txt", string.Join(Environment.NewLine, selfCheck.Run().Select(x => (x.Ok ? "[OK]   " : "[FAIL] ") + x.Text)));
        Add("environment.txt", $"插件版本: {typeof(DiagnosticPack).Assembly.GetName().Version}\nClassIsland: {host.Version}\n兼容性: {host.Summary}\nOS: {Environment.OSVersion}\n.NET: {Environment.Version}\n时间: {DateTime.Now:O}\n配置版本: {store.Settings.SchemaVersion}");
        foreach (var date in journal.LogDates().Take(3))
            Add($"logs/exam-{date:yyyyMMdd}.log", string.Join(Environment.NewLine, journal.ReadLog(date, null, null, 5000).Select(x => x.Raw)));
        Add("history.recent.json", JsonSerializer.Serialize(journal.Recent(20).Select(h => new { h.Subject, h.Start, h.End, h.Result, h.ExtendedMinutes, h.RemindersFired, h.BellOk, h.BellFail, h.BannerOk, h.BannerFail }), new JsonSerializerOptions { WriteIndented = true }));
        Add("audit.tail.txt", string.Join(Environment.NewLine, audit.Tail(200)) + Environment.NewLine + audit.Verify().Message);
        var crashDir = Path.Combine(store.ConfigFolder, "Crash");
        if (Directory.Exists(crashDir))
            foreach (var f in Directory.EnumerateFiles(crashDir, "crash-*.txt").OrderByDescending(x => x).Take(3))
                Add("crash/" + Path.GetFileName(f), File.ReadAllText(f));
        return path;
    }
}
