using ExamMode.Services;

namespace ExamMode.Models;

public enum ExamPhase { Armed, Running, Paused, Cooldown, Closed }

public sealed record ExamDefinition
{
    public required string Id { get; init; }
    public required string Subject { get; init; }
    public required DateTime Start { get; init; }
    public required DateTime End { get; init; }
    public string PlanName { get; init; } = "";
    public bool IsManual { get; init; }
    // —— v1.3：考场、课表拆分与无缝衔接 ——
    public string Room { get; init; } = "";
    public string SplitGroupId { get; init; } = "";
    public int SplitIndex { get; init; }
    public int SplitCount { get; init; }
    public bool SeamlessNext { get; init; }
    // —— v1.4：每周计划槽位带来的附加信息 ——
    public string SlotId { get; init; } = "";
    public string StageTemplate { get; init; } = "";
    public string ReminderPlan { get; init; } = "";
}

public sealed class PauseRecord
{
    public DateTime StartedAt { get; set; }
    public DateTime ResumedAt { get; set; }
    public string Reason { get; set; } = "";
    public double Seconds => Math.Max(0, (ResumedAt - StartedAt).TotalSeconds);
}

/// <summary>考试中的节奏提示：开考后 At 时给出一条文字提示。</summary>
public sealed record PacingPoint(TimeSpan At, string Text);

public sealed class ExamSession
{
    public required ExamDefinition Exam { get; set; }
    public required DateTime ArmedAt { get; init; }
    public required DateTime CloseAt { get; set; }
    public string? SubjectOverride { get; set; }
    public bool SubjectConfirmed { get; set; }
    public bool IsDemo { get; init; }
    public bool TwoMinuteChecked { get; set; }
    public ExamPhase Phase { get; set; } = ExamPhase.Armed;
    public HashSet<string> Fired { get; } = new(StringComparer.Ordinal);
    public List<TimeSpan> BeforeOffsets { get; set; } = [];
    public List<TimeSpan> DuringOffsets { get; set; } = [];
    public TimeSpan PrebellOffset { get; set; }
    public TimeSpan LateEntryOffset { get; set; }
    public TimeSpan EarliestLeaveOffset { get; set; }
    public List<PacingPoint> Pacing { get; init; } = [];
    public int ExtendedMinutes { get; set; }
    public bool EndedEarly { get; set; }
    public TimeSpan NoticeLead { get; set; }
    public string NoticeText { get; set; } = "";
    public int LastCountdown { get; set; } = int.MaxValue;
    public bool EndRepeated { get; set; }
    public bool Archived { get; set; }

    // —— v1.2：考场记录与送达统计 ——
    public List<TimelineEntry> Timeline { get; } = [];
    public List<IncidentRecord> Incidents { get; } = [];
    public List<CorrectionRecord> Corrections { get; } = [];
    public int BellOk, BellFail, BannerOk, BannerFail, SpeechCount;

    // —— v1.3：暂停/恢复、页码进度、最后音效、无缝衔接 ——
    public ExamPhase PhaseBeforePause { get; set; } = ExamPhase.Running;
    public DateTime? PausedAt { get; set; }
    public string PauseReason { get; set; } = "";
    public TimeSpan TotalPaused { get; set; }
    public List<PauseRecord> Pauses { get; } = [];
    public int CurrentPage { get; set; }
    public int TotalPages { get; set; }
    public int LastTickSecond { get; set; } = int.MaxValue;
    public bool SeamlessHandover { get; set; }

    /// <summary>会话级取消令牌：手动终止时立刻取消，铃声、待发提醒、横幅都会随之中止。</summary>
    public CancellationTokenSource Cts { get; } = new();

    public string Subject => string.IsNullOrWhiteSpace(SubjectOverride) ? Exam.Subject : SubjectOverride!;
}

/// <summary>一场考试里每条提醒的实际触发记录，用于回放与送达率统计。</summary>
public sealed class TimelineEntry
{
    public DateTime At { get; set; }
    public string Kind { get; set; } = "";
    public string Text { get; set; } = "";
    public bool BellOk { get; set; } = true;
    public bool BannerOk { get; set; } = true;
}

public sealed class IncidentRecord
{
    public DateTime At { get; set; }
    /// <summary>迟到 / 上厕所 / 换答题卡 / 违纪 / 其他</summary>
    public string Type { get; set; } = "";
    public string Seat { get; set; } = "";
    public string Note { get; set; } = "";
    public string Actor { get; set; } = "";
}

public sealed class CorrectionRecord
{
    public int Id { get; set; }
    public bool Pinned { get; set; }
    public bool Revoked { get; set; }
    public DateTime EditedAt { get; set; }
    public DateTime At { get; set; }
    public string Text { get; set; } = "";
    public string Actor { get; set; } = "";
}

