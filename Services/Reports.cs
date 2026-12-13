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
        yield return ("暂停记录", r.PauseCount > 0 ? $"{r.PauseCount} 次，共 {r.PausedSeconds / 60} 分 {r.PausedSeconds % 60} 秒" : "无");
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

    // ───────────── v1.3：iCal 日历、学期报告、复盘报告、年度回顾 ─────────────

    public static string ToIcs(IEnumerable<ExamDefinition> exams, ExamSettings s)
    {
        static string IcsEsc(string? t) => (t ?? "").Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\r", "").Replace("\n", "\\n");
        static string Dt(DateTime d) => d.ToString("yyyyMMdd'T'HHmmss");
        var sb = new StringBuilder();
        sb.Append("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//ExamMode//ClassIsland//CN\r\nCALSCALE:GREGORIAN\r\nMETHOD:PUBLISH\r\n");
        sb.Append($"X-WR-CALNAME:{IcsEsc(s.ExamTitle.Length > 0 ? s.ExamTitle : "考试模式安排")}\r\n");
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'");
        foreach (var e in exams)
        {
            var room = e.Room.Length > 0 ? e.Room : s.ExamRoom;
            var desc = string.Join("\\n", new[]
            {
                s.ExamTitle.Length > 0 ? "考试：" + s.ExamTitle : "",
                s.Invigilator.Length > 0 ? "监考：" + s.Invigilator : "",
                e.PlanName.Length > 0 ? "来源：" + e.PlanName : "",
                e.SplitCount > 1 ? $"拆分连考：第 {e.SplitIndex}/{e.SplitCount} 场" : ""
            }.Where(x => x.Length > 0));
            sb.Append("BEGIN:VEVENT\r\n");
            sb.Append($"UID:{IcsEsc(e.Id)}@exammode.classisland\r\n");
            sb.Append($"DTSTAMP:{stamp}\r\nDTSTART:{Dt(e.Start)}\r\nDTEND:{Dt(e.End)}\r\n");
            sb.Append($"SUMMARY:{IcsEsc(e.Subject + " 考试")}\r\n");
            if (room.Length > 0) sb.Append($"LOCATION:{IcsEsc(room)}\r\n");
            if (desc.Length > 0) sb.Append($"DESCRIPTION:{IcsEsc(desc)}\r\n");
            sb.Append("BEGIN:VALARM\r\nACTION:DISPLAY\r\nDESCRIPTION:考试即将开始\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\n");
            sb.Append("END:VEVENT\r\n");
        }
        foreach (var (d, name) in Parsing.ExamDays(s.ExamDayLabels))
        {
            sb.Append("BEGIN:VEVENT\r\n");
            sb.Append($"UID:examday-{d:yyyyMMdd}-{Math.Abs(name.GetHashCode())}@exammode.classisland\r\n");
            sb.Append($"DTSTAMP:{stamp}\r\nDTSTART;VALUE=DATE:{d:yyyyMMdd}\r\nDTEND;VALUE=DATE:{d.AddDays(1):yyyyMMdd}\r\n");
            sb.Append($"SUMMARY:{IcsEsc(name)}\r\nEND:VEVENT\r\n");
        }
        sb.Append("END:VCALENDAR\r\n");
        return sb.ToString();
    }

    public static string ToSemesterHtml(IReadOnlyList<HistoryRecord> records, StatsSummary st, DateTime from, DateTime to, ExamSettings s)
    {
        var sb = new StringBuilder();
        var title = (s.SchoolName.Length > 0 ? s.SchoolName + " · " : "") + "学期考试统计报告";
        var totalHours = records.Sum(r => r.ActualMinutes > 0 ? r.ActualMinutes : (r.End - r.Start).TotalMinutes) / 60.0;
        var bySubject = records.GroupBy(r => r.Subject).Select(g => new
        {
            Subject = g.Key,
            Count = g.Count(),
            Minutes = g.Sum(r => r.ActualMinutes > 0 ? r.ActualMinutes : (r.End - r.Start).TotalMinutes),
            Ext = g.Count(r => r.ExtendedMinutes > 0),
            Paused = g.Count(r => r.PauseCount > 0),
            Inc = g.Sum(r => r.Incidents.Count)
        }).OrderByDescending(x => x.Count).ToList();
        var byMonth = records.GroupBy(r => r.Start.ToString("yyyy-MM")).OrderBy(g => g.Key).ToList();
        var maxMonth = Math.Max(1, byMonth.Select(g => g.Count()).DefaultIfEmpty(1).Max());

        sb.Append($"<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><title>{Esc(title)}</title><style>");
        sb.Append("body{font-family:'Segoe UI','Microsoft YaHei',sans-serif;max-width:960px;margin:2rem auto;padding:0 1.2rem;color:#14201b;background:#f7f8f5}");
        sb.Append(".hero{background:linear-gradient(135deg,#0d261e,#183f32);color:#f3f5ee;padding:2rem 2.2rem;border-radius:18px;margin-bottom:1.5rem}");
        sb.Append(".hero h1{margin:0 0 .4rem;font-size:1.9rem}.hero p{margin:0;opacity:.8}");
        sb.Append(".kpis{display:grid;grid-template-columns:repeat(auto-fit,minmax(160px,1fr));gap:.9rem;margin:1.2rem 0}");
        sb.Append(".kpi{background:#fff;border:1px solid #e2e7e3;border-radius:14px;padding:1rem 1.2rem}.kpi small{color:#5e6f67;font-size:.8rem}.kpi b{display:block;font-size:1.8rem;margin-top:.2rem;color:#0f2d22}");
        sb.Append("section{background:#fff;border:1px solid #e2e7e3;border-radius:14px;padding:1.3rem 1.5rem;margin-bottom:1.1rem}h2{margin:0 0 .9rem;font-size:1.15rem;border-left:4px solid #2b7a33;padding-left:.6rem}");
        sb.Append("table{width:100%;border-collapse:collapse}th,td{padding:.55rem .65rem;border-bottom:1px solid #edf0ed;text-align:left;font-size:.92rem}th{background:#f4f7f5;color:#3d4d45}");
        sb.Append(".bar{height:10px;background:#e6ece8;border-radius:99px;overflow:hidden}.bar i{display:block;height:100%;background:#2b7a33}");
        sb.Append("@media print{body{background:#fff;margin:0}.hero{color:#000;background:#eee}}");
        sb.Append($"</style></head><body><div class=\"hero\"><h1>{Esc(title)}</h1><p>统计周期：{from:yyyy年M月d日} — {to:yyyy年M月d日}　·　生成时间：{DateTime.Now:yyyy-MM-dd HH:mm}</p></div>");
        sb.Append("<div class=\"kpis\">");
        sb.Append($"<div class=\"kpi\"><small>考试总场次</small><b>{st.Count}</b></div>");
        sb.Append($"<div class=\"kpi\"><small>累计总时长</small><b>{totalHours:0.0} h</b></div>");
        sb.Append($"<div class=\"kpi\"><small>平均单场</small><b>{st.AvgMinutes:0} 分</b></div>");
        sb.Append($"<div class=\"kpi\"><small>准点完成率</small><b>{st.OnTimeRate:P0}</b></div>");
        sb.Append($"<div class=\"kpi\"><small>铃声送达率</small><b>{st.BellRate:P0}</b></div>");
        sb.Append($"<div class=\"kpi\"><small>横幅送达率</small><b>{st.BannerRate:P0}</b></div>");
        sb.Append($"<div class=\"kpi\"><small>延时 / 暂停场次</small><b>{st.ExtendedCount} / {st.PausedExams}</b></div>");
        sb.Append($"<div class=\"kpi\"><small>考场事件总数</small><b>{st.IncidentCount}</b></div>");
        sb.Append("</div>");

        sb.Append("<section><h2>分科目统计</h2>");
        if (bySubject.Count == 0) sb.Append("<p>本周期暂无正式考试记录。</p>");
        else
        {
            sb.Append("<table><tr><th>科目</th><th>场次</th><th>累计时长(分)</th><th>延时场次</th><th>暂停场次</th><th>事件数</th></tr>");
            foreach (var x in bySubject) sb.Append($"<tr><td>{Esc(x.Subject)}</td><td>{x.Count}</td><td>{x.Minutes:0}</td><td>{x.Ext}</td><td>{x.Paused}</td><td>{x.Inc}</td></tr>");
            sb.Append("</table>");
        }
        sb.Append("</section>");

        sb.Append("<section><h2>月度分布</h2>");
        if (byMonth.Count == 0) sb.Append("<p>暂无数据。</p>");
        else
        {
            sb.Append("<table><tr><th style=\"width:8rem\">月份</th><th>趋势</th><th style=\"width:5rem\">场次</th></tr>");
            foreach (var m in byMonth)
                sb.Append($"<tr><td>{m.Key}</td><td><div class=\"bar\"><i style=\"width:{m.Count() * 100.0 / maxMonth:0.#}%\"></i></div></td><td>{m.Count()}</td></tr>");
            sb.Append("</table>");
        }
        sb.Append("</section>");

        sb.Append("<section><h2>考场事件分类统计（含自定义类型）</h2>");
        if (st.IncidentByType.Count == 0) sb.Append("<p>本周期未记录考场事件。</p>");
        else
        {
            var maxInc = Math.Max(1, st.IncidentByType.Values.Max());
            sb.Append("<table><tr><th style=\"width:10rem\">事件类型</th><th>占比</th><th style=\"width:5rem\">次数</th></tr>");
            foreach (var kv in st.IncidentByType.OrderByDescending(x => x.Value))
                sb.Append($"<tr><td>{Esc(kv.Key)}</td><td><div class=\"bar\"><i style=\"width:{kv.Value * 100.0 / maxInc:0.#}%\"></i></div></td><td>{kv.Value}</td></tr>");
            sb.Append("</table>");
        }
        sb.Append("</section></body></html>");
        return sb.ToString();
    }

    public static string ToRetrospectiveHtml(HistoryRecord r, ExamSettings s)
    {
        var plannedMin = r.PlannedMinutes > 0 ? r.PlannedMinutes : Math.Max(1, (r.End - r.Start).TotalMinutes - r.ExtendedMinutes - r.PausedSeconds / 60.0);
        var actualMin = r.ActualMinutes > 0 ? r.ActualMinutes : Math.Max(0, (r.End - r.Start).TotalMinutes);
        var delta = actualMin - plannedMin;
        var plan = PlanBuilder.FromSettings(s, r.Start, r.Start.AddMinutes(plannedMin), r.Subject);
        var failCount = r.BellFail + r.BannerFail;
        var lateInc = r.Incidents.Count(i => i.Type.Contains("迟到"));
        var cheatInc = r.Incidents.Count(i => i.Type.Contains("违纪"));

        var tips = new List<string>();
        if (r.BellFail > 0) tips.Add($"本场有 {r.BellFail} 次铃声播放失败，建议考前执行「环境自检」，确认音频输出设备与自定义铃声路径有效，并保持「提醒失败兜底」开启。");
        if (r.BannerFail > 0) tips.Add($"本场有 {r.BannerFail} 次横幅/语音发送异常，建议检查 ClassIsland 语音引擎或改用独立 SAPI 语音。");
        if (r.ExtendedMinutes >= 10) tips.Add($"本场延时 {r.ExtendedMinutes} 分钟，建议复核题量与计划时长，或在「答题节奏提示 / 提醒规则引擎」中增加「剩余 50% / 25%」进度提醒。");
        else if (r.ExtendedMinutes > 0) tips.Add($"本场小幅延时 {r.ExtendedMinutes} 分钟，可适当提前 1—2 分钟发卷以减少收卷压力。");
        if (r.PauseCount > 0) tips.Add($"本场发生 {r.PauseCount} 次暂停（累计 {r.PausedSeconds / 60} 分 {r.PausedSeconds % 60} 秒），建议将突发原因归档，完善考前设备与试卷核查清单。");
        if (r.Corrections.Count >= 2) tips.Add($"本场发布 {r.Corrections.Count} 条试题更正，建议加强考前印制与审题复核；必要时在考前统一展示更正。");
        if (lateInc >= 2) tips.Add($"本场记录 {lateInc} 次迟到，建议开启「预备铃」并提前 {Math.Max(5, s.ArmMinutes + 2)} 分钟启用看板与考前提醒。");
        if (cheatInc > 0) tips.Add($"本场记录 {cheatInc} 次违纪事件，建议考前开启「考生须知」朗读并强化考场守则轮播。");
        if (r.Result == "手动终止") tips.Add("本场为手动终止结束，若属于误触，建议启用教务级 PIN 或在设置页核对终止原因。");
        if (r.RemindersFired < Math.Max(1, plan.Count - 1) && r.Result == "正常结束") tips.Add($"计划 {plan.Count} 条提醒，实际触发 {r.RemindersFired} 条；请检查是否因「提前启用分钟数」小于最早考前提醒，或开启了相邻提醒合并。");
        if (tips.Count == 0) tips.Add("本场考试准点完成、提醒全部正常送达、无重大异常，当前排程与提醒节奏表现优秀，可保存为常用预设。");

        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><title>考试复盘报告</title><style>");
        sb.Append("body{font-family:'Segoe UI','Microsoft YaHei',sans-serif;max-width:900px;margin:2rem auto;padding:0 1.2rem;color:#15201b;background:#f6f7f4}");
        sb.Append(".head{background:#10261f;color:#f3f5ee;padding:1.8rem 2rem;border-radius:16px;margin-bottom:1.2rem}.head h1{margin:0 0 .3rem}.head p{margin:0;opacity:.8}");
        sb.Append(".grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(170px,1fr));gap:.8rem;margin-bottom:1.1rem}.card{background:#fff;border:1px solid #e1e6e2;border-radius:12px;padding:1rem 1.2rem}.card small{color:#607068}.card b{display:block;font-size:1.5rem;margin-top:.2rem}");
        sb.Append("section{background:#fff;border:1px solid #e1e6e2;border-radius:12px;padding:1.2rem 1.4rem;margin-bottom:1rem}h2{margin:0 0 .8rem;font-size:1.1rem}");
        sb.Append("table{width:100%;border-collapse:collapse}th,td{padding:.5rem .6rem;border-bottom:1px solid #edf0ed;text-align:left;font-size:.9rem}th{background:#f4f7f5}");
        sb.Append(".tip{padding:.7rem .9rem;border-left:4px solid #2b7a33;background:#f2f8f3;border-radius:6px;margin:.5rem 0;line-height:1.6}");
        sb.Append(".bad{color:#c0392b;font-weight:600}.ok{color:#2b7a33;font-weight:600}");
        sb.Append($"</style></head><body><div class=\"head\"><h1>考试复盘报告 · {Esc(r.Subject)}</h1><p>{r.Start:yyyy年M月d日 HH:mm} — {r.End:HH:mm}　·　结果：{Esc(r.Result)}</p></div>");
        sb.Append("<div class=\"grid\">");
        sb.Append($"<div class=\"card\"><small>计划时长</small><b>{plannedMin:0} 分钟</b></div>");
        sb.Append($"<div class=\"card\"><small>实际时长</small><b>{actualMin:0} 分钟</b></div>");
        sb.Append($"<div class=\"card\"><small>时长偏差</small><b>{delta:+0;-0;0} 分钟</b></div>");
        sb.Append($"<div class=\"card\"><small>暂停次数 / 累计</small><b>{r.PauseCount} / {r.PausedSeconds}s</b></div>");
        sb.Append($"<div class=\"card\"><small>提醒 计划/实际</small><b>{plan.Count} / {r.RemindersFired}</b></div>");
        sb.Append($"<div class=\"card\"><small>送达异常</small><b class=\"{(failCount > 0 ? "bad" : "ok")}\">{failCount}</b></div>");
        sb.Append("</div>");

        sb.Append("<section><h2>自动改进建议</h2>");
        foreach (var t in tips) sb.Append($"<div class=\"tip\">{Esc(t)}</div>");
        sb.Append("</section>");

        sb.Append("<section><h2>计划 vs 实际提醒到达</h2><table><tr><th>#</th><th>实际时间</th><th>类型</th><th>内容</th><th>送达</th></tr>");
        if (r.Timeline.Count == 0) sb.Append("<tr><td colspan=\"5\">暂无实际触发记录</td></tr>");
        else
        {
            var idx = 1;
            foreach (var t in r.Timeline)
                sb.Append($"<tr><td>{idx++}</td><td>{t.At:HH:mm:ss}</td><td>{Esc(t.Kind)}</td><td>{Esc(t.Text)}</td><td class=\"{(t.BellOk && t.BannerOk ? "ok" : "bad")}\">{(t.BellOk && t.BannerOk ? "正常" : "异常")}</td></tr>");
        }
        sb.Append("</table></section>");

        if (r.Pauses.Count > 0)
        {
            sb.Append("<section><h2>暂停记录</h2><table><tr><th>暂停时刻</th><th>恢复时刻</th><th>时长</th><th>原因</th></tr>");
            foreach (var p in r.Pauses)
                sb.Append($"<tr><td>{p.StartedAt:HH:mm:ss}</td><td>{p.ResumedAt:HH:mm:ss}</td><td>{p.Seconds:0} 秒</td><td>{Esc(p.Reason)}</td></tr>");
            sb.Append("</table></section>");
        }

        if (r.Incidents.Count > 0)
        {
            sb.Append("<section><h2>考场事件汇总</h2><table><tr><th>类型</th><th>次数</th></tr>");
            foreach (var g in r.Incidents.GroupBy(i => i.Type).OrderByDescending(g => g.Count()))
                sb.Append($"<tr><td>{Esc(g.Key)}</td><td>{g.Count()}</td></tr>");
            sb.Append("</table></section>");
        }
        sb.Append("</body></html>");
        return sb.ToString();
    }

    public static object BuildAnnualData(int year, IEnumerable<HistoryRecord> all, ExamSettings s)
    {
        var list = all.Where(r => r.Result != "演练" && r.Start.Year == year).ToList();
        var totalMin = list.Sum(r => r.ActualMinutes > 0 ? r.ActualMinutes : (r.End - r.Start).TotalMinutes);
        var subjects = list.GroupBy(r => r.Subject)
            .Select(g => new { subject = g.Key, count = g.Count(), minutes = Math.Round(g.Sum(r => r.ActualMinutes > 0 ? r.ActualMinutes : (r.End - r.Start).TotalMinutes)) })
            .OrderByDescending(x => x.count).ToList();
        var months = Enumerable.Range(1, 12).Select(m => new { month = m, count = list.Count(r => r.Start.Month == m) }).ToList();
        var onTimeCount = list.Count(r => r.Result == "正常结束" && r.ExtendedMinutes == 0 && r.PauseCount == 0);
        var onTimeRate = list.Count == 0 ? 1.0 : (double)onTimeCount / list.Count;
        var longest = list.OrderByDescending(r => r.ActualMinutes > 0 ? r.ActualMinutes : (r.End - r.Start).TotalMinutes).FirstOrDefault();
        var busiest = months.OrderByDescending(m => m.count).First();
        var bellOk = list.Sum(r => r.BellOk); var bellFail = list.Sum(r => r.BellFail);
        var incidents = list.SelectMany(r => r.Incidents).GroupBy(i => i.Type)
            .Select(g => new { type = g.Key, count = g.Count() }).OrderByDescending(x => x.count).ToList();
        var years = all.Where(r => r.Result != "演练").Select(r => r.Start.Year).Append(year).Distinct().OrderByDescending(y => y).ToList();
        return new
        {
            year,
            years,
            schoolName = s.SchoolName,
            room = s.ExamRoom,
            count = list.Count,
            totalMinutes = Math.Round(totalMin),
            totalHours = Math.Round(totalMin / 60.0, 1),
            topSubject = subjects.FirstOrDefault()?.subject ?? "—",
            topSubjectCount = subjects.FirstOrDefault()?.count ?? 0,
            onTimeRate = Math.Round(onTimeRate * 100, 1),
            onTimeCount,
            remindersFired = list.Sum(r => r.RemindersFired),
            bellRate = bellOk + bellFail == 0 ? 100.0 : Math.Round(bellOk * 100.0 / (bellOk + bellFail), 1),
            busiestMonth = busiest.count > 0 ? $"{busiest.month} 月（{busiest.count} 场）" : "—",
            longestExam = longest is null ? "—" : $"{longest.Subject}（{(longest.ActualMinutes > 0 ? longest.ActualMinutes : (longest.End - longest.Start).TotalMinutes):0} 分钟）",
            subjects,
            months,
            incidents
        };
    }

    public static string ToAnnualHtml(int year, IEnumerable<HistoryRecord> all, ExamSettings s)
    {
        var data = JsonSerializer.Serialize(BuildAnnualData(year, all, s), new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        return $"<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><title>{year} 年度考试回顾</title><style>body{{margin:0;background:#081310;color:#f4f1e8;font-family:'Segoe UI','Microsoft YaHei',sans-serif;padding:2.2rem}}.wrap{{max-width:960px;margin:auto}}.hero{{padding:2.4rem;border-radius:24px;background:radial-gradient(circle at top right,rgba(217,255,115,.22),transparent 55%),#10201b;border:1px solid rgba(255,255,255,.12)}}h1{{font-size:2.6rem;margin:.3rem 0}}.grid{{display:grid;grid-template-columns:repeat(auto-fit,minmax(190px,1fr));gap:1rem;margin:1.5rem 0}}.k{{background:#10201b;border:1px solid rgba(255,255,255,.12);border-radius:16px;padding:1.2rem}}.k small{{color:#9da9a6}}.k b{{display:block;font-size:2rem;color:#d9ff73;margin-top:.3rem}}.bars{{display:grid;grid-template-columns:repeat(12,1fr);gap:.4rem;align-items:end;height:140px;margin-top:1rem}}.bar{{background:#d9ff73;border-radius:6px 6px 0 0;min-height:4px}}.m{{text-align:center;font-size:.75rem;color:#9da9a6;margin-top:.3rem}}</style></head><body><div class=\"wrap\" id=\"app\"></div><script>const d={data};const maxM=Math.max(1,...d.months.map(x=>x.count));document.getElementById('app').innerHTML=`<div class=\"hero\"><small>${{d.schoolName||'EXAM MODE'}} · ANNUAL REVIEW</small><h1>${{d.year}} 年度考试回顾</h1><p>最忙碌月份：${{d.busiestMonth}}　·　最长单场：${{d.longestExam}}</p></div><div class=\"grid\"><div class=\"k\"><small>全年场次</small><b>${{d.count}}</b></div><div class=\"k\"><small>累计总时长</small><b>${{d.totalHours}} h</b></div><div class=\"k\"><small>最常考科目</small><b>${{d.topSubject}}</b></div><div class=\"k\"><small>最佳准点率</small><b>${{d.onTimeRate}}%</b></div><div class=\"k\"><small>提醒总次数</small><b>${{d.remindersFired}}</b></div><div class=\"k\"><small>铃声送达率</small><b>${{d.bellRate}}%</b></div></div><div class=\"k\"><small>12 个月考试分布</small><div class=\"bars\">${{d.months.map(m=>`<div><div class=\"bar\" style=\"height:${{Math.max(4,m.count/maxM*120)}}px\" title=\"${{m.month}}月 ${{m.count}}场\"></div><div class=\"m\">${{m.month}}月</div></div>`).join('')}}</div></div>`;</script></body></html>";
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
                || key.Contains("Password", StringComparison.OrdinalIgnoreCase) || key.Contains("Code", StringComparison.OrdinalIgnoreCase)
                || key.Contains("Token", StringComparison.OrdinalIgnoreCase))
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
