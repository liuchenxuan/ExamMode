using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ExamMode.Models;
using ExamMode.Services;

namespace ExamMode.Views;

[SettingsPageInfo("community.exammode.settings", "考试模式")]
public sealed class ExamSettingsPage : SettingsPageBase
{
    private readonly SettingsStore _store;
    private readonly ExamEngine _engine;
    private readonly BellService _bells;
    private readonly SelfCheck _selfCheck;
    private readonly ExamSettings _settings;
    private readonly TextBlock _countdown = new() { FontSize = 26, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray };
    private readonly TextBlock _today = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly TextBlock _log = new() { TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
    private readonly TextBlock _toast = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DarkOrange };
    private readonly TextBlock _plan = new() { TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
    private readonly TextBlock _checkResult = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly TextBlock _history = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly DispatcherTimer _timer;
    private bool _planDirty = true;
    private DateTime _resetArmedUntil = DateTime.MinValue;
    private string _quickSubject = "";
    private int _quickMinutes = 40;
    private int _quickDelay;

    public ExamSettingsPage(SettingsStore store, ExamEngine engine, BellService bells, SelfCheck selfCheck)
    {
        _store = store; _engine = engine; _bells = bells; _selfCheck = selfCheck; _settings = store.Settings;
        Content = new ScrollViewer { Content = Build() };
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { _settings.PropertyChanged += OnSettingsChanged; _timer.Start(); Refresh(); };
        Unloaded += (_, _) => { _settings.PropertyChanged -= OnSettingsChanged; _timer.Stop(); _store.Flush(); };
        _timer.Start();
        Refresh();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e) => _planDirty = true;

    private void Rebuild() => Content = new ScrollViewer { Content = Build() };

    // ───────────────────────── 页面内容 ─────────────────────────

    private Control Build()
    {
        _planDirty = true;
        var root = new StackPanel { Spacing = 14, Margin = new Avalonia.Thickness(4, 4, 20, 30) };
        root.Children.Add(Title("考试模式", "ClassIsland 2.X · 自动识别周测 · 考试看板 · 多轮提醒 · 手动终止即静音"));

        root.Children.Add(Card("运行状态", _countdown, _status, Label("今日考试"), _today, Label("最近日志"), _log, _toast,
            Buttons(("打开 / 重开看板", () => { _engine.OpenDashboard(); return Task.CompletedTask; }),
                    ("90 秒全链路演练", () => { _engine.StartDemo(); return Task.CompletedTask; }),
                    ("终止并不再触发", () => { _engine.StopManually("设置页手动终止"); return Task.CompletedTask; }),
                    ("停止所有声音", () => { _engine.StopAllSound(); return Task.CompletedTask; }),
                    ("恢复被终止的考试", () => { _engine.ResumeDismissed(); return Task.CompletedTask; })),
            Buttons(("静音 / 取消静音", () => { _engine.SetMuted(!_engine.IsMuted); return Task.CompletedTask; }),
                    ("延时 +5 分钟", () => { _engine.Extend(5); return Task.CompletedTask; }),
                    ("延时 +10 分钟", () => { _engine.Extend(10); return Task.CompletedTask; }),
                    ("提前结束考试", () => { _engine.EndNow(); return Task.CompletedTask; })),
            Help("「终止并不再触发」：立刻关闭铃声与语音、撤回横幅、清空待发提醒，本场考试今天不会再自动启用；需要时点「恢复被终止的考试」。")));

        root.Children.Add(Card("临时考试（不依赖课表）",
            Input("科目", _quickSubject, v => _quickSubject = v, "例如：数学随堂测"),
            Number("时长（分钟）", _quickMinutes, v => _quickMinutes = v, "1—600"),
            Number("几分钟后开始", _quickDelay, v => _quickDelay = v, "0 表示 15 秒后立即开始"),
            Buttons(("开始临时考试", () => { _engine.StartQuick(_quickSubject, _quickMinutes, _quickDelay); return Task.CompletedTask; }))));

        var weekdays = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var activeDays = Parsing.Weekdays(_settings.ActiveWeekdays);
        foreach (var iso in Enumerable.Range(1, 7))
        {
            var day = iso == 7 ? DayOfWeek.Sunday : (DayOfWeek)iso;
            var box = new CheckBox { Content = Parsing.WeekdayName(day), IsChecked = activeDays.Contains(day) };
            box.IsCheckedChanged += (_, _) =>
            {
                var days = Enumerable.Range(1, 7).Where(i => ((CheckBox)weekdays.Children[i - 1]).IsChecked == true);
                _settings.ActiveWeekdays = Parsing.WeekdaysToText(days);
            };
            weekdays.Children.Add(box);
        }

        root.Children.Add(Card("自动识别与收尾",
            Toggle("启用自动考试模式", _settings.Enabled, v => _settings.Enabled = v, "关闭后仍可手动运行演练或临时考试"),
            Input("考试识别关键词", _settings.Keywords, v => _settings.Keywords = v, "用逗号分隔；匹配科目名称，例如：周测,考试,月考"),
            Input("排除关键词", _settings.ExcludeKeywords, v => _settings.ExcludeKeywords = v, "名称含这些词的课程不会被当作考试，例如：讲评,分析,订正"),
            Number("最短考试时长（分钟）", _settings.MinDurationMinutes, v => _settings.MinDurationMinutes = v, "0 表示不限制；短于此时长的课程会被忽略"),
            Labeled("仅在这些星期自动启用", weekdays, "取消勾选的星期不会自动识别考试（手动计划若写了具体日期不受限制）"),
            Input("科目别名 / 显示名", _settings.SubjectAliases, v => _settings.SubjectAliases = v, "每行一条：课表中的名称=显示名称，例如「周测数学=数学」", true),
            Input("手动考试计划", _settings.ManualExams, v => _settings.ManualExams = v, "每行一场：2025-06-07 09:00-11:30 语文；省略日期表示每天（受星期限制）", true),
            Number("提前启用（分钟）", _settings.ArmMinutes, v => _settings.ArmMinutes = v, "默认 5 分钟；此时打开看板并启用免打扰"),
            Number("开考前再次自查（分钟）", _settings.RecheckMinutes, v => _settings.RecheckMinutes = v, "默认 2 分钟；重新读取课表并核对考试；0 表示不自查"),
            Number("结束后自动关闭（分钟）", _settings.AutoCloseMinutes, v => _settings.AutoCloseMinutes = v, "默认 10 分钟；若紧接着有下一场会自动提前移交")));

        root.Children.Add(Card("多轮提醒计划",
            Input("考前提醒时间点（分钟）", _settings.BeforeMinutes, v => _settings.BeforeMinutes = v, "可一轮或多轮，例如：10,5,3,1；支持 0.5 分钟", false),
            Input("考前准备文案 / 语音", _settings.PrepareTemplate, v => _settings.PrepareTemplate = v, VarHelp, true),
            Number("预备铃（开考前几分钟，0=关闭）", _settings.PrebellMinutes, v => _settings.PrebellMinutes = v, "真实考场常见的预备铃，如开考前 2 分钟"),
            Input("预备铃提示文案", _settings.PrebellTemplate, v => _settings.PrebellTemplate = v, "预备铃播放完毕后显示并朗读", true),
            Input("开考提示文案 / 语音", _settings.StartTemplate, v => _settings.StartTemplate = v, "开考铃播放完毕后显示并朗读", true),
            Input("考试中提醒时间点（距结束，分钟）", _settings.DuringMinutes, v => _settings.DuringMinutes = v, "例如：60,30,15,5；早于开考的无效时间点会自动跳过"),
            Input("考试中提醒文案 / 语音", _settings.DuringTemplate, v => _settings.DuringTemplate = v, "每轮均可使用相同模板，剩余分钟数会自动替换", true),
            Input("答题节奏提示", _settings.PacingPlan, v => _settings.PacingPlan = v, "每行一条：开考后分钟数:提示，例如「30:选择题应完成」", true),
            Number("迟到入场截止（开考后几分钟，0=关闭）", _settings.LateEntryMinutes, v => _settings.LateEntryMinutes = v, "到点提示并在看板显示截止时刻"),
            Input("入场截止文案", _settings.LateEntryTemplate, v => _settings.LateEntryTemplate = v, "可用变量同上", true),
            Number("允许交卷离场（开考后几分钟，0=关闭）", _settings.EarliestLeaveMinutes, v => _settings.EarliestLeaveMinutes = v, "到点提示并在看板显示最早离场时刻"),
            Input("允许离场文案", _settings.EarliestLeaveTemplate, v => _settings.EarliestLeaveTemplate = v, "可用变量同上", true),
            Input("考试延时文案", _settings.ExtensionTemplate, v => _settings.ExtensionTemplate = v, "延时时 {minutes} 为延长的分钟数，{end} 为新的结束时间", true),
            Input("结束提示文案 / 语音", _settings.EndTemplate, v => _settings.EndTemplate = v, "结束铃播放完毕后显示并朗读", true),
            Number("横幅正文显示秒数", _settings.BannerSeconds, v => _settings.BannerSeconds = v, "3—120 秒；可在 ClassIsland 提醒设置中进一步调整各渠道"),
            Label("提醒计划预览（按当前设置计算）"), _plan,
            Buttons(("测试考前", () => _engine.SendTestAsync("before")), ("测试开考", () => _engine.SendTestAsync("start")),
                    ("测试考试中", () => _engine.SendTestAsync("during")), ("测试结束", () => _engine.SendTestAsync("end")),
                    ("测试考场提示", () => _engine.SendTestAsync("notice")))));

        root.Children.Add(Card("考场信息与看板外观",
            Input("考试名称", _settings.ExamTitle, v => _settings.ExamTitle = v, "显示在看板顶部，例如「高二年级第一次月考」"),
            Input("考场", _settings.ExamRoom, v => _settings.ExamRoom = v, "例如：第 3 考场 · 高二（2）班"),
            Input("监考老师", _settings.Invigilator, v => _settings.Invigilator = v, "显示在看板侧栏"),
            Input("考前寄语", _settings.Motto, v => _settings.Motto = v, "显示在科目下方"),
            Input("考场守则（轮播）", _settings.RulesText, v => _settings.RulesText = v, "每行一条，看板侧栏每 8 秒轮播一条", true),
            Combo("看板主题", ["深色", "浅色", "高对比", "护眼"], ["dark", "light", "contrast", "eye"], _settings.Theme, v => _settings.Theme = v, "看板内也可按 T 键临时切换"),
            Decimal("字号缩放", _settings.FontScale, v => _settings.FontScale = v, "0.7—1.8，默认 1.0；看板内可按 + / - 临时调整"),
            Number("黄色预警（距结束几分钟）", _settings.WarnMinutes, v => _settings.WarnMinutes = v, "倒计时进入最后阶段时变为琥珀色；0 关闭"),
            Number("红色警示（距结束几分钟）", _settings.DangerMinutes, v => _settings.DangerMinutes = v, "最后冲刺阶段变为红色并闪烁；0 关闭")));

        root.Children.Add(Card("铃声与语音",
            Combo("铃声风格", ["清脆三音", "学校电铃", "柔和钟琴"], ["chime", "school", "soft"], _settings.BellStyle, v => _settings.BellStyle = v, "仅影响内置铃声；自定义文件优先"),
            Number("铃声重复次数", _settings.BellRepeat, v => _settings.BellRepeat = v, "1—3 次，开考 / 结束铃都会重复"),
            Toggle("启用语音播报", _settings.SpeechEnabled, v => _settings.SpeechEnabled = v, "关闭后只显示横幅，不朗读"),
            FileInput("预备铃声（留空使用内置铃声）", _settings.PrebellBellPath, v => _settings.PrebellBellPath = v),
            FileInput("开考铃声（留空使用内置铃声）", _settings.StartBellPath, v => _settings.StartBellPath = v),
            FileInput("结束铃声（留空使用内置铃声）", _settings.EndBellPath, v => _settings.EndBellPath = v),
            Volume(),
            Buttons(("试听预备铃", () => _bells.PlayAsync(BellKind.Prebell, CancellationToken.None)),
                    ("试听开考铃", () => _bells.PlayAsync(BellKind.Start, CancellationToken.None)),
                    ("试听结束铃", () => _bells.PlayAsync(BellKind.End, CancellationToken.None)),
                    ("停止声音", () => { _engine.StopAllSound(); return Task.CompletedTask; }))));

        root.Children.Add(Card("免打扰",
            Toggle("考试期间屏蔽其他 ClassIsland 提醒", _settings.SuppressOtherNotifications, v => _settings.SuppressOtherNotifications = v, "本插件的考试提醒不受影响；考试结束立即恢复"),
            Toggle("考前准备阶段也屏蔽", _settings.SuppressDuringArmed, v => _settings.SuppressDuringArmed = v, "关闭后仅在考试进行中屏蔽"),
            Input("免打扰白名单（提醒来源 ID）", _settings.DndAllowList, v => _settings.DndAllowList = v, "每行或逗号分隔一个提供方 GUID；被屏蔽时日志会提示来源 ID", true)));

        root.Children.Add(Card("看板与安全",
            Combo("看板浏览器", ["自动（Edge→Chrome）", "Edge", "Chrome", "系统默认"], ["auto", "edge", "chrome", "default"], _settings.Browser, v => _settings.Browser = v, "指定的浏览器不存在时回退到系统默认浏览器"),
            Toggle("自动打开看板", _settings.AutoOpenBrowser, v => _settings.AutoOpenBrowser = v, "启用考试模式时自动打开"),
            Toggle("尝试以全屏应用窗口打开", _settings.AutoFullscreen, v => _settings.AutoFullscreen = v, "使用 --app --start-fullscreen；网页内也可按 F 手动全屏"),
            Toggle("展台（Kiosk）模式", _settings.BrowserKiosk, v => _settings.BrowserKiosk = v, "更严格的全屏，没有标题栏和地址栏；退出需 Alt+F4"),
            Toggle("看板窗口被关闭后自动重开", _settings.ReopenBrowser, v => _settings.ReopenBrowser = v, "最多连续重开 3 次；想真正退出请使用「终止」"),
            Number("本地网页端口", _settings.Port, v => _settings.Port = v, "默认只监听 127.0.0.1；占用时自动尝试后续 9 个端口"),
            Toggle("允许局域网只读查看", _settings.AllowLan, v => _settings.AllowLan = v, "同网段的投影仪 / 平板可打开看板但不能操作；下次启用考试模式时生效；首次可能弹出防火墙提示"),
            Input("停止 PIN", _settings.StopPin, v => _settings.StopPin = v, "非空时，看板上的停止、延时、提前结束需要输入 PIN"),
            Toggle("写入日志文件", _settings.LogToFile, v => _settings.LogToFile = v, "每天一个文件，保存在配置目录的 Logs 下"),
            Number("日志保留天数", _settings.KeepLogDays, v => _settings.KeepLogDays = v, "超过天数的日志在启动时清理"),
            Buttons(("打开日志目录", () => OpenFolder(_engine.LogFolder)), ("打开插件配置目录", () => OpenFolder(_store.ConfigFolder)))));

        var presetButtons = ExamPresets.Names.Select(name => ($"应用「{name}」", (Func<Task>)(() =>
        {
            ExamPresets.Apply(_settings, name);
            _store.Flush();
            Rebuild();
            return Task.CompletedTask;
        }))).ToArray();
        root.Children.Add(Card("预设与配置",
            Help("预设只修改关键词、提醒时间点、预备铃与铃声风格等；文案、考场信息与安全设置不受影响。"),
            Buttons(presetButtons),
            Buttons(("导出配置…", ExportAsync), ("导入配置…", ImportAsync), ("恢复默认设置", ResetAsync))));

        root.Children.Add(Card("环境自检与考试历史",
            Buttons(("运行环境自检", () => { RunCheck(); return Task.CompletedTask; }), ("刷新历史", () => { Refresh(); return Task.CompletedTask; })),
            _checkResult, Label("最近考试记录"), _history));
        return root;
    }

    private const string VarHelp = "变量：{subject} {minutes} {seconds} {start} {end} {title} {room} {invigilator} {date} {weekday} {elapsed} {extended}";

    // ───────────────────────── 刷新与动作 ─────────────────────────

    private void Refresh()
    {
        _countdown.Text = _engine.CountdownText;
        _status.Text = _engine.StatusText;
        var today = _engine.TodayExams;
        _today.Text = today.Count == 0 ? "今天课表中没有识别到考试" : string.Join(Environment.NewLine, today.Select(x => $"{x.Start:HH:mm}—{x.End:HH:mm}  {x.Subject}"));
        _log.Text = string.Join(Environment.NewLine, _engine.Events.TakeLast(8).Reverse());
        var history = _engine.RecentHistory(6);
        _history.Text = history.Count == 0 ? "暂无记录" : string.Join(Environment.NewLine,
            history.Select(h => $"{h.Start:MM-dd HH:mm}  {h.Subject}  ·  {h.Result}" + (h.ExtendedMinutes > 0 ? $"（延时 {h.ExtendedMinutes} 分钟）" : "") + $"  ·  提醒 {h.RemindersFired} 次"));
        if (_planDirty) { _planDirty = false; _plan.Text = _engine.PreviewPlan(); }
    }

    private void RunCheck()
    {
        var items = _selfCheck.Run();
        _checkResult.Text = string.Join(Environment.NewLine, items.Select(x => (x.Ok ? "✔  " : "✖  ") + x.Text));
    }

    private static Task OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        return Task.CompletedTask;
    }

