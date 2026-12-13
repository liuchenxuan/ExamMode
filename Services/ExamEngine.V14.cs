using System.Text.Json;
using System.Text.Json.Nodes;
using ExamMode.Models;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

/// <summary>读取 V14Json（看板、提醒方案、音频等可视化配置）。</summary>
public static class V14Cfg
{
    private static string? _key;
    private static JsonObject _node = new();
    private static readonly object Gate = new();

    public static JsonObject Root(ExamSettings s)
    {
        var raw = s.V14Json ?? "";
        lock (Gate)
        {
            if (raw == _key) return _node;
            try { _node = raw.Trim().Length == 0 ? new JsonObject() : JsonNode.Parse(raw) as JsonObject ?? new JsonObject(); }
            catch { _node = new JsonObject(); }
            _key = raw;
            return _node;
        }
    }

    public static JsonNode? At(ExamSettings s, params string[] path)
    {
        JsonNode? cur = Root(s);
        foreach (var p in path)
        {
            if (cur is JsonObject o && o.TryGetPropertyValue(p, out var next)) cur = next; else return null;
        }
        return cur;
    }

    public static double Num(ExamSettings s, double fallback, params string[] path)
    {
        try { return At(s, path)?.GetValue<double>() ?? fallback; } catch { return fallback; }
    }

    public static string Str(ExamSettings s, string fallback, params string[] path)
    {
        try { return At(s, path)?.GetValue<string>() ?? fallback; } catch { return fallback; }
    }
}

/// <summary>音量分级与限幅（AUDIO-02）：各类声音可独立缩放，并受总音量上限保护。</summary>
public static class V14Audio
{
    public static ExamSettings? Settings { get; set; }

    public static float Scale(float volume, string kind = "bell")
    {
        var s = Settings;
        if (s is null) return volume;
        var mult = V14Cfg.Num(s, 1.0, "audio", "volumes", kind);
        var cap = V14Cfg.Num(s, 1.0, "audio", "cap");
        return (float)Math.Clamp(Math.Min(volume * mult, cap), 0, 1);
    }

    public static double FadeSeconds(ExamSettings s) => V14Cfg.Num(s, 0, "audio", "fade");
}

public sealed partial class ExamEngine
{
    private readonly List<NoticeDto> _notices = [];
    private int _noticeId;
    private readonly Dictionary<string, (DateTime Start, string Kind)> _away = new();
    private (string Label, Action Undo, DateTime Expires)? _undo;
    private DateTime? _mutedSince;
    private DateTime _lastSnapshot = DateTime.MinValue;
    private bool _snapshotExists;
    private bool _recovered;
    private double _lastJump;
    private DateTime _lastJumpAt = DateTime.MinValue;

    private string SnapshotPath => Path.Combine(_store.ConfigFolder, "Session", "current.json");

    // ───────────────────────── 通知队列（LAY-09 / OPS-10） ─────────────────────────

    public int PostNotice(string text, string level, int seconds, string actor)
    {
        text = (text ?? "").Trim();
        if (text.Length is 0 or > 300) throw new ArgumentException("通知内容应为 1—300 个字符");
        level = level == "urgent" ? "urgent" : "normal";
        seconds = Math.Clamp(seconds, 0, 3600);
        NoticeDto n;
        lock (_gate)
        {
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _notices.RemoveAll(x => x.ExpireUnixMs > 0 && x.ExpireUnixMs < nowMs);
            n = new NoticeDto { Id = ++_noticeId, Level = level, Text = text, AtUnixMs = nowMs, ExpireUnixMs = seconds == 0 ? 0 : nowMs + seconds * 1000L };
            _notices.Add(n);
            while (_notices.Count > 8) _notices.RemoveAt(0);
            _revision++;
        }
        Log($"{(level == "urgent" ? "紧急" : "")}通知：{text}");
        _audit.Write(actor, "发布通知", text);
        if (level == "urgent") Announce("correction", "紧急通知", text);
        PushUndo("发布通知", () => ClearNotice(n.Id, "撤销"));
        return n.Id;
    }

