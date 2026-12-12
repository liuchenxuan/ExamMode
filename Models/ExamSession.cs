namespace ExamMode.Models;

public enum ExamPhase { Armed, Running, Cooldown, Closed }

public sealed record ExamDefinition
{
    public required string Id { get; init; }
    public required string Subject { get; init; }
    public required DateTime Start { get; init; }
    public required DateTime End { get; init; }
    public string PlanName { get; init; } = "";
    public bool IsManual { get; init; }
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
    public List<TimeSpan> BeforeOffsets { get; init; } = [];
    public List<TimeSpan> DuringOffsets { get; init; } = [];
    public TimeSpan PrebellOffset { get; init; }
    public TimeSpan LateEntryOffset { get; init; }
    public TimeSpan EarliestLeaveOffset { get; init; }
    public List<PacingPoint> Pacing { get; init; } = [];
    public int ExtendedMinutes { get; set; }
    public bool EndedEarly { get; set; }

    /// <summary>会话级取消令牌：手动终止时立刻取消，铃声、待发提醒、横幅都会随之中止。</summary>
    public CancellationTokenSource Cts { get; } = new();

    public string Subject => string.IsNullOrWhiteSpace(SubjectOverride) ? Exam.Subject : SubjectOverride!;
}

public sealed class MarkerDto
{
    public double F { get; set; }
    public string Kind { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed class TodayExamDto
{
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
}
