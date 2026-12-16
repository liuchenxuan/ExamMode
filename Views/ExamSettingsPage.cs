using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ExamMode.Models;
using ExamMode.Services;

namespace ExamMode.Views;

[SettingsPageInfo("community.exammode.settings", "考试模式")]
public sealed class ExamSettingsPage : SettingsPageBase
{
    private sealed record CardInfo(string Page, Control Root, Panel Body, string Title, Expander? Expander, bool AlwaysEnabled);
    private sealed record NavDef(string Id, string Icon, string Label);

    private static readonly NavDef[] NavItems =
    [
        new("overview",  "🏠", "总览与控制"),
        new("schedule",  "📅", "识别与排程"),
        new("reminders", "🔔", "提醒与规则"),
        new("board",     "🎨", "看板与大屏"),
        new("audio",     "🔊", "铃声与语音"),
        new("security",  "🛡", "安全与联动"),
        new("reports",   "📊", "统计与报告"),
        new("ops",       "⚙", "运维与回滚")
    ];

    private readonly SettingsStore _store;
    private readonly ExamEngine _engine;
    private readonly BellService _bells;
    private readonly SelfCheck _selfCheck;
    private readonly ExamJournal _journal;
    private readonly AuditLog _audit;
    private readonly UpdateChecker _updates;
    private readonly SemesterReportService _semesterReports;
    private readonly ExamSettings _settings;