    public void ClearNotice(int id, string actor)
    {
        lock (_gate) { _notices.RemoveAll(x => id == 0 || x.Id == id); _revision++; }
        _audit.Write(actor, "清除通知", id == 0 ? "全部" : id.ToString());
    }

    // ───────────────────────── 试题更正管理（OPS-09） ─────────────────────────

    private CorrectionRecord FindCorrection(ExamSession session, int id)
    {
        for (var i = 0; i < session.Corrections.Count; i++)
            if (session.Corrections[i].Id == 0) session.Corrections[i].Id = i + 1;
        return session.Corrections.FirstOrDefault(c => c.Id == id) ?? throw new ArgumentException("找不到这条更正");
    }

    public void EditCorrection(int id, string text, string actor)
    {
        text = (text ?? "").Trim();
        if (text.Length is 0 or > 200) throw new ArgumentException("更正内容应为 1—200 个字符");
        lock (_gate)
        {
            var c = FindCorrection(_session ?? throw new InvalidOperationException("当前没有考试模式"), id);
            c.Text = text; c.EditedAt = Now(); _revision++;
        }
        Log($"试题更正 #{id} 已修改：{text}");
        _audit.Write(actor, "修改试题更正", $"#{id} {text}");
        Announce("correction", $"更正 #{id} 已修改", text);
    }

    public void RevokeCorrection(int id, string actor)
    {
        lock (_gate)
        {
            var c = FindCorrection(_session ?? throw new InvalidOperationException("当前没有考试模式"), id);
            c.Revoked = true; _revision++;
        }
        Log($"试题更正 #{id} 已撤回");
        _audit.Write(actor, "撤回试题更正", $"#{id}");
    }

    public void PinCorrection(int id, bool pinned, string actor)
    {
        lock (_gate)
        {
            var c = FindCorrection(_session ?? throw new InvalidOperationException("当前没有考试模式"), id);
            c.Pinned = pinned; _revision++;
        }
        _audit.Write(actor, pinned ? "置顶试题更正" : "取消置顶更正", $"#{id}");
    }

    // ───────────────────────── 离场 / 如厕计时（OPS-08）与批量事件（OPS-06） ─────────────────────────

    public void StartAway(string seat, string kind, string actor)
    {
        seat = (seat ?? "").Trim(); kind = string.IsNullOrWhiteSpace(kind) ? "离场" : kind.Trim();
        if (seat.Length is 0 or > 20) throw new ArgumentException("请填写座号（1—20 个字符）");
        lock (_gate)
        {
            if (_session is null) throw new InvalidOperationException("当前没有考试模式");
            _away[seat] = (Now(), kind); _revision++;
        }
        AddIncident(kind + "·离开", "开始计时", seat, actor);
    }

    public void EndAway(string seat, string actor)
    {
        (DateTime Start, string Kind) item;
        lock (_gate)
        {
            seat = (seat ?? "").Trim();
            if (!_away.Remove(seat, out item)) throw new ArgumentException("该座号没有进行中的离场计时");
            _revision++;
        }
        var spent = Now() - item.Start;
        AddIncident(item.Kind + "·归位", $"用时 {(int)spent.TotalMinutes} 分 {spent.Seconds} 秒", seat, actor);
    }

