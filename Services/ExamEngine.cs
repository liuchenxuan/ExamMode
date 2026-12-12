using System.Threading.Channels;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;
using ExamMode.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

public sealed class ExamEngine : BackgroundService
{
    private readonly ILessonsService _lessons;
    private readonly IExactTimeService _clock;
    private readonly SettingsStore _store;
    private readonly ExamScanner _scanner;
    private readonly ExamNotificationProvider _notifications;
    private readonly BellService _bells;
    private readonly ExamWebServer _web;
    private readonly ILogger<ExamEngine> _logger;
    private readonly object _gate = new();
    private readonly Channel<WorkItem> _queue = Channel.CreateUnbounded<WorkItem>();
    private readonly List<string> _events = [];
    private ExamSession? _session;
    private DateTime _previousNow;
    private DateTime _lastScan = DateTime.MinValue;
    private string _nextExamText = "正在读取课表…";
    private int _revision;

    public ExamEngine(ILessonsService lessons, IExactTimeService clock, SettingsStore store, ExamScanner scanner,
        ExamNotificationProvider notifications, BellService bells, ExamWebServer web, ILogger<ExamEngine> logger)
    {
        _lessons = lessons; _clock = clock; _store = store; _scanner = scanner;
        _notifications = notifications; _bells = bells; _web = web; _logger = logger;
        _web.Attach(this);
        _previousNow = _clock.GetCurrentLocalDateTime();
    }

    public bool IsSuppressionActive
    {
        get
        {
            lock (_gate)
                return _store.Settings.SuppressOtherNotifications && _session is { Phase: ExamPhase.Armed or ExamPhase.Running };
        }
    }

    public string StatusText
    {
        get { lock (_gate) return _session is null ? _nextExamText : $"{_session.Subject} · {_session.Exam.Start:HH:mm}—{_session.Exam.End:HH:mm}"; }
    }

