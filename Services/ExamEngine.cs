using System.Threading.Channels;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;
using ExamMode.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

public sealed class ExamEngine : BackgroundService
{
    private readonly IExactTimeService _clock;
    private readonly SettingsStore _store;
    private readonly ExamScanner _scanner;
    private readonly IExamNotifier _notifications;
    private readonly BellService _bells;
    private readonly ExamWebServer _web;
    private readonly ExamJournal _journal;
    private readonly ILogger<ExamEngine> _logger;
    private readonly object _gate = new();
    private readonly Channel<WorkItem> _queue = Channel.CreateUnbounded<WorkItem>();
    private readonly List<string> _events = [];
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

    public ExamEngine(IExactTimeService clock, SettingsStore store, ExamScanner scanner,
        IExamNotifier notifications, BellService bells, ExamWebServer web, ExamJournal journal, ILogger<ExamEngine> logger)
    {
        _clock = clock; _store = store; _scanner = scanner;
        _notifications = notifications; _bells = bells; _web = web; _journal = journal; _logger = logger;
        _web.Attach(this);
        _previousNow = _clock.GetCurrentLocalDateTime();
    }

    // ───────────────────────── 对外状态 ─────────────────────────

    public bool IsSuppressionActive
    {
        get
        {
            lock (_gate)
            {
                if (!_store.Settings.SuppressOtherNotifications || _session is null) return false;
                return _session.Phase == ExamPhase.Running || (_session.Phase == ExamPhase.Armed && _store.Settings.SuppressDuringArmed);
            }
        }
    }

    public bool IsMuted { get { lock (_gate) return _muted; } }
    public bool HasSession { get { lock (_gate) return _session is not null; } }
    public bool CanResume { get { lock (_gate) return _dismissedText.Length > 0; } }

    public string StatusText
    {
        get { lock (_gate) return _session is null ? _nextExamText : $"{_session.Subject} · {_session.Exam.Start:HH:mm}—{_session.Exam.End:HH:mm}"; }
    }

    /// <summary>设置页用：当前阶段与倒计时的一行文字。</summary>
    public string CountdownText
    {
        get
        {
            var now = _clock.GetCurrentLocalDateTime();
            lock (_gate)
            {
                if (_session is null)
                    return _nextStart is { } next && next > now ? $"距下一场开考 {Clock(next - now)}" : "当前没有进行中的考试模式";
                var s = _session;
                var text = s.Phase switch
                {
                    ExamPhase.Armed => $"距开考 {Clock(s.Exam.Start - now)}",
                    ExamPhase.Running => $"距结束 {Clock(s.Exam.End - now)}",
                    _ => $"考试已结束，{Clock(s.CloseAt - now)} 后自动关闭"
                };
                return (s.IsDemo ? "【演练】" : "") + text + (_muted ? " · 已静音" : "") + (s.ExtendedMinutes > 0 ? $" · 已延时 {s.ExtendedMinutes} 分钟" : "");
            }
        }
    }

    public IReadOnlyList<string> Events { get { lock (_gate) return _events.ToArray(); } }

    public IReadOnlyList<ExamDefinition> TodayExams { get { lock (_gate) return _today.ToArray(); } }

    public string ReadLog() => _journal.ReadTodayLog();
    public string LogFolder => _journal.LogFolder;
    public IReadOnlyList<HistoryRecord> RecentHistory(int count) => _journal.Recent(count);