public sealed class IncidentDto
{
    public string TimeText { get; set; } = "";
    public string Type { get; set; } = "";
    public string Seat { get; set; } = "";
    public string Note { get; set; } = "";
}

public sealed class MarkerDto
{
    public double F { get; set; }
    public string Kind { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed class TodayExamDto
{
    public string Id { get; set; } = "";
    public string Subject { get; set; } = "";
    public string StartIso { get; set; } = "";
    public string EndIso { get; set; } = "";
    /// <summary>upcoming / running / done / dismissed</summary>
    public string Status { get; set; } = "upcoming";
}

public sealed class AnnouncementDto
{
    public int Id { get; set; }
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    public long AtUnixMs { get; set; }
}

public sealed class ExamStateDto
{
    public bool Active { get; set; }
    public string Phase { get; set; } = "Idle";
    public string PhaseText { get; set; } = "等待考试";
    public string Subject { get; set; } = "";
    public string DetectedSubject { get; set; } = "";
    public bool SubjectConfirmed { get; set; }
    public long ServerNowUnixMs { get; set; }
    public string StartIso { get; set; } = "";
    public string EndIso { get; set; } = "";
    public string CloseIso { get; set; } = "";
    public double Progress { get; set; }
    public double? ClockOffsetSeconds { get; set; }
    public bool FullscreenRequested { get; set; }
    public bool Demo { get; set; }
    public string NextExamText { get; set; } = "今日课表中暂未发现考试";
    public string NextStartIso { get; set; } = "";
    public string[] Subjects { get; set; } = [];
    public string[] Events { get; set; } = [];
    public int Revision { get; set; }

    // —— v1.1 ——
    public string Version { get; set; } = "";
    public bool Muted { get; set; }
    public bool ReadOnly { get; set; }
    public bool PinRequired { get; set; }
    public string LanUrl { get; set; } = "";
    public int ExtendedMinutes { get; set; }
    public bool EndedEarly { get; set; }
    public int FiredCount { get; set; }
    public bool CanResume { get; set; }
    public string DismissedText { get; set; } = "";
    public string LateEntryIso { get; set; } = "";
    public string EarliestLeaveIso { get; set; } = "";
    public string PacingText { get; set; } = "";
    public string Title { get; set; } = "";
    public string Room { get; set; } = "";
    public string Invigilator { get; set; } = "";
    public string Motto { get; set; } = "";
    public string[] Rules { get; set; } = [];
    public string Theme { get; set; } = "dark";
    public double FontScale { get; set; } = 1;
    public int WarnMinutes { get; set; } = 15;
    public int DangerMinutes { get; set; } = 5;
    public MarkerDto[] Markers { get; set; } = [];
    public TodayExamDto[] Today { get; set; } = [];
    public AnnouncementDto? Announcement { get; set; }

    // —— v1.2 ——
    public bool Simulating { get; set; }
    public bool Projector { get; set; }
    public bool Touch { get; set; }
    public bool AntiBurnIn { get; set; } = true;
    public string ClockStyle { get; set; } = "digital";
    public string SchoolName { get; set; } = "";
    public string SchoolMotto { get; set; } = "";
    public bool HasLogo { get; set; }
    public bool HasBackground { get; set; }
    public string[] Modules { get; set; } = [];
    public string ColorNormal { get; set; } = "";
    public string ColorWarn { get; set; } = "";
    public string ColorDanger { get; set; } = "";
    public string Ticker { get; set; } = "";
    public string[] Corrections { get; set; } = [];
    public IncidentDto[] Incidents { get; set; } = [];
    public string ExamDayText { get; set; } = "";
    public string RemoteUrl { get; set; } = "";
    public bool Https { get; set; }
    public int PinLevels { get; set; }
    public int ExtendConfirmMinutes { get; set; } = 15;
    public string ConfirmHint { get; set; } = "";
    public string[] Replays { get; set; } = [];

    // —— v1.3 ——
    public bool Paused { get; set; }
    public string PausedAtIso { get; set; } = "";
    public string PauseReason { get; set; } = "";
    public int TotalPausedSeconds { get; set; }
    public int PauseCount { get; set; }
    public int CurrentPage { get; set; }
    public int TotalPages { get; set; }
    public string WeekParityText { get; set; } = "";
    public string SplitLabel { get; set; } = "";
    public int IncidentCount { get; set; }
    public string[] IncidentTypes { get; set; } = [];
    public string[] Conflicts { get; set; } = [];
    public int FinalTickSeconds { get; set; }
    public string FinalTickStyle { get; set; } = "tick";
    public double FinalTickVolume { get; set; } = 0.35;
    public bool EventDriven { get; set; }
    public string LastSyncReason { get; set; } = "";

    // —— v1.4 ——
    public V14State V14 { get; set; } = new();
}