    private async Task ExportAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出考试模式配置", SuggestedFileName = $"ExamMode-{DateTime.Now:yyyyMMdd}.json", DefaultExtension = "json",
            FileTypeChoices = [new FilePickerFileType("配置文件") { Patterns = ["*.json"] }]
        });
        if (file is null) return;
        _store.Export(file.Path.LocalPath);
        _toast.Text = "配置已导出：" + file.Path.LocalPath;
    }

    private async Task ImportAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "导入考试模式配置", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("配置文件") { Patterns = ["*.json"] }]
        });
        if (files.Count == 0) return;
        _store.Import(files[0].Path.LocalPath);
        Rebuild();
        _toast.Text = "配置已导入（原配置已备份为 Settings.before-import.json）";
    }

    private Task ResetAsync()
    {
        if (DateTime.Now > _resetArmedUntil)
        {
            _resetArmedUntil = DateTime.Now.AddSeconds(6);
            _toast.Text = "再次点击「恢复默认设置」以确认（6 秒内有效）；当前配置会自动备份。";
            return Task.CompletedTask;
        }
        _resetArmedUntil = DateTime.MinValue;
        _store.ResetToDefaults();
        Rebuild();
        _toast.Text = "已恢复默认设置（原配置已备份为 Settings.before-reset.json）";
        return Task.CompletedTask;
    }

    private async Task Safe(Func<Task> action)
    {
        try { _toast.Text = ""; await action(); Refresh(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _toast.Text = "操作失败：" + ex.Message; }
    }

    // ───────────────────────── 控件工厂 ─────────────────────────

    private Control Volume()
    {
        var value = new TextBlock { Text = $"音量 {Math.Round(_settings.BellVolume * 100)}%", VerticalAlignment = VerticalAlignment.Center };
        var slider = new Slider { Minimum = 0, Maximum = 1, Value = _settings.BellVolume, Width = 280 };
        slider.ValueChanged += (_, _) => { _settings.BellVolume = (float)slider.Value; value.Text = $"音量 {Math.Round(slider.Value * 100)}%"; };
        return Labeled("铃声音量", new StackPanel { Spacing = 8, Children = { slider, value } }, "使用 ClassIsland 音频服务播放，开考 / 结束提示会等待播放完成");
    }

    private Control FileInput(string label, string value, Action<string> apply)
    {
        var box = new TextBox { Text = value, MinWidth = 330, Watermark = "留空使用内置 WAV 铃声" };
        box.LostFocus += (_, _) => apply(box.Text ?? "");
        var browse = new Button { Content = "浏览…" };
        browse.Click += async (_, _) =>
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = label, AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("音频文件") { Patterns = ["*.wav", "*.mp3", "*.flac", "*.ogg"] }]
            });
            if (files.Count > 0) { box.Text = files[0].Path.LocalPath; apply(box.Text); }
        };
        return Labeled(label, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { box, browse } }, "支持本地音频；路径无效时自动回退到内置铃声");
    }

    private Control Number(string label, int value, Action<int> apply, string help)
    {
        var box = new TextBox { Text = value.ToString(), Width = 330 };
        box.LostFocus += (_, _) =>
        {
            if (int.TryParse(box.Text, out var n)) apply(n);
            else { box.Text = value.ToString(); _toast.Text = $"{label}：请输入整数"; }
        };
        return Labeled(label, box, help);
    }

    private Control Decimal(string label, double value, Action<double> apply, string help)
    {
        var box = new TextBox { Text = value.ToString("0.0#", CultureInfo.InvariantCulture), Width = 330 };
        box.LostFocus += (_, _) =>
        {
            if (double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) apply(n);
            else { box.Text = value.ToString("0.0#", CultureInfo.InvariantCulture); _toast.Text = $"{label}：请输入数字"; }
        };
        return Labeled(label, box, help);
    }

    private static Control Input(string label, string value, Action<string> apply, string help, bool multiline = false)
    {
        var box = new TextBox
        {
            Text = value, MinWidth = 330, AcceptsReturn = multiline, MinHeight = multiline ? 66 : 0,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap
        };
        box.LostFocus += (_, _) => apply(box.Text ?? "");
        return Labeled(label, box, help);
    }

    private static Control Combo(string label, string[] names, string[] values, string current, Action<string> apply, string help)
    {
        var box = new ComboBox { ItemsSource = names, SelectedIndex = Math.Max(0, Array.IndexOf(values, current)), MinWidth = 330 };
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) apply(values[box.SelectedIndex]); };
        return Labeled(label, box, help);
    }

    private static Control Toggle(string label, bool value, Action<bool> apply, string help)
    {
        var box = new CheckBox { IsChecked = value, Content = label };
        box.IsCheckedChanged += (_, _) => apply(box.IsChecked == true);
        return new StackPanel { Spacing = 5, Children = { box, Help(help) } };
    }

    private static Control Labeled(string label, Control input, string help) => new StackPanel
    { Spacing = 7, Children = { new TextBlock { Text = label, FontWeight = FontWeight.SemiBold }, input, Help(help) } };

    private static TextBlock Label(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold };
    private static TextBlock Help(string text) => new() { Text = text, Foreground = Brushes.Gray, FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private static TextBlock Title(string title, string subtitle) => new() { Text = title + "\n" + subtitle, FontSize = 24, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };

    private WrapPanel Buttons(params (string Text, Func<Task> Action)[] buttons)
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var item in buttons)
        {
            var button = new Button { Content = item.Text, Padding = new Avalonia.Thickness(14, 8), Margin = new Avalonia.Thickness(0, 0, 8, 8) };
            button.Click += async (_, _) => await Safe(item.Action);
            panel.Children.Add(button);
        }
        return panel;
    }

    private static Border Card(string title, params Control[] controls)
    {
        var panel = new StackPanel { Spacing = 17 };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeight.SemiBold });
        foreach (var control in controls) panel.Children.Add(control);
        return new Border
        {
            BorderBrush = Brushes.Gray,
            BorderThickness = new Avalonia.Thickness(1),
            CornerRadius = new Avalonia.CornerRadius(12),
            Padding = new Avalonia.Thickness(20),
            Child = panel
        };
    }
}