    public bool CheckPin(string? pin)
    {
        var required = _store.Settings.StopPin;
        return required.Length == 0 || string.Equals(required, pin ?? "", StringComparison.Ordinal);
    }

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
        _bells.StopAll();
        await _web.StopAsync();
        _store.Flush();
        await base.StopAsync(cancellationToken);
    }

    private void Tick()
    {
        var now = _clock.GetCurrentLocalDateTime();
        try { TickCore(now); }
        finally { _previousNow = now; }
    }

    private void TickCore(DateTime now)
    {
        ExamSession? session;
        lock (_gate) session = _session;

        var jump = (now - _previousNow).TotalSeconds;
        if (session is not null && Math.Abs(jump) > 5)
            Log($"检测到时间跳变 {jump:+0.#;-0.#} 秒（校时、系统休眠或手动改时间），已按新时间重新校准提醒");

        if (session is null)
        {
            if (!_store.Settings.Enabled) return;
            if (now - _lastScan > TimeSpan.FromSeconds(1))
            {
                _lastScan = now;
                ScanIdle(now);
            }
            return;
        }

        if (now >= session.CloseAt)
        {
            Log("考试结束后的冷却时间已到，考试模式自动关闭");
            var result = session.IsDemo ? "演练" : session.EndedEarly ? "提前结束" : "正常结束";
            EndSession(session, "自动关闭", result, dismiss: false, interrupt: false);
            return;
        }

        if (now - _lastScan > TimeSpan.FromSeconds(20))
        {
            _lastScan = now;
            var exams = ScanSafely(now.Date);
            lock (_gate) _today = exams;
        }
        if (now - _lastWatchdog > TimeSpan.FromSeconds(5))
        {
            _lastWatchdog = now;
            Watchdog(session);
        }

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
            }
            foreach (var offset in session.BeforeOffsets)
            {
                if (Due(session.Exam.Start - offset, now, TimeSpan.FromSeconds(45)))
                    FireOnce(session, $"before:{offset}", new WorkItem(session.Exam.Id, WorkKind.Before, offset));
            }
            if (session.PrebellOffset > TimeSpan.Zero && Due(session.Exam.Start - session.PrebellOffset, now, TimeSpan.FromSeconds(45)))
                FireOnce(session, "prebell", new WorkItem(session.Exam.Id, WorkKind.Prebell, session.PrebellOffset));
        }
        else if (now < session.Exam.End)
        {
            if (session.Phase != ExamPhase.Running)
            {
                session.Phase = ExamPhase.Running;
                Bump();
                Log($"{session.Subject}考试开始");
            }
            if (Due(session.Exam.Start, now, TimeSpan.FromSeconds(90)))
                FireOnce(session, "start", new WorkItem(session.Exam.Id, WorkKind.Start, TimeSpan.Zero));
            foreach (var offset in session.DuringOffsets)
            {
                var at = session.Exam.End - offset;
                if (at >= session.Exam.Start && Due(at, now, TimeSpan.FromSeconds(45)))
                    FireOnce(session, $"during:{offset}", new WorkItem(session.Exam.Id, WorkKind.During, offset));
            }
            foreach (var point in session.Pacing)
            {
                var at = session.Exam.Start + point.At;
                if (at < session.Exam.End && Due(at, now, TimeSpan.FromSeconds(45)))
                    FireOnce(session, $"pacing:{point.At}", new WorkItem(session.Exam.Id, WorkKind.Notice, point.At, point.Text, "答题节奏"));
            }
            if (session.LateEntryOffset > TimeSpan.Zero && session.Exam.Start + session.LateEntryOffset < session.Exam.End
                && Due(session.Exam.Start + session.LateEntryOffset, now, TimeSpan.FromSeconds(45)))
                FireOnce(session, "late", new WorkItem(session.Exam.Id, WorkKind.Notice, session.LateEntryOffset, _store.Settings.LateEntryTemplate, "入场截止"));
            if (session.EarliestLeaveOffset > TimeSpan.Zero && session.Exam.Start + session.EarliestLeaveOffset < session.Exam.End
                && Due(session.Exam.Start + session.EarliestLeaveOffset, now, TimeSpan.FromSeconds(45)))
                FireOnce(session, "leave", new WorkItem(session.Exam.Id, WorkKind.Notice, session.EarliestLeaveOffset, _store.Settings.EarliestLeaveTemplate, "允许离场"));
        }
        else
        {
            if (session.Phase != ExamPhase.Cooldown)
            {
                session.Phase = ExamPhase.Cooldown;
                Bump();
                Log($"{session.Subject}考试结束；将在 {session.CloseAt:HH:mm:ss} 自动关闭");
            }
            if (Due(session.Exam.End, now, TimeSpan.FromSeconds(90)))
                FireOnce(session, "end", new WorkItem(session.Exam.Id, WorkKind.End, TimeSpan.Zero));
        }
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

    private void ScanIdle(DateTime now)
    {
        var settings = _store.Settings;
        var exams = ScanSafely(now.Date);
        bool InWindow(ExamDefinition x) => now >= x.Start.AddMinutes(-settings.ArmMinutes) && now < x.End.AddMinutes(settings.AutoCloseMinutes);

        var window = exams.Where(x => InWindow(x) && !IsDone(x.Id))
            .OrderBy(x => x.Start > now ? 0 : 1).ThenBy(x => x.Start).FirstOrDefault();
        var next = exams.Where(x => x.End > now && !IsDone(x.Id)).OrderBy(x => x.Start).FirstOrDefault();
        var dismissed = exams.FirstOrDefault(x => InWindow(x) && _journal.IsDismissed(x.Id));

        lock (_gate)
        {
            _today = exams;
            _nextExamText = next is null ? "今日课表中暂未发现考试" : $"下一场：{next.Subject} · {next.Start:HH:mm}—{next.End:HH:mm}";
            _nextStart = next?.Start;
            _dismissedText = dismissed is null ? "" : $"「{dismissed.Subject}」已被手动终止，本场不会再次触发。";
        }
        if (window is not null) Arm(window, now, exams);
    }

    private void Watchdog(ExamSession session)
    {
        if (session.Phase == ExamPhase.Closed) return;
        if (!_web.IsRunning)
        {
            Log("看板服务意外停止，正在自动重启");
            _ = Task.Run(async () =>
            {
                try { await _web.StartAsync(); }
                catch (Exception ex) { _logger.LogError(ex, "看板服务重启失败"); }
            });
            return;
        }
        if (session.Phase is ExamPhase.Armed or ExamPhase.Running && _web.ShouldReopen())
        {
            var n = _web.Reopen();
            Log($"看板窗口已被关闭，已自动重新打开（第 {n}/3 次）");
        }
    }

    // ───────────────────────── 装载与自查 ─────────────────────────

    private void Arm(ExamDefinition exam, DateTime now, IReadOnlyList<ExamDefinition>? all, bool demo = false, bool confirmed = false, string? subject = null)
    {
        var s = _store.Settings;
        var closeAt = exam.End.Add(demo ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(s.AutoCloseMinutes));
        string? handover = null;
        if (!demo && all is not null)
        {
            var next = all.Where(x => x.Id != exam.Id && x.Start >= exam.End && !IsDone(x.Id)).OrderBy(x => x.Start).FirstOrDefault();
            if (next is not null)
            {
                var candidate = next.Start.AddMinutes(-s.ArmMinutes);
                var floor = exam.End.AddSeconds(30);
                if (candidate < floor) candidate = floor;
                if (candidate < closeAt) { closeAt = candidate; handover = $"紧接着还有「{next.Subject}」，本场将在 {closeAt:HH:mm:ss} 移交给下一场"; }
            }
        }

        var pacing = Parsing.Pacing(s.PacingPlan);
        var session = new ExamSession
        {
            Exam = exam,
            ArmedAt = now,
            CloseAt = closeAt,
            IsDemo = demo,
            SubjectOverride = subject ?? (string.IsNullOrWhiteSpace(s.DefaultSubject) ? null : s.DefaultSubject),
            SubjectConfirmed = confirmed,
            BeforeOffsets = demo
                ? [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(2)]
                : Parsing.Minutes(s.BeforeMinutes),
            DuringOffsets = demo
                ? [TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(8)]
                : Parsing.Minutes(s.DuringMinutes),
            PrebellOffset = demo ? (s.PrebellMinutes > 0 ? TimeSpan.FromSeconds(4) : TimeSpan.Zero) : TimeSpan.FromMinutes(s.PrebellMinutes),
            LateEntryOffset = demo ? (s.LateEntryMinutes > 0 ? TimeSpan.FromSeconds(20) : TimeSpan.Zero) : TimeSpan.FromMinutes(s.LateEntryMinutes),
            EarliestLeaveOffset = demo ? (s.EarliestLeaveMinutes > 0 ? TimeSpan.FromSeconds(35) : TimeSpan.Zero) : TimeSpan.FromMinutes(s.EarliestLeaveMinutes),
            Pacing = demo ? (pacing.Count > 0 ? [new PacingPoint(TimeSpan.FromSeconds(15), pacing[0].Text)] : []) : pacing
        };
        ExamSession? previous;
        lock (_gate) { previous = _session; _session = session; _muted = false; _dismissedText = ""; _revision++; }
        try { previous?.Cts.Cancel(); } catch { /* ignored */ }
        Log($"已启用考试模式：{session.Exam.Subject}，{exam.Start:HH:mm:ss} 开始（{exam.PlanName}）");
        if (handover is not null) Log(handover);
        _ = Task.Run(async () =>
        {
            try
            {
                await _web.StartAsync();
                if (_store.Settings.AutoOpenBrowser && !_web.HasActiveClient) _web.OpenDashboard();
            }
            catch (Exception ex) { _logger.LogError(ex, "考试网页启动失败"); Log("网页启动失败：" + ex.Message); }
        });
    }

    private void Recheck(ExamSession old, DateTime now)
    {
        Log($"距开考 {_store.Settings.RecheckMinutes} 分钟：重新读取课表并核对考试时间、科目");
        var exams = ScanSafely(now.Date);
        lock (_gate) _today = exams;
        var same = exams.FirstOrDefault(x => x.Id == old.Exam.Id);
        if (same is not null)
        {
            if (same.Start != old.Exam.Start || same.End != old.Exam.End || same.Subject != old.Exam.Subject)
            {
                // 保留用户已做的延时，同步课表的最新时间。
                old.Exam = same with { End = same.End.AddMinutes(old.ExtendedMinutes) };
                Bump();
                Log("自查发现课表有调整，已同步最新考试信息");
            }
            else Log("自查完成：课表未变化");
            return;
        }
        var replacement = exams.Where(x => !IsDone(x.Id) && now >= x.Start.AddMinutes(-_store.Settings.ArmMinutes) && now < x.End)
            .OrderBy(x => Math.Abs((x.Start - old.Exam.Start).TotalSeconds)).FirstOrDefault();
        if (replacement is not null)
        {
            Log($"自查发现考试已换为 {replacement.Subject}，重新装载提醒计划");
            Arm(replacement, now, exams);
        }
        else if (now < old.Exam.Start)
        {
            Log("自查发现考试已从课表移除，退出本次考试模式");
            EndSession(old, "课表已移除考试", "课表移除", dismiss: false, interrupt: true);
        }
        else Log("考试进行中课表条目被移除；为避免中断，保留当前考试直到结束");
    }

    // ───────────────────────── 提醒队列 ─────────────────────────

    private void FireOnce(ExamSession session, string key, WorkItem item)
    {
        if (!session.Fired.Add(key)) return;
        _queue.Writer.TryWrite(item);
        Log(item.Kind switch
        {
            WorkKind.Before => $"触发考前提醒：还剩 {Parsing.FormatOffset(item.Offset)}",
            WorkKind.Prebell => "触发预备铃，铃后发送预备提示",
            WorkKind.Start => "触发开考铃，铃后发送开考提示",
            WorkKind.During => $"触发考试中提醒：距离结束 {Parsing.FormatOffset(item.Offset)}",
            WorkKind.Notice => $"触发考场提示：{item.Mask}",
            _ => "触发结束铃，铃后发送结束提示"
        });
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
                var s = _store.Settings;
                var subject = session.Subject;

                var bell = item.Kind switch { WorkKind.Prebell => (BellKind?)BellKind.Prebell, WorkKind.Start => BellKind.Start, WorkKind.End => BellKind.End, _ => null };
                if (bell is { } kind)
                {
                    if (!IsMuted)
                    {
                        try { await _bells.PlayAsync(kind, ct); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        { _logger.LogWarning(ex, "铃声播放失败，继续发送视觉提醒"); Log("铃声播放失败，已继续发送提示"); }
                    }
                    ct.ThrowIfCancellationRequested();
                    lock (_gate) session = _session;
                    if (session is null || session.Exam.Id != item.ExamId) continue;
                }

                var (channel, mask, template, kindName) = item.Kind switch
                {
                    WorkKind.Before => (ExamNotificationProvider.ChannelBefore, "考试准备", s.PrepareTemplate, "before"),
                    WorkKind.Prebell => (ExamNotificationProvider.ChannelBefore, "预备铃", s.PrebellTemplate, "prebell"),
                    WorkKind.Start => (ExamNotificationProvider.ChannelStart, $"{subject} · 开考", s.StartTemplate, "start"),
                    WorkKind.During => (ExamNotificationProvider.ChannelDuring, "考试时间提醒", s.DuringTemplate, "during"),
                    WorkKind.Notice => (ExamNotificationProvider.ChannelNotice, item.Mask ?? "考场提示", item.Template ?? "", "notice"),
                    _ => (ExamNotificationProvider.ChannelEnd, $"{subject} · 考试结束", s.EndTemplate, "end")
                };
                var text = Render(template, session, item.Offset);
                if (text.Length == 0) continue;
                Announce(kindName, mask, text);
                await _notifications.ShowAsync(channel, mask, text, text, !IsMuted, ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.LogError(ex, "考试提醒队列处理失败"); }
        }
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

    private string Render(string template, ExamSession session, TimeSpan offset)
    {
        var s = _store.Settings;
        var now = _clock.GetCurrentLocalDateTime();
        var minutes = Math.Max(0, (int)Math.Ceiling(offset.TotalMinutes));
        var elapsed = Math.Max(0, (int)(now - session.Exam.Start).TotalMinutes);
        var text = template ?? "";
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
            ("{extended}", session.ExtendedMinutes.ToString())
        };
        foreach (var (key, value) in map) text = text.Replace(key, value, StringComparison.OrdinalIgnoreCase);
        return text;
    }

    // ───────────────────────── 操作 ─────────────────────────

    public void StartDemo()
    {
        lock (_gate) { if (_session is not null) throw new InvalidOperationException("已有考试模式正在运行，请先停止。"); }
        var now = _clock.GetCurrentLocalDateTime();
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
        var now = _clock.GetCurrentLocalDateTime();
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
            _revision++;
        }
        _store.Settings.DefaultSubject = subject == "其他 / 自定义" ? "" : subject;
        _store.RequestSave();
        Log($"考试科目已确认为 {subject}");
    }

    /// <summary>手动终止：立即停止铃声与语音、撤回横幅、清空待发提醒；本场考试当天不再触发。</summary>
    public void StopManually(string reason = "手动终止")
    {
        ExamSession? session;
        lock (_gate) session = _session;
        if (session is null)
        {
            StopAllSound();
            return;
        }
        EndSession(session, reason, "手动终止", dismiss: true, interrupt: true);
    }

    private void EndSession(ExamSession session, string reason, string result, bool dismiss, bool interrupt)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_session, session)) return;
            _session = null; _muted = false; _revision++;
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

        try
        {
            _journal.AddHistory(new HistoryRecord
            {
                Subject = session.Subject, Start = session.Exam.Start, End = session.Exam.End,
                FinishedAt = _clock.GetCurrentLocalDateTime(), Result = result,
                ExtendedMinutes = session.ExtendedMinutes, RemindersFired = session.Fired.Count
            });
        }
        catch (Exception ex) { _logger.LogDebug(ex, "写入考试历史失败"); }

        Log(dismiss && !session.IsDemo
            ? $"考试模式已停止：{reason}。声音已关闭，本场考试今天不会再次触发（可在设置页或看板点击「恢复」）"
            : $"考试模式已停止：{reason}");
        _ = Task.Run(_web.StopAsync);
    }

    /// <summary>立刻停止所有声音：铃声、横幅语音。</summary>
    public void StopAllSound()
    {
        _bells.StopAll();
        SpeechControl.Clear();
    }

    /// <summary>撤销今天的「手动终止」标记，下一次扫描时若仍在窗口内会重新启用。</summary>
    public void ResumeDismissed()
    {
        var n = _journal.ClearDismissed();
        _lastScan = DateTime.MinValue;
        lock (_gate) { _dismissedText = ""; _revision++; }
        Log($"已恢复被手动终止的考试（{n} 项），将在下一次扫描时重新启用");
    }

    public void Extend(int minutes)
    {
        if (minutes is < 1 or > 180) throw new ArgumentException("延时应为 1—180 分钟");
        ExamSession session;
        var now = _clock.GetCurrentLocalDateTime();
        lock (_gate)
        {
            session = _session ?? throw new InvalidOperationException("当前没有考试模式");
            if (session.Phase is ExamPhase.Cooldown or ExamPhase.Closed) throw new InvalidOperationException("考试已结束，不能再延时");
            session.Exam = session.Exam with { End = session.Exam.End.AddMinutes(minutes) };
            session.CloseAt = session.CloseAt.AddMinutes(minutes);
            session.ExtendedMinutes += minutes;
            // 终止时间后移后，尚未到点的提醒需要重新生效。
            foreach (var offset in session.DuringOffsets)
                if (session.Exam.End - offset > now) session.Fired.Remove($"during:{offset}");
            if (session.EarliestLeaveOffset > TimeSpan.Zero && session.Exam.Start + session.EarliestLeaveOffset > now) session.Fired.Remove("leave");
            _revision++;
        }
        Log($"考试延时 {minutes} 分钟，新的结束时间 {session.Exam.End:HH:mm:ss}");
        _queue.Writer.TryWrite(new WorkItem(session.Exam.Id, WorkKind.Notice, TimeSpan.FromMinutes(minutes), _store.Settings.ExtensionTemplate, "考试延时"));
    }

    public void EndNow()
    {
        var now = _clock.GetCurrentLocalDateTime();
        string subject;
        lock (_gate)
        {
            var session = _session ?? throw new InvalidOperationException("当前没有考试模式");
            if (session.Phase != ExamPhase.Running) throw new InvalidOperationException("仅在考试进行中可以提前结束");
            session.Exam = session.Exam with { End = now };
            session.CloseAt = now.Add(session.IsDemo ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(_store.Settings.AutoCloseMinutes));
            session.EndedEarly = true;
            subject = session.Subject;
            _revision++;
        }
        Log($"{subject}考试被提前结束，将按正常流程播放结束铃");
    }

    public void SetMuted(bool muted)
    {
        lock (_gate) { _muted = muted; _revision++; }
        if (muted) StopAllSound();
        Log(muted ? "已静音：铃声与语音关闭，横幅与看板提示保留" : "已取消静音");
    }

    public void NoteBlocked(string source)
    {
        lock (_gate) { if (!_blockedSources.Add(source)) return; }
        Log($"考试免打扰已屏蔽来源 {source} 的提醒；如需放行，可将此 ID 加入设置页的免打扰白名单");
    }

    public void OpenDashboard()
    {
        if (_web.IsRunning) { _web.OpenDashboard(); return; }
        _ = Task.Run(async () =>
        {
            try { await _web.StartAsync(); _web.OpenDashboard(); }
            catch (Exception ex) { _logger.LogWarning(ex, "手动打开考试网页失败"); }
        });
    }

    /// <summary>按当前设置生成提醒计划预览（优先使用当前/下一场真实考试，否则用示例）。</summary>
    public string PreviewPlan()
    {
        var now = _clock.GetCurrentLocalDateTime();
        ExamDefinition? exam;
        lock (_gate) exam = _session?.Exam ?? _today.Where(x => x.End > now).OrderBy(x => x.Start).FirstOrDefault();
        var sample = exam is null;
        var start = exam?.Start ?? now.Date.AddHours(9);
        var end = exam?.End ?? now.Date.AddHours(11);
        var plan = PlanBuilder.FromSettings(_store.Settings, start, end);
        var head = sample ? $"示例考试 {start:HH:mm}—{end:HH:mm}（今日课表中没有考试）" : $"{exam!.Subject} {start:HH:mm}—{end:HH:mm}";
        return head + Environment.NewLine + string.Join(Environment.NewLine, plan.Select(e => $"{e.At:HH:mm:ss}  {e.Label}"));
    }

    // ───────────────────────── 状态输出 ─────────────────────────

    public ExamStateDto GetState()
    {
        var now = _clock.GetCurrentLocalDateTime();
        var settings = _store.Settings;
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
                Events = _events.TakeLast(12).Reverse().ToArray(),
                Version = typeof(ExamEngine).Assembly.GetName().Version?.ToString(3) ?? "",
                Muted = _muted,
                CanResume = _dismissedText.Length > 0,
                DismissedText = _dismissedText,
                Title = settings.ExamTitle, Room = settings.ExamRoom, Invigilator = settings.Invigilator,
                Motto = settings.Motto, Rules = Parsing.Lines(settings.RulesText),
                Theme = settings.Theme, FontScale = settings.FontScale,
                WarnMinutes = settings.WarnMinutes, DangerMinutes = settings.DangerMinutes,
                Announcement = _announcement
            };
            var currentId = _session?.Exam.Id;
            dto.Today = _today.Select(x => new TodayExamDto
            {
                Subject = x.Id == currentId ? _session!.Subject : x.Subject,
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
            dto.ExtendedMinutes = s.ExtendedMinutes; dto.EndedEarly = s.EndedEarly; dto.FiredCount = s.Fired.Count;
            dto.PhaseText = s.Phase switch { ExamPhase.Armed => "距离考试开始", ExamPhase.Running => "距离考试结束", ExamPhase.Cooldown => "考试已结束", _ => "考试模式已关闭" };
            var (from, to) = s.Phase switch
            {
                ExamPhase.Armed => (s.Exam.Start.AddMinutes(-settings.ArmMinutes), s.Exam.Start),
                ExamPhase.Running => (s.Exam.Start, s.Exam.End),
                _ => (s.Exam.End, s.CloseAt)
            };
            dto.Progress = to > from ? Math.Clamp((now - from).TotalSeconds / (to - from).TotalSeconds, 0, 1) : 1;

            if (s.Phase != ExamPhase.Cooldown && to > from)
            {
                var span = (to - from).TotalSeconds;
                dto.Markers = PlanBuilder.FromSession(s)
                    .Where(e => e.Kind is not ("start" or "end") && e.At > from && e.At < to)
                    .Select(e => new MarkerDto { F = (e.At - from).TotalSeconds / span, Kind = e.Kind, Label = $"{e.At:HH:mm} {e.Label}" })
                    .ToArray();
            }
            if (s.LateEntryOffset > TimeSpan.Zero && s.Exam.Start + s.LateEntryOffset < s.Exam.End) dto.LateEntryIso = (s.Exam.Start + s.LateEntryOffset).ToString("o");
            if (s.EarliestLeaveOffset > TimeSpan.Zero && s.Exam.Start + s.EarliestLeaveOffset < s.Exam.End) dto.EarliestLeaveIso = (s.Exam.Start + s.EarliestLeaveOffset).ToString("o");
            if (s.Phase == ExamPhase.Running)
            {
                var elapsed = now - s.Exam.Start;
                dto.PacingText = s.Pacing.Where(p => p.At <= elapsed).Select(p => p.Text).LastOrDefault() ?? "";
            }
            return dto;
        }
    }

    private void Bump() { lock (_gate) _revision++; }

    private void Log(string text)
    {
        lock (_gate) { _events.Add($"{DateTime.Now:HH:mm:ss}  {text}"); if (_events.Count > 80) _events.RemoveAt(0); _revision++; }
        _journal.Write(text);
        _logger.LogInformation("{ExamEvent}", text);
    }

    private enum WorkKind { Before, Prebell, Start, During, Notice, End }
    private sealed record WorkItem(string ExamId, WorkKind Kind, TimeSpan Offset, string? Template = null, string? Mask = null);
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
