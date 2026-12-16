using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ExamMode.Models;

namespace ExamMode.Services;

public sealed record ApiResult(int Status, string Type, byte[] Body, string Extra = "")
{
    public static ApiResult Json(object o, int status = 200) => new(status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(o, WeeklyPlanner.Json)));
    public static ApiResult Err(string msg, int status = 400) => Json(new { ok = false, error = msg }, status);
    public static ApiResult Ok(object? extra = null) => Json(extra ?? new { ok = true });
    public static ApiResult Text(string text, string type = "text/plain; charset=utf-8", string? fileName = null) =>
        new(200, type, Encoding.UTF8.GetBytes(text), fileName is null ? "" : $"Content-Disposition: attachment; filename*=UTF-8''{Uri.EscapeDataString(fileName)}\r\n");
    public static ApiResult Bytes(byte[] data, string type, string fileName) =>
        new(200, type, data, $"Content-Disposition: attachment; filename*=UTF-8''{Uri.EscapeDataString(fileName)}\r\n");
}

public sealed record SettingMeta(string Name, string Label, string Group, string Kind, bool Simple = false, string[]? Options = null, double Min = 0, double Max = 0, string Help = "");

/// <summary>可视化工作室（/studio）的后端接口：周计划、看板设计配置、设置中心、快照、数据分析与自检。</summary>
public sealed class StudioApi(SettingsStore store, ExamScanner scanner, ExamJournal journal, AuditLog audit)
{
    public static readonly Dictionary<string, string> Groups = new()
    {
        ["exam"] = "考试与提醒", ["board"] = "看板外观", ["audio"] = "声音与语音", ["security"] = "安全与联动", ["data"] = "数据与报告", ["advanced"] = "高级"
    };

    private static readonly string[] Hidden =
    [
        ..SettingsStore.SecretNames, nameof(ExamSettings.V14Json), nameof(ExamSettings.WeeklyPlanJson), nameof(ExamSettings.WeeklyPlanBackup),
        nameof(ExamSettings.SchemaVersion), nameof(ExamSettings.SetupDone), nameof(ExamSettings.LastSemesterReportKey), nameof(ExamSettings.SeatDirectoryData),
        nameof(ExamSettings.SeatDirectoryPath), nameof(ExamSettings.FavoriteSettings), nameof(ExamSettings.PlannerMigrated), nameof(ExamSettings.UiMode)
    ];

