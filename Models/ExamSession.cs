namespace ExamMode.Models;

public enum ExamPhase { Armed, Running, Cooldown, Closed }

public sealed class ExamDefinition
{
    public required string Id { get; init; }
    public required string Subject { get; init; }
    public required DateTime Start { get; init; }
    public required DateTime End { get; init; }
    public string PlanName { get; init; } = "";
}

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
    public string Subject => string.IsNullOrWhiteSpace(SubjectOverride) ? Exam.Subject : SubjectOverride!;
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
    public string[] Subjects { get; set; } = [];
    public string[] Events { get; set; } = [];
    public int Revision { get; set; }
}
