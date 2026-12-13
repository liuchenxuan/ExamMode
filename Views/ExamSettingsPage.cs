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
    private sealed record CardInfo(Control Root, Panel Body, string Title, Expander? Expander, bool AlwaysEnabled);

    private readonly SettingsStore _store;
    private readonly ExamEngine _engine;
    private readonly BellService _bells;
    private readonly SelfCheck _selfCheck;
    private readonly ExamJournal _journal;
    private readonly AuditLog _audit;
    private readonly UpdateChecker _updates;
    private readonly ExamSettings _settings;
    private readonly List<CardInfo> _cards = [];
    private readonly TextBlock _countdown = new() { FontSize = 26, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.65 };
    private readonly TextBlock _today = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly TextBlock _log = new() { TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
    private readonly TextBlock _toast = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DarkOrange };
    private readonly TextBlock _plan = new() { TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
    private readonly TextBlock _checkResult = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly TextBlock _history = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly TextBlock _stats = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly TextBlock _confirmCode = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold, Foreground = Brushes.DarkOrange };
    private readonly TextBlock _lockState = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _updateState = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _logView = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, MinHeight = 220, MaxHeight = 360, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
    private readonly StackPanel _wizardBody = new() { Spacing = 12 };
    private readonly DispatcherTimer _timer;
    private TextBox? _searchBox;
    private StackPanel? _unlockPanel;
    private bool _planDirty = true;
    private int _tick;
    private int _wizardStep;
    private DateTime _resetArmedUntil = DateTime.MinValue;
    private DateTime _unlockedUntil = DateTime.MinValue;
    private string _pendingTamperedPath = "";
    private DateTime _pendingTamperedUntil = DateTime.MinValue;
    private string _quickSubject = "";
    private int _quickMinutes = 40;
    private int _quickDelay;
    private string _simText = DateTime.Today.AddHours(8).AddMinutes(50).ToString("yyyy-MM-dd HH:mm:ss");
    private string _histQuery = "", _histResult = "全部";
    private string _logLevel = "全部", _logQuery = "";
    private DateTime? _logDate;

    public ExamSettingsPage(SettingsStore store, ExamEngine engine, BellService bells, SelfCheck selfCheck, ExamJournal journal, AuditLog audit, UpdateChecker updates)
    {
        _store = store; _engine = engine; _bells = bells; _selfCheck = selfCheck; _journal = journal; _audit = audit; _updates = updates; _settings = store.Settings;
        Content = new ScrollViewer { Content = Build() };
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { _settings.PropertyChanged += OnSettingsChanged; _timer.Start(); Refresh(); };
        Unloaded += (_, _) => { _settings.PropertyChanged -= OnSettingsChanged; _timer.Stop(); _store.Flush(); };
        _timer.Start();
        Refresh();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e) => _planDirty = true;

    private void Rebuild() { _cards.Clear(); Content = new ScrollViewer { Content = Build() }; }

    private bool Locked => _settings.LockSettingsDuringExam && _engine.HasSession && DateTime.Now > _unlockedUntil;
    private bool AdminOk => Access.EffectivePin(_settings, Access.Admin).Length == 0 || DateTime.Now < _unlockedUntil;

    // ───────────────────────── 页面内容 ─────────────────────────

    private Control Build()
    {
        _planDirty = true;
        var root = new StackPanel { Spacing = 14, Margin = new Avalonia.Thickness(4, 4, 20, 30) };
        root.Children.Add(Title("考试模式", $"ClassIsland 2.X · v{typeof(ExamSettingsPage).Assembly.GetName().Version?.ToString(3)} · 自动识别周测 · 考试看板 · 多轮提醒 · 手动终止即静音"));

        _searchBox = new TextBox { Watermark = "🔍 搜索设置项（例如：铃声、PIN、延时、端口）", MinWidth = 330 };
        _searchBox.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) ApplySearch(_searchBox.Text ?? ""); };
        root.Children.Add(_searchBox);

        _unlockPanel = BuildUnlockPanel();
        root.Children.Add(_unlockPanel);

        // —— 运行状态 ——
        root.Children.Add(Card("运行状态", false, true, _countdown, _status, Label("今日考试"), _today, Label("最近日志"), _log, _toast, _confirmCode,
            Buttons(("打开 / 重开看板", () => { _engine.OpenDashboard(); return Task.CompletedTask; }),
                    ("90 秒全链路演练", () => { _engine.StartDemo(); return Task.CompletedTask; }),
                    ("终止并不再触发", () => { _engine.StopManually("设置页手动终止", "设置页"); return Task.CompletedTask; }),
                    ("停止所有声音", () => { _engine.StopAllSound(); return Task.CompletedTask; }),
                    ("恢复被终止的考试", () => { _engine.ResumeDismissed("设置页"); return Task.CompletedTask; })),
            Buttons(("静音 / 取消静音", () => { _engine.SetMuted(!_engine.IsMuted, "设置页"); return Task.CompletedTask; }),
                    ("延时 +5 分钟", () => { _engine.Extend(5, "设置页"); return Task.CompletedTask; }),
                    ("延时 +10 分钟", () => { _engine.Extend(10, "设置页"); return Task.CompletedTask; }),
                    ("提前结束考试", () => { _engine.EndNow("设置页"); return Task.CompletedTask; })),
            Help("「终止并不再触发」：立刻关闭铃声与语音、撤回横幅、清空待发提醒，本场考试今天不会再自动启用；需要时点「恢复被终止的考试」。")));

        if (!_settings.SetupDone) { RenderWizard(); root.Children.Add(Card("首次使用向导", false, false, _wizardBody)); }

        root.Children.Add(Card("临时考试（不依赖课表）", false, false,
            Input("科目", _quickSubject, v => _quickSubject = v, "例如：数学随堂测"),
            Number("时长（分钟）", _quickMinutes, v => _quickMinutes = v, "1—600", 1, 600),
            Number("几分钟后开始", _quickDelay, v => _quickDelay = v, "0 表示 15 秒后立即开始", 0, 240),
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

        root.Children.Add(Card("自动识别与收尾", false, false,
            Toggle("启用自动考试模式", _settings.Enabled, v => _settings.Enabled = v, "关闭后仍可手动运行演练或临时考试"),
            Input("考试识别关键词", _settings.Keywords, v => _settings.Keywords = v, "用逗号分隔；匹配科目名称，例如：周测,考试,月考"),
            Input("排除关键词", _settings.ExcludeKeywords, v => _settings.ExcludeKeywords = v, "名称含这些词的课程不会被当作考试，例如：讲评,分析,订正"),
            Number("最短考试时长（分钟）", _settings.MinDurationMinutes, v => _settings.MinDurationMinutes = v, "0 表示不限制；短于此时长的课程会被忽略", 0, 600),
            Labeled("仅在这些星期自动启用", weekdays, "取消勾选的星期不会自动识别考试（手动计划若写了具体日期不受限制）"),
            Input("科目别名 / 显示名", _settings.SubjectAliases, v => _settings.SubjectAliases = v, "每行一条：课表中的名称=显示名称，例如「周测数学=数学」", true),
            Input("手动考试计划", _settings.ManualExams, v => _settings.ManualExams = v, "每行一场：2025-06-07 09:00-11:30 语文；省略日期表示每天（受星期限制）", true, ValidateManual),
            Input("考试日倒计时", _settings.ExamDayLabels, v => _settings.ExamDayLabels = v, "每行一个：2026-06-20 期末考试；非考试日在看板与设置页显示「距离…还有 N 天」", true, ValidateExamDays),
            Number("倒计时横幅提示（距考试 N 天内，0=不弹）", _settings.ExamDayNoticeDays, v => _settings.ExamDayNoticeDays = v, "进入范围后，每天首次空闲时在主界面弹一次横幅", 0, 365),
            Number("提前启用（分钟）", _settings.ArmMinutes, v => _settings.ArmMinutes = v, "默认 5 分钟；此时打开看板并启用免打扰", 1, 120),
            Number("开考前再次自查（分钟）", _settings.RecheckMinutes, v => _settings.RecheckMinutes = v, "默认 2 分钟；重新读取课表并核对考试；0 表示不自查。装载后课表变动也会每 10 秒自动同步", 0, 120),
            Number("结束后自动关闭（分钟）", _settings.AutoCloseMinutes, v => _settings.AutoCloseMinutes = v, "默认 10 分钟；若紧接着有下一场会自动提前移交", 1, 120)));

        root.Children.Add(Card("多轮提醒计划", false, false,
            Input("考前提醒时间点（分钟）", _settings.BeforeMinutes, v => _settings.BeforeMinutes = v, "可一轮或多轮，例如：10,5,3,1；支持 0.5 分钟", false, ValidateMinutes),
            TemplateEditor("考前准备文案 / 语音", _settings.PrepareTemplate, v => _settings.PrepareTemplate = v, "多条文案用 || 或换行分隔，每次随机选一条"),
            Number("预备铃（开考前几分钟，0=关闭）", _settings.PrebellMinutes, v => _settings.PrebellMinutes = v, "真实考场常见的预备铃，如开考前 2 分钟", 0, 60),
            TemplateEditor("预备铃提示文案", _settings.PrebellTemplate, v => _settings.PrebellTemplate = v, "预备铃播放完毕后显示并朗读"),
            TemplateEditor("开考提示文案 / 语音", _settings.StartTemplate, v => _settings.StartTemplate = v, "开考铃播放完毕后显示并朗读"),
            Input("考试中提醒时间点（距结束，分钟）", _settings.DuringMinutes, v => _settings.DuringMinutes = v, "例如：60,30,15,5；早于开考的无效时间点会自动跳过", false, ValidateMinutes),
            TemplateEditor("考试中提醒文案 / 语音", _settings.DuringTemplate, v => _settings.DuringTemplate = v, "每轮均可使用相同模板，剩余分钟数会自动替换"),
            Input("答题节奏提示", _settings.PacingPlan, v => _settings.PacingPlan = v, "每行一条：开考后分钟数:提示，例如「30:选择题应完成」", true),
            Number("迟到入场截止（开考后几分钟，0=关闭）", _settings.LateEntryMinutes, v => _settings.LateEntryMinutes = v, "到点提示并在看板显示截止时刻", 0, 600),
            TemplateEditor("入场截止文案", _settings.LateEntryTemplate, v => _settings.LateEntryTemplate = v, "可用变量同上"),
            Number("允许交卷离场（开考后几分钟，0=关闭）", _settings.EarliestLeaveMinutes, v => _settings.EarliestLeaveMinutes = v, "到点提示并在看板显示最早离场时刻", 0, 600),
            TemplateEditor("允许离场文案", _settings.EarliestLeaveTemplate, v => _settings.EarliestLeaveTemplate = v, "可用变量同上"),
            TemplateEditor("考试延时文案", _settings.ExtensionTemplate, v => _settings.ExtensionTemplate = v, "延时时 {minutes} 为延长的分钟数，{end} 为新的结束时间"),
            TemplateEditor("结束提示文案 / 语音", _settings.EndTemplate, v => _settings.EndTemplate = v, "结束铃播放完毕后显示并朗读"),
            Number("横幅正文显示秒数", _settings.BannerSeconds, v => _settings.BannerSeconds = v, "3—120 秒；可在 ClassIsland 提醒设置中进一步调整各渠道", 3, 120),
            Label("提醒计划预览（按当前设置计算）"), _plan,
            Buttons(("测试考前", () => _engine.SendTestAsync("before")), ("测试开考", () => _engine.SendTestAsync("start")),
                    ("测试考试中", () => _engine.SendTestAsync("during")), ("测试结束", () => _engine.SendTestAsync("end")),
                    ("测试考场提示", () => _engine.SendTestAsync("notice")))));

        root.Children.Add(Card("分科目设置", true, false,
            Input("分科目提示语 / 文案模板", _settings.SubjectTemplates, v => _settings.SubjectTemplates = v,
                "每行一条。「数学=请检查计算过程」会填入文案里的 {hint}；「数学.during=整句模板」则整条覆盖该科目的某类提醒（before / prebell / start / during / end / late / leave）", true),
            Input("分科目提醒时间点", _settings.SubjectPlans, v => _settings.SubjectPlans = v,
                "每行一科：数学: before=10,5,1; during=60,30,15; prebell=2; late=20; leave=40；没写的项沿用全局设置", true),
            Input("分科目警示阈值", _settings.SubjectThresholds, v => _settings.SubjectThresholds = v, "每行一科：数学=20,8（黄色预警分钟, 红色警示分钟）", true)));

        root.Children.Add(Card("提醒行为", true, false,
            Toggle("提醒失败兜底", _settings.FallbackBeep, v => _settings.FallbackBeep = v, "铃声 / 横幅 / 语音失败时，看板同步大字提示并补一声系统提示音"),
            Toggle("文案随机池", _settings.RandomPool, v => _settings.RandomPool = v, "模板里用 || 或换行写多条文案时随机选一条；关闭则始终使用第一条"),
            Number("相邻提醒合并（秒，0=关闭）", _settings.MergeSeconds, v => _settings.MergeSeconds = v, "相隔不超过该秒数的几条提醒合成一次播报，避免连续打断", 0, 120),
            Number("结束提醒重复间隔（秒，0=不重复）", _settings.EndRepeatSeconds, v => _settings.EndRepeatSeconds = v, "结束提示间隔这么久再播一遍；3 秒内相同内容不会重复", 0, 600),
            Number("最后 N 秒逐秒倒计时语音（0=关闭）", _settings.FinalCountdownSeconds, v => _settings.FinalCountdownSeconds = v, "考试结束前最后 N 秒逐秒读出 10、9、8…", 0, 60),
            Toggle("开考前朗读考生须知", _settings.NoticeEnabled, v => _settings.NoticeEnabled = v, "在开考铃之前自动朗读下面的须知"),
            Number("须知提前多少秒朗读", _settings.NoticeLeadSeconds, v => _settings.NoticeLeadSeconds = v, "距开考 N 秒时朗读；请留足朗读时间", 10, 600),
            Input("考生须知内容", _settings.NoticeText, v => _settings.NoticeText = v, "可使用文案变量", true)));

        root.Children.Add(Card("考场信息与看板外观", false, false,
            Input("考试名称", _settings.ExamTitle, v => _settings.ExamTitle = v, "显示在看板顶部，例如「高二年级第一次月考」"),
            Input("考场", _settings.ExamRoom, v => _settings.ExamRoom = v, "例如：第 3 考场 · 高二（2）班"),
            Input("监考老师", _settings.Invigilator, v => _settings.Invigilator = v, "显示在看板侧栏"),
            Input("考前寄语", _settings.Motto, v => _settings.Motto = v, "显示在科目下方"),
            Input("考场守则（轮播）", _settings.RulesText, v => _settings.RulesText = v, "每行一条，看板侧栏每 8 秒轮播一条", true),
            Input("校名", _settings.SchoolName, v => _settings.SchoolName = v, "显示在看板顶部"),
            Input("校训", _settings.SchoolMotto, v => _settings.SchoolMotto = v, "显示在看板底部"),
            FileInput("校徽（水印）", _settings.LogoPath, v => _settings.LogoPath = v, "图片文件", ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif"], "留空不显示校徽"),
            FileInput("看板背景图", _settings.BackgroundPath, v => _settings.BackgroundPath = v, "图片文件", ["*.png", "*.jpg", "*.jpeg", "*.webp"], "留空使用默认背景"),
            Combo("看板主题", ["深色", "浅色", "高对比", "护眼"], ["dark", "light", "contrast", "eye"], _settings.Theme, v => _settings.Theme = v, "看板内也可按 T 键临时切换"),
            Combo("时钟样式", ["数字", "模拟表盘 + 扇形进度", "数字 + 表盘"], ["digital", "analog", "both"], _settings.ClockStyle, v => _settings.ClockStyle = v, "看板内可按 A 键切换"),
            Toggle("投影仪版式（教室后排可读）", _settings.ProjectorMode, v => _settings.ProjectorMode = v, "超大字号 + 高对比，隐藏侧栏；看板内可按 P 键切换"),
            Toggle("触控版式", _settings.TouchMode, v => _settings.TouchMode = v, "更大的按钮；左右滑动切换主题，上下滑动切换迷你模式"),
            Toggle("防烧屏微漂移", _settings.AntiBurnIn, v => _settings.AntiBurnIn = v, "长时间静态显示时让画面极缓慢地漂移几个像素"),
            Decimal("字号缩放", _settings.FontScale, v => _settings.FontScale = v, "0.7—1.8，默认 1.0；看板内可按 + / - 临时调整", 0.7, 1.8),
            Number("黄色预警（距结束几分钟）", _settings.WarnMinutes, v => _settings.WarnMinutes = v, "倒计时进入最后阶段时变为琥珀色；0 关闭", 0, 600),
            Number("红色警示（距结束几分钟）", _settings.DangerMinutes, v => _settings.DangerMinutes = v, "最后冲刺阶段变为红色并闪烁；0 关闭", 0, 600),
            Input("主色（正常）", _settings.ColorNormal, v => _settings.ColorNormal = v, "形如 #d9ff73；留空使用主题默认", false, ValidateColor),
            Input("预警色", _settings.ColorWarn, v => _settings.ColorWarn = v, "形如 #ffc857；留空使用主题默认", false, ValidateColor),
            Input("警示色", _settings.ColorDanger, v => _settings.ColorDanger = v, "形如 #ff8b72；留空使用主题默认", false, ValidateColor),
            ModulePicker(),
            ScreenPicker("主看板显示在", _settings.DisplayIndex, v => _settings.DisplayIndex = v, "指定副屏 / 投影仪后，看板会在该显示器上全屏；0 表示由浏览器决定"),
            ScreenPicker("第二块看板显示在", _settings.SecondDisplayIndex, v => _settings.SecondDisplayIndex = v, "例如教室前后各一块屏；0 表示不开启"),
            Combo("第二块看板布局", ["超大时钟", "完整看板", "考场守则"], ["clock", "full", "rules"], _settings.SecondLayout, v => _settings.SecondLayout = v, "副屏上显示的内容"),
            Toggle("每场结束自动保存看板截图", _settings.ArchiveScreenshot, v => _settings.ArchiveScreenshot = v, "需要 Edge / Chrome；保存在配置目录的 Archive 文件夹")));

        root.Children.Add(Card("铃声与语音", false, false,
            Combo("铃声风格", ["清脆三音", "学校电铃", "柔和钟琴"], ["chime", "school", "soft"], _settings.BellStyle, v => _settings.BellStyle = v, "仅影响内置铃声；自定义文件优先"),
            Number("铃声重复次数", _settings.BellRepeat, v => _settings.BellRepeat = v, "1—3 次，开考 / 结束铃都会重复", 1, 3),
            Number("自定义铃声最长时长（秒，0=不裁剪）", _settings.BellMaxSeconds, v => _settings.BellMaxSeconds = v, "WAV 会裁剪并淡出；其他格式到时间后直接停止", 0, 120),
            Decimal("淡入淡出（秒）", _settings.BellFadeSeconds, v => _settings.BellFadeSeconds = v, "仅对 16 位 WAV 文件生效", 0, 10),
            Toggle("启用语音播报", _settings.SpeechEnabled, v => _settings.SpeechEnabled = v, "关闭后只显示横幅，不朗读"),
            Combo("语音引擎", ["ClassIsland 语音服务", "独立语音（Windows SAPI）"], ["classisland", "sapi"], _settings.SpeechEngine, v => _settings.SpeechEngine = v, "独立语音可单独设置声线 / 语速 / 音量，与铃声音量分开"),
            VoicePicker(),
            Number("语速（-10 到 10）", _settings.SpeechRate, v => _settings.SpeechRate = v, "仅独立语音生效", -10, 10),
            Number("语音音量（0—100）", _settings.SpeechVolume, v => _settings.SpeechVolume = v, "仅独立语音生效", 0, 100),
            FileInput("预备铃声（留空使用内置铃声）", _settings.PrebellBellPath, v => _settings.PrebellBellPath = v, "音频文件", ["*.wav", "*.mp3", "*.flac", "*.ogg"], "留空使用内置 WAV 铃声"),
            FileInput("开考铃声（留空使用内置铃声）", _settings.StartBellPath, v => _settings.StartBellPath = v, "音频文件", ["*.wav", "*.mp3", "*.flac", "*.ogg"], "留空使用内置 WAV 铃声"),
            FileInput("结束铃声（留空使用内置铃声）", _settings.EndBellPath, v => _settings.EndBellPath = v, "音频文件", ["*.wav", "*.mp3", "*.flac", "*.ogg"], "留空使用内置 WAV 铃声"),
            Volume(),
            Buttons(("试听预备铃", () => _bells.PlayAsync(BellKind.Prebell, CancellationToken.None)),
                    ("试听开考铃", () => _bells.PlayAsync(BellKind.Start, CancellationToken.None)),
                    ("试听结束铃", () => _bells.PlayAsync(BellKind.End, CancellationToken.None)),
                    ("停止声音", () => { _engine.StopAllSound(); return Task.CompletedTask; }))));

        root.Children.Add(Card("免打扰与系统联动", true, false,
            Toggle("考试期间屏蔽其他 ClassIsland 提醒", _settings.SuppressOtherNotifications, v => _settings.SuppressOtherNotifications = v, "本插件的考试提醒不受影响；考试结束立即恢复"),
            Toggle("考前准备阶段也屏蔽", _settings.SuppressDuringArmed, v => _settings.SuppressDuringArmed = v, "关闭后仅在考试进行中屏蔽"),
            Input("免打扰白名单（提醒来源 ID）", _settings.DndAllowList, v => _settings.DndAllowList = v, "每行或逗号分隔一个提供方 GUID；被屏蔽时日志会提示来源 ID", true),
            Toggle("阻止系统休眠与屏保", _settings.PreventSleep, v => _settings.PreventSleep = v, "考试期间保持屏幕常亮，结束后自动恢复"),
            Toggle("压低其他应用的声音", _settings.DuckOtherAudio, v => _settings.DuckOtherAudio = v, "仅 Windows；ClassIsland 自己的铃声与语音不受影响，结束后逐个还原"),
            Number("其他应用保留音量（%）", _settings.DuckPercent, v => _settings.DuckPercent = v, "0 为完全静音", 0, 100),
            Toggle("关闭 Windows 弹窗通知", _settings.SuppressToasts, v => _settings.SuppressToasts = v, "仅 Windows；考试期间关闭系统通知弹窗，结束（或下次启动）时还原"),
            Toggle("考试期间退出 ClassIsland 需要 PIN", _settings.GuardExit, v => _settings.GuardExit = v, "需要先设置 PIN；对强制结束进程无效")));

        root.Children.Add(Card("看板与安全", true, false,
            Combo("看板浏览器", ["自动（Edge→Chrome）", "Edge", "Chrome", "系统默认"], ["auto", "edge", "chrome", "default"], _settings.Browser, v => _settings.Browser = v, "指定的浏览器不存在时回退到系统默认浏览器"),
            Toggle("自动打开看板", _settings.AutoOpenBrowser, v => _settings.AutoOpenBrowser = v, "启用考试模式时自动打开"),
            Toggle("尝试以全屏应用窗口打开", _settings.AutoFullscreen, v => _settings.AutoFullscreen = v, "使用 --app --start-fullscreen；网页内也可按 F 手动全屏"),
            Toggle("展台（Kiosk）模式", _settings.BrowserKiosk, v => _settings.BrowserKiosk = v, "更严格的全屏，没有标题栏和地址栏；退出需 Alt+F4"),
            Toggle("看板窗口被关闭后自动重开", _settings.ReopenBrowser, v => _settings.ReopenBrowser = v, "连续重开 3 次后每 5 分钟再试一次，休眠恢复后立即重试；想真正退出请使用「终止」"),
            Number("本地网页端口", _settings.Port, v => _settings.Port = v, "默认只监听 127.0.0.1；占用时自动尝试后续 9 个端口", 1024, 65535),
            Toggle("允许局域网只读查看", _settings.AllowLan, v => _settings.AllowLan = v, "同网段的投影仪 / 平板可打开看板但不能操作；下次启用考试模式时生效；首次可能弹出防火墙提示"),
            Toggle("使用 HTTPS（本地自签名证书）", _settings.UseHttps, v => _settings.UseHttps = v, "局域网访问首次需要信任证书；本机窗口自动信任"),
            Toggle("启用手机遥控", _settings.RemoteEnabled, v => _settings.RemoteEnabled = v, "看板「更多 → 手机遥控二维码」扫码进入；需要遥控 PIN，连续输错会锁定 60 秒；建议同时启用 HTTPS"),
            Input("遥控 PIN（至少 4 位）", _settings.RemotePin, v => _settings.RemotePin = v, "手机遥控页的口令，与下面的操作 PIN 相互独立", false, v => v.Length is > 0 and < 4 ? "至少 4 位" : null),
            Input("监考员 PIN（停止 PIN）", _settings.StopPin, v => _settings.StopPin = v, "非空时，延时 ≤ 阈值、滚动通知、试题更正、事件记录需要它"),
            Input("教务 PIN", _settings.AcademicPin, v => _settings.AcademicPin = v, "留空沿用监考员 PIN。终止 / 提前结束 / 恢复 / 长延时需要教务及以上"),
            Input("管理员 PIN", _settings.AdminPin, v => _settings.AdminPin = v, "留空沿用教务 PIN。解锁设置页、退出 ClassIsland、导入配置需要它"),
            Number("超长延时阈值（分钟）", _settings.ExtendConfirmMinutes, v => _settings.ExtendConfirmMinutes = v, "超过它的延时需要教务 PIN + 二次确认码", 1, 180),
            Input("固定确认码（可选）", _settings.ExtendConfirmCode, v => _settings.ExtendConfirmCode = v, "留空时每次生成一次性确认码，显示在教师机主界面与本页"),
            Toggle("考试期间锁定设置页", _settings.LockSettingsDuringExam, v => _settings.LockSettingsDuringExam = v, "考试进行中设置页只读，需要管理员 PIN 临时解锁"),
            Input("配置签名口令", _settings.SignPassphrase, v => _settings.SignPassphrase = v, "导出的配置带签名；导入时口令不同或内容被改动会警告并拒绝"),
            Toggle("写入日志文件", _settings.LogToFile, v => _settings.LogToFile = v, "每天一个文件，保存在配置目录的 Logs 下"),
            Number("日志保留天数", _settings.KeepLogDays, v => _settings.KeepLogDays = v, "超过天数的日志在启动时清理", 1, 365),
            Number("日志归档（超过几天的日志压缩成月度包）", _settings.ArchiveLogDays, v => _settings.ArchiveLogDays = v, "归档在启动时进行", 1, 365),
            Input("日志归档密码（可选）", _settings.LogArchivePassword, v => _settings.LogArchivePassword = v, "非空时归档使用 AES-256-GCM 加密为 .zip.enc"),
            Buttons(("打开日志目录", () => OpenFolder(_engine.LogFolder)), ("打开插件配置目录", () => OpenFolder(_store.ConfigFolder)))));

        var presetButtons = ExamPresets.Names.Select(name => ($"应用「{name}」", (Func<Task>)(() =>
        {
            ExamPresets.Apply(_settings, name);
            _store.Flush();
            Rebuild();
            return Task.CompletedTask;
        }))).ToArray();
        root.Children.Add(Card("预设与配置", false, false,
            Help("预设只修改关键词、提醒时间点、预备铃与铃声风格等；文案、考场信息与安全设置不受影响。"),
            Buttons(presetButtons),
            Buttons(("导出配置（带签名）…", ExportAsync), ("导入配置…", ImportAsync), ("恢复默认设置", ResetAsync))));

        root.Children.Add(Card("考试统计与历史", false, false,
            Label("统计（自学期开始日起）"), _stats,
            Input("学期开始日期", _settings.SemesterStart, v => _settings.SemesterStart = v, "例如 2026-02-24；留空统计最近 180 天", false, v => v.Length > 0 && !DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? "日期格式应为 yyyy-MM-dd" : null),
            Input("搜索历史（科目 / 名称 / 考场）", _histQuery, v => _histQuery = v, "输入后点「查询」"),
            Combo("结果筛选", ["全部", "正常结束", "提前结束", "手动终止", "课表移除", "演练"], ["全部", "正常结束", "提前结束", "手动终止", "课表移除", "演练"], _histResult, v => _histResult = v, "按考试结果筛选"),
            Buttons(("查询", () => { RefreshHistory(); return Task.CompletedTask; }),
                    ("导出 CSV…", () => ExportHistoryAsync("csv")), ("导出 Excel…", () => ExportHistoryAsync("xlsx")),
                    ("导出最近一场监考记录单（Word）…", () => ExportReportAsync("docx")), ("导出监考记录单（打印版）…", () => ExportReportAsync("html"))),
            _history));

        root.Children.Add(Card("日志查看器与审计", true, false,
            Combo("级别", ["全部", "警告以上", "仅错误"], ["全部", "WARN", "ERROR"], _logLevel, v => { _logLevel = v; }, "按级别过滤"),
            Input("搜索日志", _logQuery, v => _logQuery = v, "输入关键字后点「刷新日志」"),
            Buttons(("刷新日志", () => { RefreshLogView(); return Task.CompletedTask; }), ("上一天", () => { ShiftLogDay(-1); return Task.CompletedTask; }), ("下一天", () => { ShiftLogDay(1); return Task.CompletedTask; }),
                    ("立即归档旧日志", ArchiveNow), ("解密归档…", DecryptArchiveAsync)),
            _logView,
            Buttons(("校验审计日志", () => { var r = _engine.VerifyAudit(); _toast.Text = (r.Ok ? "✔ " : "✖ ") + r.Message; return Task.CompletedTask; }),
                    ("查看最近审计记录", () => { _logView.Text = string.Join(Environment.NewLine, _engine.AuditTail(80)); return Task.CompletedTask; }))));

        root.Children.Add(Card("调试：模拟某天", true, false,
            Help("让引擎按指定的日期时间运行，用于排练整场考试；铃声与提醒会真实触发。模拟期间看板顶部会显示「模拟时间」标记。"),
            Input("模拟的日期时间", _simText, v => _simText = v, "格式 yyyy-MM-dd HH:mm:ss；建议设为开考前几分钟", false, v => DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? null : "日期时间格式不正确"),
            Buttons(("开始模拟", () => { _engine.StartSimulation(DateTime.Parse(_simText, CultureInfo.InvariantCulture)); return Task.CompletedTask; }),
                    ("结束模拟", () => { _engine.StopSimulation(); return Task.CompletedTask; }))));

        root.Children.Add(Card("环境自检、诊断与更新", false, false,
            Buttons(("运行环境自检", () => { RunCheck(); return Task.CompletedTask; }), ("刷新历史", () => { Refresh(); return Task.CompletedTask; }),
                    ("导出诊断包…", ExportDiagnosticsAsync), ("检查更新", CheckUpdateAsync)),
            Toggle("自动检查更新", _settings.CheckUpdates, v => _settings.CheckUpdates = v, "仅在空闲时访问 GitHub Releases，每天至多一次；不上传任何课表或设置"),
            _updateState, _checkResult));

        foreach (var c in _cards) c.Root.IsVisible = true;
        return root;
    }

    // ───────────────────────── 首次使用向导 ─────────────────────────

    private void RenderWizard()
    {
        _wizardBody.Children.Clear();
        _wizardBody.Children.Add(Label($"第 {_wizardStep + 1} / 3 步"));
        switch (_wizardStep)
        {
            case 0:
                _wizardBody.Children.Add(Help("选一个最接近你场景的预设，它会设置识别关键词与提醒时间点；之后都可以单独调整。"));
                _wizardBody.Children.Add(Buttons(ExamPresets.Names.Select(n => ($"套用「{n}」", (Func<Task>)(() => { ExamPresets.Apply(_settings, n); _toast.Text = $"已套用预设：{n}"; return Task.CompletedTask; }))).ToArray()));
                _wizardBody.Children.Add(Input("考试识别关键词", _settings.Keywords, v => _settings.Keywords = v, "课表中科目名称含这些词时识别为考试，例如：周测,月考"));
                break;
            case 1:
                _wizardBody.Children.Add(Input("考前提醒时间点（分钟）", _settings.BeforeMinutes, v => _settings.BeforeMinutes = v, "例如：10,5,3,1", false, ValidateMinutes));
                _wizardBody.Children.Add(Input("考试中提醒时间点（距结束，分钟）", _settings.DuringMinutes, v => _settings.DuringMinutes = v, "例如：60,30,15,5", false, ValidateMinutes));
                _wizardBody.Children.Add(Number("预备铃（开考前几分钟，0=关闭）", _settings.PrebellMinutes, v => _settings.PrebellMinutes = v, "真实考场常见的预备铃", 0, 60));
                break;
            default:
                _wizardBody.Children.Add(Help("最后测试一下声音和横幅是否正常。"));
                _wizardBody.Children.Add(Buttons(("试听开考铃", () => _bells.PlayAsync(BellKind.Start, CancellationToken.None)), ("试听结束铃", () => _bells.PlayAsync(BellKind.End, CancellationToken.None)),
                    ("测试横幅与语音", () => _engine.SendTestAsync("before")), ("停止声音", () => { _engine.StopAllSound(); return Task.CompletedTask; })));
                break;
        }
        _wizardBody.Children.Add(Buttons(
            ("上一步", () => { if (_wizardStep > 0) { _wizardStep--; RenderWizard(); } return Task.CompletedTask; }),
            (_wizardStep < 2 ? "下一步" : "完成向导", () => { if (_wizardStep < 2) { _wizardStep++; RenderWizard(); } else { _settings.SetupDone = true; _store.Flush(); Rebuild(); } return Task.CompletedTask; }),
            ("跳过向导", () => { _settings.SetupDone = true; _store.Flush(); Rebuild(); return Task.CompletedTask; })));
    }

    // ───────────────────────── 搜索 / 锁定 ─────────────────────────

    private void ApplySearch(string query)
    {
        query = query.Trim();
        foreach (var card in _cards)
        {
            var titleHit = query.Length > 0 && card.Title.Contains(query, StringComparison.OrdinalIgnoreCase);
            var visible = 0;
            foreach (var child in card.Body.Children.Skip(1))
            {
                if (child.Tag is string text)
                {
                    var show = query.Length == 0 || titleHit || text.Contains(query, StringComparison.OrdinalIgnoreCase);
                    child.IsVisible = show;
                    if (show) visible++;
                }
                else child.IsVisible = query.Length == 0 || titleHit;
            }
            card.Root.IsVisible = query.Length == 0 || titleHit || visible > 0;
            if (card.Expander is not null && query.Length > 0) card.Expander.IsExpanded = titleHit || visible > 0;
        }
    }

    private StackPanel BuildUnlockPanel()
    {
        var pin = new TextBox { PasswordChar = '●', Watermark = "管理员 PIN", Width = 200 };
        var button = new Button { Content = "解锁设置 10 分钟" };
        button.Click += (_, _) =>
        {
            var check = Access.Check(_settings, pin.Text, Access.Admin);
            if (!check.Ok) { _toast.Text = check.Error; _audit.Write("设置页", "解锁失败"); return; }
            _unlockedUntil = DateTime.Now.AddMinutes(10); pin.Text = "";
            _audit.Write(check.Actor, "解锁设置页");
            Refresh();
        };
        var panel = new StackPanel { Spacing = 8, IsVisible = false };
        panel.Children.Add(_lockState);
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { pin, button } });
        return panel;
    }

    private bool RequireAdmin(string action)
    {
        if (AdminOk) return true;
        _toast.Text = $"「{action}」需要管理员权限：请先在页面顶部输入管理员 PIN 解锁。";
        return false;
    }

    private static string? ValidateMinutes(string v) => v.Length == 0 || Parsing.Minutes(v).Count > 0 ? null : "请输入以逗号分隔的分钟数，例如 10,5,1";
    private static string? ValidateColor(string v) => v.Length == 0 || System.Text.RegularExpressions.Regex.IsMatch(v, "^#[0-9a-fA-F]{6}$") ? null : "颜色格式应为 #RRGGBB";
    private static string? ValidateManual(string v)
    {
        var errors = new List<string>();
        Parsing.ManualExams(v, errors);
        return errors.Count == 0 ? null : $"第 {errors.Count} 行无法解析：{errors[0]}";
    }
    private static string? ValidateExamDays(string v)
    {
        var bad = Parsing.Lines(v).Count(l => !Parsing.ExamDays(l).Any());
        return bad == 0 ? null : $"有 {bad} 行格式不对，应为「2026-06-20 期末考试」";
    }

    // ───────────────────────── 刷新与动作 ─────────────────────────

    private void Refresh()
    {
        _countdown.Text = _engine.CountdownText;
        _status.Text = _engine.StatusText;
        var today = _engine.TodayExams;
        _today.Text = today.Count == 0 ? "今天课表中没有识别到考试" : string.Join(Environment.NewLine, today.Select(x => $"{x.Start:HH:mm}—{x.End:HH:mm}  {x.Subject}"));
        _log.Text = string.Join(Environment.NewLine, _engine.Events.TakeLast(8).Reverse());
        var code = _engine.PendingConfirm;
        _confirmCode.Text = code.Length > 0 ? $"延时二次确认码：{code}（2 分钟内有效）" : "";
        if (_tick++ % 10 == 0) RefreshHistory();
        if (_planDirty) { _planDirty = false; _plan.Text = _engine.PreviewPlan(); }
        var us = _updates.Last;
        _updateState.Text = $"版本 v{UpdateChecker.Current.ToString(3)} · {us.Message}" + (us.HasNew ? $"：{us.Url}" : "");

        var locked = Locked;
        foreach (var card in _cards) if (!card.AlwaysEnabled) card.Root.IsEnabled = !locked;
        if (_unlockPanel is not null)
        {
            _unlockPanel.IsVisible = locked || (Access.EffectivePin(_settings, Access.Admin).Length > 0 && DateTime.Now >= _unlockedUntil && _settings.LockSettingsDuringExam);
            _lockState.Text = locked ? "🔒 考试进行中，设置已锁定。输入管理员 PIN 可临时解锁。" : "设置未锁定。";
        }
    }

    private void RefreshHistory()
    {
        var list = _journal.Query(_histQuery, _histResult);
        _history.Text = list.Count == 0 ? "没有符合条件的记录" : string.Join(Environment.NewLine,
            list.Take(12).Select(h => $"{h.Start:MM-dd HH:mm}  {h.Subject}  ·  {h.Result}" + (h.ExtendedMinutes > 0 ? $"（延时 {h.ExtendedMinutes} 分钟）" : "") + $"  ·  提醒 {h.RemindersFired} 次" + (h.Incidents.Count > 0 ? $"  ·  事件 {h.Incidents.Count}" : "")))
            + (list.Count > 12 ? $"{Environment.NewLine}… 共 {list.Count} 条，导出可获得完整列表" : "");
        var st = _engine.Stats();
        _stats.Text = $"{st.Since:yyyy-MM-dd} 起共 {st.Count} 场 · 平均实际用时 {st.AvgMinutes:0} 分钟 · 延时 {st.ExtendedCount} 次 · 手动终止 {st.TerminatedCount} 次 · 提前结束 {st.EarlyCount} 次 · 考场事件 {st.IncidentCount} 条"
            + Environment.NewLine + $"提醒送达率：铃声 {st.BellRate:P0}（成功 {st.BellOk} / 失败 {st.BellFail}）· 横幅 {st.BannerRate:P0}（成功 {st.BannerOk} / 失败 {st.BannerFail}）";
    }

    private void RefreshLogView()
    {
        var dates = _journal.LogDates();
        _logDate ??= dates.FirstOrDefault(DateTime.Today);
        var level = _logLevel;
        var lines = _journal.ReadLog(_logDate.Value, level, _logQuery, 400);
        _logView.Text = $"—— {_logDate:yyyy-MM-dd}（共 {lines.Count} 行，最多显示 400 行）——" + Environment.NewLine + string.Join(Environment.NewLine, lines.Select(l => l.Raw));
    }

    private void ShiftLogDay(int delta)
    {
        _logDate = (_logDate ?? DateTime.Today).AddDays(delta);
        RefreshLogView();
    }

    private Task ArchiveNow()
    {
        var n = LogArchive.ArchiveOld(_engine.LogFolder, _settings.ArchiveLogDays, _settings.LogArchivePassword);
        _toast.Text = n == 0 ? "没有需要归档的旧日志" : $"已归档 {n} 个日志文件到 Logs/archive";
        return Task.CompletedTask;
    }

    private async Task DecryptArchiveAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "选择加密归档", AllowMultiple = false, FileTypeFilter = [new FilePickerFileType("加密归档") { Patterns = ["*.enc"] }] });
        if (files.Count == 0) return;
        var output = LogArchive.DecryptFile(files[0].Path.LocalPath, _settings.LogArchivePassword);
        _toast.Text = "已解密为：" + output;
    }

    private void RunCheck()
    {
        var items = _selfCheck.Run();
        _checkResult.Text = string.Join(Environment.NewLine, items.Select(x => (x.Ok ? "✔  " : "✖  ") + x.Text));
    }

    private async Task CheckUpdateAsync()
    {
        var r = await _updates.CheckAsync(force: true);
        _toast.Text = r.Message;
    }

    private static Task OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        return Task.CompletedTask;
    }

    private async Task<string?> PickSaveAsync(string title, string suggested, string ext, string kind)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return null;
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title, SuggestedFileName = suggested, DefaultExtension = ext,
            FileTypeChoices = [new FilePickerFileType(kind) { Patterns = [$"*.{ext}"] }]
        });
        return file?.Path.LocalPath;
    }

    private async Task ExportAsync()
    {
        var path = await PickSaveAsync("导出考试模式配置", $"ExamMode-{DateTime.Now:yyyyMMdd}.json", "json", "配置文件");
        if (path is null) return;
        _store.Export(path);
        _audit.Write("设置页", "导出配置", Path.GetFileName(path));
        _toast.Text = "配置已导出（带签名）：" + path;
    }

    private async Task ImportAsync()
    {
        if (!RequireAdmin("导入配置")) return;
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "导入考试模式配置", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("配置文件") { Patterns = ["*.json"] }]
        });
        if (files.Count == 0) return;
        var path = files[0].Path.LocalPath;
        var force = _pendingTamperedPath == path && DateTime.Now < _pendingTamperedUntil;
        var result = _store.Import(path, force);
        if (result.Status == ImportStatus.Tampered && !force)
        {
            _pendingTamperedPath = path; _pendingTamperedUntil = DateTime.Now.AddSeconds(20);
            _toast.Text = result.Message + " 若确认要导入，请在 20 秒内再次选择同一文件。";
            return;
        }
        _audit.Write("设置页", "导入配置", $"{Path.GetFileName(path)}：{result.Message}");
        Rebuild();
        _toast.Text = $"配置已导入：{result.Message}（原配置已备份为 Settings.before-import.json）";
    }

    private Task ResetAsync()
    {
        if (!RequireAdmin("恢复默认设置")) return Task.CompletedTask;
        if (DateTime.Now > _resetArmedUntil)
        {
            _resetArmedUntil = DateTime.Now.AddSeconds(6);
            _toast.Text = "再次点击「恢复默认设置」以确认（6 秒内有效）；当前配置会自动备份。";
            return Task.CompletedTask;
        }
        _resetArmedUntil = DateTime.MinValue;
        _store.ResetToDefaults();
        _audit.Write("设置页", "恢复默认设置");
        Rebuild();
        _toast.Text = "已恢复默认设置（原配置已备份为 Settings.before-reset.json）";
        return Task.CompletedTask;
    }

    private async Task ExportHistoryAsync(string format)
    {
        var list = _journal.Query(_histQuery, _histResult);
        var path = await PickSaveAsync("导出考试历史", $"exam-history-{DateTime.Now:yyyyMMdd}.{format}", format, format == "csv" ? "CSV 文件" : "Excel 工作簿");
        if (path is null) return;
        await File.WriteAllBytesAsync(path, format == "csv" ? Reports.ToCsv(list) : Reports.ToXlsx(list));
        _toast.Text = $"已导出 {list.Count} 条历史记录：{path}";
    }

    private async Task ExportReportAsync(string format)
    {
        var record = _engine.ReportSource(-1);
        if (record is null) { _toast.Text = "还没有可导出的考试记录"; return; }
        var path = await PickSaveAsync("导出监考记录单", $"监考记录单-{record.Subject}-{record.Start:yyyyMMdd}.{format}", format, format == "docx" ? "Word 文档" : "网页（可打印为 PDF）");
        if (path is null) return;
        await File.WriteAllBytesAsync(path, format == "docx" ? Reports.ToDocx(record) : System.Text.Encoding.UTF8.GetBytes(Reports.ToHtml(record)));
        _audit.Write("设置页", "导出监考记录单", $"{record.Subject} {record.Start:yyyy-MM-dd}");
        _toast.Text = "监考记录单已导出：" + path;
    }

    private async Task ExportDiagnosticsAsync()
    {
        var path = await PickSaveAsync("导出诊断包", $"ExamMode-diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.zip", "zip", "诊断包");
        if (path is null) return;
        DiagnosticPack.Create(path, _store, _journal, _selfCheck, _audit, HostCompat.Detect());
        _toast.Text = "诊断包已导出（PIN、口令与密码已脱敏）：" + path;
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

    private Control FileInput(string label, string value, Action<string> apply, string kind, string[] patterns, string watermark)
    {
        var box = new TextBox { Text = value, MinWidth = 330, Watermark = watermark };
        box.LostFocus += (_, _) => apply(box.Text ?? "");
        var browse = new Button { Content = "浏览…" };
        browse.Click += async (_, _) =>
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            { Title = label, AllowMultiple = false, FileTypeFilter = [new FilePickerFileType(kind) { Patterns = patterns }] });
            if (files.Count > 0) { box.Text = files[0].Path.LocalPath; apply(box.Text); }
        };
        return Labeled(label, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { box, browse } }, "路径无效时自动回退到默认");
    }

    /// <summary>带范围校验的整数输入：越界时输入框变红并说明范围，不会应用非法值。</summary>
    private Control Number(string label, int value, Action<int> apply, string help, int min = int.MinValue, int max = int.MaxValue)
    {
        var range = min == int.MinValue && max == int.MaxValue ? "" : $"（范围 {min}—{max}）";
        var box = new TextBox { Text = value.ToString(), Width = 330 };
        var error = ErrorText();
        string? Check()
        {
            if (!int.TryParse(box.Text, out var n)) return "请输入整数";
            return n < min || n > max ? $"超出范围，应为 {min}—{max}" : null;
        }
        box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Mark(box, error, Check()); };
        box.LostFocus += (_, _) =>
        {
            if (Check() is null) apply(int.Parse(box.Text!));
            else { _toast.Text = $"{label}：{Check()}"; }
        };
        return Labeled(label, new StackPanel { Spacing = 4, Children = { box, error } }, help + range);
    }

    private Control Decimal(string label, double value, Action<double> apply, string help, double min, double max)
    {
        var box = new TextBox { Text = value.ToString("0.0#", CultureInfo.InvariantCulture), Width = 330 };
        var error = ErrorText();
        string? Check() => !double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? "请输入数字" : n < min || n > max ? $"超出范围，应为 {min}—{max}" : null;
        box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Mark(box, error, Check()); };
        box.LostFocus += (_, _) =>
        {
            if (Check() is null) apply(double.Parse(box.Text!, CultureInfo.InvariantCulture));
            else _toast.Text = $"{label}：{Check()}";
        };
        return Labeled(label, new StackPanel { Spacing = 4, Children = { box, error } }, help);
    }

    private Control Input(string label, string value, Action<string> apply, string help, bool multiline = false, Func<string, string?>? validate = null)
    {
        var box = new TextBox
        {
            Text = value, MinWidth = 330, AcceptsReturn = multiline, MinHeight = multiline ? 66 : 0,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap
        };
        var error = ErrorText();
        if (validate is not null) box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Mark(box, error, validate(box.Text ?? "")); };
        box.LostFocus += (_, _) =>
        {
            var problem = validate?.Invoke(box.Text ?? "");
            if (problem is null) apply(box.Text ?? "");
            else _toast.Text = $"{label}：{problem}（未保存）";
        };
        return Labeled(label, validate is null ? box : new StackPanel { Spacing = 4, Children = { box, error } }, help);
    }

    /// <summary>文案模板编辑器：点选变量插入到光标处，并实时预览渲染结果。</summary>
    private Control TemplateEditor(string label, string value, Action<string> apply, string help)
    {
        var box = new TextBox { Text = value, MinWidth = 330, AcceptsReturn = true, MinHeight = 66, TextWrapping = TextWrapping.Wrap };
        var preview = new TextBlock { Opacity = 0.75, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        void Update() { try { preview.Text = "预览：" + _engine.PreviewTemplate(box.Text ?? ""); } catch { preview.Text = ""; } }
        box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Update(); };
        box.LostFocus += (_, _) => apply(box.Text ?? "");
        var vars = new WrapPanel();
        foreach (var v in new[] { "{subject}", "{minutes}", "{seconds}", "{start}", "{end}", "{title}", "{room}", "{invigilator}", "{date}", "{weekday}", "{elapsed}", "{extended}", "{hint}" })
        {
            var b = new Button { Content = v, FontSize = 11, Padding = new Avalonia.Thickness(6, 2), Margin = new Avalonia.Thickness(0, 0, 4, 4) };
            b.Click += (_, _) =>
            {
                var text = box.Text ?? ""; var at = Math.Clamp(box.CaretIndex, 0, text.Length);
                box.Text = text.Insert(at, v); box.CaretIndex = at + v.Length; apply(box.Text); box.Focus();
            };
            vars.Children.Add(b);
        }
        Update();
        return Labeled(label, new StackPanel { Spacing = 6, Children = { box, vars, preview } }, help + "；点击变量按钮插入到光标处");
    }

    private Control ModulePicker()
    {
        var current = Parsing.Modules(_settings.Modules).ToList();
        var names = new Dictionary<string, string> { ["schedule"] = "考试时段", ["clock"] = "时间源", ["close"] = "自动收尾", ["rules"] = "考场守则", ["today"] = "今日考试", ["log"] = "运行日志" };
        var panel = new WrapPanel();
        foreach (var key in Parsing.AllModules)
        {
            var box = new CheckBox { Content = names[key], IsChecked = current.Contains(key), Margin = new Avalonia.Thickness(0, 0, 12, 0) };
            var k = key;
            box.IsCheckedChanged += (_, _) =>
            {
                var list = Parsing.Modules(_settings.Modules).ToList();
                if (box.IsChecked == true) { if (!list.Contains(k)) list.Add(k); } else list.Remove(k);
                _settings.Modules = string.Join(",", list);
            };
            panel.Children.Add(box);
        }
        return Labeled("看板侧栏显示的模块", panel, "默认布局；顺序与个性化布局可在看板「更多 → 自定义看板布局」里拖排并保存在本机");
    }

    private Control ScreenPicker(string label, int current, Action<int> apply, string help)
    {
        var screens = ScreenInfo.List();
        var names = new List<string> { "自动（不指定）" };
        names.AddRange(screens.Select(s => s.ToString()));
        var values = Enumerable.Range(0, names.Count).Select(i => i.ToString()).ToArray();
        return Combo(label, names.ToArray(), values, Math.Min(current, names.Count - 1).ToString(), v => apply(int.Parse(v)),
            screens.Count == 0 ? help + "（暂未读取到显示器列表，可直接保存序号后在考试时生效）" : help);
    }

    private Control VoicePicker()
    {
        var voices = SpeechControl.ListVoices();
        var names = new List<string> { "系统默认声线" };
        names.AddRange(voices);
        var values = new List<string> { "" };
        values.AddRange(voices);
        return Combo("独立语音声线", names.ToArray(), values.ToArray(), _settings.SpeechVoice, v => _settings.SpeechVoice = v, voices.Length == 0 ? "未检测到 SAPI 声线（仅 Windows 可用）" : "仅独立语音生效");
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
        return new StackPanel { Spacing = 5, Children = { box, Help(help) }, Tag = label + " " + help };
    }

    private static Control Labeled(string label, Control input, string help) => new StackPanel
    { Spacing = 7, Children = { new TextBlock { Text = label, FontWeight = FontWeight.SemiBold }, input, Help(help) }, Tag = label + " " + help };

    private static TextBlock ErrorText() => new() { Foreground = Brushes.OrangeRed, FontSize = 12, IsVisible = false, TextWrapping = TextWrapping.Wrap };

    private static void Mark(TextBox box, TextBlock error, string? problem)
    {
        box.BorderBrush = problem is null ? null : Brushes.OrangeRed;
        error.Text = problem ?? "";
        error.IsVisible = problem is not null;
    }

    private static TextBlock Label(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold };
    private static TextBlock Help(string text) => new() { Text = text, Opacity = 0.65, FontSize = 12, TextWrapping = TextWrapping.Wrap };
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

    /// <summary>分区卡片。advanced=true 的卡片默认折叠；搜索时会自动展开命中的卡片。</summary>
    private Control Card(string title, bool advanced, bool alwaysEnabled, params Control[] controls)
    {
        var panel = new StackPanel { Spacing = 17 };
        Expander? expander = null;
        panel.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeight.SemiBold, IsVisible = !advanced });
        foreach (var control in controls) panel.Children.Add(control);
        Control root;
        if (advanced)
        {
            expander = new Expander { Header = title + "（高级）", IsExpanded = false, Content = panel };
            root = expander;
            // 折叠卡片的第一个子元素是隐藏的标题占位，保持与普通卡片相同的索引约定。
        }
        else
        {
            root = new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromArgb(80, 128, 128, 128)),
                BorderThickness = new Avalonia.Thickness(1),
                CornerRadius = new Avalonia.CornerRadius(12),
                Padding = new Avalonia.Thickness(20),
                Child = panel
            };
        }
        _cards.Add(new CardInfo(root, panel, title, expander, alwaysEnabled));
        return root;
    }
}