    /// <summary>批量座号：以空格 / 逗号 / 顿号分隔，一次记录多条同类事件。</summary>
    public int AddIncidents(string type, string note, string seats, string actor)
    {
        var list = (seats ?? "").Split([' ', ',', '，', '、', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(40).ToList();
        if (list.Count == 0) { AddIncident(type, note, "", actor); return 1; }
        foreach (var seat in list) AddIncident(type, note, seat, actor);
        return list.Count;
    }

    // ───────────────────────── 时间控制（OPS-03） ─────────────────────────

    /// <summary>调整结束时刻，可加时也可减时；提醒会按新的结束时刻重新生效。</summary>
    public void AdjustEnd(int deltaMinutes, string actor)
    {
        if (deltaMinutes == 0) return;
        if (deltaMinutes is < -180 or > 180) throw new ArgumentException("调整幅度应在 ±180 分钟内");
        if (deltaMinutes > 0) { Extend(deltaMinutes, actor); return; }
        var now = Now();
        ExamSession session;
        lock (_gate)
        {
            session = _session ?? throw new InvalidOperationException("当前没有考试模式");
            if (session.Phase is ExamPhase.Cooldown or ExamPhase.Closed) throw new InvalidOperationException("考试已结束，不能再调整");
            var newEnd = session.Exam.End.AddMinutes(deltaMinutes);
            if (newEnd <= now.AddSeconds(15) || newEnd <= session.Exam.Start.AddMinutes(1)) throw new InvalidOperationException("减时后结束时间不能早于现在，请改用「提前结束」");
            session.Exam = session.Exam with { End = newEnd };
            session.CloseAt = session.CloseAt.AddMinutes(deltaMinutes);
            session.ExtendedMinutes += deltaMinutes;
            session.LastCountdown = int.MaxValue;
            _revision++;
        }
        Log($"考试减时 {-deltaMinutes} 分钟，新的结束时间 {session.Exam.End:HH:mm:ss}");
        _audit.Write(actor, "考试调整结束时刻", $"{session.Subject} {deltaMinutes:+0;-0} 分钟，新的结束时间 {session.Exam.End:HH:mm:ss}");
    }

    /// <summary>直接修改结束时刻（HH:mm 或 HH:mm:ss）。</summary>
    public int SetEndAt(string hhmm, string actor)
    {
        if (!TimeSpan.TryParse(hhmm, out var t)) throw new ArgumentException("时间格式应为 HH:mm");
        DateTime end;
        lock (_gate) { end = (_session ?? throw new InvalidOperationException("当前没有考试模式")).Exam.End; }
        var delta = (int)Math.Round((end.Date + t - end).TotalMinutes);
        AdjustEnd(delta, actor);
        return delta;
    }

    // ───────────────────────── 撤销（OPS-04） ─────────────────────────

    public void PushUndo(string label, Action undo)
    {
        lock (_gate) _undo = (label, undo, DateTime.Now.AddSeconds(45));
    }

    public string Undo(string actor)
    {
        (string Label, Action Undo, DateTime Expires)? u;
        lock (_gate) { u = _undo; _undo = null; }
        if (u is null || u.Value.Expires < DateTime.Now) throw new InvalidOperationException("没有可撤销的操作（仅 45 秒内有效）");
        u.Value.Undo();
        _audit.Write(actor, "撤销操作", u.Value.Label);
        Log("已撤销：" + u.Value.Label);
        return u.Value.Label;
    }

    // ───────────────────────── 静音补偿（ALERT-07） ─────────────────────────

    private void OnMuteChanged(bool was, bool now)
    {
        if (now && !was) { _mutedSince = Now(); return; }
        if (!now && was && _mutedSince is { } since)
        {
            _mutedSince = null;
            ExamSession? session; lock (_gate) session = _session;
            if (session is null) return;
            var missed = session.Timeline.Where(t => t.At >= since && t.Kind is not "notice").Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
            if (missed.Count == 0) return;
            var text = $"静音期间错过 {missed.Count} 条提醒：" + string.Join("；", missed.TakeLast(4));
            Log(text);
            try { PostNotice(text.Length > 280 ? text[..280] : text, "normal", 40, "系统"); } catch { /* ignored */ }
        }
    }

    // ───────────────────────── 分方案提醒（ALERT-02 / SCHED-01） ─────────────────────────

    private void ApplyReminderPlan(ExamSession session)
    {
        if (session.IsDemo) return;
        var name = session.Exam.ReminderPlan;
        if (string.IsNullOrWhiteSpace(name)) return;
        var s = _store.Settings;
        var before = V14Cfg.Str(s, "", "alerts", "plans", name, "before");
        var during = V14Cfg.Str(s, "", "alerts", "plans", name, "during");
        if (before.Length > 0) session.BeforeOffsets = Parsing.Minutes(before);
        if (during.Length > 0) session.DuringOffsets = Parsing.Minutes(during);
    }

    // ───────────────────────── 会话快照与恢复（REL-02） ─────────────────────────

    private void V14Tick(DateTime now, ExamSession? session)
    {
        var jump = (now - _previousNow).TotalSeconds;
        if (_previousNow != default && Math.Abs(jump) > 5) { _lastJump = jump; _lastJumpAt = now; }
        if (session is null)
        {
            if (_snapshotExists && (now - _lastSnapshot).TotalSeconds > 2)
            {
                try { File.Delete(SnapshotPath); } catch { /* ignored */ }
                _snapshotExists = false;
            }
            return;
        }
        if (session.IsDemo || !_store.Settings.SessionRecovery) return;
        if ((now - _lastSnapshot).TotalSeconds < 5) return;
        _lastSnapshot = now;
        try
        {
            SessionSnap snap;
            lock (_gate)
            {
                snap = new SessionSnap
                {
                    ExamId = session.Exam.Id, Subject = session.Exam.Subject, SubjectOverride = session.SubjectOverride, Confirmed = session.SubjectConfirmed,
                    Start = session.Exam.Start, End = session.Exam.End, CloseAt = session.CloseAt, PlanName = session.Exam.PlanName, Room = session.Exam.Room,
                    IsManual = session.Exam.IsManual, SlotId = session.Exam.SlotId, StageTemplate = session.Exam.StageTemplate, ReminderPlan = session.Exam.ReminderPlan,
                    Extended = session.ExtendedMinutes, Fired = session.Fired.ToList(), PausedSeconds = session.TotalPaused.TotalSeconds,
                    PausedAt = session.Phase == ExamPhase.Paused ? session.PausedAt : null, PauseReason = session.PauseReason,
                    CurrentPage = session.CurrentPage, TotalPages = session.TotalPages,
                    Incidents = session.Incidents.ToList(), Corrections = session.Corrections.ToList(), Muted = _muted, Ticker = _ticker, SavedAt = now
                };
            }
            Directory.CreateDirectory(Path.GetDirectoryName(SnapshotPath)!);
            var tmp = SnapshotPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snap));
            File.Move(tmp, SnapshotPath, true);
            _snapshotExists = true;
        }
        catch (Exception ex) { _logger.LogDebug(ex, "保存会话快照失败"); }
    }