    /// <summary>设置项目录：中文名、分区、控件类型、是否属于「精简模式」。未列出的项目归入「高级」，仅专业模式显示。</summary>
    public static readonly SettingMeta[] Catalog =
    [
        new(nameof(ExamSettings.Enabled), "启用自动考试模式", "exam", "bool", true),
        new(nameof(ExamSettings.Keywords), "识别关键词", "exam", "text", true, null, 0, 0, "课表科目名包含任一关键词即识别为考试，逗号分隔"),
        new(nameof(ExamSettings.ExcludeKeywords), "排除关键词", "exam", "text", false),
        new(nameof(ExamSettings.ArmMinutes), "考前几分钟自动启用", "exam", "int", true, null, 1, 60),
        new(nameof(ExamSettings.BeforeMinutes), "考前提醒（分钟）", "exam", "text", true, null, 0, 0, "例：5,3,1"),
        new(nameof(ExamSettings.DuringMinutes), "考中提醒（剩余分钟）", "exam", "text", true, null, 0, 0, "例：60,30,15,5"),
        new(nameof(ExamSettings.DefaultSubject), "默认科目", "exam", "text"),
        new(nameof(ExamSettings.ExamTitle), "考试名称", "exam", "text", true),
        new(nameof(ExamSettings.ExamRoom), "考场 / 教室", "exam", "text", true),
        new(nameof(ExamSettings.Invigilator), "监考老师", "exam", "text", true),
        new(nameof(ExamSettings.ClassName), "班级标识", "exam", "text", true),
        new(nameof(ExamSettings.WeekParityMode), "单双周筛选", "exam", "select", false, ["all", "odd", "even"]),
        new(nameof(ExamSettings.PrepareTemplate), "考前提醒文案", "exam", "area"),
        new(nameof(ExamSettings.StartTemplate), "开考提示文案", "exam", "area"),
        new(nameof(ExamSettings.DuringTemplate), "考中提醒文案", "exam", "area"),
        new(nameof(ExamSettings.EndTemplate), "结束提示文案", "exam", "area"),
        new(nameof(ExamSettings.ReminderRules), "提醒规则（文本，高级）", "exam", "area"),
        new(nameof(ExamSettings.ManualExams), "单次考试计划（带日期）", "exam", "area", false, null, 0, 0, "每行：2026-06-07 09:00-11:30 语文 @考场"),
        new(nameof(ExamSettings.Theme), "看板主题", "board", "select", true, ["dark", "light", "contrast", "eye"]),
        new(nameof(ExamSettings.FontScale), "字号倍率", "board", "num", true, null, 0.7, 1.8),
        new(nameof(ExamSettings.WarnMinutes), "黄色警示（剩余分钟）", "board", "int", true, null, 0, 120),
        new(nameof(ExamSettings.DangerMinutes), "红色警示（剩余分钟）", "board", "int", true, null, 0, 60),
        new(nameof(ExamSettings.Motto), "考前寄语", "board", "text", true),
        new(nameof(ExamSettings.SchoolName), "校名", "board", "text", true),
        new(nameof(ExamSettings.SchoolMotto), "校训", "board", "text"),
        new(nameof(ExamSettings.RulesText), "考场守则", "board", "area", true),
        new(nameof(ExamSettings.ClockStyle), "时钟样式", "board", "select", false, ["digital", "analog", "both"]),
        new(nameof(ExamSettings.ProjectorMode), "教室后排可读（投影版式）", "board", "bool", true),
        new(nameof(ExamSettings.TouchMode), "触控一体机版式", "board", "bool"),
        new(nameof(ExamSettings.AntiBurnIn), "防烧屏微漂移", "board", "bool"),
        new(nameof(ExamSettings.ColorNormal), "正常阶段颜色", "board", "color"),
        new(nameof(ExamSettings.ColorWarn), "警示颜色", "board", "color"),
        new(nameof(ExamSettings.ColorDanger), "紧急颜色", "board", "color"),
        new(nameof(ExamSettings.AutoOpenBrowser), "考前自动打开看板", "board", "bool", true),
        new(nameof(ExamSettings.AutoFullscreen), "自动全屏", "board", "bool", true),
        new(nameof(ExamSettings.DisplayIndex), "看板显示器序号（0=默认）", "board", "int", false, null, 0, 8),
        new(nameof(ExamSettings.SpeechEnabled), "启用语音播报", "audio", "bool", true),
        new(nameof(ExamSettings.BellVolume), "铃声音量", "audio", "num", true, null, 0, 1),
        new(nameof(ExamSettings.BellStyle), "内置铃声风格", "audio", "text"),
        new(nameof(ExamSettings.BellRepeat), "铃声重复次数", "audio", "int", false, null, 1, 3),
        new(nameof(ExamSettings.SpeechRate), "语速（-10~10）", "audio", "int", false, null, -10, 10),
        new(nameof(ExamSettings.SpeechVolume), "语音音量（0~100）", "audio", "int", false, null, 0, 100),
        new(nameof(ExamSettings.FinalCountdownSeconds), "最后 N 秒逐秒语音（0=关）", "audio", "int", false, null, 0, 60),
        new(nameof(ExamSettings.FinalTickSeconds), "最后 N 秒滴答 / 心跳（0=关）", "audio", "int", false, null, 0, 120),
        new(nameof(ExamSettings.FinalTickVolume), "最后音效音量", "audio", "num", false, null, 0, 1),
        new(nameof(ExamSettings.SuppressOtherNotifications), "考试期间屏蔽其他提醒", "security", "bool", true),
        new(nameof(ExamSettings.PreventSleep), "考试期间阻止休眠", "security", "bool", true),
        new(nameof(ExamSettings.LockSettingsDuringExam), "考试期间设置只读", "security", "bool", true),
        new(nameof(ExamSettings.GuardExit), "限制关闭 ClassIsland（需 PIN）", "security", "bool"),
        new(nameof(ExamSettings.AllowLan), "局域网只读看板", "security", "bool"),
        new(nameof(ExamSettings.StudentDataConsent), "我已知晓：学生名单仅保存在本机", "security", "bool", false, null, 0, 0, "启用考生速查类数据前需确认"),
        new(nameof(ExamSettings.SessionRecovery), "崩溃 / 断电后恢复当前考试", "security", "bool", true),
        new(nameof(ExamSettings.AwayLimitMinutes), "离场超时提示（分钟）", "security", "int", false, null, 1, 60),
        new(nameof(ExamSettings.PunctualToleranceMinutes), "准点率容差（±分钟）", "data", "int", true, null, 1, 10),
        new(nameof(ExamSettings.PaperSize), "报告纸型", "data", "select", false, ["A4", "A5", "compact"]),
        new(nameof(ExamSettings.ExportHeader), "报告页眉", "data", "text"),
        new(nameof(ExamSettings.ExportFooter), "报告页脚", "data", "text"),
        new(nameof(ExamSettings.KeepLogDays), "日志保留天数", "data", "int", false, null, 1, 365),
        new(nameof(ExamSettings.ArchiveScreenshot), "每场结束自动存档截图", "data", "bool"),
        new(nameof(ExamSettings.BackupKeep), "配置备份保留份数", "data", "int", false, null, 3, 200),
        new(nameof(ExamSettings.SpeechEngine), "语音引擎", "audio", "select", true, ["edge", "classisland", "sapi"], 0, 0, "edge = 插件内置 EdgeTTS；classisland = 跟随宿主语音设置；sapi = Windows 本地声线"),
        new(nameof(ExamSettings.EdgeVoice), "EdgeTTS 声线", "audio", "text", true, null, 0, 0, "例：zh-CN-XiaoxiaoNeural、zh-CN-YunxiNeural、zh-CN-YunjianNeural"),
        new(nameof(ExamSettings.EdgeFallback), "EdgeTTS 失败时自动降级", "audio", "bool", false),
        new(nameof(ExamSettings.SemesterStart), "学期开始日期（yyyy-MM-dd）", "data", "text"),
        new(nameof(ExamSettings.SemesterEnd), "学期结束日期", "data", "text")
    ];