    private readonly List<CardInfo> _cards = [];
    private readonly Dictionary<string, Button> _navButtons = [];
    private readonly TextBlock _countdown = new() { FontSize = 26, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.72 };
    private readonly TextBlock _today = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly TextBlock _log = new() { TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
    private readonly TextBlock _toast = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DarkOrange, FontWeight = FontWeight.Medium };
    private readonly TextBlock _plan = new() { TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
    private readonly TextBlock _checkResult = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly TextBlock _history = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly TextBlock _stats = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly TextBlock _incidentStats = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.85 };
    private readonly TextBlock _confirmCode = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold, Foreground = Brushes.DarkOrange };
    private readonly TextBlock _lockState = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _updateState = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _conflictText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly TextBlock _watcherText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75 };
    private readonly TextBlock _parityLine = new() { TextWrapping = TextWrapping.Wrap, FontSize = 14, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _weeklySummary = new() { TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 13, LineHeight = 22 };
    private bool _extPending;
    private readonly TextBlock _kpiToday = new() { FontSize = 22, FontWeight = FontWeight.Bold };
    private readonly TextBlock _kpiParity = new() { FontSize = 22, FontWeight = FontWeight.Bold };
    private readonly TextBlock _kpiConflict = new() { FontSize = 22, FontWeight = FontWeight.Bold };
    private readonly TextBlock _kpiState = new() { FontSize = 22, FontWeight = FontWeight.Bold };
    private readonly TextBlock _pageHeading = new() { FontSize = 20, FontWeight = FontWeight.SemiBold };
    private readonly TextBox _logView = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, MinHeight = 220, MaxHeight = 360, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
    private readonly TextBox _diffView = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 140, MaxHeight = 280, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
    private readonly StackPanel _wizardBody = new() { Spacing = 12 };
    private readonly DispatcherTimer _timer;

    private Border? _conflictBanner;
    private Border? _sidebar;
    private ComboBox? _revCombo;
    private List<SettingsRevision> _revisions = [];
    private TextBox? _searchBox;
    private StackPanel? _unlockPanel;
    private string _activePage = "overview";
    private bool _sidebarCollapsed;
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
    private string _pauseReason = "";
    private string _simText = DateTime.Today.AddHours(8).AddMinutes(50).ToString("yyyy-MM-dd HH:mm:ss");
    private string _histQuery = "", _histResult = "全部";
    private string _logLevel = "全部", _logQuery = "";
    private DateTime? _logDate;

    public ExamSettingsPage(SettingsStore store, ExamEngine engine, BellService bells, SelfCheck selfCheck,
        ExamJournal journal, AuditLog audit, UpdateChecker updates, SemesterReportService semesterReports)
    {
        _store = store; _engine = engine; _bells = bells; _selfCheck = selfCheck;
        _journal = journal; _audit = audit; _updates = updates; _semesterReports = semesterReports;
        _settings = store.Settings;
        Content = BuildShell();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { _settings.PropertyChanged += OnSettingsChanged; _store.ExternalChanged += OnExternalChanged; _planDirty = true; _timer.Start(); Refresh(); };
        Unloaded += (_, _) => { _settings.PropertyChanged -= OnSettingsChanged; _store.ExternalChanged -= OnExternalChanged; _timer.Stop(); _store.Flush(); };
        _timer.Start();
        Refresh();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e) => _planDirty = true;
    private void Rebuild()
    {
        // 先摘掉旧界面：页面里有多个复用的 TextBlock 字段，必须先解除旧父级，才能挂到新界面上。
        Content = null;
        _cards.Clear(); _navButtons.Clear();
        Content = BuildShell();
    }

    private ScrollViewer? FindScroll() => (Content as Grid)?.Children.OfType<ScrollViewer>().FirstOrDefault();

    /// <summary>可视化工作室 / 遥控页修改了设置：本页的控件是按当时的值静态构建的，必须重建才能显示新值（保留所在分页与滚动位置）。</summary>
    private void OnExternalChanged(string source)
    {
        if (_extPending) return;
        _extPending = true;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await Task.Delay(350);   // 合并短时间内的多次写入
                for (var i = 0; i < 6; i++)
                {
                    var focus = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
                    if (focus is TextBox && focus.GetVisualAncestors().Contains(this)) await Task.Delay(1500);   // 用户正在本页输入：稍后再同步，不打断
                    else break;
                }
                _extPending = false;
                var offset = FindScroll()?.Offset ?? default;
                var tip = $"已同步来自可视化工作室的修改（{DateTime.Now:HH:mm:ss}）";
                Rebuild();
                _toast.Text = tip;
                _planDirty = true;
                Refresh();
                Dispatcher.UIThread.Post(() => { if (FindScroll() is { } sv) sv.Offset = offset; }, DispatcherPriority.Background);
            }
            catch { /* 刷新失败不影响使用，下次打开页面会读取最新值 */ }
            finally { _extPending = false; }
        });
    }

    private bool Locked => _settings.LockSettingsDuringExam && _engine.HasSession && DateTime.Now > _unlockedUntil;
    private bool AdminOk => Access.EffectivePin(_settings, Access.Admin).Length == 0 || DateTime.Now < _unlockedUntil;

    // ───────────────────────── 多页 + 可折叠侧栏骨架 ─────────────────────────

    private Control BuildShell()
    {
        _planDirty = true;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };

        // 左侧可收缩导航栏
        var navStack = new StackPanel { Spacing = 4 };
        var collapseBtn = new Button
        {
            Content = _sidebarCollapsed ? "☰" : "☰  收起导航",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(10, 8),
            Margin = new Thickness(0, 0, 0, 8)
        };
        collapseBtn.Click += (_, _) => { _sidebarCollapsed = !_sidebarCollapsed; UpdateSidebarWidth(collapseBtn); };
        navStack.Children.Add(collapseBtn);

        foreach (var item in NavItems)
        {
            var id = item.Id;
            var btn = new Button
            {
                Content = _sidebarCollapsed ? item.Icon : $"{item.Icon}  {item.Label}",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 9),
                CornerRadius = new CornerRadius(8),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0)
            };
            ToolTip.SetTip(btn, item.Label);
            btn.Click += (_, _) =>
            {
                _activePage = id;
                if (_searchBox is not null && !string.IsNullOrEmpty(_searchBox.Text)) _searchBox.Text = "";
                ApplyPageFilter();
            };
            _navButtons[id] = btn;
            navStack.Children.Add(btn);
        }

        _sidebar = new Border
        {
            Width = _sidebarCollapsed ? 52 : 178,
            Padding = new Thickness(8, 10),
            Margin = new Thickness(0, 0, 14, 0),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(20, 128, 128, 128)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(55, 128, 128, 128)),
            BorderThickness = new Thickness(1),
            Child = navStack
        };
        Grid.SetColumn(_sidebar, 0);
        grid.Children.Add(_sidebar);

        // 右侧内容区
        var body = new StackPanel { Spacing = 14, Margin = new Thickness(0, 2, 18, 28) };
        body.Children.Add(BuildHeaderBanner());

        _searchBox = new TextBox { Watermark = "🔍 跨页搜索设置项（例如：拆分、单双周、规则、PIN、暂停、SMTP、回滚）" };
        _searchBox.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) ApplyPageFilter(); };
        body.Children.Add(_searchBox);

        _unlockPanel = BuildUnlockPanel();
        body.Children.Add(_unlockPanel);
        body.Children.Add(_toast);
        body.Children.Add(_pageHeading);

        BuildAllCards(body);

        var scroll = new ScrollViewer { Content = body };
        Grid.SetColumn(scroll, 1);
        grid.Children.Add(scroll);

        ApplyPageFilter();
        return grid;
    }

    private void UpdateSidebarWidth(Button collapseBtn)
    {
        if (_sidebar is not null) _sidebar.Width = _sidebarCollapsed ? 52 : 178;
        collapseBtn.Content = _sidebarCollapsed ? "☰" : "☰  收起导航";
        foreach (var item in NavItems)
            if (_navButtons.TryGetValue(item.Id, out var btn))
                btn.Content = _sidebarCollapsed ? item.Icon : $"{item.Icon}  {item.Label}";
    }

    private Control BuildHeaderBanner()
    {
        var ver = typeof(ExamSettingsPage).Assembly.GetName().Version?.ToString(3) ?? "1.4.0";
        var badge = new Border
        {
            CornerRadius = new CornerRadius(99),
            Padding = new Thickness(10, 3),
            Background = new SolidColorBrush(Color.FromArgb(45, 79, 191, 159)),
            Child = new TextBlock { Text = $"v{ver} · ClassIsland 2.X", FontSize = 11, FontWeight = FontWeight.SemiBold }
        };
        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center,
            Children = { new TextBlock { Text = "考试模式", FontSize = 24, FontWeight = FontWeight.Bold }, badge }
        };
        return new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(18, 14),
            Background = new SolidColorBrush(Color.FromArgb(24, 79, 191, 159)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(65, 79, 191, 159)),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    titleRow,
                    new TextBlock { Text = "聚焦单机单班周测与考试看板 · 可视化周测计划 · 拖拽看板布局 · 触控工具条 · 崩溃恢复 · 图形化复盘与数据体检", Opacity = 0.72, FontSize = 12, TextWrapping = TextWrapping.Wrap }
                }
            }
        };
    }

    private static Control KpiTile(string label, TextBlock value) => new Border
    {
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(14, 10),
        Margin = new Thickness(0, 0, 10, 8),
        MinWidth = 138,
        Background = new SolidColorBrush(Color.FromArgb(18, 128, 128, 128)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(50, 128, 128, 128)),
        BorderThickness = new Thickness(1),
        Child = new StackPanel { Spacing = 2, Children = { new TextBlock { Text = label, FontSize = 11, Opacity = 0.65 }, value } }
    };

    // ───────────────────────── 8 个管理页卡片 ─────────────────────────

    private void BuildAllCards(StackPanel root)
    {
        // === 1. 总览与控制 ===
        var kpis = new WrapPanel
        {
            Children =
            {
                KpiTile("当前状态", _kpiState),
                KpiTile("今日考试", _kpiToday),
                KpiTile("本周周次", _kpiParity),
                KpiTile("排程冲突", _kpiConflict)
            }
        };
        _conflictBanner = new Border
        {
            IsVisible = false,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 9),
            Background = new SolidColorBrush(Color.FromArgb(35, 255, 140, 0)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(120, 255, 140, 0)),
            BorderThickness = new Thickness(1),
            Child = _conflictText
        };

        root.Children.Add(Card("overview", "实时运行状态与考中控制", false, true,
            kpis, _conflictBanner, _countdown, _status, _watcherText, _confirmCode,
            Buttons(("🧭 可视化工作室", () => { _engine.OpenPage("studio"); return Task.CompletedTask; }),
                    ("打开主看板", () => { _engine.OpenDashboard(); return Task.CompletedTask; }),
                    ("考场查询页", () => { _engine.OpenPage("lookup"); return Task.CompletedTask; }),
                    ("全校总览大屏", () => { _engine.OpenPage("overview"); return Task.CompletedTask; }),
                    ("年度回顾页", () => { _engine.OpenPage("annual"); return Task.CompletedTask; }),
                    ("90 秒全链路演练", () => { _engine.StartDemo(); return Task.CompletedTask; })),
            Input("暂停原因（可选）", _pauseReason, v => _pauseReason = v, "点击「暂停计时」时记录并展示在看板"),
            Buttons(("⏸ 暂停计时", () => { _engine.Pause(_pauseReason, "设置页"); return Task.CompletedTask; }),
                    ("▶ 恢复计时（自动顺延）", () => { _engine.ResumeTimer("设置页"); return Task.CompletedTask; }),
                    ("静音 / 取消静音", () => { _engine.SetMuted(!_engine.IsMuted, "设置页"); return Task.CompletedTask; }),
                    ("延时 +5 分钟", () => { _engine.Extend(5, "设置页"); return Task.CompletedTask; }),
                    ("延时 +10 分钟", () => { _engine.Extend(10, "设置页"); return Task.CompletedTask; }),
                    ("提前结束考试", () => { _engine.EndNow("设置页"); return Task.CompletedTask; })),
            Buttons(("终止并不再触发", () => { _engine.StopManually("设置页手动终止", "设置页"); return Task.CompletedTask; }),
                    ("停止所有声音", () => { _engine.StopAllSound(); return Task.CompletedTask; }),
                    ("恢复被终止的考试", () => { _engine.ResumeDismissed("设置页"); return Task.CompletedTask; }),
                    ("立即重算课表", () => { _engine.TriggerScheduleReload("设置页手动刷新"); return Task.CompletedTask; })),
            Label("今日考试"), _today,
            Label("最近日志"), _log));

        if (!_settings.SetupDone) { RenderWizard(); root.Children.Add(Card("overview", "首次使用向导", false, false, _wizardBody)); }

        root.Children.Add(Card("overview", "快速发起临时考试", false, false,
            Input("科目", _quickSubject, v => _quickSubject = v, "例如：数学随堂测"),
            Number("时长（分钟）", _quickMinutes, v => _quickMinutes = v, "1—600", 1, 600),
            Number("几分钟后开始", _quickDelay, v => _quickDelay = v, "0 表示 15 秒后立即开始", 0, 240),
            Buttons(("开始临时考试", () => { _engine.StartQuick(_quickSubject, _quickMinutes, _quickDelay); return Task.CompletedTask; }))));

        // === 2. 识别与排程 ===
        var weekdays = new WrapPanel();
        var activeDays = Parsing.Weekdays(_settings.ActiveWeekdays);
        foreach (var iso in Enumerable.Range(1, 7))
        {
            var day = iso == 7 ? DayOfWeek.Sunday : (DayOfWeek)iso;
            var box = new CheckBox { Content = Parsing.WeekdayName(day), IsChecked = activeDays.Contains(day), Margin = new Thickness(0, 0, 12, 0) };
            box.IsCheckedChanged += (_, _) =>
            {
                var days = Enumerable.Range(1, 7).Where(i => ((CheckBox)weekdays.Children[i - 1]).IsChecked == true);
                _settings.ActiveWeekdays = Parsing.WeekdaysToText(days);
            };
            weekdays.Children.Add(box);
        }

        root.Children.Add(Card("schedule", "📅 每周周测（可视化）—— 取代旧的文本式周测设置", false, true,
            new TextBlock { Text = "在「星期 × 时间」网格上点击、拖动、缩放即可安排每周周测；支持单双周、例外日期（调休）、强制启用、模板收藏、CSV 导入导出、冲突检查与看板预览。升级时旧的每天重复计划可一键迁移并备份，随时可回退。", TextWrapping = TextWrapping.Wrap, Opacity = 0.8 },
            Buttons(("打开可视化周测计划", () => { _engine.OpenPage("studio#plan"); return Task.CompletedTask; }),
                    ("打开可视化工作室（看板 / 提醒 / 数据）", () => { _engine.OpenPage("studio"); return Task.CompletedTask; }),
                    ("本班周测配置向导", () => { _engine.OpenPage("studio#home"); return Task.CompletedTask; }))));
        root.Children.Add(Card("schedule", "📆 单双周状态与每周周测概览（与可视化工作室实时同步）", false, false,
            _parityLine,
            Buttons(("这周是单周", () => CalibrateAsync("odd")),
                    ("这周是双周", () => CalibrateAsync("even")),
                    ("在工作室里查看 / 编辑", () => { _engine.OpenPage("studio#plan"); return Task.CompletedTask; })),
            new TextBlock { Text = "每周周测安排（同一时间段单周、双周考不同科目时并排显示）：", Opacity = 0.7, FontSize = 12, TextWrapping = TextWrapping.Wrap },
            _weeklySummary));
        root.Children.Add(Card("schedule", "自动识别与单双周", false, false,
            Toggle("启用自动考试模式", _settings.Enabled, v => _settings.Enabled = v, "已升级为事件驱动课表联动：订阅 ClassIsland 换课 / 调休事件，毫秒级重算"),
            Input("考试识别关键词", _settings.Keywords, v => _settings.Keywords = v, "用逗号分隔；匹配科目名称，例如：周测,考试,月考"),
            Input("排除关键词", _settings.ExcludeKeywords, v => _settings.ExcludeKeywords = v, "名称含这些词的课程不会被当作考试，例如：讲评,分析,订正"),
            Number("最短考试时长（分钟）", _settings.MinDurationMinutes, v => _settings.MinDurationMinutes = v, "0 表示不限制", 0, 600),
            Labeled("仅在这些星期自动启用", weekdays, "手动计划若写了具体日期不受限制"),
            Combo("单双周筛选（自动识别）", ["全部周次", "仅单周", "仅双周"], ["all", "odd", "even"], _settings.WeekParityMode, v => _settings.WeekParityMode = v, "手动计划与拆分规则也可单独加 [单] / [双] 标签"),
            Combo("单双周计算来源", ["跟随 ClassIsland 多周轮换", "按自定义基准日计算"], ["classisland", "custom"], _settings.WeekParitySource, v => _settings.WeekParitySource = v, "跟随 ClassIsland 时读取其「多周轮换」的两周位置（1 = 单周）；读取失败会自动改用基准日"),
            Input("单周基准日期（第 1 周）", _settings.WeekParityBaseDate, v => _settings.WeekParityBaseDate = v, "格式 yyyy-MM-dd；该日所在周 = 单周。留空则沿用学期开始日，都没有时按默认连续周次推算（可能不准）", false, ValidateDate),
            Buttons(("在工作室里一键校准单双周（推荐）", () => { _engine.OpenPage("studio#plan"); return Task.CompletedTask; })),
            Input("科目别名 / 显示名", _settings.SubjectAliases, v => _settings.SubjectAliases = v, "每行一条：周测数学=数学", true),
            Number("提前启用（分钟）", _settings.ArmMinutes, v => _settings.ArmMinutes = v, "此时打开看板并启用免打扰", 1, 120),
            Number("开考前再次自查（分钟）", _settings.RecheckMinutes, v => _settings.RecheckMinutes = v, "0 表示不自查", 0, 120),
            Number("结束后自动关闭（分钟）", _settings.AutoCloseMinutes, v => _settings.AutoCloseMinutes = v, "紧接着有下一场会自动提前移交；零间隔拆分连考会无缝切换", 1, 120)));

        root.Children.Add(Card("schedule", "课表拆分（一节周测考两科 · 支持无间隔衔接）", false, false,
            Input("拆分规则", _settings.SplitRules, v => _settings.SplitRules = v,
                "每行一条。示例：\n周测=物理:45,化学:45（无间隔衔接）\n周测=物理:40,间隔:5,化学:45\n理综周测=物理:50%,化学:50%\n周测[单]=09:00-09:45 物理 | 09:45-10:30 化学",
                true, ValidateSplitRules)));

        root.Children.Add(Card("schedule", "单次考试计划（带日期，旧版文本方式）、批量导入与日历导出", false, false,
            Input("手动考试计划", _settings.ManualExams, v => _settings.ManualExams = v,
                "每行一场：2026-06-07 09:00-11:30 语文 @第3考场 [单]；考场与单双周可选，省略日期表示每天", true, ValidateManual),
            Buttons(("从 Excel / CSV 批量导入（合并）…", () => ImportScheduleAsync(false)),
                    ("批量导入（覆盖现有）…", () => ImportScheduleAsync(true)),
                    ("下载 Excel 模板", () => SaveTemplateAsync("xlsx")),
                    ("下载 CSV 模板", () => SaveTemplateAsync("csv")),
                    ("导出 iCal 日历（.ics）…", ExportIcsAsync)),
            Number("冲突检测：最小考试间隔（分钟）", _settings.ConflictMinGapMinutes, v => _settings.ConflictMinGapMinutes = v, "两场考试间隔短于此值会提示（同一课表拆分组的无缝衔接自动豁免）", 0, 120),
            Input("考试日倒计时", _settings.ExamDayLabels, v => _settings.ExamDayLabels = v, "每行一个：2026-06-20 期末考试", true, ValidateExamDays),
            Number("倒计时横幅提示（距考试 N 天内，0=不弹）", _settings.ExamDayNoticeDays, v => _settings.ExamDayNoticeDays = v, "每天首次空闲时在主界面弹一次横幅", 0, 365)));

        // === 3. 提醒与规则 ===
        root.Children.Add(Card("reminders", "多轮固定提醒计划", false, false,
            Input("考前提醒时间点（分钟）", _settings.BeforeMinutes, v => _settings.BeforeMinutes = v, "例如：10,5,3,1；支持 0.5 分钟", false, ValidateMinutes),
            TemplateEditor("考前准备文案 / 语音", _settings.PrepareTemplate, v => _settings.PrepareTemplate = v, "多条文案用 || 或换行分隔，每次随机选一条"),
            Number("预备铃（开考前几分钟，0=关闭）", _settings.PrebellMinutes, v => _settings.PrebellMinutes = v, "真实考场常见的预备铃", 0, 60),
            TemplateEditor("预备铃提示文案", _settings.PrebellTemplate, v => _settings.PrebellTemplate = v, "预备铃播放完毕后显示并朗读"),
            TemplateEditor("开考提示文案 / 语音", _settings.StartTemplate, v => _settings.StartTemplate = v, "开考铃播放完毕后显示并朗读"),
            Input("考试中提醒时间点（距结束，分钟）", _settings.DuringMinutes, v => _settings.DuringMinutes = v, "例如：60,30,15,5", false, ValidateMinutes),
            TemplateEditor("考试中提醒文案 / 语音", _settings.DuringTemplate, v => _settings.DuringTemplate = v, "剩余分钟数会自动替换"),
            Input("答题节奏提示", _settings.PacingPlan, v => _settings.PacingPlan = v, "每行一条：30:选择题应完成", true),
            Number("迟到入场截止（开考后几分钟，0=关闭）", _settings.LateEntryMinutes, v => _settings.LateEntryMinutes = v, "到点提示并在看板显示截止时刻", 0, 600),
            TemplateEditor("入场截止文案", _settings.LateEntryTemplate, v => _settings.LateEntryTemplate = v, "可用变量同上"),
            Number("允许交卷离场（开考后几分钟，0=关闭）", _settings.EarliestLeaveMinutes, v => _settings.EarliestLeaveMinutes = v, "到点提示并在看板显示最早离场时刻", 0, 600),
            TemplateEditor("允许离场文案", _settings.EarliestLeaveTemplate, v => _settings.EarliestLeaveTemplate = v, "可用变量同上"),
            TemplateEditor("考试延时文案", _settings.ExtensionTemplate, v => _settings.ExtensionTemplate = v, "延时时 {minutes} 为延长分钟数"),
            TemplateEditor("结束提示文案 / 语音", _settings.EndTemplate, v => _settings.EndTemplate = v, "结束铃播放完毕后显示并朗读"),
            Number("横幅正文显示秒数", _settings.BannerSeconds, v => _settings.BannerSeconds = v, "3—120 秒", 3, 120)));

        root.Children.Add(Card("reminders", "提醒规则引擎（条件触发）", false, false,
            Input("条件规则列表", _settings.ReminderRules, v => _settings.ReminderRules = v,
                "每行一条：条件 => 文案（末尾可加 [仅横幅]）。示例：\n剩余<=25% => 考试时间仅剩四分之一，请加快答题。\n已用>=50% => 考试已过半，注意时间分配。\n进入最后一页 => 已进入最后一页，请预留检查时间。\n科目=数学 && 剩余<=20% => 数学请检查计算过程与单位。\n暂停恢复 => 考试已恢复，请继续专注作答。",
                true, ValidateRules),
            Number("默认试卷总页数（0=不显示页码进度）", _settings.DefaultTotalPages, v => _settings.DefaultTotalPages = v, "考中可在看板或手机遥控页随时更新当前页码，触发「进入最后一页」等规则", 0, 100),
            Label("提醒计划预览（含固定提醒与时间型规则）"), _plan,
            Buttons(("测试考前", () => _engine.SendTestAsync("before")), ("测试开考", () => _engine.SendTestAsync("start")),
                    ("测试考试中", () => _engine.SendTestAsync("during")), ("测试结束", () => _engine.SendTestAsync("end")),
                    ("测试考场提示", () => _engine.SendTestAsync("notice")))));

        root.Children.Add(Card("reminders", "分科目设置", true, false,
            Input("分科目提示语 / 文案模板", _settings.SubjectTemplates, v => _settings.SubjectTemplates = v, "「数学=请检查计算过程」填入 {hint}；「数学.during=整句模板」整条覆盖", true),
            Input("分科目提醒时间点", _settings.SubjectPlans, v => _settings.SubjectPlans = v, "数学: before=10,5,1; during=60,30,15; prebell=2", true),
            Input("分科目警示阈值", _settings.SubjectThresholds, v => _settings.SubjectThresholds = v, "数学=20,8（黄,红）", true)));

        root.Children.Add(Card("reminders", "提醒行为与考生须知", true, false,
            Toggle("提醒失败兜底", _settings.FallbackBeep, v => _settings.FallbackBeep = v, "失败时看板大字提示并补系统提示音"),
            Toggle("文案随机池", _settings.RandomPool, v => _settings.RandomPool = v, "用 || 或换行写多条文案时随机选一条"),
            Number("相邻提醒合并（秒，0=关闭）", _settings.MergeSeconds, v => _settings.MergeSeconds = v, "避免连续打断", 0, 120),
            Number("结束提醒重复间隔（秒，0=不重复）", _settings.EndRepeatSeconds, v => _settings.EndRepeatSeconds = v, "结束提示间隔 N 秒再播一遍", 0, 600),
            Number("最后 N 秒逐秒倒计时语音（0=关闭）", _settings.FinalCountdownSeconds, v => _settings.FinalCountdownSeconds = v, "逐秒读出 10、9、8…", 0, 60),
            Toggle("开考前朗读考生须知", _settings.NoticeEnabled, v => _settings.NoticeEnabled = v, "开考铃前自动朗读"),
            Number("须知提前多少秒朗读", _settings.NoticeLeadSeconds, v => _settings.NoticeLeadSeconds = v, "请留足朗读时间", 10, 600),
            Input("考生须知内容", _settings.NoticeText, v => _settings.NoticeText = v, "可使用文案变量", true)));

        // === 4. 看板与大屏 ===
        root.Children.Add(Card("board", "考场信息与看板外观", false, false,
            Input("考试名称", _settings.ExamTitle, v => _settings.ExamTitle = v, "例如：高二年级第 8 周周测"),
            Input("考场", _settings.ExamRoom, v => _settings.ExamRoom = v, "例如：高二（2）班 · 第 3 考场"),
            Input("监考老师", _settings.Invigilator, v => _settings.Invigilator = v, "显示在看板侧栏"),
            Input("考前寄语", _settings.Motto, v => _settings.Motto = v, "显示在科目下方"),
            Input("考场守则（轮播）", _settings.RulesText, v => _settings.RulesText = v, "每行一条，每 8 秒轮播", true),
            Input("校名", _settings.SchoolName, v => _settings.SchoolName = v, "显示在看板顶部"),
            Input("校训", _settings.SchoolMotto, v => _settings.SchoolMotto = v, "显示在看板底部"),
            FileInput("校徽（水印）", _settings.LogoPath, v => _settings.LogoPath = v, "图片文件", ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif"], "留空不显示"),
            FileInput("看板背景图", _settings.BackgroundPath, v => _settings.BackgroundPath = v, "图片文件", ["*.png", "*.jpg", "*.jpeg", "*.webp"], "留空使用默认背景"),
            Combo("看板主题", ["深色", "浅色", "高对比", "护眼"], ["dark", "light", "contrast", "eye"], _settings.Theme, v => _settings.Theme = v, "看板内按 T 键临时切换"),
            Combo("时钟样式", ["数字", "模拟表盘 + 扇形进度", "数字 + 表盘"], ["digital", "analog", "both"], _settings.ClockStyle, v => _settings.ClockStyle = v, "看板内按 A 键切换"),
            Toggle("投影仪版式（教室后排可读）", _settings.ProjectorMode, v => _settings.ProjectorMode = v, "按 P 键切换"),
            Toggle("触控版式", _settings.TouchMode, v => _settings.TouchMode = v, "更大按钮与滑动手势"),
            Toggle("防烧屏微漂移", _settings.AntiBurnIn, v => _settings.AntiBurnIn = v, "极缓慢漂移几个像素"),
            Decimal("字号缩放", _settings.FontScale, v => _settings.FontScale = v, "0.7—1.8", 0.7, 1.8),
            Number("黄色预警（距结束几分钟）", _settings.WarnMinutes, v => _settings.WarnMinutes = v, "0 关闭", 0, 600),
            Number("红色警示（距结束几分钟）", _settings.DangerMinutes, v => _settings.DangerMinutes = v, "0 关闭", 0, 600),
            Input("主色（正常）", _settings.ColorNormal, v => _settings.ColorNormal = v, "#RRGGBB", false, ValidateColor),
            Input("预警色", _settings.ColorWarn, v => _settings.ColorWarn = v, "#RRGGBB", false, ValidateColor),
            Input("警示色", _settings.ColorDanger, v => _settings.ColorDanger = v, "#RRGGBB", false, ValidateColor),
            ModulePicker(),
            ScreenPicker("主看板显示在", _settings.DisplayIndex, v => _settings.DisplayIndex = v, "0 表示由浏览器决定"),
            ScreenPicker("第二块看板显示在", _settings.SecondDisplayIndex, v => _settings.SecondDisplayIndex = v, "0 表示不开启"),
            Combo("第二块看板布局", ["超大时钟", "完整看板", "考场守则"], ["clock", "full", "rules"], _settings.SecondLayout, v => _settings.SecondLayout = v, "副屏布局"),
            Toggle("每场结束自动保存看板截图", _settings.ArchiveScreenshot, v => _settings.ArchiveScreenshot = v, "保存在 Archive 文件夹")));

        root.Children.Add(Card("board", "考场查询与导航页（/lookup）", false, false,
            Help("适合考前在走廊大屏或触控一体机打开：输入学号或姓名即可查到考场、座位高亮图与步行路线。"),
            FileInput("座位表文件（CSV / Excel）", _settings.SeatDirectoryPath, v => _settings.SeatDirectoryPath = v, "表格文件", ["*.csv", "*.xlsx"], "表头：学号,姓名,考场,座位,班级,路线,科目"),
            Input("内联座位表数据（可选，CSV 格式）", _settings.SeatDirectoryData, v => _settings.SeatDirectoryData = v, "20260101,张三,第1考场,05,高二(1)班,A栋2楼东侧", true),
            Input("考场路线指引", _settings.RoomRoutes, v => _settings.RoomRoutes = v, "每行一条：第1考场=教学楼A栋2楼东侧第1间，大厅右转上楼", true),
            Toggle("查询结果姓名脱敏（如 张*明）", _settings.LookupMaskName, v => _settings.LookupMaskName = v, "保护考生隐私"),
            Buttons(("打开考场查询页", () => { _engine.OpenPage("lookup"); return Task.CompletedTask; }),
                    ("下载座位表 CSV 模板", SaveSeatTemplateAsync))));

        root.Children.Add(Card("board", "全校考场总览大屏（/overview）", true, false,
            Help("教务处视图：自动汇总本机与局域网各考场状态（未开始 / 进行中 / 已暂停 / 已结束 / 异常 / 离线）。"),
            Input("对等考场地址列表", _settings.OverviewPeers, v => _settings.OverviewPeers = v, "每行一个：第2考场=http://192.168.1.102:45763（对方需开启局域网只读）", true),
            PinInput("外部上报口令（可选）", () => _settings.OverviewToken, v => _settings.OverviewToken = v, "POST /api/overview/report 时通过 X-Overview-Token 校验；PBKDF2 哈希存储"),
            Buttons(("打开全校总览大屏", () => { _engine.OpenPage("overview"); return Task.CompletedTask; }))));

        // === 5. 铃声与语音 ===
        root.Children.Add(Card("audio", "铃声、语音与最后倒计时音效", false, false,
            Combo("铃声风格", ["清脆三音", "学校电铃", "柔和钟琴"], ["chime", "school", "soft"], _settings.BellStyle, v => _settings.BellStyle = v, "仅影响内置铃声"),
            Number("铃声重复次数", _settings.BellRepeat, v => _settings.BellRepeat = v, "1—3 次", 1, 3),
            Number("自定义铃声最长时长（秒，0=不裁剪）", _settings.BellMaxSeconds, v => _settings.BellMaxSeconds = v, "WAV 自动裁剪并淡出", 0, 120),
            Decimal("淡入淡出（秒）", _settings.BellFadeSeconds, v => _settings.BellFadeSeconds = v, "仅 16 位 WAV", 0, 10),
            FileInput("预备铃声", _settings.PrebellBellPath, v => _settings.PrebellBellPath = v, "音频文件", ["*.wav", "*.mp3", "*.flac", "*.ogg"], "留空使用内置铃声"),
            FileInput("开考铃声", _settings.StartBellPath, v => _settings.StartBellPath = v, "音频文件", ["*.wav", "*.mp3", "*.flac", "*.ogg"], "留空使用内置铃声"),
            FileInput("结束铃声", _settings.EndBellPath, v => _settings.EndBellPath = v, "音频文件", ["*.wav", "*.mp3", "*.flac", "*.ogg"], "留空使用内置铃声"),
            Volume("铃声音量", _settings.BellVolume, v => _settings.BellVolume = v),
            Buttons(("试听预备铃", () => _bells.PlayAsync(BellKind.Prebell, CancellationToken.None)),
                    ("试听开考铃", () => _bells.PlayAsync(BellKind.Start, CancellationToken.None)),
                    ("试听结束铃", () => _bells.PlayAsync(BellKind.End, CancellationToken.None)),
                    ("停止声音", () => { _engine.StopAllSound(); return Task.CompletedTask; }))));

        root.Children.Add(Card("audio", "最后 X 秒氛围音效（心跳 / 滴答）", false, false,
            Number("最后多少秒启用（0=关闭）", _settings.FinalTickSeconds, v => _settings.FinalTickSeconds = v, "在考试结束前最后 X 秒播放轻微节奏音效，主铃声播放时自动避让", 0, 120),
            Combo("音效风格", ["轻微滴答", "柔和心跳", "心跳 + 滴答"], ["tick", "heartbeat", "both"], _settings.FinalTickStyle, v => _settings.FinalTickStyle = v, "建议周测使用较低音量以免造成紧张"),
            Volume("最后音效音量", _settings.FinalTickVolume, v => _settings.FinalTickVolume = v),
            Buttons(("试听当前音效", () => _bells.PlayTickAsync(_settings.FinalTickStyle, _settings.FinalTickVolume, CancellationToken.None)))));

        root.Children.Add(Card("audio", "语音播报引擎（内置 EdgeTTS / ClassIsland / 系统 SAPI）", false, false,
            Toggle("启用语音播报", _settings.SpeechEnabled, v => _settings.SpeechEnabled = v, "关闭后只显示横幅"),
            Combo("语音引擎", ["内置 EdgeTTS（微软在线语音，推荐）", "ClassIsland 语音服务（跟随宿主语音设置）", "独立语音（Windows SAPI 本地声线）"], ["edge", "classisland", "sapi"], _settings.SpeechEngine,
                v => { _settings.SpeechEngine = v; _toast.Text = v == "edge" ? "已切换为内置 EdgeTTS：不依赖宿主语音设置，可直接试听" : v == "sapi" ? "已切换为 Windows SAPI 独立语音" : "已切换为 ClassIsland 语音服务（引擎由宿主「设置 → 语音」决定）"; },
                "内置 EdgeTTS 直接连接微软 Edge 在线语音，不受 ClassIsland 当前所选语音引擎限制；断网时自动降级。"),
            EdgeVoicePicker(),
            Toggle("EdgeTTS 失败时自动降级", _settings.EdgeFallback, v => _settings.EdgeFallback = v, "断网 / 被拦截时，改用 ClassIsland 语音服务，再退到 Windows SAPI；已合成过的句子（含最后倒计时数字）有本地缓存，断网也能播"),
            VoicePicker(),
            Number("语速（-10 到 10）", _settings.SpeechRate, v => _settings.SpeechRate = v, "EdgeTTS 与 SAPI 生效（EdgeTTS 每档 ±5%）", -10, 10),
            Number("语音音量（0—100）", _settings.SpeechVolume, v => _settings.SpeechVolume = v, "EdgeTTS 与 SAPI 生效", 0, 100),
            Buttons(("🔊 试听语音", TestSpeechAsync),
                    ("停止声音", () => { _engine.StopAllSound(); SpeechControl.Clear(); return Task.CompletedTask; })),
            Help("试听会真实合成并播放；失败时这里会显示具体原因（例如无法联网），正式播报则会按上面的开关自动降级。")));

        // === 6. 安全与联动 ===
        root.Children.Add(Card("security", "PIN 与口令（PBKDF2-SHA256 + 随机盐）", false, false,
            Help("所有 PIN 与确认码均使用 PBKDF2-HMAC-SHA256（120,000 次迭代 + 16 字节随机盐）存储，配置文件中不再保存任何明文。输入新值点「保存」即可更新，留空保持不变。"),
            PinInput("监考员 PIN（停止 PIN）", () => _settings.StopPin, v => _settings.StopPin = v, "短延时、滚动通知、试题更正、事件记录、页码更新"),
            PinInput("教务 PIN", () => _settings.AcademicPin, v => _settings.AcademicPin = v, "留空沿用监考员 PIN；终止 / 暂停 / 恢复 / 提前结束 / 长延时"),
            PinInput("管理员 PIN", () => _settings.AdminPin, v => _settings.AdminPin = v, "留空沿用教务 PIN；解锁设置页、回滚设置、退出 ClassIsland、导入配置"),
            PinInput("手机遥控 PIN（至少 4 位）", () => _settings.RemotePin, v => _settings.RemotePin = v, "手机遥控页独立口令", minLen: 4),
            Number("超长延时阈值（分钟）", _settings.ExtendConfirmMinutes, v => _settings.ExtendConfirmMinutes = v, "超过此值需教务 PIN + 二次确认码", 1, 180),
            PinInput("固定延时确认码（可选）", () => _settings.ExtendConfirmCode, v => _settings.ExtendConfirmCode = v, "留空时每次生成一次性确认码"),
            SecretInput("配置签名口令", () => _settings.SignPassphrase, v => _settings.SignPassphrase = PinCrypto.ProtectSignPassphrase(v), "以 PBKDF2 派生密钥形式存储，不落盘明文"),
            Toggle("考试期间锁定设置页", _settings.LockSettingsDuringExam, v => _settings.LockSettingsDuringExam = v, "需管理员 PIN 临时解锁 10 分钟")));

        root.Children.Add(Card("security", "浏览器、网络与手机遥控", false, false,
            Combo("看板浏览器", ["自动（Edge→Chrome）", "Edge", "Chrome", "系统默认"], ["auto", "edge", "chrome", "default"], _settings.Browser, v => _settings.Browser = v, "自动全屏建议 Edge / Chrome"),
            Toggle("自动打开看板", _settings.AutoOpenBrowser, v => _settings.AutoOpenBrowser = v, "启用考试模式时自动打开"),
            Toggle("全屏应用窗口打开", _settings.AutoFullscreen, v => _settings.AutoFullscreen = v, "网页内也可按 F 全屏"),
            Toggle("展台（Kiosk）模式", _settings.BrowserKiosk, v => _settings.BrowserKiosk = v, "更严格的全屏"),
            Toggle("看板窗口关闭后自动重开", _settings.ReopenBrowser, v => _settings.ReopenBrowser = v, "无人值守自恢复"),
            Number("本地网页端口", _settings.Port, v => _settings.Port = v, "占用时自动顺延 9 个端口", 1024, 65535),
            Toggle("允许局域网只读查看", _settings.AllowLan, v => _settings.AllowLan = v, "同网段投影仪 / 平板 / 走廊屏可查看"),
            Toggle("使用 HTTPS（本地自签名证书）", _settings.UseHttps, v => _settings.UseHttps = v, "局域网访问建议开启"),
            Toggle("启用手机遥控", _settings.RemoteEnabled, v => _settings.RemoteEnabled = v, "扫码进入 /remote，连续输错 5 次锁定 60 秒")));

        root.Children.Add(Card("security", "免打扰与系统联动", true, false,
            Toggle("考试期间屏蔽其他 ClassIsland 提醒", _settings.SuppressOtherNotifications, v => _settings.SuppressOtherNotifications = v, "本插件提醒不受影响"),
            Toggle("考前准备阶段也屏蔽", _settings.SuppressDuringArmed, v => _settings.SuppressDuringArmed = v, "关闭后仅在考试进行中与暂停时屏蔽"),
            Input("免打扰白名单（提醒来源 ID）", _settings.DndAllowList, v => _settings.DndAllowList = v, "每行或逗号分隔 GUID", true),
            Toggle("阻止系统休眠与屏保", _settings.PreventSleep, v => _settings.PreventSleep = v, "结束后自动恢复"),
            Toggle("压低其他应用声音", _settings.DuckOtherAudio, v => _settings.DuckOtherAudio = v, "仅 Windows"),
            Number("其他应用保留音量（%）", _settings.DuckPercent, v => _settings.DuckPercent = v, "0 为完全静音", 0, 100),
            Toggle("关闭 Windows 弹窗通知", _settings.SuppressToasts, v => _settings.SuppressToasts = v, "仅 Windows"),
            Toggle("考试期间退出 ClassIsland 需要 PIN", _settings.GuardExit, v => _settings.GuardExit = v, "需先设置 PIN")));

        // === 7. 统计与报告 ===
        root.Children.Add(Card("reports", "考试统计与自定义事件分类", false, false,
            _stats,
            Label("事件分类统计（含自定义类型）"), _incidentStats,
            Input("自定义考场事件类型", _settings.CustomIncidentTypes, v => _settings.CustomIncidentTypes = v,
                "用逗号或换行分隔，例如：身体不适,听力故障,加发草稿纸,空调异常；会自动合并到看板与遥控页的事件下拉框并分别统计", true),
            Input("学期开始日期", _settings.SemesterStart, v => _settings.SemesterStart = v, "yyyy-MM-dd；留空统计最近 180 天", false, ValidateDate),
            Input("学期结束日期", _settings.SemesterEnd, v => _settings.SemesterEnd = v, "yyyy-MM-dd；到达后可自动生成学期报告", false, ValidateDate)));

        root.Children.Add(Card("reports", "学期报告自动生成与邮件发送", false, false,
            Toggle("学期末自动生成学期报告", _settings.AutoSemesterReport, v => _settings.AutoSemesterReport = v, "到达「学期结束日期」后空闲时自动生成到 Reports/；配置了 SMTP 时同时发送邮件"),
            Input("SMTP 服务器", _settings.SmtpHost, v => _settings.SmtpHost = v, "例如 smtp.qq.com / smtp.163.com"),
            Number("SMTP 端口", _settings.SmtpPort, v => _settings.SmtpPort = v, "常见 587 / 465 / 25", 1, 65535),
            Toggle("启用 SSL / TLS", _settings.SmtpSsl, v => _settings.SmtpSsl = v, "推荐开启"),
            Input("SMTP 用户名", _settings.SmtpUser, v => _settings.SmtpUser = v, "通常为邮箱地址"),
            SecretInput("SMTP 密码 / 授权码", () => _settings.SmtpPassword, v => _settings.SmtpPassword = PinCrypto.ProtectSecret(v), "使用本机密钥 AES-256-GCM 加密存储"),
            Input("发件人邮箱", _settings.SmtpFrom, v => _settings.SmtpFrom = v, "留空沿用 SMTP 用户名"),
            Input("收件人邮箱", _settings.SmtpTo, v => _settings.SmtpTo = v, "多个收件人用逗号分隔"),
            Buttons(("立即导出学期报告…", ExportSemesterAsync),
                    ("在浏览器预览学期报告", () => { _engine.OpenPage("api/report/semester"); return Task.CompletedTask; }),
                    ("发送学期报告邮件", async () => { _toast.Text = await _semesterReports.SendEmailAsync(); }),
                    ("打开报告目录", () => OpenFolder(_semesterReports.ReportFolder)))));

        root.Children.Add(Card("reports", "历史记录、复盘报告与年度回顾", false, false,
            Input("搜索历史（科目 / 名称 / 考场）", _histQuery, v => _histQuery = v, "输入后点「查询」"),
            Combo("结果筛选", ["全部", "正常结束", "提前结束", "手动终止", "课表移除", "演练"], ["全部", "正常结束", "提前结束", "手动终止", "课表移除", "演练"], _histResult, v => _histResult = v, "按结果筛选"),
            Buttons(("查询", () => { RefreshHistory(); return Task.CompletedTask; }),
                    ("导出 CSV…", () => ExportHistoryAsync("csv")),
                    ("导出 Excel…", () => ExportHistoryAsync("xlsx")),
                    ("监考记录单（Word）…", () => ExportReportAsync("docx")),
                    ("监考记录单（打印版）…", () => ExportReportAsync("html"))),
            Buttons(("导出最近一场复盘报告…", ExportRetroAsync),
                    ("预览复盘报告", () => { _engine.OpenPage("api/report/retrospective?i=-1"); return Task.CompletedTask; }),
                    ("打开年度考试回顾", () => { _engine.OpenPage("annual"); return Task.CompletedTask; }),
                    ("导出年度回顾 HTML…", ExportAnnualAsync)),
            _history));

        // === 8. 运维与回滚 ===
        var presetButtons = ExamPresets.Names.Select(name => ($"应用「{name}」", (Func<Task>)(() =>
        {
            ExamPresets.Apply(_settings, name);
            _store.Flush($"应用预设：{name}");
            Rebuild();
            return Task.CompletedTask;
        }))).ToArray();
        root.Children.Add(Card("ops", "一键预设与配置导入导出", false, false,
            Help("预设只修改关键词、提醒时间点、预备铃与铃声风格等；每次修改都会记入下方「设置变更历史」。"),
            Buttons(presetButtons),
            Buttons(("导出配置（带签名）…", ExportAsync), ("导入配置…", ImportAsync), ("恢复默认设置", ResetAsync))));

        _revCombo = new ComboBox { MinWidth = 360 };
        _revCombo.SelectionChanged += (_, _) => ShowRevisionDiff();
        root.Children.Add(Card("ops", "设置变更历史与一键回滚", false, false,
            Help("自动保存最近 50 次设置快照（敏感字段在差异中自动脱敏）。选择任意历史版本可对比差异并一键回滚。"),
            _revCombo,
            Buttons(("刷新历史版本", () => { RefreshRevisions(); return Task.CompletedTask; }),
                    ("对比与当前配置的差异", () => { ShowRevisionDiff(vsCurrent: true); return Task.CompletedTask; }),
                    ("一键回滚到所选版本", RollbackAsync)),
            _diffView));

        root.Children.Add(Card("ops", "日志查看器、归档与审计", true, false,
            Toggle("写入日志文件", _settings.LogToFile, v => _settings.LogToFile = v, "保存在配置目录 Logs 下"),
            Number("日志保留天数", _settings.KeepLogDays, v => _settings.KeepLogDays = v, "1—365", 1, 365),
            Number("日志归档天数", _settings.ArchiveLogDays, v => _settings.ArchiveLogDays = v, "超过天数的日志按月压缩", 1, 365),
            SecretInput("日志归档密码（可选）", () => _settings.LogArchivePassword, v => _settings.LogArchivePassword = PinCrypto.ProtectSecret(v), "AES-256-GCM 加密为 .zip.enc；口令本身加密存储"),
            Combo("级别", ["全部", "警告以上", "仅错误"], ["全部", "WARN", "ERROR"], _logLevel, v => _logLevel = v, "按级别过滤"),
            Input("搜索日志", _logQuery, v => _logQuery = v, "输入关键字后点「刷新日志」"),
            Buttons(("刷新日志", () => { RefreshLogView(); return Task.CompletedTask; }), ("上一天", () => { ShiftLogDay(-1); return Task.CompletedTask; }), ("下一天", () => { ShiftLogDay(1); return Task.CompletedTask; }),
                    ("立即归档旧日志", ArchiveNow), ("解密归档…", DecryptArchiveAsync),
                    ("打开日志目录", () => OpenFolder(_engine.LogFolder)), ("打开配置目录", () => OpenFolder(_store.ConfigFolder))),
            _logView,
            Buttons(("校验审计日志", () => { var r = _engine.VerifyAudit(); _toast.Text = (r.Ok ? "✔ " : "✖ ") + r.Message; return Task.CompletedTask; }),
                    ("查看最近审计记录", () => { _logView.Text = string.Join(Environment.NewLine, _engine.AuditTail(80)); return Task.CompletedTask; }))));

        root.Children.Add(Card("ops", "调试：模拟某天", true, false,
            Input("模拟的日期时间", _simText, v => _simText = v, "yyyy-MM-dd HH:mm:ss", false, v => DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? null : "日期时间格式不正确"),
            Buttons(("开始模拟", () => { _engine.StartSimulation(DateTime.Parse(_simText, CultureInfo.InvariantCulture)); return Task.CompletedTask; }),
                    ("结束模拟", () => { _engine.StopSimulation(); return Task.CompletedTask; }))));

        root.Children.Add(Card("ops", "环境自检、诊断与更新", false, false,
            Buttons(("运行环境自检", () => { RunCheck(); return Task.CompletedTask; }),
                    ("导出诊断包…", ExportDiagnosticsAsync), ("检查更新", CheckUpdateAsync)),
            Toggle("自动检查更新", _settings.CheckUpdates, v => _settings.CheckUpdates = v, "仅在空闲时访问 GitHub Releases"),
            _updateState, _checkResult));

        RefreshRevisions();
    }

    private void ApplyPageFilter()
    {
        var query = (_searchBox?.Text ?? "").Trim();
        var searching = query.Length > 0;
        var active = NavItems.FirstOrDefault(x => x.Id == _activePage) ?? NavItems[0];
        _pageHeading.Text = searching ? $"🔍 搜索结果：「{query}」" : $"{active.Icon}  {active.Label}";

        foreach (var kv in _navButtons)
        {
            var on = !searching && kv.Key == _activePage;
            kv.Value.Background = on ? new SolidColorBrush(Color.FromArgb(55, 79, 191, 159)) : Brushes.Transparent;
            kv.Value.FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal;
        }

        foreach (var card in _cards)
        {
            if (!searching)
            {
                card.Root.IsVisible = card.Page == _activePage;
                foreach (var child in card.Body.Children.Skip(1)) child.IsVisible = true;
                continue;
            }
            var titleHit = card.Title.Contains(query, StringComparison.OrdinalIgnoreCase);
            var visible = 0;
            foreach (var child in card.Body.Children.Skip(1))
            {
                if (child.Tag is string text)
                {
                    var show = titleHit || text.Contains(query, StringComparison.OrdinalIgnoreCase);
                    child.IsVisible = show;
                    if (show) visible++;
                }
                else child.IsVisible = titleHit;
            }
            card.Root.IsVisible = titleHit || visible > 0;
            if (card.Expander is not null) card.Expander.IsExpanded = titleHit || visible > 0;
        }
    }

    // ───────────────────────── 变更历史与回滚 ─────────────────────────

    private void RefreshRevisions()
    {
        if (_revCombo is null) return;
        _revisions = _store.History.List().ToList();
        _revCombo.ItemsSource = _revisions.Count == 0
            ? new[] { "暂无设置变更记录" }
            : _revisions.Select(r => $"{r.At:yyyy-MM-dd HH:mm:ss} · {r.Reason}（{r.ChangedCount} 项）").ToArray();
        _revCombo.SelectedIndex = 0;
        ShowRevisionDiff();
    }

    private void ShowRevisionDiff(bool vsCurrent = false)
    {
        if (_revCombo is null || _revisions.Count == 0 || _revCombo.SelectedIndex < 0 || _revCombo.SelectedIndex >= _revisions.Count)
        { _diffView.Text = "暂无差异可显示。修改任意设置后将自动生成快照。"; return; }
        var rev = _revisions[_revCombo.SelectedIndex];
        var diffs = vsCurrent ? _store.History.DiffAgainstCurrent(rev.Id, _settings) : rev.Diffs;
        var head = vsCurrent ? $"当前配置 → 回滚至 {rev.Id} 将变更 {diffs.Count} 项：" : $"版本 {rev.Id}（{rev.Reason}）共变更 {diffs.Count} 项：";
        _diffView.Text = head + Environment.NewLine + (diffs.Count == 0 ? "（无差异）" : string.Join(Environment.NewLine, diffs.Select(d => $"• {d.Key}:  {d.OldValue}  →  {d.NewValue}")));
    }

    private Task RollbackAsync()
    {
        if (!RequireAdmin("回滚设置")) return Task.CompletedTask;
        if (_revCombo is null || _revisions.Count == 0 || _revCombo.SelectedIndex < 0 || _revCombo.SelectedIndex >= _revisions.Count)
        { _toast.Text = "请先选择要回滚的历史版本"; return Task.CompletedTask; }
        var rev = _revisions[_revCombo.SelectedIndex];
        if (!_store.Rollback(rev.Id)) { _toast.Text = "回滚失败：快照文件不存在"; return Task.CompletedTask; }
        _audit.Write("设置页", "回滚设置", rev.Id);
        _engine.TriggerScheduleReload("回滚设置");
        Rebuild();
        _toast.Text = $"已回滚到 {rev.At:yyyy-MM-dd HH:mm:ss}（{rev.Reason}）";
        return Task.CompletedTask;
    }

    // ───────────────────────── 向导与锁定 ─────────────────────────

    private void RenderWizard()
    {
        _wizardBody.Children.Clear();
        _wizardBody.Children.Add(Label($"第 {_wizardStep + 1} / 3 步"));
        switch (_wizardStep)
        {
            case 0:
                _wizardBody.Children.Add(Help("选一个最接近你场景的预设，之后都可以单独调整。"));
                _wizardBody.Children.Add(Buttons(ExamPresets.Names.Select(n => ($"套用「{n}」", (Func<Task>)(() => { ExamPresets.Apply(_settings, n); _toast.Text = $"已套用预设：{n}"; return Task.CompletedTask; }))).ToArray()));
                _wizardBody.Children.Add(Input("考试识别关键词", _settings.Keywords, v => _settings.Keywords = v, "例如：周测,月考"));
                break;
            case 1:
                _wizardBody.Children.Add(Input("考前提醒时间点（分钟）", _settings.BeforeMinutes, v => _settings.BeforeMinutes = v, "例如：10,5,3,1", false, ValidateMinutes));
                _wizardBody.Children.Add(Input("考试中提醒时间点（距结束，分钟）", _settings.DuringMinutes, v => _settings.DuringMinutes = v, "例如：60,30,15,5", false, ValidateMinutes));
                _wizardBody.Children.Add(Number("预备铃（开考前几分钟，0=关闭）", _settings.PrebellMinutes, v => _settings.PrebellMinutes = v, "如开考前 2 分钟", 0, 60));
                break;
            default:
                _wizardBody.Children.Add(Help("最后测试一下声音和横幅是否正常。"));
                _wizardBody.Children.Add(Buttons(("试听开考铃", () => _bells.PlayAsync(BellKind.Start, CancellationToken.None)), ("试听结束铃", () => _bells.PlayAsync(BellKind.End, CancellationToken.None)),
                    ("测试横幅与语音", () => _engine.SendTestAsync("before")), ("停止声音", () => { _engine.StopAllSound(); return Task.CompletedTask; })));
                break;
        }
        _wizardBody.Children.Add(Buttons(
            ("上一步", () => { if (_wizardStep > 0) { _wizardStep--; RenderWizard(); } return Task.CompletedTask; }),
            (_wizardStep < 2 ? "下一步" : "完成向导", () => { if (_wizardStep < 2) { _wizardStep++; RenderWizard(); } else { _settings.SetupDone = true; _store.Flush("完成首次向导"); Rebuild(); } return Task.CompletedTask; }),
            ("跳过向导", () => { _settings.SetupDone = true; _store.Flush("跳过首次向导"); Rebuild(); return Task.CompletedTask; })));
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
        return new StackPanel { Spacing = 8, IsVisible = false, Children = { _lockState, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { pin, button } } } };
    }

    private bool RequireAdmin(string action)
    {
        if (AdminOk) return true;
        _toast.Text = $"「{action}」需要管理员权限：请先在页面顶部输入管理员 PIN 解锁。";
        return false;
    }

    // ───────────────────────── 校验器 ─────────────────────────

    private static string? ValidateMinutes(string v) => v.Length == 0 || Parsing.Minutes(v).Count > 0 ? null : "请输入以逗号分隔的分钟数，例如 10,5,1";
    private static string? ValidateColor(string v) => v.Length == 0 || System.Text.RegularExpressions.Regex.IsMatch(v, "^#[0-9a-fA-F]{6}$") ? null : "颜色格式应为 #RRGGBB";
    private static string? ValidateDate(string v) => v.Length == 0 || DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? null : "日期格式应为 yyyy-MM-dd";
    private static string? ValidateManual(string v) { var e = new List<string>(); Parsing.ManualExams(v, e); return e.Count == 0 ? null : $"有 {e.Count} 行无法解析：{e[0]}"; }
    private static string? ValidateSplitRules(string v) { var e = new List<string>(); Parsing.SplitRules(v, e); return e.Count == 0 ? null : $"有 {e.Count} 行无法解析：{e[0]}"; }
    private static string? ValidateRules(string v) { var e = new List<string>(); RuleEngine.Parse(v, e); return e.Count == 0 ? null : $"有 {e.Count} 行无法解析：{e[0]}"; }
    private static string? ValidateExamDays(string v) { var bad = Parsing.Lines(v).Count(l => !Parsing.ExamDays(l).Any()); return bad == 0 ? null : $"有 {bad} 行格式不对，应为「2026-06-20 期末考试」"; }

    // ───────────────────────── 刷新与导入导出 ─────────────────────────

    private void Refresh()
    {
        _countdown.Text = _engine.CountdownText;
        _status.Text = _engine.StatusText;
        _watcherText.Text = _engine.WatcherSummary;
        var today = _engine.TodayExams;
        _today.Text = today.Count == 0 ? "今天课表中没有识别到考试" : string.Join(Environment.NewLine,
            today.Select(x => $"{x.Start:HH:mm}—{x.End:HH:mm}  {x.Subject}" + (x.Room.Length > 0 ? $"  @{x.Room}" : "") + (x.SplitCount > 1 ? $"  [拆分 {x.SplitIndex}/{x.SplitCount}]" : "")));
        _log.Text = string.Join(Environment.NewLine, _engine.Events.TakeLast(8).Reverse());
        _confirmCode.Text = _engine.PendingConfirm is { Length: > 0 } code ? $"延时二次确认码：{code}（2 分钟内有效）" : "";

        var conflicts = _engine.Conflicts;
        _kpiState.Text = _engine.IsPaused ? "已暂停" : _engine.HasSession ? "运行中" : "空闲";
        _kpiToday.Text = $"{today.Count} 场";
        _kpiParity.Text = _engine.WeekParityText;
        _kpiConflict.Text = conflicts.Count == 0 ? "0" : $"{conflicts.Count} 处";
        _kpiConflict.Foreground = conflicts.Count == 0 ? Brushes.MediumSeaGreen : Brushes.OrangeRed;
        if (_conflictBanner is not null)
        {
            _conflictBanner.IsVisible = conflicts.Count > 0;
            _conflictText.Text = conflicts.Count == 0 ? "" : "⚠ 检测到考试排程冲突：" + Environment.NewLine + string.Join(Environment.NewLine, conflicts.Take(5).Select(c => "• " + c.Message));
        }

        if (_tick++ % 10 == 0) RefreshHistory();
        if (_planDirty)
        {
            _planDirty = false;
            _plan.Text = _engine.PreviewPlan();
            UpdateParityPanel();
        }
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

    private void UpdateParityPanel()
    {
        try
        {
            var p = _engine.ParityNow;
            _parityLine.Text = $"今天所在周：{(p.Parity == "odd" ? "单周" : "双周")}" + (p.WeekNo is { } n ? $" · 第 {n} 周" : "") + $"　依据：{p.SourceText}"
                               + (p.Reliable ? "" : "　⚠ 尚未校准，可能与学校实际相反") + (p.Note.Length > 0 ? Environment.NewLine + p.Note : "");
            _weeklySummary.Text = WeeklyPlanner.Summarize(WeeklyPlanner.Load(_settings));
        }
        catch (Exception ex) { _parityLine.Text = "读取单双周状态失败：" + ex.Message; }
    }

    private void RefreshHistory()
    {
        var list = _journal.Query(_histQuery, _histResult);
        _history.Text = list.Count == 0 ? "没有符合条件的记录" : string.Join(Environment.NewLine,
            list.Take(12).Select(h => $"{h.Start:MM-dd HH:mm}  {h.Subject}  ·  {h.Result}" + (h.ExtendedMinutes > 0 ? $"（延时 {h.ExtendedMinutes}m）" : "") + (h.PauseCount > 0 ? $"（暂停 {h.PauseCount} 次）" : "") + $"  ·  提醒 {h.RemindersFired}" + (h.Incidents.Count > 0 ? $"  ·  事件 {h.Incidents.Count}" : "")))
            + (list.Count > 12 ? $"{Environment.NewLine}… 共 {list.Count} 条" : "");
        var st = _engine.Stats();
        _stats.Text = $"{st.Since:yyyy-MM-dd} 起共 {st.Count} 场 · 平均 {st.AvgMinutes:0} 分 · 准点率 {st.OnTimeRate:P0} · 延时 {st.ExtendedCount} · 暂停 {st.PausedExams} · 终止 {st.TerminatedCount} · 提前结束 {st.EarlyCount}"
            + Environment.NewLine + $"送达率：铃声 {st.BellRate:P0}（{st.BellOk}/{st.BellOk + st.BellFail}）· 横幅 {st.BannerRate:P0}（{st.BannerOk}/{st.BannerOk + st.BannerFail}）";
        _incidentStats.Text = st.IncidentByType.Count == 0 ? "暂无考场事件记录"
            : string.Join("　·　", st.IncidentByType.OrderByDescending(x => x.Value).Select(x => $"{x.Key} {x.Value}"));
    }

    private async Task ImportScheduleAsync(bool replace)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "批量导入考试安排（Excel / CSV）", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("表格文件") { Patterns = ["*.xlsx", "*.csv"] }]
        });
        if (files.Count == 0) return;
        var res = ScheduleImporter.ImportFile(files[0].Path.LocalPath);
        if (res.Imported > 0)
        {
            _settings.ManualExams = ScheduleImporter.Merge(_settings.ManualExams, res.Lines, replace);
            _store.Flush($"批量导入考试安排（{res.Imported} 条）");
            _engine.TriggerScheduleReload("批量导入考试安排");
            Rebuild();
        }
        _toast.Text = $"导入完成：成功 {res.Imported} 条，跳过 {res.Skipped} 行" + (res.Errors.Count > 0 ? $"，失败 {res.Errors.Count} 行（{res.Errors[0]}）" : "");
    }

    private async Task SaveTemplateAsync(string fmt)
    {
        var path = await PickSaveAsync("保存考试安排导入模板", $"exam-schedule-template.{fmt}", fmt, fmt == "xlsx" ? "Excel 工作簿" : "CSV 文件");
        if (path is null) return;
        await File.WriteAllBytesAsync(path, fmt == "xlsx" ? ScheduleImporter.TemplateXlsx() : ScheduleImporter.TemplateCsv());
        _toast.Text = "模板已保存：" + path;
    }

    private async Task SaveSeatTemplateAsync()
    {
        var path = await PickSaveAsync("保存座位表模板", "exam-seats-template.csv", "csv", "CSV 文件");
        if (path is null) return;
        await File.WriteAllBytesAsync(path, SeatDirectory.TemplateCsv());
        _toast.Text = "座位表模板已保存：" + path;
    }

    private async Task ExportIcsAsync()
    {
        var path = await PickSaveAsync("导出考试日历（iCal）", $"exammode-schedule-{DateTime.Now:yyyyMMdd}.ics", "ics", "iCalendar 日历");
        if (path is null) return;
        await File.WriteAllTextAsync(path, _engine.ExportIcs(60), new UTF8Encoding(false));
        _toast.Text = "已导出未来 60 天考试日历：" + path;
    }

    private async Task ExportSemesterAsync()
    {
        var path = await PickSaveAsync("导出学期统计报告", $"semester-report-{DateTime.Now:yyyyMMdd}.html", "html", "网页报告");
        if (path is null) return;
        _semesterReports.ExportToFile(path);
        _toast.Text = "学期报告已导出：" + path;
    }

    private async Task ExportRetroAsync()
    {
        var rec = _engine.ReportSource(-1);
        if (rec is null) { _toast.Text = "还没有可复盘的考试记录"; return; }
        var path = await PickSaveAsync("导出考试复盘报告", $"复盘报告-{rec.Subject}-{rec.Start:yyyyMMdd}.html", "html", "网页报告");
        if (path is null) return;
        await File.WriteAllTextAsync(path, Reports.ToRetrospectiveHtml(rec, _settings), new UTF8Encoding(false));
        _toast.Text = "复盘报告已导出：" + path;
    }

    private async Task ExportAnnualAsync()
    {
        var y = DateTime.Now.Year;
        var path = await PickSaveAsync("导出年度考试回顾", $"exam-annual-{y}.html", "html", "网页报告");
        if (path is null) return;
        await File.WriteAllTextAsync(path, _engine.AnnualHtml(y), new UTF8Encoding(false));
        _toast.Text = "年度回顾已导出：" + path;
    }

    private void RefreshLogView()
    {
        var dates = _journal.LogDates();
        _logDate ??= dates.FirstOrDefault(DateTime.Today);
        var lines = _journal.ReadLog(_logDate.Value, _logLevel, _logQuery, 400);
        _logView.Text = $"—— {_logDate:yyyy-MM-dd}（共 {lines.Count} 行）——" + Environment.NewLine + string.Join(Environment.NewLine, lines.Select(l => l.Raw));
    }

    private void ShiftLogDay(int delta) { _logDate = (_logDate ?? DateTime.Today).AddDays(delta); RefreshLogView(); }

    private Task ArchiveNow()
    {
        var n = LogArchive.ArchiveOld(_engine.LogFolder, _settings.ArchiveLogDays, PinCrypto.UnprotectSecret(_settings.LogArchivePassword));
        _toast.Text = n == 0 ? "没有需要归档的旧日志" : $"已归档 {n} 个日志文件到 Logs/archive";
        return Task.CompletedTask;
    }

    private async Task DecryptArchiveAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "选择加密归档", AllowMultiple = false, FileTypeFilter = [new FilePickerFileType("加密归档") { Patterns = ["*.enc"] }] });
        if (files.Count == 0) return;
        var output = LogArchive.DecryptFile(files[0].Path.LocalPath, PinCrypto.UnprotectSecret(_settings.LogArchivePassword));
        _toast.Text = "已解密为：" + output;
    }

    private void RunCheck()
    {
        var items = _selfCheck.Run();
        _checkResult.Text = string.Join(Environment.NewLine, items.Select(x => (x.Ok ? "✔  " : "✖  ") + x.Text));
    }

    private async Task CheckUpdateAsync() { var r = await _updates.CheckAsync(force: true); _toast.Text = r.Message; }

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
        { Title = title, SuggestedFileName = suggested, DefaultExtension = ext, FileTypeChoices = [new FilePickerFileType(kind) { Patterns = [$"*.{ext}"] }] });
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
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "导入考试模式配置", AllowMultiple = false, FileTypeFilter = [new FilePickerFileType("配置文件") { Patterns = ["*.json"] }] });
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
        _toast.Text = $"配置已导入：{result.Message}";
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
        _toast.Text = "已恢复默认设置";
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
        await File.WriteAllBytesAsync(path, format == "docx" ? Reports.ToDocx(record) : Encoding.UTF8.GetBytes(Reports.ToHtml(record)));
        _audit.Write("设置页", "导出监考记录单", $"{record.Subject} {record.Start:yyyy-MM-dd}");
        _toast.Text = "监考记录单已导出：" + path;
    }

    private async Task ExportDiagnosticsAsync()
    {
        var path = await PickSaveAsync("导出诊断包", $"ExamMode-diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.zip", "zip", "诊断包");
        if (path is null) return;
        DiagnosticPack.Create(path, _store, _journal, _selfCheck, _audit, HostCompat.Detect());
        _toast.Text = "诊断包已导出（敏感字段已脱敏）：" + path;
    }

    private async Task Safe(Func<Task> action)
    {
        try { _toast.Text = ""; await action(); Refresh(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _toast.Text = "操作失败：" + ex.Message; }
    }

    // ───────────────────────── 控件工厂 ─────────────────────────

    /// <summary>PBKDF2 加密 PIN 输入控件：从不回显哈希或明文，支持单独保存与清除。</summary>
    private Control PinInput(string label, Func<string> get, Action<string> set, string help, int minLen = 1)
    {
        var state = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        void Sync()
        {
            var has = get().Length > 0;
            state.Text = has ? "🔒 已设置（PBKDF2）" : "未设置";
            state.Foreground = has ? Brushes.MediumSeaGreen : Brushes.Gray;
        }
        Sync();
        var box = new TextBox { PasswordChar = '●', Width = 210, Watermark = "输入新 PIN（留空不变）" };
        var save = new Button { Content = "保存" };
        save.Click += (_, _) =>
        {
            var v = (box.Text ?? "").Trim();
            if (v.Length == 0) return;
            if (v.Length < minLen) { _toast.Text = $"{label}：至少需要 {minLen} 位"; return; }
            set(PinCrypto.Hash(v));
            _store.Flush($"更新 {label}");
            box.Text = "";
            Sync();
            _toast.Text = $"{label} 已使用 PBKDF2 + 随机盐加密保存";
        };
        var clear = new Button { Content = "清除" };
        clear.Click += (_, _) => { set(""); _store.Flush($"清除 {label}"); box.Text = ""; Sync(); _toast.Text = $"{label} 已清除"; };
        return Labeled(label, new WrapPanel { Children = { box, Spacer(), save, Spacer(), clear, Spacer(), state } }, help);
    }

    private Control SecretInput(string label, Func<string> get, Action<string> setProtected, string help)
    {
        var state = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        void Sync()
        {
            var has = get().Length > 0;
            state.Text = has ? "🔒 已加密存储" : "未设置";
            state.Foreground = has ? Brushes.MediumSeaGreen : Brushes.Gray;
        }
        Sync();
        var box = new TextBox { PasswordChar = '●', Width = 210, Watermark = "输入新口令（留空不变）" };
        var save = new Button { Content = "保存" };
        save.Click += (_, _) =>
        {
            var v = box.Text ?? "";
            if (v.Length == 0) return;
            setProtected(v);
            _store.Flush($"更新 {label}");
            box.Text = "";
            Sync();
            _toast.Text = $"{label} 已加密保存";
        };
        var clear = new Button { Content = "清除" };
        clear.Click += (_, _) => { setProtected(""); _store.Flush($"清除 {label}"); box.Text = ""; Sync(); _toast.Text = $"{label} 已清除"; };
        return Labeled(label, new WrapPanel { Children = { box, Spacer(), save, Spacer(), clear, Spacer(), state } }, help);
    }

    private static Control Spacer() => new Border { Width = 8 };

    private static Control Volume(string label, float initial, Action<float> apply)
    {
        var value = new TextBlock { Text = $"音量 {Math.Round(initial * 100)}%", VerticalAlignment = VerticalAlignment.Center };
        var slider = new Slider { Minimum = 0, Maximum = 1, Value = initial, Width = 280 };
        slider.ValueChanged += (_, _) => { apply((float)slider.Value); value.Text = $"音量 {Math.Round(slider.Value * 100)}%"; };
        return Labeled(label, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { slider, value } }, "0%—100%");
    }

    private Control FileInput(string label, string value, Action<string> apply, string kind, string[] patterns, string watermark)
    {
        var box = new TextBox { Text = value, MinWidth = 320, Watermark = watermark };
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
        return Labeled(label, new WrapPanel { Children = { box, Spacer(), browse } }, "路径无效时自动回退到默认");
    }

    private Control Number(string label, int value, Action<int> apply, string help, int min = int.MinValue, int max = int.MaxValue)
    {
        var range = min == int.MinValue && max == int.MaxValue ? "" : $"（范围 {min}—{max}）";
        var box = new TextBox { Text = value.ToString(), Width = 260 };
        var error = ErrorText();
        string? Check() => !int.TryParse(box.Text, out var n) ? "请输入整数" : n < min || n > max ? $"超出范围，应为 {min}—{max}" : null;
        box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Mark(box, error, Check()); };
        box.LostFocus += (_, _) => { if (Check() is null) apply(int.Parse(box.Text!)); else _toast.Text = $"{label}：{Check()}"; };
        return Labeled(label, new StackPanel { Spacing = 4, Children = { box, error } }, help + range);
    }

    private Control Decimal(string label, double value, Action<double> apply, string help, double min, double max)
    {
        var box = new TextBox { Text = value.ToString("0.0#", CultureInfo.InvariantCulture), Width = 260 };
        var error = ErrorText();
        string? Check() => !double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? "请输入数字" : n < min || n > max ? $"超出范围，应为 {min}—{max}" : null;
        box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Mark(box, error, Check()); };
        box.LostFocus += (_, _) => { if (Check() is null) apply(double.Parse(box.Text!, CultureInfo.InvariantCulture)); else _toast.Text = $"{label}：{Check()}"; };
        return Labeled(label, new StackPanel { Spacing = 4, Children = { box, error } }, help);
    }

    private Control Input(string label, string value, Action<string> apply, string help, bool multiline = false, Func<string, string?>? validate = null)
    {
        var box = new TextBox
        {
            Text = value, MinWidth = 320, AcceptsReturn = multiline, MinHeight = multiline ? 72 : 0,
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

    private Control TemplateEditor(string label, string value, Action<string> apply, string help)
    {
        var box = new TextBox { Text = value, MinWidth = 320, AcceptsReturn = true, MinHeight = 64, TextWrapping = TextWrapping.Wrap };
        var preview = new TextBlock { Opacity = 0.75, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        void Update() { try { preview.Text = "预览：" + _engine.PreviewTemplate(box.Text ?? ""); } catch { preview.Text = ""; } }
        box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Update(); };
        box.LostFocus += (_, _) => apply(box.Text ?? "");
        var vars = new WrapPanel();
        foreach (var v in new[] { "{subject}", "{minutes}", "{seconds}", "{start}", "{end}", "{title}", "{room}", "{invigilator}", "{date}", "{weekday}", "{elapsed}", "{extended}", "{hint}" })
        {
            var b = new Button { Content = v, FontSize = 11, Padding = new Thickness(6, 2), Margin = new Thickness(0, 0, 4, 4) };
            b.Click += (_, _) =>
            {
                var text = box.Text ?? ""; var at = Math.Clamp(box.CaretIndex, 0, text.Length);
                box.Text = text.Insert(at, v); box.CaretIndex = at + v.Length; apply(box.Text); box.Focus();
            };
            vars.Children.Add(b);
        }
        Update();
        return Labeled(label, new StackPanel { Spacing = 6, Children = { box, vars, preview } }, help);
    }

    private Control ModulePicker()
    {
        var current = Parsing.Modules(_settings.Modules).ToList();
        var names = new Dictionary<string, string> { ["schedule"] = "考试时段", ["clock"] = "时间源", ["close"] = "自动收尾", ["rules"] = "考场守则", ["today"] = "今日考试", ["log"] = "运行日志" };
        var panel = new WrapPanel();
        foreach (var key in Parsing.AllModules)
        {
            var box = new CheckBox { Content = names[key], IsChecked = current.Contains(key), Margin = new Thickness(0, 0, 12, 0) };
            var k = key;
            box.IsCheckedChanged += (_, _) =>
            {
                var list = Parsing.Modules(_settings.Modules).ToList();
                if (box.IsChecked == true) { if (!list.Contains(k)) list.Add(k); } else list.Remove(k);
                _settings.Modules = string.Join(",", list);
            };
            panel.Children.Add(box);
        }
        return Labeled("看板侧栏显示的模块", panel, "顺序可在看板「更多 → 自定义看板布局」里调整");
    }

    private Control ScreenPicker(string label, int current, Action<int> apply, string help)
    {
        var screens = ScreenInfo.List();
        var names = new List<string> { "自动（不指定）" };
        names.AddRange(screens.Select(s => s.ToString()));
        var values = Enumerable.Range(0, names.Count).Select(i => i.ToString()).ToArray();
        return Combo(label, names.ToArray(), values, Math.Min(current, names.Count - 1).ToString(), v => apply(int.Parse(v)), help);
    }

    private Task CalibrateAsync(string kind)
    {
        var msg = WeeklyPlanner.CalibrateParity(_settings, _engine.NowForUi(), kind);
        _store.Flush("设置页校准单双周");
        _engine.TriggerScheduleReload("单双周已校准");
        _planDirty = true;
        _toast.Text = "✔ " + msg;
        Refresh();
        return Task.CompletedTask;
    }

    private async Task TestSpeechAsync()
    {
        _toast.Text = "正在试听……";
        var (ok, message) = await SpeechControl.TestAsync("考试即将开始，请同学们做好准备。");
        _toast.Text = (ok ? "✔ " : "✖ ") + message;
    }

    private Control EdgeVoicePicker()
    {
        var names = EdgeTts.Voices.Select(v => v.Name).ToList();
        var values = EdgeTts.Voices.Select(v => v.Id).ToList();
        if (!values.Contains(_settings.EdgeVoice)) { names.Add(_settings.EdgeVoice + "（自定义）"); values.Add(_settings.EdgeVoice); }
        return Combo("EdgeTTS 声线", names.ToArray(), values.ToArray(), _settings.EdgeVoice, v => _settings.EdgeVoice = v,
            "其他声线 ID 可在可视化工作室「设置中心 → 声音与语音」里直接填写，例如 zh-CN-YunyangNeural");
    }

    private Control VoicePicker()
    {
        var voices = SpeechControl.ListVoices();
        var names = new List<string> { "系统默认声线" }; names.AddRange(voices);
        var values = new List<string> { "" }; values.AddRange(voices);
        return Combo("SAPI 声线", names.ToArray(), values.ToArray(), _settings.SpeechVoice, v => _settings.SpeechVoice = v, voices.Length == 0 ? "未检测到 SAPI 声线" : "仅 Windows SAPI 引擎使用");
    }

    private static Control Combo(string label, string[] names, string[] values, string current, Action<string> apply, string help)
    {
        var box = new ComboBox { ItemsSource = names, SelectedIndex = Math.Max(0, Array.IndexOf(values, current)), MinWidth = 280 };
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) apply(values[box.SelectedIndex]); };
        return Labeled(label, box, help);
    }

    private static Control Toggle(string label, bool value, Action<bool> apply, string help)
    {
        var box = new CheckBox { IsChecked = value, Content = label };
        box.IsCheckedChanged += (_, _) => apply(box.IsChecked == true);
        return new StackPanel { Spacing = 4, Children = { box, Help(help) }, Tag = label + " " + help };
    }

    private static Control Labeled(string label, Control input, string help) => new StackPanel
    { Spacing = 6, Children = { new TextBlock { Text = label, FontWeight = FontWeight.SemiBold }, input, Help(help) }, Tag = label + " " + help };

    private static TextBlock ErrorText() => new() { Foreground = Brushes.OrangeRed, FontSize = 12, IsVisible = false, TextWrapping = TextWrapping.Wrap };
    private static void Mark(TextBox box, TextBlock error, string? problem) { box.BorderBrush = problem is null ? null : Brushes.OrangeRed; error.Text = problem ?? ""; error.IsVisible = problem is not null; }
    private static TextBlock Label(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold };
    private static TextBlock Help(string text) => new() { Text = text, Opacity = 0.65, FontSize = 12, TextWrapping = TextWrapping.Wrap };

    private WrapPanel Buttons(params (string Text, Func<Task> Action)[] buttons)
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var item in buttons)
        {
            var button = new Button { Content = item.Text, Padding = new Thickness(13, 7), Margin = new Thickness(0, 0, 8, 8), CornerRadius = new CornerRadius(8) };
            button.Click += async (_, _) => await Safe(item.Action);
            panel.Children.Add(button);
        }
        return panel;
    }

    private Control Card(string page, string title, bool advanced, bool alwaysEnabled, params Control[] controls)
    {
        var panel = new StackPanel { Spacing = 14 };
        Expander? expander = null;
        panel.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, IsVisible = !advanced });
        foreach (var control in controls) panel.Children.Add(control);
        Control root;
        if (advanced)
        {
            expander = new Expander { Header = title + "（可展开）", IsExpanded = false, Content = panel, CornerRadius = new CornerRadius(12) };
            root = expander;
        }
        else
        {
            root = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(14, 128, 128, 128)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(65, 128, 128, 128)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(18),
                Child = panel
            };
        }
        _cards.Add(new CardInfo(page, root, panel, title, expander, alwaysEnabled));
        return root;
    }
}