    private void TryRestoreSession()
    {
        try
        {
            var s = _store.Settings;
            if (!File.Exists(SnapshotPath)) return;
            if (!s.SessionRecovery) { File.Delete(SnapshotPath); return; }
            var snap = JsonSerializer.Deserialize<SessionSnap>(File.ReadAllText(SnapshotPath));
            var now = Now();
            if (snap is null || snap.IsDemo || now > snap.CloseAt || now.Date != snap.Start.Date) { File.Delete(SnapshotPath); return; }
            var exam = new ExamDefinition
            {
                Id = snap.ExamId, Subject = snap.Subject, Start = snap.Start, End = snap.End, PlanName = snap.PlanName, IsManual = snap.IsManual,
                Room = snap.Room, SlotId = snap.SlotId, StageTemplate = snap.StageTemplate, ReminderPlan = snap.ReminderPlan
            };
            Arm(exam, now, null, confirmed: snap.Confirmed, subject: snap.SubjectOverride);
            lock (_gate)
            {
                var ss = _session;
                if (ss is null) return;
                ss.ExtendedMinutes = snap.Extended; ss.CloseAt = snap.CloseAt;
                foreach (var f in snap.Fired) ss.Fired.Add(f);
                ss.TotalPaused = TimeSpan.FromSeconds(snap.PausedSeconds);
                ss.CurrentPage = snap.CurrentPage; ss.TotalPages = snap.TotalPages;
                ss.Incidents.AddRange(snap.Incidents); ss.Corrections.AddRange(snap.Corrections);
                if (snap.PausedAt is { } pa) { ss.PausedAt = pa; ss.Phase = ExamPhase.Paused; ss.PhaseBeforePause = ExamPhase.Running; ss.PauseReason = snap.PauseReason; }
                _muted = snap.Muted; _ticker = snap.Ticker;
                _recovered = true; _revision++;
            }
            _snapshotExists = true;
            Log($"检测到上次异常退出，已从快照恢复「{snap.Subject}」（保存于 {snap.SavedAt:HH:mm:ss}，已发送的提醒不会重复播报）", "WARN");
            _audit.Write("系统", "恢复会话快照", snap.Subject);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "恢复会话快照失败"); try { File.Delete(SnapshotPath); } catch { /* ignored */ } }
    }

    // ───────────────────────── 临时取消（SCHED-10） ─────────────────────────

    public void CancelUpcoming(string examId, string reason, string actor)
    {
        ExamDefinition? exam;
        lock (_gate) exam = _today.FirstOrDefault(x => x.Id == examId) ?? _session?.Exam;
        if (exam is null || exam.Id != examId) throw new ArgumentException("找不到这场考试");
        ExamSession? running; lock (_gate) running = _session;
        if (running is not null && running.Exam.Id == examId)
        {
            if (running.Phase is ExamPhase.Running or ExamPhase.Paused) throw new InvalidOperationException("考试已经开始，请使用「终止」或「提前结束」");
            StopManually("临时取消：" + reason, actor);
        }
        else _journal.Dismiss(examId);
        _journal.AddHistory(new HistoryRecord
        {
            Id = exam.Id + "#cancel", Subject = exam.Subject, Start = exam.Start, End = exam.End, FinishedAt = Now(),
            Result = "已取消", Title = string.IsNullOrWhiteSpace(reason) ? "临时取消" : reason, Room = exam.Room, PlannedMinutes = (exam.End - exam.Start).TotalMinutes
        });
        _audit.Write(actor, "临时取消考试", $"{exam.Subject} {exam.Start:HH:mm} {reason}");
        Log($"已取消「{exam.Subject}」（{exam.Start:HH:mm}）：{reason}");
        TriggerScheduleReload("临时取消");
    }

    // ───────────────────────── 状态扩展 ─────────────────────────

    private void AugmentState(ExamStateDto dto, ExamSession s, DateTime now)
    {
        var v = dto.V14;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        v.ExamId = s.Exam.Id; v.SlotTitle = s.Exam.PlanName; v.StageTemplate = s.Exam.StageTemplate; v.ReminderPlan = s.Exam.ReminderPlan;
        v.StartIso = s.Exam.Start.ToString("o");
        v.Delivery = new DeliveryDto { BellOk = s.BellOk, BellFail = s.BellFail, BannerOk = s.BannerOk, BannerFail = s.BannerFail, Speech = s.SpeechCount };
        v.Recovered = _recovered;
        for (var i = 0; i < s.Corrections.Count; i++) if (s.Corrections[i].Id == 0) s.Corrections[i].Id = i + 1;
        v.CorrectionItems = s.Corrections.Select(c => new CorrectionItemDto { Id = c.Id, Text = c.Text, Pinned = c.Pinned, Revoked = c.Revoked, TimeText = c.At.ToString("HH:mm"), Edited = c.EditedAt != default }).ToArray();
        dto.Corrections = s.Corrections.Where(c => !c.Revoked).OrderBy(c => c.Pinned ? 1 : 0).ThenBy(c => c.At).Select(c => c.Text).ToArray();
        var limit = _store.Settings.AwayLimitMinutes;
        v.Away = _away.Select(a => new AwayDto
        {
            Seat = a.Key, Kind = a.Value.Kind, StartIso = a.Value.Start.ToString("o"), LimitMinutes = limit,
            Seconds = (int)(now - a.Value.Start).TotalSeconds, Over = (now - a.Value.Start).TotalMinutes > limit
        }).ToArray();
        _notices.RemoveAll(x => x.ExpireUnixMs > 0 && x.ExpireUnixMs < nowMs);
        v.Notices = _notices.ToArray();
        if (_undo is { } u && u.Expires > DateTime.Now) { v.UndoLabel = u.Label; v.UndoSeconds = (int)(u.Expires - DateTime.Now).TotalSeconds; }
        v.LastJumpSeconds = _lastJump;
        v.LastJumpAtUnixMs = _lastJumpAt == DateTime.MinValue ? 0 : (long)(DateTime.UtcNow - (now - _lastJumpAt)).Subtract(DateTime.UnixEpoch).TotalMilliseconds;
    }
}