    private static readonly Dictionary<string, SettingMeta> CatalogMap = Catalog.ToDictionary(x => x.Name);

    private IEnumerable<PropertyInfo> Props() => typeof(ExamSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanRead && p.CanWrite && !Hidden.Contains(p.Name) && p.PropertyType.IsPrimitive | (p.PropertyType == typeof(string)));

    private static string GroupOf(string name) => CatalogMap.TryGetValue(name, out var m) ? m.Group : "advanced";

    private object SettingsDump()
    {
        var s = store.Settings;
        var defaults = new ExamSettings();
        var items = new List<object>();
        foreach (var p in Props())
        {
            CatalogMap.TryGetValue(p.Name, out var m);
            var kind = m?.Kind ?? (p.PropertyType == typeof(bool) ? "bool" : p.PropertyType == typeof(int) ? "int" : p.PropertyType == typeof(string) ? "text" : "num");
            items.Add(new
            {
                name = p.Name, label = m?.Label ?? p.Name, group = m?.Group ?? "advanced", kind, simple = m?.Simple ?? false,
                options = m?.Options, min = m?.Min ?? 0, max = m?.Max ?? 0, help = m?.Help ?? "",
                value = p.GetValue(s), def = p.GetValue(defaults), changed = !Equals(p.GetValue(s), p.GetValue(defaults))
            });
        }
        return new { items, groups = Groups, mode = s.UiMode, favorites = s.FavoriteSettings, pinRequired = Access.AnyPin(s) };
    }

