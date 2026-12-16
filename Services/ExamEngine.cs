using System.Threading.Channels;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;
using ExamMode.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

public sealed partial class ExamEngine : BackgroundService
{
    private readonly IExactTimeService _clock;
    private readonly SettingsStore _store;
    private readonly ExamScanner _scanner;
    private readonly IExamNotifier _notifications;
    private readonly BellService _bells;
    private readonly ExamWebServer _web;
    private readonly ExamJournal _journal;
    private readonly AuditLog _audit;
    private readonly SystemGuards _guards;
    private readonly ExamEvents _events;
    private readonly UpdateChecker _updates;
    private readonly ScheduleWatcher _watcher;
    private readonly SemesterReportService _semesterReports;
    private readonly ILogger<ExamEngine> _logger;
    private readonly object _gate = new();
    private readonly Channel<WorkItem> _queue = Channel.CreateUnbounded<WorkItem>();
    private readonly List<string> _eventLog = [];
    private readonly HashSet<string> _finished = new(StringComparer.Ordinal);
    private readonly HashSet<string> _blockedSources = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<ExamDefinition> _today = [];
    private ExamSession? _session;
    private DateTime _previousNow;
    private DateTime _lastScan = DateTime.MinValue;
    private DateTime _lastWatchdog = DateTime.MinValue;
    private string _nextExamText = "正在读取课表…";
    private DateTime? _nextStart;
    private string _dismissedText = "";
    private AnnouncementDto? _announcement;
    private int _announcementId;
    private bool _muted;
    private int _revision;
    private TimeSpan _sim;
    private string _ticker = "";
    private string _examDayText = "";
    private DateTime _examDayNoticed = DateTime.MinValue;
    private DateTime _lastExamDayCalc = DateTime.MinValue;
    private DateTime _lastUpdateCheck = DateTime.MinValue;
    private string _confirmCode = "";
    private DateTime _confirmUntil = DateTime.MinValue;
    private string _lastShownText = "";
    private DateTime _lastShownAt = DateTime.MinValue;
    private volatile bool _scheduleDirty = true;
    private string _lastSyncReason = "启动初始化";
    private DateTime _lastScanDate = DateTime.MinValue;
    private DateTime _lastSemesterCheck = DateTime.MinValue;
    private List<ExamConflict> _conflicts = [];

    public ExamEngine(IExactTimeService clock, SettingsStore store, ExamScanner scanner,
        IExamNotifier notifications, BellService bells, ExamWebServer web, ExamJournal journal,
        AuditLog audit, SystemGuards guards, ExamEvents events, UpdateChecker updates,
        ScheduleWatcher watcher, SemesterReportService semesterReports, ILogger<ExamEngine> logger)
    {
        _clock = clock; _store = store; _scanner = scanner;
        _notifications = notifications; _bells = bells; _web = web; _journal = journal;
        _audit = audit; _guards = guards; _events = events; _updates = updates;
        _watcher = watcher; _semesterReports = semesterReports; _logger = logger;
        _web.Attach(this);
        _previousNow = Now();
    }

    /// <summary>引擎使用的「现在」：ClassIsland 精确时间 + 模拟偏移（调试用的「模拟某天」）。</summary>
    private DateTime Now() => _clock.GetCurrentLocalDateTime() + _sim;
    public DateTime NowForUi() => Now();

    public bool IsSimulating => _sim != TimeSpan.Zero;
    public string PendingConfirm { get { lock (_gate) return _confirmUntil > Now() ? _confirmCode : ""; } }
    public IReadOnlyList<string> AuditTail(int count) => _audit.Tail(count);
    public (bool Ok, int Count, string Message) VerifyAudit() => _audit.Verify();
    public UpdateChecker.Result UpdateStatus => _updates.Last;

    // ───────────────────────── 对外状态 ─────────────────────────

    public bool IsSuppressionActive
    {
        get
        {
            lock (_gate)
            {
                if (!_store.Settings.SuppressOtherNotifications || _session is null) return false;
                return _session.Phase is ExamPhase.Running or ExamPhase.Paused || (_session.Phase == ExamPhase.Armed && _store.Settings.SuppressDuringArmed);
            }
        }
    }

    public bool IsMuted { get { lock (_gate) return _muted; } }
    public bool IsPaused { get { lock (_gate) return _session?.Phase == ExamPhase.Paused; } }
    public bool HasSession { get { lock (_gate) return _session is not null; } }
    public bool CanResume { get { lock (_gate) return _dismissedText.Length > 0; } }
    public IReadOnlyList<ExamConflict> Conflicts { get { lock (_gate) return _conflicts.ToArray(); } }
    public string WeekParityText => _scanner.GetWeekParityText(Now().Date);
    /// <summary>今天所在周的单双周判定及依据（设置页展示用）。</summary>
    public ParityInfo ParityNow => _scanner.GetParityInfo(Now().Date);
    public ExamScanner Scanner => _scanner;
    public string WatcherSummary => _watcher.IsSubscribed
        ? $"事件驱动已激活（累计响应 {_watcher.EventCount} 次{(_watcher.LastReason.Length > 0 ? " · 最近：" + _watcher.LastReason : "")}）"
        : "未激活";

    public string StatusText
    {
        get { lock (_gate) return _session is null ? _nextExamText : $"{_session.Subject} · {_session.Exam.Start:HH:mm}—{_session.Exam.End:HH:mm}"; }
    }

    /// <summary>设置页用：当前阶段与倒计时的一行文字。</summary>
    public string CountdownText
    {
        get
        {
            var now = Now();
            lock (_gate)
            {
                if (_session is null)
                    return (IsSimulating ? "【模拟】" : "") + (_nextStart is { } next && next > now ? $"距下一场开考 {Clock(next - now)}" : _examDayText.Length > 0 ? _examDayText : "当前没有进行中的考试模式");
                var s = _session;
                var frozen = s.PausedAt ?? now;
                var text = s.Phase switch
                {
                    ExamPhase.Armed => $"距开考 {Clock(s.Exam.Start - now)}",
                    ExamPhase.Running => $"距结束 {Clock(s.Exam.End - now)}",
                    ExamPhase.Paused => $"⏸ 已暂停（剩余 {Clock((s.PhaseBeforePause == ExamPhase.Armed ? s.Exam.Start : s.Exam.End) - frozen)}）",
                    _ => $"考试已结束，{Clock(s.CloseAt - now)} 后自动关闭"
                };
                return (s.IsDemo ? "【演练】" : "") + (IsSimulating ? "【模拟】" : "") + text + (_muted ? " · 已静音" : "") + (s.ExtendedMinutes > 0 ? $" · 已延时 {s.ExtendedMinutes} 分钟" : "") + (s.TotalPaused > TimeSpan.Zero ? $" · 累计暂停 {Math.Round(s.TotalPaused.TotalSeconds)}s" : "");
            }
        }
    }

    public IReadOnlyList<string> Events { get { lock (_gate) return _eventLog.ToArray(); } }

    public IReadOnlyList<ExamDefinition> TodayExams { get { lock (_gate) return _today.ToArray(); } }

    public string ReadLog() => _journal.ReadTodayLog();
    public string LogFolder => _journal.LogFolder;
    public IReadOnlyList<HistoryRecord> RecentHistory(int count) => _journal.Recent(count);

    public bool CheckPin(string? pin, int level = Access.Academic) => Access.Check(_store.Settings, pin, level).Ok;
    public IReadOnlyList<HistoryRecord> QueryHistory(string? text = null, string? result = null) => _journal.Query(text, result);
    public StatsSummary Stats() => _journal.Stats();
    public void AuditRemoteFailure(string ip) => _audit.Write("遥控", "PIN 错误", ip);

