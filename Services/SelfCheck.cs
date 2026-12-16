using System.Net;
using System.Net.Sockets;
using ClassIsland.Core.Abstractions.Services;

namespace ExamMode.Services;

public sealed record CheckItem(bool Ok, string Text);

/// <summary>环境自检：在考试前一键确认课表、关键词、铃声、端口、浏览器、时间源是否正常。</summary>
public sealed class SelfCheck(ExamScanner scanner, SettingsStore store, ExamWebServer web, BellService bells, IExactTimeService clock, AuditLog audit, UpdateChecker updates)
{
    public IReadOnlyList<CheckItem> Run()
    {
        var s = store.Settings;
        var items = new List<CheckItem>();
        void Add(bool ok, string text) => items.Add(new CheckItem(ok, text));

        try
        {
            var now = clock.GetCurrentLocalDateTime();
            var exams = scanner.Scan(now.Date);
            Add(true, $"课表读取正常，今天识别到 {exams.Count} 场考试" + (exams.Count > 0 ? "：" + string.Join("、", exams.Select(x => $"{x.Subject} {x.Start:HH:mm}")) : ""));
            Add(true, $"时间源：ClassIsland 精确时间（当前 {now:HH:mm:ss}）" + (HostClockInfo.ReadTimeOffsetSeconds() is { } off && off != 0 ? $"，已应用偏移 {off:+0.#;-0.#} 秒" : ""));
        }
        catch (Exception ex) { Add(false, "读取课表失败：" + ex.Message); }

        Add(Parsing.Terms(s.Keywords).Length > 0, Parsing.Terms(s.Keywords).Length > 0 ? $"识别关键词：{string.Join(" / ", Parsing.Terms(s.Keywords))}" : "识别关键词为空，将使用默认的「周测、考试」");
        Add(s.Enabled, s.Enabled ? "自动考试模式已启用" : "自动考试模式已关闭，仅能手动运行演练或临时考试");

        var errors = new List<string>();
        var manual = Parsing.ManualExams(s.ManualExams, errors);
        if (s.ManualExams.Trim().Length > 0) Add(errors.Count == 0, errors.Count == 0 ? $"手动考试计划格式正确（{manual.Count} 条）" : $"手动考试计划有 {errors.Count} 行无法解析：{errors[0]}");

        var before = Parsing.Minutes(s.BeforeMinutes);
        var during = Parsing.Minutes(s.DuringMinutes);
        Add(before.Count > 0, before.Count > 0 ? $"考前提醒 {before.Count} 轮" : "未配置考前提醒时间点");
        Add(during.Count > 0, during.Count > 0 ? $"考试中提醒 {during.Count} 轮" : "未配置考试中提醒时间点");
        if (before.Count > 0 && before.Max(x => x.TotalMinutes) > s.ArmMinutes)
            Add(false, $"最早的考前提醒（{before.Max(x => x.TotalMinutes):0.#} 分钟）早于「提前启用」的 {s.ArmMinutes} 分钟，这一轮提醒不会触发");

        foreach (var (label, path, kind) in new[] { ("开考铃", s.StartBellPath, BellKind.Start), ("结束铃", s.EndBellPath, BellKind.End), ("预备铃", s.PrebellBellPath, BellKind.Prebell) })
        {
            if (string.IsNullOrWhiteSpace(path)) { Add(true, $"{label}：使用内置「{StyleName(s.BellStyle)}」铃声"); continue; }
            Add(File.Exists(path), File.Exists(path) ? $"{label}：{Path.GetFileName(path)}" : $"{label}文件不存在，将自动回退到内置铃声：{path}");
            _ = kind;
        }
        Add(s.BellVolume > 0.01f, s.BellVolume > 0.01f ? $"铃声音量 {Math.Round(s.BellVolume * 100)}%" : "铃声音量为 0，将听不到铃声");

        var exe = ExamWebServer.FindBrowser(s.Browser);
        Add(exe is not null || s.Browser == "default" || !OperatingSystem.IsWindows(),
            exe is not null ? $"看板浏览器：{Path.GetFileName(exe)}" : "未找到所选浏览器，将使用系统默认浏览器（可能无法自动全屏）");

        if (web.IsRunning) Add(true, $"看板服务运行中：{web.Url}");
        else
        {
            try
            {
                var l = new TcpListener(IPAddress.Loopback, s.Port);
                l.Start(); l.Stop();
                Add(true, $"端口 {s.Port} 可用");
            }
            catch { Add(true, $"端口 {s.Port} 被占用，将自动尝试后续 9 个端口"); }
        }

        if (s.AllowLan) Add(true, "已开启局域网只读看板：同网段设备可以查看但不能操作，首次启用时 Windows 防火墙可能弹出提示");
        if (s.StopPin.Length > 0) Add(true, "已设置停止 PIN：网页上的停止 / 延时 / 提前结束需要输入");
        Add(true, $"免打扰：{(s.SuppressOtherNotifications ? "已启用" : "已关闭")}" + (Parsing.Terms(s.DndAllowList).Length > 0 ? $"，白名单 {Parsing.Terms(s.DndAllowList).Length} 项" : ""));
        Add(s.SpeechEnabled, !s.SpeechEnabled ? "语音播报已关闭，只显示横幅" : s.SpeechEngine switch
        {
            "edge" => $"语音播报已启用：内置 EdgeTTS（{s.EdgeVoice}）" + (s.EdgeFallback ? "，断网时自动降级到 ClassIsland / 系统语音" : "，已关闭自动降级") + (SpeechControl.LastError.Length > 0 ? $"；最近一次失败：{SpeechControl.LastError}" : ""),
            "sapi" => "语音播报已启用：Windows SAPI 独立语音",
            _ => "语音播报已启用：ClassIsland 语音服务（引擎由宿主「语音设置」决定；想固定使用 EdgeTTS 请把本插件的语音引擎改为「内置 EdgeTTS」）"
        });

        try
        {
            var probe = Path.Combine(store.ConfigFolder, ".write-test");
            File.WriteAllText(probe, "ok"); File.Delete(probe);
            Add(true, "配置目录可写：" + store.ConfigFolder);
        }
        catch (Exception ex) { Add(false, "配置目录不可写：" + ex.Message); }

        // —— v1.2 ——
        var host = HostCompat.Detect();
        Add(host.HasCompletedToken && host.HasSourceGuid && host.HasSpeech, $"宿主 ClassIsland {host.Version}：{host.Summary}");
        var voices = s.SpeechEngine == "sapi" ? SpeechControl.ListVoices() : [];
        if (s.SpeechEngine == "sapi") Add(voices.Length > 0, voices.Length > 0 ? $"独立语音（SAPI）可用，共 {voices.Length} 个声线" : "独立语音（SAPI）不可用，将回退到系统提示音与大字提醒");
        var levels = new[] { Access.EffectivePin(s, 1), Access.EffectivePin(s, 2), Access.EffectivePin(s, 3) };
        if (levels.Any(x => x.Length > 0))
        {
            var allHashed = new[] { s.StopPin, s.AcademicPin, s.AdminPin, s.RemotePin, s.ExtendConfirmCode }.Where(x => x.Length > 0).All(PinCrypto.IsHashed);
            Add(allHashed, $"权限：监考员 {(levels[0].Length > 0 ? "已设" : "无")} · 教务 {(s.AcademicPin.Length > 0 ? "已设" : "沿用上级")} · 管理员 {(s.AdminPin.Length > 0 ? "已设" : "沿用上级")}（{(allHashed ? "PBKDF2 加盐哈希已启用" : "存在待迁移明文 PIN")}）");
        }
        if (s.RemoteEnabled) Add(s.RemotePin.Length > 0 && s.AllowLan, s.RemotePin.Length > 0 ? (s.AllowLan ? "手机遥控已启用（需要遥控 PIN，连续输错会锁定 60 秒）" : "手机遥控已启用，但未开启局域网访问，手机无法连接") : "手机遥控未设置 PIN，遥控不会启用");

        // —— v1.3 ——
        try
        {
            var today = clock.GetCurrentLocalDateTime().Date;
            Add(true, $"单双周：{scanner.GetWeekParityText(today)}（筛选：{(s.WeekParityMode == "odd" ? "仅单周" : s.WeekParityMode == "even" ? "仅双周" : "全部")}）");
            var conflicts = scanner.DetectConflicts(today, 14);
            Add(conflicts.Count == 0, conflicts.Count == 0 ? "未来 14 天未检测到考试冲突" : $"检测到 {conflicts.Count} 处考试冲突：{conflicts[0].Message}");
        }
        catch (Exception ex) { Add(false, "冲突检测失败：" + ex.Message); }
        var splitErr = new List<string>();
        var splits = Parsing.SplitRules(s.SplitRules, splitErr);
        if (s.SplitRules.Trim().Length > 0) Add(splitErr.Count == 0, splitErr.Count == 0 ? $"课表拆分规则有效（{splits.Count} 条）" : $"课表拆分规则有 {splitErr.Count} 行无法解析：{splitErr[0]}");
        var ruleErr = new List<string>();
        var rules = RuleEngine.Parse(s.ReminderRules, ruleErr);
        if (s.ReminderRules.Trim().Length > 0) Add(ruleErr.Count == 0, ruleErr.Count == 0 ? $"提醒规则引擎有效（{rules.Count} 条）" : $"提醒规则有 {ruleErr.Count} 行无法解析：{ruleErr[0]}");
        if (s.UseHttps) Add(true, "看板使用 HTTPS 自签名证书：本机窗口自动信任，局域网设备首次访问需要手动信任");
        if (s.GuardExit || s.SuppressToasts || s.DuckOtherAudio) Add(OperatingSystem.IsWindows(), OperatingSystem.IsWindows() ? "系统联动已启用（仅考试期间生效，结束后自动还原）" : "系统联动仅支持 Windows");
        var audit1 = audit.Verify();
        Add(audit1.Ok, audit1.Message);
        var crashes = CrashReporter.Pending(store.ConfigFolder);
        if (crashes > 0) Add(false, $"发现 {crashes} 份崩溃报告，建议导出诊断包反馈");
        if (updates.Last.Checked) Add(!updates.Last.HasNew, updates.Last.Message);
        if (Parsing.ExamDays(s.ExamDayLabels).Count > 0) Add(true, "考试日倒计时已配置");

        _ = bells;
        return items;
    }

    public static string StyleName(string style) => style switch { "school" => "学校电铃", "soft" => "柔和钟琴", _ => "清脆三音" };
}