    private static object? Convert(PropertyInfo p, JsonElement v)
    {
        var t = p.PropertyType;
        if (t == typeof(bool)) return v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && v.GetString() is "true" or "1");
        if (t == typeof(int)) return v.ValueKind == JsonValueKind.Number ? v.GetInt32() : int.Parse(v.GetString() ?? "0");
        if (t == typeof(double)) return v.ValueKind == JsonValueKind.Number ? v.GetDouble() : double.Parse(v.GetString() ?? "0");
        if (t == typeof(float)) return v.ValueKind == JsonValueKind.Number ? (float)v.GetDouble() : float.Parse(v.GetString() ?? "0");
        if (t == typeof(string)) return v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString();
        return null;
    }

    // ───────────────────────── 路由 ─────────────────────────

    public ApiResult? Handle(string method, string path, Dictionary<string, string> query, string body, bool isLocal, ExamEngine? engine)
    {
        try
        {
            if (method == "GET") return Get(path, query, isLocal, engine);
            if (method == "POST" && isLocal)
            {
                var result = Post(path, body, engine);
                // 工作室改了数据：让插件设置页同步刷新（页面上的控件是静态构建的，不会自己更新）。
                if (result is { Status: >= 200 and < 300 }) store.NotifyExternalChange("studio:" + path);
                return result;
            }
            if (method == "POST") return ApiResult.Err("只读看板不能执行操作", 403);
            return null;
        }
        catch (JsonException) { return ApiResult.Err("请求格式不正确"); }
        catch (Exception ex) { return ApiResult.Err(ex.Message); }
    }

    private static readonly HashSet<string> LocalOnlyGet =
    [
        "/api/studio/settings", "/api/studio/snapshots", "/api/studio/diff", "/api/studio/export", "/api/studio/manual.md",
        "/api/v14/stats", "/api/v14/history", "/api/v14/review", "/api/v14/timeline", "/api/v14/compare", "/api/v14/data/health",
        "/api/v14/preflight", "/api/v14/capabilities", "/api/v14/diag", "/api/planner/csv", "/api/v14/shot", "/api/v14/backups"
    ];

    private ApiResult? Get(string path, Dictionary<string, string> q, bool isLocal, ExamEngine? engine)
    {
        if (LocalOnlyGet.Contains(path) && !isLocal) return ApiResult.Err("仅本机可访问", 403);
        var s = store.Settings;
        var data = new StudioData(store, scanner, journal, audit);
        switch (path)
        {
            case "/api/v14/config":
                return ApiResult.Text(string.IsNullOrWhiteSpace(s.V14Json) ? "{}" : s.V14Json, "application/json; charset=utf-8");
            case "/api/planner":
            {
                var doc = WeeklyPlanner.Load(s);
                var date = q.TryGetValue("date", out var d) && DateTime.TryParse(d, out var dt) ? dt : DateTime.Now;
                return ApiResult.Json(new
                {
                    doc, issues = WeeklyPlanner.Validate(doc, s.ConflictMinGapMinutes, scanner.GetWeekParity),
                    week = WeeklyPlanner.WeekView(doc, date, scanner.GetParityInfo), parity = ParityPanel(date),
                    migrated = s.PlannerMigrated, hasBackup = !string.IsNullOrWhiteSpace(s.WeeklyPlanBackup),
                    legacyLines = Parsing.Lines(s.ManualExams).Length, parityMode = s.WeekParityMode, keywords = s.Keywords,
                    migrationPreview = s.PlannerMigrated ? null : WeeklyPlanner.Migrate(s, false)
                });
            }
            case "/api/planner/week":
            {
                var date = q.TryGetValue("date", out var d) && DateTime.TryParse(d, out var dt) ? dt : DateTime.Now;
                return ApiResult.Json(WeeklyPlanner.WeekView(WeeklyPlanner.Load(s), date, scanner.GetParityInfo));
            }
            case "/api/studio/rev":
                return ApiResult.Json(new { rev = store.Revision });
            case "/api/planner/parity":
            {
                var date = q.TryGetValue("date", out var d) && DateTime.TryParse(d, out var dt) ? dt : DateTime.Now;
                return ApiResult.Json(ParityPanel(date));
            }
            case "/api/planner/csv":
                return q.GetValueOrDefault("kind") == "template"
                    ? ApiResult.Text(WeeklyPlanner.CsvTemplate(), "text/csv; charset=utf-8", "周测计划模板.csv")
                    : ApiResult.Text(WeeklyPlanner.ToCsv(WeeklyPlanner.Load(s)), "text/csv; charset=utf-8", $"周测计划-{DateTime.Now:yyyyMMdd}.csv");
            case "/api/studio/settings": return ApiResult.Json(SettingsDump());
            case "/api/studio/snapshots": return ApiResult.Json(new { named = ListNamed(), history = store.History.List().Take(50).Select(r => new { r.Id, r.Reason, r.At }) });
            case "/api/studio/diff": return ApiResult.Json(Diff(q.GetValueOrDefault("id") ?? ""));
            case "/api/studio/export":
            {
                var groups = (q.GetValueOrDefault("groups") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
                return ApiResult.Text(ExportGroups(groups), "application/json; charset=utf-8", $"exammode-config-{DateTime.Now:yyyyMMdd}.json");
            }
            case "/api/studio/manual.md": return ApiResult.Text(Manual(), "text/markdown; charset=utf-8", "ExamMode-配置说明书.md");
            case "/api/v14/stats": return ApiResult.Json(data.Stats(q));
            case "/api/v14/history": return ApiResult.Json(data.HistoryList(q));
            case "/api/v14/compare": return ApiResult.Json(data.Compare(q.GetValueOrDefault("subject") ?? ""));
            case "/api/v14/review": return data.Review(q);
            case "/api/v14/timeline": return data.Timeline(q);
            case "/api/v14/data/health": return ApiResult.Json(data.Health());
            case "/api/v14/preflight": return ApiResult.Json(data.Preflight(engine));
            case "/api/v14/capabilities": return ApiResult.Json(data.Capabilities());
            case "/api/v14/diag": return data.Diag(q, engine);
            case "/api/v14/backups": return ApiResult.Json(new { items = UpdateGuard.List(store) });
            case "/api/v14/shot":
            {
                var name = Path.GetFileName(q.GetValueOrDefault("name") ?? "");
                var file = Path.Combine(store.ConfigFolder, "Archive", name);
                if (name.Length == 0 || !File.Exists(file)) return ApiResult.Err("找不到截图", 404);
                var type = name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ? "image/jpeg" : "application/octet-stream";
                return new ApiResult(200, type, File.ReadAllBytes(file));
            }
        }
        return null;
    }

    private ApiResult? Post(string path, string body, ExamEngine? engine)
    {
        var s = store.Settings;
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        var root = doc.RootElement;
        string Str(string n) => root.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        bool Flag(string n) => root.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;

        // 权限：配置了 PIN 时，工作室写操作需要教务 PIN，危险操作需要管理员 PIN。
        int need = path switch
        {
            "/api/v14/data/purge" or "/api/v14/data/graduate" or "/api/v14/restore" or "/api/studio/import" or "/api/studio/snapshots" or "/api/studio/settings" => Access.Admin,
            "/api/v14/tag" or "/api/v14/selftest" => Access.None,
            _ => Access.Academic
        };
        string actor = "工作室";
        if (need > 0 && Access.AnyPin(s))
        {
            var chk = Access.Check(s, Str("pin"), need);
            if (!chk.Ok) return ApiResult.Err(chk.Error, 403);
            actor = "工作室·" + chk.Actor;
        }
        var locked = s.LockSettingsDuringExam && engine?.HasSession == true && path is not ("/api/v14/tag" or "/api/v14/selftest" or "/api/v14/config");

        switch (path)
        {
            case "/api/v14/config":
            {
                var cfg = root.TryGetProperty("config", out var c) ? c.GetRawText() : "{}";
                if (cfg.Length > 300_000) return ApiResult.Err("配置过大");
                JsonNode.Parse(cfg);
                s.V14Json = cfg;
                store.Flush("保存看板设计");
                audit.Write(actor, "保存看板设计", $"{cfg.Length} 字节");
                return ApiResult.Ok();
            }
            case "/api/planner":
            {
                if (locked) return ApiResult.Err("考试进行中，设置只读");
                switch (Str("action"))
                {
                    case "save":
                    case "preview":
                    {
                        var plan = JsonSerializer.Deserialize<WeeklyPlanDoc>(root.GetProperty("doc").GetRawText(), WeeklyPlanner.Json) ?? new WeeklyPlanDoc();
                        WeeklyPlanner.Normalize(plan);
                        var week = WeeklyPlanner.WeekView(plan, DateTime.TryParse(Str("date"), out var dt) ? dt : DateTime.Now, scanner.GetParityInfo);
                        var issues = WeeklyPlanner.Validate(plan, s.ConflictMinGapMinutes, scanner.GetWeekParity);
                        if (Str("action") == "save")
                        {
                            WeeklyPlanner.Save(s, plan);
                            if (root.TryGetProperty("keywords", out var kw) && kw.ValueKind == JsonValueKind.String) s.Keywords = kw.GetString() ?? s.Keywords;
                            store.Flush("保存每周周测计划");
                            audit.Write(actor, "保存每周周测计划", $"{plan.Slots.Count} 个槽位");
                            engine?.TriggerScheduleReload("周计划已更新");
                        }
                        return ApiResult.Json(new { ok = true, week, issues, parity = ParityPanel(DateTime.TryParse(Str("date"), out var pdt) ? pdt : DateTime.Now) });
                    }
                    case "from-lessons":
                    {
                        // 复制课表里的周测：同时扫描「本周」与「下一周」。两周都有 → 每周；只有其中一周有 → 标注对应的单 / 双周，
                        // 避免把单周才上的周测误复制成「每周」。
                        var monday = ExamScanner.MondayOf(DateTime.TryParse(Str("date"), out var md) ? md : DateTime.Now);
                        var list = new List<WeekSlot>();
                        var weekA = scanner.GetWeekParity(monday);
                        var weekB = scanner.GetWeekParity(monday.AddDays(7));
                        for (var i = 0; i < 7; i++)
                        {
                            var a1 = scanner.Scan(monday.AddDays(i)).Where(x => !x.IsManual).ToList();
                            var b1 = scanner.Scan(monday.AddDays(i + 7)).Where(x => !x.IsManual).ToList();
                            bool Has(List<ExamDefinition> l, ExamDefinition x) => l.Any(y => y.Start.ToString("HH:mm") == x.Start.ToString("HH:mm") && y.Subject == x.Subject);
                            void Add(ExamDefinition x, string parity)
                            {
                                var start = x.Start.ToString("HH:mm");
                                if (list.Any(l => l.Weekday == i + 1 && l.Start == start && l.Subject == x.Subject && l.Parity == parity)) return;
                                list.Add(new WeekSlot { Weekday = i + 1, Start = start, Duration = Math.Max(1, (int)(x.End - x.Start).TotalMinutes), Subject = x.Subject, Room = x.Room, Parity = parity, Note = "由课表复制" });
                            }
                            foreach (var x in a1) Add(x, weekA == weekB || Has(b1, x) ? "all" : weekA);
                            foreach (var x in b1) if (!Has(a1, x)) Add(x, weekA == weekB ? "all" : weekB);
                        }
                        return ApiResult.Json(new { ok = true, slots = list });
                    }
                    case "parity-config":
                    {
                        // 单双周设置：来源 / 基准日 / 全局筛选；或者「本周是单周 / 双周」一键校准。
                        var anchor = DateTime.TryParse(Str("date"), out var pd) ? pd : DateTime.Now;
                        var calibrate = Str("calibrate");
                        var summary = new List<string>();
                        if (calibrate is "odd" or "even")
                        {
                            summary.Add(WeeklyPlanner.CalibrateParity(s, anchor, calibrate));
                        }
                        if (root.TryGetProperty("source", out var so) && so.ValueKind == JsonValueKind.String && so.GetString() is "classisland" or "custom")
                        { s.WeekParitySource = so.GetString()!; summary.Add("来源：" + s.WeekParitySource); }
                        if (root.TryGetProperty("baseDate", out var bd) && bd.ValueKind == JsonValueKind.String)
                        {
                            var text = (bd.GetString() ?? "").Trim();
                            if (text.Length > 0 && !DateTime.TryParse(text, out _)) return ApiResult.Err("基准日期格式应为 yyyy-MM-dd");
                            s.WeekParityBaseDate = text.Length == 0 ? "" : DateTime.Parse(text).ToString("yyyy-MM-dd");
                            summary.Add("基准日：" + (s.WeekParityBaseDate.Length == 0 ? "（空）" : s.WeekParityBaseDate));
                        }
                        if (root.TryGetProperty("mode", out var mo) && mo.ValueKind == JsonValueKind.String && mo.GetString() is "all" or "odd" or "even")
                        { s.WeekParityMode = mo.GetString()!; summary.Add("课表识别筛选：" + s.WeekParityMode); }
                        store.Flush("更新单双周设置");
                        audit.Write(actor, "更新单双周设置", string.Join("；", summary));
                        engine?.TriggerScheduleReload("单双周设置已更新");
                        var cur = WeeklyPlanner.Load(s);
                        return ApiResult.Json(new { ok = true, parity = ParityPanel(anchor), week = WeeklyPlanner.WeekView(cur, anchor, scanner.GetParityInfo), issues = WeeklyPlanner.Validate(cur, s.ConflictMinGapMinutes, scanner.GetWeekParity) });
                    }
                    case "migrate":
                    {
                        var rep = WeeklyPlanner.Migrate(s, Flag("apply"));
                        if (rep.Applied) { store.Flush("迁移旧周测设置到可视化周计划"); audit.Write(actor, "迁移周计划", $"新增 {rep.Created} 个槽位"); engine?.TriggerScheduleReload("周计划迁移"); }
                        return ApiResult.Json(new { ok = true, report = rep });
                    }
                    case "rollback":
                        if (!WeeklyPlanner.Rollback(s)) return ApiResult.Err("没有可回退的迁移备份");
                        store.Flush("回退周计划迁移"); audit.Write(actor, "回退周计划迁移", "");
                        engine?.TriggerScheduleReload("周计划回退");
                        return ApiResult.Ok();
                    case "import-preview":
                    case "import-apply":
                    {
                        var rows = WeeklyPlanner.ParseText(Str("text"), Str("mode") == "replace" ? new WeeklyPlanDoc() : WeeklyPlanner.Load(s), Str("defaultParity"));
                        if (Str("action") == "import-apply")
                        {
                            var plan = WeeklyPlanner.Load(s);
                            var copy = JsonSerializer.Deserialize<WeeklyPlanDoc>(JsonSerializer.Serialize(plan, WeeklyPlanner.Json), WeeklyPlanner.Json)!;
                            if (Str("mode") == "replace") copy.Slots.Clear();
                            copy.Slots.AddRange(rows.Where(r => r.Status == "ok" && r.Slot is not null).Select(r => r.Slot!));
                            WeeklyPlanner.Save(s, copy);
                            store.Flush("导入周测计划"); audit.Write(actor, "导入周测计划", $"{rows.Count(r => r.Status == "ok")} 条");
                            engine?.TriggerScheduleReload("周计划导入");
                        }
                        return ApiResult.Json(new { ok = true, rows, imported = rows.Count(r => r.Status == "ok") });
                    }
                }
                return ApiResult.Err("未知的周计划操作");
            }
            case "/api/studio/settings":
            {
                if (locked) return ApiResult.Err("考试进行中，设置只读");
                var props = Props().ToDictionary(p => p.Name);
                var changed = new List<string>();
                if (root.TryGetProperty("patch", out var patch))
                    foreach (var kv in patch.EnumerateObject())
                    {
                        if (!props.TryGetValue(kv.Name, out var p)) continue;
                        p.SetValue(s, Convert(p, kv.Value)); changed.Add(kv.Name);
                    }
                if (root.TryGetProperty("reset", out var rs))
                    foreach (var n in rs.EnumerateArray())
                        if (props.TryGetValue(n.GetString() ?? "", out var p)) { p.SetValue(s, p.GetValue(new ExamSettings())); changed.Add(p.Name); }
                if (root.TryGetProperty("mode", out var md)) s.UiMode = md.GetString() ?? "simple";
                if (root.TryGetProperty("favorites", out var fv)) s.FavoriteSettings = fv.GetString() ?? "";
                if (changed.Count > 0) { store.Flush("工作室修改：" + string.Join("、", changed.Take(4)) + (changed.Count > 4 ? "…" : "")); audit.Write(actor, "修改设置", string.Join(",", changed)); engine?.TriggerScheduleReload("设置已更新"); }
                return ApiResult.Ok(new { ok = true, changed });
            }
            case "/api/studio/snapshots":
            {
                if (locked) return ApiResult.Err("考试进行中，设置只读");
                var props = Str("props").Split(',', StringSplitOptions.RemoveEmptyEntries);
                switch (Str("action"))
                {
                    case "save": SaveNamed(Str("name"), Str("note")); audit.Write(actor, "保存配置快照", Str("name")); return ApiResult.Ok();
                    case "delete": DeleteNamed(Str("name")); return ApiResult.Ok();
                    case "restore":
                    {
                        var node = LoadSnap(Str("name")) ?? throw new ArgumentException("找不到该快照");
                        ApplyNode(node, props);
                        store.Flush("恢复配置快照：" + Str("name")); audit.Write(actor, "恢复配置快照", Str("name") + (props.Length > 0 ? $"（仅 {props.Length} 项）" : ""));
                        return ApiResult.Ok();
                    }
                    case "revert":
                    {
                        if (props.Length == 0) { if (!store.Rollback(Str("id"))) return ApiResult.Err("找不到该历史版本"); audit.Write(actor, "回滚设置", Str("id")); return ApiResult.Ok(); }
                        var snap = store.History.LoadSnapshot(Str("id")) ?? throw new ArgumentException("找不到该历史版本");
                        var node = JsonNode.Parse(JsonSerializer.Serialize(snap)) as JsonObject ?? new JsonObject();
                        ApplyNode(node, props);
                        store.Flush("按项回滚设置"); audit.Write(actor, "按项回滚设置", string.Join(",", props));
                        return ApiResult.Ok();
                    }
                }
                return ApiResult.Err("未知操作");
            }
            case "/api/studio/import":
            {
                if (locked) return ApiResult.Err("考试进行中，设置只读");
                var text = Str("data");
                var node = JsonNode.Parse(text) as JsonObject ?? throw new ArgumentException("文件格式不正确");
                var inner = node["settings"] as JsonObject ?? node;
                var groups = Str("groups").Split(',', StringSplitOptions.RemoveEmptyEntries);
                var names = Props().Where(p => groups.Length == 0 || groups.Contains(GroupOf(p.Name))).Select(p => p.Name).ToList();
                if (groups.Length == 0 || groups.Contains("board")) names.Add(nameof(ExamSettings.V14Json));
                if (groups.Length == 0 || groups.Contains("exam")) names.Add(nameof(ExamSettings.WeeklyPlanJson));
                var diff = DiffNode(inner, names);
                if (Flag("apply"))
                {
                    ApplyNode(inner, names.Where(n => diff.Any(d => d.key == n)).ToArray());
                    store.Flush("导入配置（分区）"); audit.Write(actor, "导入配置", $"{diff.Count} 项");
                }
                return ApiResult.Json(new { ok = true, diff, applied = Flag("apply") });
            }
            case "/api/v14/tag": return ApiResult.Json(new { ok = true, tags = new StudioData(store, scanner, journal, audit).SetTag(Str("id"), root) });
            case "/api/v14/data/purge":
            {
                var rep = new StudioData(store, scanner, journal, audit).Purge(Str("from"), Str("to"), Str("kinds").Split(',', StringSplitOptions.RemoveEmptyEntries), actor);
                return ApiResult.Ok(new { ok = true, report = rep });
            }
            case "/api/v14/data/graduate":
            {
                if (Str("confirm") != "清除") return ApiResult.Err("请输入「清除」以确认");
                var rep = new StudioData(store, scanner, journal, audit).Graduate(actor);
                return ApiResult.Ok(new { ok = true, report = rep });
            }
            case "/api/v14/backup": return ApiResult.Ok(new { ok = true, name = UpdateGuard.Backup(store, Str("tag")) });
            case "/api/v14/restore":
                if (locked) return ApiResult.Err("考试进行中，设置只读");
                UpdateGuard.Restore(store, Str("name")); audit.Write(actor, "从备份恢复", Str("name")); engine?.TriggerScheduleReload("配置已恢复");
                return ApiResult.Ok();
            case "/api/v14/selftest":
                if (engine is null) return ApiResult.Err("引擎未就绪");
                _ = engine.SendTestAsync(Str("kind") is "start" or "end" or "before" ? Str("kind") : "before");
                return ApiResult.Ok();
        }
        return null;
    }

    /// <summary>单双周面板数据：当前周的判定依据、设置、前后若干周的单双周序列。</summary>
    private object ParityPanel(DateTime date)
    {
        var s = store.Settings;
        var monday = ExamScanner.MondayOf(date);
        var cur = scanner.GetParityInfo(monday);
        var weeks = Enumerable.Range(-2, 10).Select(i =>
        {
            var m = monday.AddDays(i * 7); var p = scanner.GetParityInfo(m);
            return new { monday = m.ToString("yyyy-MM-dd"), parity = p.Parity, weekNo = p.WeekNo, current = i == 0 };
        }).ToList();
        return new
        {
            current = new { cur.Parity, text = cur.Parity == "odd" ? "单周" : "双周", cur.Source, cur.SourceText, cur.WeekNo, cur.Reliable, cur.Note },
            source = s.WeekParitySource, baseDate = s.WeekParityBaseDate, semesterStart = s.SemesterStart, mode = s.WeekParityMode, weeks
        };
    }

    // ───────────────────────── 快照 / 差异 / 导出 ─────────────────────────

    private string SnapDir
    {
        get { var d = Path.Combine(store.ConfigFolder, "Snapshots"); Directory.CreateDirectory(d); return d; }
    }

    private static string SafeName(string n) => string.Concat((n ?? "").Trim().Where(c => !Path.GetInvalidFileNameChars().Contains(c) && c != '.')).Trim();

    private JsonObject SettingsNode(bool withSecrets = false)
    {
        var node = JsonNode.Parse(JsonSerializer.Serialize(store.Settings)) as JsonObject ?? new JsonObject();
        if (!withSecrets) foreach (var n in SettingsStore.SecretNames) node.Remove(n);
        return node;
    }

    private void SaveNamed(string name, string note)
    {
        name = SafeName(name);
        if (name.Length is 0 or > 40) throw new ArgumentException("快照名称应为 1—40 个字符");
        var node = SettingsNode();
        node["__note"] = note; node["__at"] = DateTime.Now.ToString("s");
        File.WriteAllText(Path.Combine(SnapDir, name + ".json"), node.ToJsonString());
    }

    private void DeleteNamed(string name) { var f = Path.Combine(SnapDir, SafeName(name) + ".json"); if (File.Exists(f)) File.Delete(f); }

    private JsonObject? LoadSnap(string name)
    {
        var f = Path.Combine(SnapDir, SafeName(name) + ".json");
        return File.Exists(f) ? JsonNode.Parse(File.ReadAllText(f)) as JsonObject : null;
    }

    private IEnumerable<object> ListNamed() => Directory.GetFiles(SnapDir, "*.json").OrderByDescending(File.GetLastWriteTime).Select(f =>
    {
        string note = "", at = "";
        try { var n = JsonNode.Parse(File.ReadAllText(f)) as JsonObject; note = n?["__note"]?.GetValue<string>() ?? ""; at = n?["__at"]?.GetValue<string>() ?? ""; } catch { /* ignored */ }
        return new { name = Path.GetFileNameWithoutExtension(f), note, at };
    }).ToList();

    private List<(string key, string label, string current, string incoming)> DiffNode(JsonObject incoming, IEnumerable<string> names)
    {
        var cur = SettingsNode();
        var result = new List<(string, string, string, string)>();
        foreach (var n in names)
        {
            if (SettingsStore.SecretNames.Contains(n)) continue;
            var a = cur[n]?.ToJsonString() ?? ""; var b = incoming[n]?.ToJsonString() ?? "";
            if (incoming[n] is null || a == b) continue;
            var label = CatalogMap.TryGetValue(n, out var m) ? m.Label : n;
            result.Add((n, label, Trim(a), Trim(b)));
        }
        return result;
    }

    private static string Trim(string v) => v.Length > 160 ? v[..160] + "…" : v;

    private object Diff(string id)
    {
        JsonObject? snap = null;
        if (id.StartsWith("named:")) snap = LoadSnap(id[6..]);
        else if (store.History.LoadSnapshot(id) is { } old) snap = JsonNode.Parse(JsonSerializer.Serialize(old)) as JsonObject;
        if (snap is null) return new { ok = false, items = Array.Empty<object>() };
        var items = DiffNode(snap, Props().Select(p => p.Name).Append(nameof(ExamSettings.V14Json)).Append(nameof(ExamSettings.WeeklyPlanJson)))
            .Select(d => new { d.key, d.label, current = d.current, snapshot = d.incoming });
        return new { ok = true, items };
    }

    private void ApplyNode(JsonObject node, string[] names)
    {
        var s = store.Settings;
        var all = typeof(ExamSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite).ToDictionary(p => p.Name);
        var pick = names.Length > 0 ? names : Props().Select(p => p.Name).Append(nameof(ExamSettings.V14Json)).Append(nameof(ExamSettings.WeeklyPlanJson)).ToArray();
        foreach (var n in pick)
        {
            if (SettingsStore.SecretNames.Contains(n) || !all.TryGetValue(n, out var p) || node[n] is null) continue;
            try { p.SetValue(s, node[n].Deserialize(p.PropertyType)); } catch { /* 类型不兼容时跳过 */ }
        }
    }

    private string ExportGroups(string[] groups)
    {
        var node = SettingsNode();
        var keep = Props().Where(p => groups.Length == 0 || groups.Contains(GroupOf(p.Name))).Select(p => p.Name).ToHashSet();
        if (groups.Length == 0 || groups.Contains("board")) keep.Add(nameof(ExamSettings.V14Json));
        if (groups.Length == 0 || groups.Contains("exam")) keep.Add(nameof(ExamSettings.WeeklyPlanJson));
        var settings = new JsonObject();
        foreach (var k in keep) if (node[k] is { } v) settings[k] = v.DeepClone();
        var env = new JsonObject
        {
            ["format"] = "exammode-partial-config", ["pluginVersion"] = typeof(StudioApi).Assembly.GetName().Version?.ToString(3),
            ["exportedAt"] = DateTime.Now.ToString("O"), ["groups"] = string.Join(",", groups), ["includesSecrets"] = false, ["settings"] = settings
        };
        return env.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    private string Manual()
    {
        var s = store.Settings; var def = new ExamSettings();
        var sb = new StringBuilder($"# 考试模式 · 配置说明书\n\n> 生成时间 {DateTime.Now:yyyy-MM-dd HH:mm} · 班级：{(s.ClassName.Length > 0 ? s.ClassName : "未设置")} · 不含任何 PIN / 口令\n\n");
        foreach (var g in Groups)
        {
            var rows = Props().Where(p => GroupOf(p.Name) == g.Key).ToList();
            if (rows.Count == 0) continue;
            sb.AppendLine($"## {g.Value}\n\n| 设置项 | 当前值 | 默认值 |\n|---|---|---|");
            foreach (var p in rows)
            {
                var label = CatalogMap.TryGetValue(p.Name, out var m) ? m.Label : p.Name;
                string F(object? o) => (o?.ToString() ?? "").Replace("|", "\\|").Replace("\n", " ⏎ ");
                var cur = p.GetValue(s); var d = p.GetValue(def);
                if (g.Key == "advanced" && Equals(cur, d)) continue;
                sb.AppendLine($"| {label} | {F(cur)} | {F(d)} |");
            }
            sb.AppendLine();
        }
        var plan = WeeklyPlanner.Load(s);
        sb.AppendLine("## 每周周测计划\n\n| 星期 | 开始 | 时长 | 科目 | 名称 | 单双周 | 启用 |\n|---|---|---|---|---|---|---|");
        foreach (var x in plan.Slots.OrderBy(x => x.Weekday).ThenBy(x => x.Start))
            sb.AppendLine($"| {WeeklyPlanner.Name(x.Weekday)} | {x.Start} | {x.Duration} | {x.Subject} | {x.Title} | {x.Parity switch { "odd" => "单", "even" => "双", _ => "全" }} | {(x.Enabled ? "是" : "否")} |");
        return sb.ToString();
    }
}