    private static string Clock(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        return $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}";
    }

    // ───────────────────────── 主循环 ─────────────────────────

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var worker = ProcessQueueAsync(stoppingToken);
        Log("考试模式服务已启动；时间源：ClassIsland 精确时间");
        foreach (var note in _store.TakeMigrationNotes()) Log(note);
        _guards.Recover();
        StartupTimings.Mark("考试引擎启动");
        TryRestoreSession();
        StartupTimings.Mark("会话快照检查完成");
        var compat = HostCompat.Detect();
        Log($"宿主 ClassIsland {compat.Version}：{compat.Summary}", compat.HasCompletedToken && compat.HasSourceGuid ? "INFO" : "WARN");
        _watcher.Start(reason =>
        {
            _lastSyncReason = reason;
            _scheduleDirty = true;
            Log($"收到课表事件（{reason}），已触发毫秒级重算");
        });
        Log("事件驱动课表联动已订阅（换课 / 调休 / 临时课表实时响应）");
        if (CrashReporter.Pending(_store.ConfigFolder) is > 0 and var crashes) Log($"发现 {crashes} 份上次运行遗留的崩溃报告（配置目录 Crash 文件夹），可在设置页导出诊断包", "WARN");
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { Tick(); }
                catch (Exception ex) { _logger.LogError(ex, "考试模式主循环异常"); }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _queue.Writer.TryComplete();
            await _web.StopAsync();
        }
        await worker;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        ExamSession? old;
        lock (_gate) { old = _session; _session = null; _revision++; }
        try { old?.Cts.Cancel(); } catch { /* ignored */ }
        _watcher.Dispose();
        _bells.StopAll();
        _guards.Leave();
        await _web.StopAsync();
        _store.Flush();
        await base.StopAsync(cancellationToken);
    }

    private void Tick()
    {
        var now = Now();
        try { TickCore(now); }
        finally { _previousNow = now; }
    }

    private void TickCore(DateTime now)
    {
        ExamSession? session;
        lock (_gate) session = _session;
        V14Tick(now, session);

        var jump = (now - _previousNow).TotalSeconds;
        if (Math.Abs(jump) > 5)
        {
            if (session is not null) Log($"检测到时间跳变 {jump:+0.#;-0.#} 秒（校时、系统休眠或手动改时间），已按新时间重新校准提醒");
            _web.ResetReopen();   // 休眠恢复后让看板尽快自动恢复
        }

        var dateChanged = now.Date != _lastScanDate;
        var needRescan = _scheduleDirty || dateChanged || now - _lastScan > TimeSpan.FromMinutes(5);

        if (session is null)
        {
            if (!_store.Settings.Enabled) return;
            if (needRescan)
            {
                _scheduleDirty = false;
                _lastScan = now;
                _lastScanDate = now.Date;
                _watcher.RefreshPlanBinding(now.Date);
                ScanIdle(now, rescan: true);
            }
            else if (now - _lastWatchdog > TimeSpan.FromSeconds(1))
            {
                // 仅用缓存的今日考试表检查是否进入提前启用窗口，不再每秒重复读课表。
                _lastWatchdog = now;
                ScanIdle(now, rescan: false);
            }
            return;
        }

        // 暂停期间：冻结计时与所有提醒，仅保留看门狗与系统联动。
        if (session.Phase == ExamPhase.Paused)
        {
            if (now - _lastWatchdog > TimeSpan.FromSeconds(5))
            {
                _lastWatchdog = now;
                Watchdog(session);
                _guards.Tick();
            }
            return;
        }

        if (now >= session.CloseAt)
        {
            var result = session.IsDemo ? "演练" : session.EndedEarly ? "提前结束" : "正常结束";
            if (session.SeamlessHandover)
            {
                // 课表拆分 / 零间隔连考：不关闭看板服务，直接衔接下一场。
                var endPlan = PlanBuilder.FromSession(session, _store.Settings.ReminderRules).FirstOrDefault(e => e.Kind == "end");
                if (endPlan is not null && !session.Fired.Contains(endPlan.Key) && Due(endPlan.At, now, TimeSpan.FromSeconds(30)))
                    FireEntry(session, [], endPlan);
                Log($"「{session.Subject}」已到点，正在无间隔衔接下一场考试");
                EndSession(session, "无缝衔接下一场", result, dismiss: false, interrupt: false, keepWeb: true);
                _scheduleDirty = true;
                ScanIdle(now, rescan: true);
                return;
            }
            Log("考试结束后的冷却时间已到，考试模式自动关闭");
            EndSession(session, "自动关闭", result, dismiss: false, interrupt: false);
            return;
        }

        if (needRescan)
        {
            _scheduleDirty = false;
            _lastScan = now;
            _lastScanDate = now.Date;
            _watcher.RefreshPlanBinding(now.Date);
            var exams = ScanSafely(now.Date);
            var conflicts = DetectConflictsSafely(now.Date);
            lock (_gate) { _today = exams; _conflicts = conflicts; }
            if (session.Phase == ExamPhase.Armed && !session.IsDemo && !session.Exam.Id.StartsWith("quick-", StringComparison.Ordinal))
            {
                Reconcile(session, now, exams, quiet: true);
                lock (_gate) session = _session;
                if (session is null) return;
            }
        }
        if (now - _lastWatchdog > TimeSpan.FromSeconds(5))
        {
            _lastWatchdog = now;
            Watchdog(session);
            _guards.Tick();
        }

        var rulesText = _store.Settings.ReminderRules;
        var plan = PlanBuilder.FromSession(session, rulesText);
        if (now < session.Exam.Start)
        {
            session.Phase = ExamPhase.Armed;
            var recheckAt = session.Exam.Start.AddMinutes(-_store.Settings.RecheckMinutes);
            if (!session.IsDemo && _store.Settings.RecheckMinutes > 0 && !session.TwoMinuteChecked && Due(recheckAt, now, TimeSpan.FromSeconds(90)))
            {
                session.TwoMinuteChecked = true;
                Recheck(session, now);
                lock (_gate) session = _session;
                if (session is null) return;
                plan = PlanBuilder.FromSession(session, rulesText);
            }
            foreach (var e in plan)
                if (e.Kind is "before" or "prebell" or "notice" && Due(e.At, now, TimeSpan.FromSeconds(45))) FireEntry(session, plan, e);
        }
        else if (now < session.Exam.End)
        {
            if (session.Phase != ExamPhase.Running)
            {
                session.Phase = ExamPhase.Running;
                Bump();
                Log($"{session.Subject}考试开始");
                _events.RaiseStarted(session);
            }
            foreach (var e in plan)
            {
                if (e.Kind == "start") { if (Due(e.At, now, TimeSpan.FromSeconds(90))) FireEntry(session, plan, e); }
                else if (e.Kind is "during" or "pacing" or "late" or "leave" && Due(e.At, now, TimeSpan.FromSeconds(45))) FireEntry(session, plan, e);
            }
            EvaluateRules(session, now, justResumed: false);
            FinalCountdown(session, now);
            FinalTick(session, now);
        }
        else
        {
            if (session.Phase != ExamPhase.Cooldown)
            {
                session.Phase = ExamPhase.Cooldown;
                Bump();
                Log($"{session.Subject}考试结束；将在 {session.CloseAt:HH:mm:ss} 自动关闭");
                _events.RaiseEnded(session);
                ScheduleArchive(session);
            }
            var end = plan.FirstOrDefault(e => e.Kind == "end");
            if (end is not null && Due(end.At, now, TimeSpan.FromSeconds(90))) FireEntry(session, plan, end);
        }
    }

    private void EvaluateRules(ExamSession session, DateTime now, bool justResumed)
    {
        var rules = RuleEngine.Parse(_store.Settings.ReminderRules);
        if (rules.Count == 0) return;
        foreach (var r in rules)
        {
            if (r.HasEvent("resumed") && !justResumed) continue;
            var key = r.HasEvent("resumed") ? $"{r.Id}#{session.Pauses.Count}" : r.Id;
            if (session.Fired.Contains(key)) continue;
            if (!RuleEngine.Evaluate(r, session, now, justResumed)) continue;
            // 纯时间规则若已过容忍窗太久（例如中途重启），避免一启动就集中补发
            if (r.IsTimeOnly && RuleEngine.EstimateAt(r, session.Exam.Start, session.Exam.End, session.TotalPaused) is { } est && now - est > TimeSpan.FromSeconds(60))
            { session.Fired.Add(key); continue; }
            FireOnce(session, key, new WorkItem(session.Exam.Id, WorkKind.Notice, TimeSpan.Zero, r.Message, "规则提醒", "rule", Silent: r.Silent));
        }
    }

    private void FinalCountdown(ExamSession session, DateTime now)
    {
        var seconds = _store.Settings.FinalCountdownSeconds;
        if (seconds <= 0 || IsMuted) return;
        var remain = (int)Math.Ceiling((session.Exam.End - now).TotalSeconds);
        if (remain <= seconds + 90) SpeechControl.PrewarmCountdown(seconds);   // 提前合成并缓存倒计时数字（EdgeTTS），现场零延迟
        if (remain < 1 || remain > seconds || remain >= session.LastCountdown) return;
        session.LastCountdown = remain;
        SpeechControl.Speak(remain.ToString(), TimeSpan.FromMilliseconds(1500));   // 排队太久的数字直接丢弃，不念过时的倒数
    }

    private void FinalTick(ExamSession session, DateTime now)
    {
        var s = _store.Settings;
        if (s.FinalTickSeconds <= 0 || IsMuted) return;
        var remain = (int)Math.Ceiling((session.Exam.End - now).TotalSeconds);
        if (remain < 1 || remain > s.FinalTickSeconds || remain >= session.LastTickSecond) return;
        session.LastTickSecond = remain;
        _ = _bells.PlayTickAsync(s.FinalTickStyle, s.FinalTickVolume, session.Cts.Token);
    }

    private void ScheduleArchive(ExamSession session)
    {
        if (!_store.Settings.ArchiveScreenshot || session.IsDemo || session.Archived) return;
        session.Archived = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(4000);
                var name = string.Concat($"{session.Exam.Start:yyyyMMdd-HHmm}-{session.Subject}".Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
                var path = Path.Combine(_store.ConfigFolder, "Archive", name + ".png");
                Log(await _web.CaptureAsync(path) ? $"已保存看板截图：{Path.GetFileName(path)}" : "看板截图失败（需要 Edge / Chrome，且看板服务仍在运行）", "INFO");
            }
            catch (Exception ex) { _logger.LogDebug(ex, "看板截图失败"); }
        });
    }

    private static bool Due(DateTime target, DateTime now, TimeSpan lateWindow)
        // 正常跨秒与短暂卡顿可补发；休眠后已过容忍窗的旧提醒不集中补播。
        => target <= now && now - target <= lateWindow;

    private bool IsFinished(string examId) { lock (_finished) return _finished.Contains(examId); }
    private void MarkFinished(string examId) { lock (_finished) _finished.Add(examId); }
    private bool IsDone(string examId) => IsFinished(examId) || _journal.IsDismissed(examId);

    private IReadOnlyList<ExamDefinition> ScanSafely(DateTime date)
    {
        try { return _scanner.Scan(date); }
        catch (Exception ex) { _logger.LogWarning(ex, "读取课表失败"); return []; }
    }

    private List<ExamConflict> DetectConflictsSafely(DateTime date)
    {
        try { return _scanner.DetectConflicts(date, 14); }
        catch { return []; }
    }

    public void TriggerScheduleReload(string reason = "手动刷新")
    {
        _lastSyncReason = reason;
        _scheduleDirty = true;
    }

    private void ScanIdle(DateTime now, bool rescan)
    {
        var settings = _store.Settings;
        IReadOnlyList<ExamDefinition> exams;
        if (rescan)
        {
            exams = ScanSafely(now.Date);
            var conflicts = DetectConflictsSafely(now.Date);
            lock (_gate) { _today = exams; _conflicts = conflicts; }
        }
        else lock (_gate) exams = _today;

        bool InWindow(ExamDefinition x) => now >= x.Start.AddMinutes(-settings.ArmMinutes) && now < x.End.AddMinutes(settings.AutoCloseMinutes);

        var window = exams.Where(x => InWindow(x) && !IsDone(x.Id))
            .OrderBy(x => x.Start > now ? 0 : 1).ThenBy(x => x.Start).FirstOrDefault();
        var next = exams.Where(x => x.End > now && !IsDone(x.Id)).OrderBy(x => x.Start).FirstOrDefault();
        var dismissed = exams.FirstOrDefault(x => InWindow(x) && _journal.IsDismissed(x.Id));

        lock (_gate)
        {
            _nextExamText = next is null ? "今日课表中暂未发现考试" : $"下一场：{next.Subject} · {next.Start:HH:mm}—{next.End:HH:mm}";
            _nextStart = next?.Start;
            _dismissedText = dismissed is null ? "" : $"「{dismissed.Subject}」已被手动终止，本场不会再次触发。";
        }
        if (window is not null) { Arm(window, now, exams); return; }
        UpdateExamDay(now);
        MaybeCheckUpdates(now);
        MaybeAutoSemesterReport(now);
    }

    private void MaybeAutoSemesterReport(DateTime now)
    {
        if (DateTime.Now - _lastSemesterCheck < TimeSpan.FromHours(1)) return;
        _lastSemesterCheck = DateTime.Now;
        _ = Task.Run(async () =>
        {
            var note = await _semesterReports.MaybeAutoGenerateAsync(now);
            if (note is not null) Log(note);
        });
    }

    /// <summary>考试日倒计时：非考试日在看板 / 设置页提示「距离期末考试还有 N 天」，每天首次空闲时在主界面弹一次横幅。</summary>
    private void UpdateExamDay(DateTime now)
    {
        if (now - _lastExamDayCalc < TimeSpan.FromSeconds(30)) return;
        _lastExamDayCalc = now;
        var upcoming = Parsing.ExamDays(_store.Settings.ExamDayLabels).FirstOrDefault(x => x.Date >= now.Date);
        string text = "";
        if (upcoming.Name is not null)
        {
            var days = (int)(upcoming.Date - now.Date).TotalDays;
            text = days == 0 ? $"今天是「{upcoming.Name}」" : $"距离「{upcoming.Name}」还有 {days} 天（{upcoming.Date:M月d日}）";
            var limit = _store.Settings.ExamDayNoticeDays;
            if (limit > 0 && days <= limit && _examDayNoticed != now.Date)
            {
                _examDayNoticed = now.Date;
                _ = _notifications.ShowAsync(ExamNotificationProvider.ChannelNotice, "考试日倒计时", text, text, false)
                    .ContinueWith(t => _logger.LogDebug(t.Exception, "考试日倒计时提示失败"), TaskContinuationOptions.OnlyOnFaulted);
            }
        }
        lock (_gate) _examDayText = text;
    }

    private void MaybeCheckUpdates(DateTime now)
    {
        if (!_store.Settings.CheckUpdates || DateTime.Now - _lastUpdateCheck < TimeSpan.FromHours(6)) return;
        _lastUpdateCheck = DateTime.Now;
        _ = Task.Run(async () =>
        {
            var before = _updates.Last.Latest;
            var result = await _updates.CheckAsync();
            if (result.HasNew && result.Latest != before) Log($"{result.Message}：{result.Url}");
        });
    }

    private void Watchdog(ExamSession session)
    {
        if (session.Phase == ExamPhase.Closed) return;
        if (!_web.IsRunning)
        {
            Log("看板服务意外停止，正在自动重启", "WARN");
            _ = Task.Run(async () =>
            {
                try { await _web.StartAsync(); }
                catch (Exception ex) { _logger.LogError(ex, "看板服务重启失败"); }
            });
            return;
        }
        if (session.Phase is ExamPhase.Armed or ExamPhase.Running or ExamPhase.Paused && _web.ShouldReopen())
        {
            var n = _web.Reopen();
            Log($"看板窗口已被关闭或无响应，已自动重新打开（第 {n} 次尝试）", "WARN");
        }
    }

    // ───────────────────────── 装载与自查 ─────────────────────────

    private void Arm(ExamDefinition exam, DateTime now, IReadOnlyList<ExamDefinition>? all, bool demo = false, bool confirmed = false, string? subject = null)
    {
        var s = _store.Settings;
        var closeAt = exam.End.Add(demo ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(s.AutoCloseMinutes));
        string? handover = null;
        var seamless = false;
        if (!demo && all is not null)
        {
            var next = all.Where(x => x.Id != exam.Id && x.Start >= exam.End && !IsDone(x.Id)).OrderBy(x => x.Start).FirstOrDefault();
            if (next is not null)
            {
                var gap = next.Start - exam.End;
                if (exam.SeamlessNext || gap <= TimeSpan.FromSeconds(5))
                {
                    closeAt = exam.End;
                    seamless = true;
                    handover = $"无间隔连考：结束后将直接无缝衔接「{next.Subject}」（{next.Start:HH:mm}—{next.End:HH:mm}）";
                }
                else
                {
                    var candidate = next.Start.AddMinutes(-s.ArmMinutes);
                    var floor = exam.End.AddSeconds(30);
                    if (candidate < floor) candidate = floor;
                    if (candidate < closeAt) { closeAt = candidate; handover = $"紧接着还有「{next.Subject}」，本场将在 {closeAt:HH:mm:ss} 移交给下一场"; }
                }
            }
        }

        var pacing = Parsing.Pacing(s.PacingPlan);
        var session = new ExamSession
        {
            Exam = exam,
            ArmedAt = now,
            CloseAt = closeAt,
            IsDemo = demo,
            SubjectOverride = subject ?? (exam.SplitCount > 1 ? exam.Subject : (string.IsNullOrWhiteSpace(s.DefaultSubject) ? null : s.DefaultSubject)),
            SubjectConfirmed = confirmed || exam.SplitCount > 1,
            Pacing = demo ? (pacing.Count > 0 ? [new PacingPoint(TimeSpan.FromSeconds(15), pacing[0].Text)] : []) : pacing,
            TotalPages = s.DefaultTotalPages,
            CurrentPage = s.DefaultTotalPages > 0 ? 1 : 0,
            SeamlessHandover = seamless
        };
        ApplyOffsets(session);
        ExamSession? previous;
        lock (_gate) { previous = _session; _session = session; _muted = false; _dismissedText = ""; _revision++; }
        try { previous?.Cts.Cancel(); } catch { /* ignored */ }
        Log($"已启用考试模式：{session.Exam.Subject}，{exam.Start:HH:mm:ss} 开始（{exam.PlanName}）");
        if (handover is not null) Log(handover);
        _audit.Write("系统", "装载考试", $"{session.Subject} {exam.Start:yyyy-MM-dd HH:mm}—{exam.End:HH:mm}{(demo ? "（演练）" : "")}");
        _events.RaiseArmed(session);
        _guards.Enter();
        if (_guards.Describe() is { } guardText && guardText != "未启用系统联动") Log("系统联动：" + guardText);
        _ = Task.Run(async () =>
        {
            try
            {
                await _web.StartAsync();
                if (_store.Settings.AutoOpenBrowser && !_web.HasActiveClient) _web.OpenDashboard();
            }
            catch (Exception ex) { _logger.LogError(ex, "考试网页启动失败"); Log("网页启动失败：" + ex.Message, "ERROR"); }
        });
    }

    /// <summary>按「全局设置 + 分科目覆盖」计算提醒时间点（演练使用压缩时间）。</summary>
    private void ApplyOffsets(ExamSession session)
    {
        var s = _store.Settings;
        var demo = session.IsDemo;
        var o = Offsets.For(s, session.Subject);
        session.BeforeOffsets = demo ? [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(2)] : o.Before;
        session.DuringOffsets = demo ? [TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(8)] : o.During;
        session.PrebellOffset = demo ? (o.Prebell > TimeSpan.Zero ? TimeSpan.FromSeconds(4) : TimeSpan.Zero) : o.Prebell;
        session.LateEntryOffset = demo ? (o.Late > TimeSpan.Zero ? TimeSpan.FromSeconds(20) : TimeSpan.Zero) : o.Late;
        session.EarliestLeaveOffset = demo ? (o.Leave > TimeSpan.Zero ? TimeSpan.FromSeconds(35) : TimeSpan.Zero) : o.Leave;
        ApplyReminderPlan(session);
        session.NoticeLead = s.NoticeEnabled && s.NoticeText.Length > 0 ? (demo ? TimeSpan.FromSeconds(7) : TimeSpan.FromSeconds(s.NoticeLeadSeconds)) : TimeSpan.Zero;
    }

    private void Recheck(ExamSession old, DateTime now)
    {
        if (old.Exam.Id.StartsWith("quick-", StringComparison.Ordinal)) return;
        Log($"距开考 {_store.Settings.RecheckMinutes} 分钟：重新读取课表并核对考试时间、科目");
        var exams = ScanSafely(now.Date);
        lock (_gate) _today = exams;
        Reconcile(old, now, exams, quiet: false);
    }

    /// <summary>把装载中的考试与最新课表对齐：时间 / 科目变化则同步，换成别的考试则重新装载，被移除则退出。</summary>
    private void Reconcile(ExamSession old, DateTime now, IReadOnlyList<ExamDefinition> exams, bool quiet)
    {
        var same = exams.FirstOrDefault(x => x.Id == old.Exam.Id);
        if (same is not null)
        {
            if (same.Start != old.Exam.Start || same.End != old.Exam.End.AddMinutes(-old.ExtendedMinutes) || same.Subject != old.Exam.Subject)
            {
                // 保留用户已做的延时，同步课表的最新时间。
                old.Exam = same with { End = same.End.AddMinutes(old.ExtendedMinutes) };
                ApplyOffsets(old);
                Bump();
                Log("课表有调整，已同步最新考试信息并重新计算提醒计划");
            }
            else if (!quiet) Log("自查完成：课表未变化");
            return;
        }
        var replacement = exams.Where(x => !IsDone(x.Id) && now >= x.Start.AddMinutes(-_store.Settings.ArmMinutes) && now < x.End)
            .OrderBy(x => Math.Abs((x.Start - old.Exam.Start).TotalSeconds)).FirstOrDefault();
        if (replacement is not null)
        {
            Log($"课表已调整：考试换为 {replacement.Subject}（{replacement.Start:HH:mm}），重新装载提醒计划");
            Arm(replacement, now, exams);
        }
        else if (now < old.Exam.Start)
        {
            Log("课表已调整：考试已从课表移除或移到其他时段，退出本次考试模式");
            EndSession(old, "课表已移除考试", "课表移除", dismiss: false, interrupt: true, actor: "系统");
        }
        else if (!quiet) Log("考试进行中课表条目被移除；为避免中断，保留当前考试直到结束");
    }

    // ───────────────────────── 提醒队列 ─────────────────────────

    private void FireOnce(ExamSession session, string key, WorkItem item)
    {
        if (!session.Fired.Add(key)) return;
        _queue.Writer.TryWrite(item);
        Log((item.Kind switch
        {
            WorkKind.Before => $"触发考前提醒：还剩 {Parsing.FormatOffset(item.Offset)}",
            WorkKind.Prebell => "触发预备铃，铃后发送预备提示",
            WorkKind.Start => "触发开考铃，铃后发送开考提示",
            WorkKind.During => $"触发考试中提醒：距离结束 {Parsing.FormatOffset(item.Offset)}",
            WorkKind.Notice => $"触发考场提示：{item.Mask}",
            _ => "触发结束铃，铃后发送结束提示"
        }) + (item.Merged is { Count: > 0 } ? $"（合并了 {item.Merged.Count} 条相邻提醒）" : ""));
    }

    private WorkItem? ItemFor(ExamSession session, PlanEntry e)
    {
        var s = _store.Settings;
        var id = session.Exam.Id;
        return e.Kind switch
        {
            "before" => new WorkItem(id, WorkKind.Before, e.Offset),
            "prebell" => new WorkItem(id, WorkKind.Prebell, e.Offset),
            "notice" => new WorkItem(id, WorkKind.Notice, e.Offset, s.NoticeText, "考生须知", "notice"),
            "start" => new WorkItem(id, WorkKind.Start, TimeSpan.Zero),
            "during" => new WorkItem(id, WorkKind.During, e.Offset),
            "pacing" => new WorkItem(id, WorkKind.Notice, e.Offset, e.Text, "答题节奏", "pacing"),
            "late" => new WorkItem(id, WorkKind.Notice, e.Offset, s.LateEntryTemplate, "入场截止", "late"),
            "leave" => new WorkItem(id, WorkKind.Notice, e.Offset, s.EarliestLeaveTemplate, "允许离场", "leave"),
            "end" => new WorkItem(id, WorkKind.End, TimeSpan.Zero),
            _ => null
        };
    }

    /// <summary>触发一条计划提醒；开启「提醒合并」时，把紧随其后的几条非铃声提醒合成一次播报，避免连续打断。</summary>
    private void FireEntry(ExamSession session, List<PlanEntry> plan, PlanEntry e)
    {
        if (session.Fired.Contains(e.Key)) return;
        var item = ItemFor(session, e);
        if (item is null) return;
        var window = TimeSpan.FromSeconds(_store.Settings.MergeSeconds);
        if (window > TimeSpan.Zero && e.Kind is "before" or "during" or "pacing" or "late" or "leave")
        {
            var merged = new List<WorkItem>();
            foreach (var x in plan.Where(x => x.At > e.At && x.At <= e.At + window && x.At < session.Exam.End && !session.Fired.Contains(x.Key)
                                              && x.Kind is "before" or "during" or "pacing" or "late" or "leave"))
            {
                if (ItemFor(session, x) is { } extra) { session.Fired.Add(x.Key); merged.Add(extra); }
            }
            if (merged.Count > 0) item = item with { Merged = merged };
        }
        FireOnce(session, e.Key, item);
    }

    private (string Channel, string Mask, string Template, string KindName, string Sub) Describe(WorkItem item, ExamSession session)
    {
        var s = _store.Settings;
        var subject = session.Subject;
        return item.Kind switch
        {
            WorkKind.Before => (ExamNotificationProvider.ChannelBefore, "考试准备", s.PrepareTemplate, "before", "before"),
            WorkKind.Prebell => (ExamNotificationProvider.ChannelBefore, "预备铃", s.PrebellTemplate, "prebell", "prebell"),
            WorkKind.Start => (ExamNotificationProvider.ChannelStart, $"{subject} · 开考", s.StartTemplate, "start", "start"),
            WorkKind.During => (ExamNotificationProvider.ChannelDuring, "考试时间提醒", s.DuringTemplate, "during", "during"),
            WorkKind.Notice => (ExamNotificationProvider.ChannelNotice, item.Mask ?? "考场提示", item.Template ?? "", "notice", item.Sub ?? "notice"),
            _ => (ExamNotificationProvider.ChannelEnd, $"{subject} · 考试结束", s.EndTemplate, "end", "end")
        };
    }

    private string ComposeText(WorkItem item, ExamSession session)
    {
        var d = Describe(item, session);
        var text = Render(item.Raw ? item.Template ?? "" : ResolveTemplate(d.Sub, session, d.Template), session, item.Offset, item.Raw);
        if (item.Merged is { Count: > 0 })
            text = string.Join(" ", new[] { text }.Concat(item.Merged.Select(m => ComposeText(m, session))).Where(t => t.Length > 0));
        return text;
    }

    private async Task ProcessQueueAsync(CancellationToken token)
    {
        await foreach (var item in _queue.Reader.ReadAllAsync(token))
        {
            try
            {
                ExamSession? session;
                lock (_gate) session = _session;
                if (session is null || session.Exam.Id != item.ExamId || session.Cts.IsCancellationRequested) continue;
                using var link = CancellationTokenSource.CreateLinkedTokenSource(token, session.Cts.Token);
                var ct = link.Token;

                var bellOk = true;
                var bell = item.Kind switch { WorkKind.Prebell => (BellKind?)BellKind.Prebell, WorkKind.Start => BellKind.Start, WorkKind.End => BellKind.End, _ => null };
                if (bell is { } kind)
                {
                    if (!IsMuted)
                    {
                        try { await _bells.PlayAsync(kind, ct); session.BellOk++; }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            bellOk = false; session.BellFail++;
                            _logger.LogWarning(ex, "铃声播放失败，继续发送视觉提醒");
                            Fallback("铃声播放失败，已改用系统提示音并继续发送提示");
                        }
                    }
                    ct.ThrowIfCancellationRequested();
                    lock (_gate) session = _session;
                    if (session is null || session.Exam.Id != item.ExamId) continue;
                }

                var d = Describe(item, session);
                var text = ComposeText(item, session);
                if (text.Length == 0) continue;
                // 防重复：同一内容在 3 秒内不重复提示（例如合并、延时与重复策略叠加）。
                if (text == _lastShownText && Now() - _lastShownAt < TimeSpan.FromSeconds(3)) continue;
                _lastShownText = text; _lastShownAt = Now();

                var bannerOk = true;
                Announce(d.KindName, d.Mask, text);
                var speak = !IsMuted && !item.Silent;
                if (speak && _store.Settings.SpeechEnabled) session.SpeechCount++;
                try { await _notifications.ShowAsync(d.Channel, d.Mask, text, text, speak, ct); session.BannerOk++; }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    bannerOk = false; session.BannerFail++;
                    _logger.LogWarning(ex, "横幅 / 语音发送失败");
                    Fallback("横幅或语音发送失败，已在看板显示大字提醒并播放系统提示音");
                }
                lock (_gate) session.Timeline.Add(new TimelineEntry { At = Now(), Kind = d.KindName, Text = d.Mask + "：" + text, BellOk = bellOk, BannerOk = bannerOk });

                // 重复策略：结束提醒间隔 N 秒再播一遍（只重复一次，且仅在仍处于结束阶段时）。
                if (item.Kind == WorkKind.End && _store.Settings.EndRepeatSeconds > 0 && !session.EndRepeated)
                {
                    session.EndRepeated = true;
                    var delay = TimeSpan.FromSeconds(_store.Settings.EndRepeatSeconds);
                    var captured = session;
                    _ = Task.Delay(delay, captured.Cts.Token).ContinueWith(t =>
                    {
                        if (t.IsCanceled) return;
                        lock (_gate) { if (!ReferenceEquals(_session, captured)) return; }
                        _queue.Writer.TryWrite(new WorkItem(captured.Exam.Id, WorkKind.Notice, TimeSpan.Zero, _store.Settings.EndTemplate, "考试结束 · 再次提醒", "end"));
                    }, TaskScheduler.Default);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.LogError(ex, "考试提醒队列处理失败"); }
        }
    }

    /// <summary>提醒失败兜底：看板大字提示已同步显示，再补一声系统提示音，保证现场一定有感知。</summary>
    private void Fallback(string reason)
    {
        Log(reason, "WARN");
        if (_store.Settings.FallbackBeep && !IsMuted) SystemBeep.Play();
    }

    private void Announce(string kind, string title, string text)
    {
        lock (_gate)
        {
            _announcement = new AnnouncementDto
            {
                Id = ++_announcementId, Kind = kind, Title = title, Text = text,
                AtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            _revision++;
        }
    }

    /// <summary>分科目文案：数学.during=… 覆盖整条模板；「数学=…」提供 {hint}。</summary>
    private string ResolveTemplate(string subKind, ExamSession session, string fallback)
    {
        var list = Parsing.SubjectTemplates(_store.Settings.SubjectTemplates);
        if (list.Count == 0) return fallback;
        var match = list.LastOrDefault(x => x.Kind == subKind && string.Equals(x.Subject, session.Subject, StringComparison.OrdinalIgnoreCase));
        return match?.Text ?? fallback;
    }

    private string Variant(string template)
    {
        if (!template.Contains("||") && !template.Contains('\n')) return template;
        if (_store.Settings.RandomPool) return Parsing.PickVariant(template);
        return template.Split(["||", "\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
    }

    private string Render(string template, ExamSession session, TimeSpan offset, bool raw = false)
    {
        if (raw) return template;
        var s = _store.Settings;
        var now = Now();
        var minutes = Math.Max(0, (int)Math.Ceiling(offset.TotalMinutes));
        var elapsed = Math.Max(0, (int)(now - session.Exam.Start).TotalMinutes);
        var hint = Parsing.SubjectTemplates(s.SubjectTemplates).LastOrDefault(x => x.Kind is null && string.Equals(x.Subject, session.Subject, StringComparison.OrdinalIgnoreCase))?.Text ?? "";
        var text = Variant(template ?? "");
        var map = new (string Key, string Value)[]
        {
            ("{subject}", session.Subject),
            ("{minutes}", minutes.ToString()),
            ("{seconds}", ((int)offset.TotalSeconds).ToString()),
            ("{start}", session.Exam.Start.ToString("HH:mm:ss")),
            ("{end}", session.Exam.End.ToString("HH:mm:ss")),
            ("{title}", s.ExamTitle),
            ("{room}", s.ExamRoom),
            ("{invigilator}", s.Invigilator),
            ("{date}", session.Exam.Start.ToString("M月d日")),
            ("{weekday}", Parsing.WeekdayName(session.Exam.Start.DayOfWeek)),
            ("{elapsed}", elapsed.ToString()),
            ("{extended}", session.ExtendedMinutes.ToString()),
            ("{hint}", hint)
        };
        foreach (var (key, value) in map) text = text.Replace(key, value, StringComparison.OrdinalIgnoreCase);
        return text.Trim();
    }

    /// <summary>设置页的模板预览：用示例数据渲染，不触发任何提醒。</summary>
    public string PreviewTemplate(string template)
    {
        var s = _store.Settings;
        var start = DateTime.Today.AddHours(9); var end = start.AddHours(2);
        var sample = new ExamSession
        {
            Exam = new ExamDefinition { Id = "preview", Subject = string.IsNullOrWhiteSpace(s.DefaultSubject) ? "数学" : s.DefaultSubject, Start = start, End = end },
            ArmedAt = start, CloseAt = end
        };
        return Render(template, sample, TimeSpan.FromMinutes(5));
    }

    // ───────────────────────── 操作 ─────────────────────────

    public void StartDemo()
    {
        lock (_gate) { if (_session is not null) throw new InvalidOperationException("已有考试模式正在运行，请先停止。"); }
        var now = Now();
        var exam = new ExamDefinition
        {
            Id = "demo-" + Guid.NewGuid().ToString("N"), Subject = string.IsNullOrWhiteSpace(_store.Settings.DefaultSubject) ? "数学" : _store.Settings.DefaultSubject,
            Start = now.AddSeconds(12), End = now.AddSeconds(72), PlanName = "90 秒全链路演练"
        };
        Arm(exam, now, null, demo: true);
    }

    /// <summary>临时考试：不依赖课表，立即（或若干分钟后）开始。</summary>
    public void StartQuick(string subject, int durationMinutes, int delayMinutes)
    {
        subject = (subject ?? "").Trim();
        if (subject.Length is 0 or > 40) throw new ArgumentException("科目名称应为 1—40 个字符");
        if (durationMinutes is < 1 or > 600) throw new ArgumentException("时长应为 1—600 分钟");
        if (delayMinutes is < 0 or > 240) throw new ArgumentException("延后开始应为 0—240 分钟");
        lock (_gate) { if (_session is not null) throw new InvalidOperationException("已有考试模式正在运行，请先停止。"); }
        var now = Now();
        var start = delayMinutes == 0 ? now.AddSeconds(15) : now.AddMinutes(delayMinutes);
        var exam = new ExamDefinition
        {
            Id = "quick-" + Guid.NewGuid().ToString("N"), Subject = subject,
            Start = start, End = start.AddMinutes(durationMinutes), PlanName = "临时考试", IsManual = true
        };
        Arm(exam, now, null, confirmed: true, subject: subject);
    }

    public async Task SendTestAsync(string kind = "before")
    {
        var (channel, mask, text) = kind switch
        {
            "start" => (ExamNotificationProvider.ChannelStart, "测试 · 开考", "这是开考提示的测试。"),
            "during" => (ExamNotificationProvider.ChannelDuring, "测试 · 考试时间提醒", "这是考试中提醒的测试，距离结束还有 15 分钟。"),
            "end" => (ExamNotificationProvider.ChannelEnd, "测试 · 考试结束", "这是考试结束提示的测试。"),
            "notice" => (ExamNotificationProvider.ChannelNotice, "测试 · 考场提示", "这是考场提示的测试。"),
            _ => (ExamNotificationProvider.ChannelBefore, "考试模式 · 测试", "这是一条考试模式测试提醒。语音、横幅和提醒渠道均已连通。")
        };
        await _notifications.ShowAsync(channel, mask, text, text, !IsMuted);
    }

    public void SetSubject(string subject)
    {
        subject = subject.Trim();
        if (subject.Length == 0 || subject.Length > 40) throw new ArgumentException("科目名称应为 1—40 个字符");
        lock (_gate)
        {
            if (_session is null) return;
            _session.SubjectOverride = subject;
            _session.SubjectConfirmed = true;
            if (!_session.IsDemo) ApplyOffsets(_session);   // 分科目提醒计划随科目切换
            _revision++;
        }
        _store.Settings.DefaultSubject = subject == "其他 / 自定义" ? "" : subject;
        _store.RequestSave();
        Log($"考试科目已确认为 {subject}");
        _audit.Write("看板", "确认科目", subject);
    }

    /// <summary>手动终止：立即停止铃声与语音、撤回横幅、清空待发提醒；本场考试当天不再触发。</summary>
    public void StopManually(string reason = "手动终止", string actor = "本机")
    {
        ExamSession? session;
        lock (_gate) session = _session;
        if (session is null)
        {
            StopAllSound();
            return;
        }
        EndSession(session, reason, "手动终止", dismiss: true, interrupt: true, actor);
    }

    private void EndSession(ExamSession session, string reason, string result, bool dismiss, bool interrupt, string actor = "系统", bool keepWeb = false)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_session, session)) return;
            _session = null; _muted = false; _ticker = ""; _revision++;
        }
        try { session.Cts.Cancel(); } catch { /* ignored */ }
        if (interrupt)
        {
            while (_queue.Reader.TryRead(out _)) { }   // 清掉尚未发出的提醒
            StopAllSound();
            _notifications.CancelAll();                // 撤回排队中/显示中的横幅，同时清空语音队列
        }
        if (dismiss && !session.IsDemo)
        {
            _journal.Dismiss(session.Exam.Id);
            lock (_gate) _dismissedText = $"「{session.Subject}」已被手动终止，本场不会再次触发。";
        }
        else MarkFinished(session.Exam.Id);

        try { _journal.AddHistory(BuildRecord(session, result)); }
        catch (Exception ex) { _logger.LogDebug(ex, "写入考试历史失败"); }

        Log(dismiss && !session.IsDemo
            ? $"考试模式已停止：{reason}。声音已关闭，本场考试今天不会再次触发（可在设置页或看板点击「恢复」）"
            : $"考试模式已停止：{reason}");
        if (result is "手动终止" or "提前结束") _audit.Write(actor, result, $"{session.Subject}：{reason}");
        _events.RaiseStopped(session, result);
        if (!keepWeb)
        {
            _guards.Leave();
            _ = Task.Run(_web.StopAsync);
        }
    }

    private HistoryRecord BuildRecord(ExamSession session, string result)
    {
        var s = _store.Settings;
        var now = Now();
        var actualEnd = now < session.Exam.End ? now : session.Exam.End;
        var room = session.Exam.Room.Length > 0 ? session.Exam.Room : s.ExamRoom;
        lock (_gate)
        {
            var paused = session.TotalPaused + (session.PausedAt is { } pa ? now - pa : TimeSpan.Zero);
            var planned = Math.Max(0, (session.Exam.End - session.Exam.Start - session.TotalPaused).TotalMinutes - session.ExtendedMinutes);
            return new HistoryRecord
            {
                Id = session.Exam.Id, Subject = session.Subject, Start = session.Exam.Start, End = session.Exam.End,
                FinishedAt = now, Result = result, ExtendedMinutes = session.ExtendedMinutes, RemindersFired = session.Fired.Count,
                Title = s.ExamTitle, Room = room, Invigilator = s.Invigilator,
                ActualMinutes = Math.Max(0, Math.Round((actualEnd - session.Exam.Start - paused).TotalMinutes, 1)),
                PlannedMinutes = Math.Round(planned, 1),
                PauseCount = session.Pauses.Count + (session.PausedAt is not null ? 1 : 0),
                PausedSeconds = (int)Math.Round(paused.TotalSeconds),
                Pauses = session.Pauses.ToList(),
                BellOk = session.BellOk, BellFail = session.BellFail, BannerOk = session.BannerOk, BannerFail = session.BannerFail, SpeechCount = session.SpeechCount,
                Incidents = session.Incidents.ToList(), Corrections = session.Corrections.ToList(), Timeline = session.Timeline.ToList()
            };
        }
    }

    /// <summary>立刻停止所有声音：铃声、横幅语音。</summary>
    public void StopAllSound()
    {
        _bells.StopAll();
        SpeechControl.Clear();
    }

    /// <summary>撤销今天的「手动终止」标记，下一次扫描时若仍在窗口内会重新启用。</summary>
    public void ResumeDismissed(string actor = "本机")
    {
        var n = _journal.ClearDismissed();
        _lastScan = DateTime.MinValue;
        _scheduleDirty = true;
        lock (_gate) { _dismissedText = ""; _revision++; }
        Log($"已恢复被手动终止的考试（{n} 项），将在下一次扫描时重新启用");
        _audit.Write(actor, "恢复被终止的考试", $"{n} 项");
    }

    public void Extend(int minutes, string actor = "设置页", string? confirmCode = null, bool enforceConfirm = false)
    {
        if (minutes is < 1 or > 180) throw new ArgumentException("延时应为 1—180 分钟");
        var s = _store.Settings;
        var now = Now();
        // 二次确认：超过阈值的延时需要监考确认码（固定码，或一次性确认码显示在教师机主界面上）。
        if (enforceConfirm && minutes > s.ExtendConfirmMinutes)
        {
            if (s.ExtendConfirmCode.Length > 0)
            {
                if (!PinCrypto.Verify(s.ExtendConfirmCode, confirmCode)) throw new ConfirmRequiredException($"延时超过 {s.ExtendConfirmMinutes} 分钟，请输入监考确认码");
            }
            else
            {
                string expected; DateTime until;
                lock (_gate) { expected = _confirmCode; until = _confirmUntil; }
                if (string.IsNullOrEmpty(confirmCode) || confirmCode != expected || now > until)
                {
                    var code = Random.Shared.Next(100000, 999999).ToString();
                    lock (_gate) { _confirmCode = code; _confirmUntil = now.AddMinutes(2); }
                    Log($"延时 {minutes} 分钟需要二次确认，确认码已显示在教师机上（2 分钟内有效）");
                    _ = _notifications.ShowAsync(ExamNotificationProvider.ChannelNotice, "延时确认码", $"延时 {minutes} 分钟的确认码：{code}（2 分钟内有效）", "", false);
                    throw new ConfirmRequiredException($"延时超过 {s.ExtendConfirmMinutes} 分钟需要二次确认：确认码已显示在教师机 ClassIsland 主界面与设置页，请输入后重试");
                }
                lock (_gate) _confirmCode = "";
            }
        }
        ExamSession session;
        lock (_gate)
        {
            session = _session ?? throw new InvalidOperationException("当前没有考试模式");
            if (session.Phase is ExamPhase.Cooldown or ExamPhase.Closed) throw new InvalidOperationException("考试已结束，不能再延时");
            session.Exam = session.Exam with { End = session.Exam.End.AddMinutes(minutes) };
            session.CloseAt = session.CloseAt.AddMinutes(minutes);
            session.ExtendedMinutes += minutes;
            session.LastCountdown = int.MaxValue;
            // 终止时间后移后，尚未到点的提醒需要重新生效。
            foreach (var offset in session.DuringOffsets)
                if (session.Exam.End - offset > now) session.Fired.Remove($"during:{offset}");
            if (session.EarliestLeaveOffset > TimeSpan.Zero && session.Exam.Start + session.EarliestLeaveOffset > now) session.Fired.Remove("leave");
            _revision++;
        }
        Log($"考试延时 {minutes} 分钟，新的结束时间 {session.Exam.End:HH:mm:ss}");
        _audit.Write(actor, "考试延时", $"{session.Subject} +{minutes} 分钟，新的结束时间 {session.Exam.End:HH:mm:ss}");
        _queue.Writer.TryWrite(new WorkItem(session.Exam.Id, WorkKind.Notice, TimeSpan.FromMinutes(minutes), _store.Settings.ExtensionTemplate, "考试延时", "extension"));
        PushUndo($"延时 +{minutes} 分钟", () => AdjustEnd(-minutes, "撤销"));
    }

    public void EndNow(string actor = "本机")
    {
        var now = Now();
        string subject;
        lock (_gate)
        {
            var session = _session ?? throw new InvalidOperationException("当前没有考试模式");
            if (session.Phase is not (ExamPhase.Running or ExamPhase.Paused)) throw new InvalidOperationException("仅在考试进行中或暂停时可以提前结束");
            if (session.Phase == ExamPhase.Paused && session.PausedAt is { } pa)
            {
                session.Pauses.Add(new PauseRecord { StartedAt = pa, ResumedAt = now, Reason = session.PauseReason });
                session.TotalPaused += now - pa;
                session.PausedAt = null;
                session.PauseReason = "";
                session.Phase = ExamPhase.Running;
            }
            session.Exam = session.Exam with { End = now };
            session.CloseAt = now.Add(session.IsDemo ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(_store.Settings.AutoCloseMinutes));
            session.EndedEarly = true;
            subject = session.Subject;
            _revision++;
        }
        Log($"{subject}考试被提前结束，将按正常流程播放结束铃");
        _audit.Write(actor, "提前结束考试", subject);
    }

    public void SetMuted(bool muted, string actor = "本机")
    {
        bool wasMuted;
        lock (_gate) { wasMuted = _muted; _muted = muted; _revision++; }
        OnMuteChanged(wasMuted, muted);
        if (muted) StopAllSound();
        Log(muted ? "已静音：铃声与语音关闭，横幅与看板提示保留" : "已取消静音");
        _audit.Write(actor, muted ? "静音" : "取消静音");
    }

    /// <summary>暂停计时：突发状况时冻结倒计时与全部提醒，恢复后自动顺延。</summary>
    public void Pause(string reason = "", string actor = "本机")
    {
        reason = (reason ?? "").Trim();
        var now = Now();
        ExamSession session;
        lock (_gate)
        {
            session = _session ?? throw new InvalidOperationException("当前没有考试模式");
            if (session.Phase == ExamPhase.Paused) throw new InvalidOperationException("考试已处于暂停状态");
            if (session.Phase is not (ExamPhase.Armed or ExamPhase.Running)) throw new InvalidOperationException("仅在考前准备或考试进行中可暂停");
            session.PhaseBeforePause = session.Phase;
            session.Phase = ExamPhase.Paused;
            session.PausedAt = now;
            session.PauseReason = reason;
            _revision++;
        }
        StopAllSound();
        var msg = $"{session.Subject}考试已暂停计时" + (reason.Length > 0 ? $"（{reason}）" : "") + "，请保持安静等待通知。";
        Log(msg, "WARN");
        _audit.Write(actor, "暂停计时", $"{session.Subject} {reason}".Trim());
        _events.RaisePaused(session, reason);
        Announce("notice", "考试已暂停", msg);
        _queue.Writer.TryWrite(new WorkItem(session.Exam.Id, WorkKind.Notice, TimeSpan.Zero, msg, "考试暂停", "pause", Raw: true));
    }

    /// <summary>恢复计时：按暂停时长自动顺延结束时间与所有尚未触发的提醒。</summary>
    public void ResumeTimer(string actor = "本机")
    {
        var now = Now();
        ExamSession session;
        TimeSpan delta;
        lock (_gate)
        {
            session = _session ?? throw new InvalidOperationException("当前没有考试模式");
            if (session.Phase != ExamPhase.Paused || session.PausedAt is not { } started)
                throw new InvalidOperationException("当前未处于暂停状态");
            delta = now - started;
            if (delta < TimeSpan.Zero) delta = TimeSpan.Zero;
            session.Pauses.Add(new PauseRecord { StartedAt = started, ResumedAt = now, Reason = session.PauseReason });
            session.TotalPaused += delta;
            if (session.PhaseBeforePause == ExamPhase.Armed)
                session.Exam = session.Exam with { Start = session.Exam.Start + delta, End = session.Exam.End + delta };
            else
                session.Exam = session.Exam with { End = session.Exam.End + delta };
            session.CloseAt += delta;
            session.Phase = session.PhaseBeforePause;
            session.PausedAt = null;
            session.PauseReason = "";
            session.LastCountdown = int.MaxValue;
            session.LastTickSecond = int.MaxValue;
            _revision++;
        }
        var shiftText = delta.TotalMinutes >= 1 ? $"{(int)delta.TotalMinutes} 分 {delta.Seconds} 秒" : $"{Math.Max(1, (int)Math.Round(delta.TotalSeconds))} 秒";
        var msg = $"{session.Subject}考试已恢复计时，所有提醒自动顺延 {shiftText}，新的结束时间 {session.Exam.End:HH:mm:ss}。";
        Log(msg);
        _audit.Write(actor, "恢复计时", $"{session.Subject} 顺延 {shiftText}");
        _events.RaiseResumed(session, shiftText);
        Announce("notice", "恢复计时", msg);
        _queue.Writer.TryWrite(new WorkItem(session.Exam.Id, WorkKind.Notice, TimeSpan.Zero, msg, "恢复计时", "resume", Raw: true));
        EvaluateRules(session, now, justResumed: true);
    }

    /// <summary>更新当前试卷页码进度（用于触发「进入最后一页」「页码>=N」等规则）。</summary>
    public void SetPage(int current, int total, string actor = "本机")
    {
        if (total is < 0 or > 200) throw new ArgumentException("总页数应为 0—200");
        current = Math.Clamp(current, 0, Math.Max(total, 200));
        ExamSession session;
        lock (_gate)
        {
            session = _session ?? throw new InvalidOperationException("当前没有考试模式");
            session.TotalPages = total;
            session.CurrentPage = current;
            _revision++;
        }
        Log($"试卷进度更新：第 {current} / {total} 页");
        _audit.Write(actor, "更新页码进度", $"{current}/{total}");
        if (session.Phase == ExamPhase.Running) EvaluateRules(session, Now(), justResumed: false);
    }

    // —— 考场记录：事件、滚动通知、试题更正 ——

    public void AddIncident(string type, string note, string seat, string actor)
    {
        type = (type ?? "").Trim(); note = (note ?? "").Trim(); seat = (seat ?? "").Trim();
        if (type.Length is 0 or > 20) throw new ArgumentException("事件类型应为 1—20 个字符");
        if (note.Length > 120 || seat.Length > 20) throw new ArgumentException("说明或座位号过长");
        lock (_gate)
        {
            var session = _session ?? throw new InvalidOperationException("当前没有考试模式");
            session.Incidents.Add(new IncidentRecord { At = Now(), Type = type, Note = note, Seat = seat, Actor = actor });
            _revision++;
        }
        Log($"考场记录：{type}{(seat.Length > 0 ? " · 座位 " + seat : "")}{(note.Length > 0 ? " · " + note : "")}");
        _audit.Write(actor, "考场记录", $"{type} {seat} {note}".Trim());
    }

    /// <summary>设置 / 清除看板底部的滚动通知（空文本即清除）。</summary>
    public void SetTicker(string text, string actor)
    {
        text = (text ?? "").Trim();
        if (text.Length > 200) throw new ArgumentException("滚动通知不能超过 200 个字符");
        lock (_gate)
        {
            if (_session is null && text.Length > 0) throw new InvalidOperationException("当前没有考试模式");
            _ticker = text; _revision++;
        }
        Log(text.Length == 0 ? "已清除滚动通知" : "滚动通知：" + text);
        _audit.Write(actor, text.Length == 0 ? "清除滚动通知" : "发布滚动通知", text);
    }

    /// <summary>考中发布试题更正 / 补充说明：大字覆盖层、横幅、记录发布时间。</summary>
    public void PostCorrection(string text, string actor)
    {
        text = (text ?? "").Trim();
        if (text.Length is 0 or > 200) throw new ArgumentException("更正内容应为 1—200 个字符");
        ExamSession session;
        lock (_gate)
        {
            session = _session ?? throw new InvalidOperationException("当前没有考试模式");
            session.Corrections.Add(new CorrectionRecord { Id = session.Corrections.Count + 1, At = Now(), Text = text, Actor = actor });
            _revision++;
        }
        Log("试题更正：" + text);
        _audit.Write(actor, "发布试题更正", text);
        Announce("correction", "试题更正", text);
        _queue.Writer.TryWrite(new WorkItem(session.Exam.Id, WorkKind.Notice, TimeSpan.Zero, text, "试题更正", "correction", Raw: true));
    }

    // —— 调试：模拟某天 ——

    public void StartSimulation(DateTime when)
    {
        lock (_gate) { if (_session is not null) throw new InvalidOperationException("已有考试模式正在运行，请先停止。"); }
        _sim = when - _clock.GetCurrentLocalDateTime();
        _previousNow = Now(); _lastScan = DateTime.MinValue; _scheduleDirty = true;
        lock (_finished) _finished.Clear();
        Log($"进入「模拟某天」调试模式：引擎时间设为 {when:yyyy-MM-dd HH:mm:ss}，铃声与提醒会真实触发");
        _audit.Write("本机", "开始模拟", when.ToString("yyyy-MM-dd HH:mm:ss"));
        lock (_gate) _revision++;
    }

    public void StopSimulation()
    {
        lock (_gate) { if (_session is not null) throw new InvalidOperationException("请先停止当前考试模式，再退出模拟。"); }
        _sim = TimeSpan.Zero; _previousNow = Now(); _lastScan = DateTime.MinValue; _scheduleDirty = true;
        lock (_finished) _finished.Clear();
        Log("已退出「模拟某天」调试模式，恢复真实时间");
        _audit.Write("本机", "结束模拟");
        lock (_gate) _revision++;
    }

    public void NoteBlocked(string source)
    {
        lock (_gate) { if (!_blockedSources.Add(source)) return; }
        Log($"考试免打扰已屏蔽来源 {source} 的提醒；如需放行，可将此 ID 加入设置页的免打扰白名单");
    }

    public void OpenDashboard() => OpenPage("");

    public void OpenPage(string relativePath)
    {
        if (_web.IsRunning) { _web.OpenPage(relativePath); return; }
        _ = Task.Run(async () =>
        {
            try { await _web.StartAsync(); _web.OpenPage(relativePath); }
            catch (Exception ex) { _logger.LogWarning(ex, "手动打开考试网页失败"); }
        });
    }

    public string ExportIcs(int days = 30) => Reports.ToIcs(_scanner.ScanRange(Now().Date, days), _store.Settings);
    public object AnnualData(int year) => Reports.BuildAnnualData(year, _journal.All(), _store.Settings);
    public string AnnualHtml(int year) => Reports.ToAnnualHtml(year, _journal.All(), _store.Settings);
    public string SemesterHtml() => _semesterReports.GenerateHtml();
    public string RetrospectiveHtml(int index)
    {
        var rec = ReportSource(index) ?? throw new InvalidOperationException("没有可复盘的考试记录");
        return Reports.ToRetrospectiveHtml(rec, _store.Settings);
    }

    /// <summary>按当前设置生成提醒计划预览（优先使用当前/下一场真实考试，否则用示例）。</summary>
    public string PreviewPlan()
    {
        var (exam, sample, plan) = CurrentPlan();
        var head = sample ? $"示例考试 {exam.Start:HH:mm}—{exam.End:HH:mm}（今日课表中没有考试）" : $"{exam.Subject} {exam.Start:HH:mm}—{exam.End:HH:mm}";
        return head + Environment.NewLine + string.Join(Environment.NewLine, plan.Select(e => $"{e.At:HH:mm:ss}  {e.Label}"));
    }

    private (ExamDefinition Exam, bool Sample, List<PlanEntry> Plan) CurrentPlan()
    {
        var now = Now();
        ExamDefinition? exam; ExamSession? session;
        lock (_gate) { session = _session; exam = _session?.Exam ?? _today.Where(x => x.End > now).OrderBy(x => x.Start).FirstOrDefault(); }
        var sample = exam is null;
        exam ??= new ExamDefinition { Id = "sample", Subject = "示例", Start = now.Date.AddHours(9), End = now.Date.AddHours(11) };
        var plan = session is not null ? PlanBuilder.FromSession(session, _store.Settings.ReminderRules) : PlanBuilder.FromSettings(_store.Settings, exam.Start, exam.End, sample ? null : exam.Subject);
        return (exam, sample, plan);
    }

    /// <summary>看板「提醒预演」：整场考试的提醒时间线（不触发任何声音）。</summary>
    public PlanDto PlanForDashboard()
    {
        var (exam, sample, plan) = CurrentPlan();
        return new PlanDto
        {
            Title = sample ? "示例考试 · 提醒预演" : $"{exam.Subject} · 提醒预演",
            StartIso = exam.Start.ToString("o"), EndIso = exam.End.ToString("o"),
            Entries = plan.Select(e => new PlanEntryDto { AtIso = e.At.ToString("o"), Kind = e.Kind, Label = e.Label }).ToList()
        };
    }

    /// <summary>某场历史考试的提醒回放（index 0 为最近一场）。</summary>
    public PlanDto ReplayPlan(int index)
    {
        var all = _journal.All().Where(h => h.Timeline.Count > 0).ToList();
        if (index < 0 || index >= all.Count) return new PlanDto { Title = "没有可回放的记录" };
        var h = all[index];
        return new PlanDto
        {
            Title = $"{h.Subject} · {h.Start:M月d日 HH:mm} · 提醒回放",
            StartIso = h.Start.ToString("o"), EndIso = h.End.AddMinutes(h.ExtendedMinutes).ToString("o"),
            Entries = h.Timeline.Select(t => new PlanEntryDto { AtIso = t.At.ToString("o"), Kind = t.Kind, Label = t.Text + (t.BellOk && t.BannerOk ? "" : "（送达异常）") }).ToList()
        };
    }

    public HistoryRecord? ReportSource(int index)
    {
        if (index < 0)
        {
            ExamSession? live;
            lock (_gate) live = _session;
            if (live is not null) return BuildRecord(live, "进行中");
            return _journal.Recent(1).FirstOrDefault();
        }
        return _journal.All().ElementAtOrDefault(index);
    }

    // ───────────────────────── 状态输出 ─────────────────────────

    public ExamStateDto GetState()
    {
        var now = Now();
        var settings = _store.Settings;
        var thresholds = Parsing.Thresholds(settings.SubjectThresholds);
        lock (_gate)
        {
            var dto = new ExamStateDto
            {
                ServerNowUnixMs = new DateTimeOffset(now.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(now, DateTimeKind.Local) : now).ToUnixTimeMilliseconds(),
                ClockOffsetSeconds = HostClockInfo.ReadTimeOffsetSeconds(),
                FullscreenRequested = settings.AutoFullscreen,
                NextExamText = _nextExamText,
                NextStartIso = _nextStart?.ToString("o") ?? "",
                Revision = _revision,
                Events = _eventLog.Where(e => !e.Contains("[DEBUG]")).TakeLast(12).Reverse().ToArray(),
                Version = typeof(ExamEngine).Assembly.GetName().Version?.ToString(3) ?? "",
                Muted = _muted,
                CanResume = _dismissedText.Length > 0,
                DismissedText = _dismissedText,
                Title = settings.ExamTitle, Room = settings.ExamRoom, Invigilator = settings.Invigilator,
                Motto = settings.Motto, Rules = Parsing.Lines(settings.RulesText),
                Theme = settings.Theme, FontScale = settings.FontScale,
                WarnMinutes = settings.WarnMinutes, DangerMinutes = settings.DangerMinutes,
                Announcement = _announcement,
                Simulating = IsSimulating, Projector = settings.ProjectorMode, Touch = settings.TouchMode, AntiBurnIn = settings.AntiBurnIn,
                ClockStyle = settings.ClockStyle, SchoolName = settings.SchoolName, SchoolMotto = settings.SchoolMotto,
                HasLogo = SafeExists(settings.LogoPath), HasBackground = SafeExists(settings.BackgroundPath),
                Modules = Parsing.Modules(settings.Modules) is { Length: > 0 } m ? m : Parsing.AllModules,
                ColorNormal = settings.ColorNormal, ColorWarn = settings.ColorWarn, ColorDanger = settings.ColorDanger,
                Ticker = _ticker, ExamDayText = _examDayText, ExtendConfirmMinutes = settings.ExtendConfirmMinutes,
                PinLevels = new[] { Access.EffectivePin(settings, 1), Access.EffectivePin(settings, 2), Access.EffectivePin(settings, 3) }.Where(x => x.Length > 0).Distinct().Count(),
                Replays = _journal.All().Where(h => h.Timeline.Count > 0).Take(8).Select(h => $"{h.Start:MM-dd HH:mm} {h.Subject}").ToArray(),
                WeekParityText = _scanner.GetWeekParityText(now.Date),
                IncidentTypes = Parsing.IncidentTypes(settings.CustomIncidentTypes),
                Conflicts = _conflicts.Take(5).Select(c => c.Message).ToArray(),
                FinalTickSeconds = settings.FinalTickSeconds,
                FinalTickStyle = settings.FinalTickStyle,
                FinalTickVolume = settings.FinalTickVolume,
                EventDriven = _watcher.IsSubscribed,
                LastSyncReason = _lastSyncReason
            };
            var currentId = _session?.Exam.Id;
            dto.Today = _today.Select(x => new TodayExamDto
            {
                Id = x.Id, Subject = x.Id == currentId ? _session!.Subject : x.Subject,
                StartIso = x.Start.ToString("o"), EndIso = x.End.ToString("o"),
                Status = x.Id == currentId ? "running"
                    : _journal.IsDismissed(x.Id) ? "dismissed"
                    : IsFinished(x.Id) || x.End <= now ? "done" : "upcoming"
            }).ToArray();

            if (_session is null)
            {
                dto.Subjects = _scanner.GetSubjects();
                return dto;
            }
            var s = _session;
            dto.Active = true; dto.Phase = s.Phase.ToString(); dto.Subject = s.Subject; dto.DetectedSubject = s.Exam.Subject;
            dto.SubjectConfirmed = s.SubjectConfirmed; dto.StartIso = s.Exam.Start.ToString("o"); dto.EndIso = s.Exam.End.ToString("o");
            dto.CloseIso = s.CloseAt.ToString("o"); dto.Demo = s.IsDemo; dto.Subjects = _scanner.GetSubjects(s.Exam.Subject);
            if (s.Exam.Room.Length > 0) dto.Room = s.Exam.Room;
            dto.ExtendedMinutes = s.ExtendedMinutes; dto.EndedEarly = s.EndedEarly; dto.FiredCount = s.Fired.Count;
            dto.Paused = s.Phase == ExamPhase.Paused;
            dto.PausedAtIso = s.PausedAt?.ToString("o") ?? "";
            dto.PauseReason = s.PauseReason;
            dto.TotalPausedSeconds = (int)Math.Round((s.TotalPaused + (s.PausedAt is { } pa ? now - pa : TimeSpan.Zero)).TotalSeconds);
            dto.PauseCount = s.Pauses.Count + (s.PausedAt is not null ? 1 : 0);
            dto.CurrentPage = s.CurrentPage;
            dto.TotalPages = s.TotalPages;
            dto.IncidentCount = s.Incidents.Count;
            if (s.Exam.SplitCount > 1)
                dto.SplitLabel = $"拆分连考 {s.Exam.SplitIndex}/{s.Exam.SplitCount}" + (s.SeamlessHandover ? " · 无缝衔接下一场" : "");
            if (thresholds.TryGetValue(s.Subject, out var t)) { dto.WarnMinutes = t.Warn; dto.DangerMinutes = t.Danger; }
            dto.Corrections = s.Corrections.TakeLast(5).Select(c => $"{c.At:HH:mm} {c.Text}").ToArray();
            dto.Incidents = s.Incidents.TakeLast(6).Reverse().Select(i => new IncidentDto { TimeText = i.At.ToString("HH:mm"), Type = i.Type, Seat = i.Seat, Note = i.Note }).ToArray();
            var evalNow = s.PausedAt ?? now;
            var effectivePhase = s.Phase == ExamPhase.Paused ? s.PhaseBeforePause : s.Phase;
            dto.PhaseText = s.Phase switch { ExamPhase.Armed => "距离考试开始", ExamPhase.Running => "距离考试结束", ExamPhase.Paused => "考试已暂停", ExamPhase.Cooldown => "考试已结束", _ => "考试模式已关闭" };
            var (from, to) = effectivePhase switch
            {
                ExamPhase.Armed => (s.Exam.Start.AddMinutes(-settings.ArmMinutes), s.Exam.Start),
                ExamPhase.Running => (s.Exam.Start, s.Exam.End),
                _ => (s.Exam.End, s.CloseAt)
            };
            dto.Progress = to > from ? Math.Clamp((evalNow - from).TotalSeconds / (to - from).TotalSeconds, 0, 1) : 1;

            if (effectivePhase != ExamPhase.Cooldown && to > from)
            {
                var span = (to - from).TotalSeconds;
                dto.Markers = PlanBuilder.FromSession(s, settings.ReminderRules)
                    .Where(e => e.Kind is not ("start" or "end") && e.At > from && e.At < to)
                    .Select(e => new MarkerDto { F = (e.At - from).TotalSeconds / span, Kind = e.Kind, Label = $"{e.At:HH:mm} {e.Label}" })
                    .ToArray();
            }
            if (s.LateEntryOffset > TimeSpan.Zero && s.Exam.Start + s.TotalPaused + s.LateEntryOffset < s.Exam.End) dto.LateEntryIso = (s.Exam.Start + s.TotalPaused + s.LateEntryOffset).ToString("o");
            if (s.EarliestLeaveOffset > TimeSpan.Zero && s.Exam.Start + s.TotalPaused + s.EarliestLeaveOffset < s.Exam.End) dto.EarliestLeaveIso = (s.Exam.Start + s.TotalPaused + s.EarliestLeaveOffset).ToString("o");
            if (effectivePhase == ExamPhase.Running)
            {
                var elapsed = evalNow - s.Exam.Start - s.TotalPaused;
                dto.PacingText = s.Pacing.Where(p => p.At <= elapsed).Select(p => p.Text).LastOrDefault() ?? "";
            }
            AugmentState(dto, s, now);
            return dto;
        }
    }

    private static bool SafeExists(string path)
    {
        try { return !string.IsNullOrWhiteSpace(path) && File.Exists(path); } catch { return false; }
    }

    private void Bump() { lock (_gate) _revision++; }

    private void Log(string text, string level = "INFO")
    {
        lock (_gate) { _eventLog.Add($"{DateTime.Now:HH:mm:ss}  {text}"); if (_eventLog.Count > 80) _eventLog.RemoveAt(0); _revision++; }
        _journal.Write(text, level);
        if (level == "INFO") _logger.LogInformation("{ExamEvent}", text);
        else _logger.LogWarning("{ExamEvent}", text);
    }

    private enum WorkKind { Before, Prebell, Start, During, Notice, End }
    private sealed record WorkItem(string ExamId, WorkKind Kind, TimeSpan Offset, string? Template = null, string? Mask = null, string? Sub = null, List<WorkItem>? Merged = null, bool Raw = false, bool Silent = false);
}

public sealed class PlanEntryDto
{
    public string AtIso { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed class PlanDto
{
    public string Title { get; set; } = "";
    public string StartIso { get; set; } = "";
    public string EndIso { get; set; } = "";
    public List<PlanEntryDto> Entries { get; set; } = [];
}

internal static class HostClockInfo
{
    public static double? ReadTimeOffsetSeconds()
    {
        try
        {
            var host = IAppHost.Host;
            if (host is null) return null;
            var type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("ClassIsland.Services.SettingsService", false)).FirstOrDefault(t => t is not null);
            var service = type is null ? null : host.Services.GetService(type);
            var settings = service?.GetType().GetProperty("Settings")?.GetValue(service);
            var value = settings?.GetType().GetProperty("TimeOffsetSeconds")?.GetValue(settings);
            return value is double d ? d : null;
        }
        catch { return null; }
    }
}