    public IReadOnlyList<string> Events { get { lock (_gate) return _events.ToArray(); } }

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
            try { BellService.CreateBell(_bells.DefaultStartBell, true); } catch { /* optional asset */ }
        }
        await worker;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_gate) { _session = null; _revision++; }
        await _web.StopAsync();
        _store.Flush();
        await base.StopAsync(cancellationToken);
    }

    private void Tick()
    {
        var now = _clock.GetCurrentLocalDateTime();
        ExamSession? session;
        lock (_gate) session = _session;

        if (session is null)
        {
            if (!_store.Settings.Enabled) { _previousNow = now; return; }
            if (now - _lastScan > TimeSpan.FromSeconds(1))
            {
                _lastScan = now;
                var exams = ScanSafely(now.Date);
                var window = exams.Where(x => now >= x.Start.AddMinutes(-_store.Settings.ArmMinutes) && now < x.End.AddMinutes(_store.Settings.AutoCloseMinutes))
                    .OrderBy(x => x.Start > now ? 0 : 1).ThenBy(x => x.Start).FirstOrDefault();
                var next = exams.Where(x => x.End > now).OrderBy(x => x.Start).FirstOrDefault();
                _nextExamText = next is null ? "今日课表中暂未发现考试" : $"下一场：{next.Subject} · {next.Start:HH:mm}—{next.End:HH:mm}";
                if (window is not null) Arm(window, now);
            }
            _previousNow = now;
            return;
        }

        if (now >= session.CloseAt)
        {
            Log("考试结束后的冷却时间已到，考试模式自动关闭");
            StopSession("自动关闭");
            _previousNow = now;
            return;
        }

        if (now < session.Exam.Start)
        {
            session.Phase = ExamPhase.Armed;
            var recheckAt = session.Exam.Start.AddMinutes(-_store.Settings.RecheckMinutes);
            if (_store.Settings.RecheckMinutes > 0 && !session.TwoMinuteChecked && Due(recheckAt, now, TimeSpan.FromSeconds(90)))
            {
                session.TwoMinuteChecked = true;
                Recheck(session, now);
                session = _session;
                if (session is null) { _previousNow = now; return; }
            }
            foreach (var offset in session.BeforeOffsets)
            {
                var at = session.Exam.Start - offset;
                if (Due(at, now, TimeSpan.FromSeconds(45)))
                    FireOnce(session, $"before:{offset}", new WorkItem(session.Exam.Id, WorkKind.Before, offset));
            }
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
        _previousNow = now;
    }

    private bool Due(DateTime target, DateTime now, TimeSpan startupLateWindow)
        // 正常跨秒与短暂卡顿可补发；休眠后已过容忍窗的旧提醒不集中补播。
        => target <= now && now - target <= startupLateWindow;

    private IReadOnlyList<ExamDefinition> ScanSafely(DateTime date)
    {
        try { return _scanner.Scan(date, _store.Settings.Keywords); }
        catch (Exception ex) { _logger.LogWarning(ex, "读取课表失败"); return []; }
    }

    private void Arm(ExamDefinition exam, DateTime now, bool demo = false)
    {
        var session = new ExamSession
        {
            Exam = exam,
            ArmedAt = now,
            CloseAt = exam.End.Add(demo ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(_store.Settings.AutoCloseMinutes)),
            IsDemo = demo,
            SubjectOverride = string.IsNullOrWhiteSpace(_store.Settings.DefaultSubject) ? null : _store.Settings.DefaultSubject,
            SubjectConfirmed = false,
            BeforeOffsets = demo
                ? [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(2)]
                : ParseMinutes(_store.Settings.BeforeMinutes),
            DuringOffsets = demo
                ? [TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(8)]
                : ParseMinutes(_store.Settings.DuringMinutes)
        };
        lock (_gate) { _session = session; _revision++; }
        Log($"已启用考试模式：{session.Exam.Subject}，{exam.Start:HH:mm:ss} 开始（课表：{exam.PlanName}）");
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
        Log("距开考 2 分钟：重新读取课表并核对考试时间、科目");
        var exams = ScanSafely(now.Date);
        var same = exams.FirstOrDefault(x => x.Id == old.Exam.Id);
        if (same is not null)
        {
            if (same.Start != old.Exam.Start || same.End != old.Exam.End || same.Subject != old.Exam.Subject)
            {
                old.Exam = same;
                Bump();
                Log("自查发现课表有调整，已同步最新考试信息");
            }
            else Log("自查完成：课表未变化");
            return;
        }
        var replacement = exams.Where(x => now >= x.Start.AddMinutes(-_store.Settings.ArmMinutes) && now < x.End)
            .OrderBy(x => Math.Abs((x.Start - old.Exam.Start).TotalSeconds)).FirstOrDefault();
        if (replacement is not null)
        {
            Log($"自查发现考试已换为 {replacement.Subject}，重新装载提醒计划");
            Arm(replacement, now);
        }
        else if (now < old.Exam.Start)
        {
            Log("自查发现考试已从课表移除，退出本次考试模式");
            StopSession("课表已移除考试");
        }
        else Log("考试进行中课表条目被移除；为避免中断，保留当前考试直到结束");
    }

    private void FireOnce(ExamSession session, string key, WorkItem item)
    {
        if (!session.Fired.Add(key)) return;
        _queue.Writer.TryWrite(item);
        Log(item.Kind switch
        {
            WorkKind.Before => $"触发考前提醒：还剩 {FormatOffset(item.Offset)}",
            WorkKind.Start => "触发开考铃，铃后发送开考提示",
            WorkKind.During => $"触发考试中提醒：距离结束 {FormatOffset(item.Offset)}",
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
                if (session is null || session.Exam.Id != item.ExamId) continue;
                var subject = session.Subject;
                if (item.Kind is WorkKind.Start or WorkKind.End)
                {
                    try { await _bells.PlayAsync(item.Kind == WorkKind.Start, token); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    { _logger.LogWarning(ex, "铃声播放失败，继续发送视觉提醒"); Log("铃声播放失败，已继续发送提示"); }
                    lock (_gate) session = _session;
                    if (session is null || session.Exam.Id != item.ExamId) continue;
                }
                switch (item.Kind)
                {
                    case WorkKind.Before:
                        var beforeText = Render(_store.Settings.PrepareTemplate, session, item.Offset);
                        await _notifications.ShowAsync(ExamNotificationProvider.ChannelBefore, "考试准备", beforeText, beforeText);
                        break;
                    case WorkKind.Start:
                        var startText = Render(_store.Settings.StartTemplate, session, item.Offset);
                        await _notifications.ShowAsync(ExamNotificationProvider.ChannelStart, $"{subject} · 开考", startText, startText);
                        break;
                    case WorkKind.During:
                        var duringText = Render(_store.Settings.DuringTemplate, session, item.Offset);
                        await _notifications.ShowAsync(ExamNotificationProvider.ChannelDuring, "考试时间提醒", duringText, duringText);
                        break;
                    case WorkKind.End:
                        var endText = Render(_store.Settings.EndTemplate, session, item.Offset);
                        await _notifications.ShowAsync(ExamNotificationProvider.ChannelEnd, $"{subject} · 考试结束", endText, endText);
                        break;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.LogError(ex, "考试提醒队列处理失败"); }
        }
    }

    private static string Render(string template, ExamSession session, TimeSpan offset)
    {
        var minutes = Math.Max(0, (int)Math.Ceiling(offset.TotalMinutes));
        return (template ?? "").Replace("{subject}", session.Subject, StringComparison.OrdinalIgnoreCase)
            .Replace("{minutes}", minutes.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{seconds}", ((int)offset.TotalSeconds).ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{start}", session.Exam.Start.ToString("HH:mm:ss"), StringComparison.OrdinalIgnoreCase)
            .Replace("{end}", session.Exam.End.ToString("HH:mm:ss"), StringComparison.OrdinalIgnoreCase);
    }

    private static List<TimeSpan> ParseMinutes(string text)
    {
        var values = new SortedSet<double>();
        foreach (var part in (text ?? "").Split([',', '，', ';', '；', '|', ' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (double.TryParse(part, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 && n <= 1440)
                values.Add(n);
        return values.Select(TimeSpan.FromMinutes).ToList();
    }

    public void StartDemo()
    {
        lock (_gate) { if (_session is not null) throw new InvalidOperationException("已有考试模式正在运行，请先停止。"); }
        var now = _clock.GetCurrentLocalDateTime();
        var exam = new ExamDefinition
        {
            Id = "demo-" + Guid.NewGuid().ToString("N"), Subject = string.IsNullOrWhiteSpace(_store.Settings.DefaultSubject) ? "数学" : _store.Settings.DefaultSubject,
            Start = now.AddSeconds(12), End = now.AddSeconds(72), PlanName = "90 秒全链路演练"
        };
        Arm(exam, now, true);
    }

    public async Task SendTestAsync()
    {
        var text = "这是一条考试模式测试提醒。语音、横幅和提醒渠道均已连通。";
        await _notifications.ShowAsync(ExamNotificationProvider.ChannelBefore, "考试模式 · 测试", text, text);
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

    public void StopSession(string reason = "手动停止")
    {
        ExamSession? old;
        lock (_gate) { old = _session; _session = null; _revision++; }
        if (old is not null) Log($"考试模式已停止：{reason}");
        _ = Task.Run(_web.StopAsync);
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

    public ExamStateDto GetState()
    {
        var now = _clock.GetCurrentLocalDateTime();
        lock (_gate)
        {
            var dto = new ExamStateDto
            {
                ServerNowUnixMs = new DateTimeOffset(now.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(now, DateTimeKind.Local) : now).ToUnixTimeMilliseconds(),
                ClockOffsetSeconds = HostClockInfo.ReadTimeOffsetSeconds(),
                FullscreenRequested = _store.Settings.AutoFullscreen,
                NextExamText = _nextExamText,
                Revision = _revision,
                Events = _events.TakeLast(12).Reverse().ToArray()
            };
            if (_session is null)
            {
                dto.Subjects = _scanner.GetSubjects();
                return dto;
            }
            var s = _session;
            dto.Active = true; dto.Phase = s.Phase.ToString(); dto.Subject = s.Subject; dto.DetectedSubject = s.Exam.Subject;
            dto.SubjectConfirmed = s.SubjectConfirmed; dto.StartIso = s.Exam.Start.ToString("o"); dto.EndIso = s.Exam.End.ToString("o");
            dto.CloseIso = s.CloseAt.ToString("o"); dto.Demo = s.IsDemo; dto.Subjects = _scanner.GetSubjects(s.Exam.Subject);
            dto.PhaseText = s.Phase switch { ExamPhase.Armed => "距离考试开始", ExamPhase.Running => "距离考试结束", ExamPhase.Cooldown => "考试已结束", _ => "考试模式已关闭" };
            var (from, to) = s.Phase switch
            {
                ExamPhase.Armed => (s.Exam.Start.AddMinutes(-_store.Settings.ArmMinutes), s.Exam.Start),
                ExamPhase.Running => (s.Exam.Start, s.Exam.End),
                _ => (s.Exam.End, s.CloseAt)
            };
            dto.Progress = to > from ? Math.Clamp((now - from).TotalSeconds / (to - from).TotalSeconds, 0, 1) : 1;
            return dto;
        }
    }

    private static string FormatOffset(TimeSpan offset) => offset.TotalMinutes >= 1 ? $"{Math.Ceiling(offset.TotalMinutes):0} 分钟" : $"{offset.TotalSeconds:0} 秒";
    private void Bump() { lock (_gate) _revision++; }
    private void Log(string text)
    {
        lock (_gate) { _events.Add($"{DateTime.Now:HH:mm:ss}  {text}"); if (_events.Count > 80) _events.RemoveAt(0); _revision++; }
        _logger.LogInformation("{ExamEvent}", text);
    }

    private enum WorkKind { Before, Start, During, End }
    private sealed record WorkItem(string ExamId, WorkKind Kind, TimeSpan Offset);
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
