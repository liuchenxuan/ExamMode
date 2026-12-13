using ExamMode.Models;

namespace ExamMode.Services;

public sealed class NoticeDto
{
    public int Id { get; set; }
    /// <summary>normal / urgent</summary>
    public string Level { get; set; } = "normal";
    public string Text { get; set; } = "";
    public long AtUnixMs { get; set; }
    public long ExpireUnixMs { get; set; }
}

public sealed class CorrectionItemDto
{
    public int Id { get; set; }
    public string Text { get; set; } = "";
    public bool Pinned { get; set; }
    public bool Revoked { get; set; }
    public string TimeText { get; set; } = "";
    public bool Edited { get; set; }
}

public sealed class AwayDto
{
    public string Seat { get; set; } = "";
    public string Kind { get; set; } = "";
    public string StartIso { get; set; } = "";
    public int Seconds { get; set; }
    public int LimitMinutes { get; set; }
    public bool Over { get; set; }
}

public sealed class DeliveryDto
{
    public int BellOk { get; set; }
    public int BellFail { get; set; }
    public int BannerOk { get; set; }
    public int BannerFail { get; set; }
    public int Speech { get; set; }
}

public sealed class V14State
{
    public string ExamId { get; set; } = "";
    public string SlotTitle { get; set; } = "";
    public string StageTemplate { get; set; } = "";
    public string ReminderPlan { get; set; } = "";
    public NoticeDto[] Notices { get; set; } = [];
    public CorrectionItemDto[] CorrectionItems { get; set; } = [];
    public AwayDto[] Away { get; set; } = [];
    public string UndoLabel { get; set; } = "";
    public int UndoSeconds { get; set; }
    public DeliveryDto Delivery { get; set; } = new();
    public bool Recovered { get; set; }
    public double LastJumpSeconds { get; set; }
    public long LastJumpAtUnixMs { get; set; }
    public string StartIso { get; set; } = "";
}

/// <summary>崩溃 / 断电恢复用的会话快照。</summary>
public sealed class SessionSnap
{
    public string ExamId { get; set; } = "";
    public string Subject { get; set; } = "";
    public string? SubjectOverride { get; set; }
    public bool Confirmed { get; set; }
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public DateTime CloseAt { get; set; }
    public string PlanName { get; set; } = "";
    public string Room { get; set; } = "";
    public bool IsManual { get; set; }
    public string SlotId { get; set; } = "";
    public string StageTemplate { get; set; } = "";
    public string ReminderPlan { get; set; } = "";
    public bool IsDemo { get; set; }
    public int Extended { get; set; }
    public List<string> Fired { get; set; } = [];
    public double PausedSeconds { get; set; }
    public DateTime? PausedAt { get; set; }
    public string PauseReason { get; set; } = "";
    public int CurrentPage { get; set; }
    public int TotalPages { get; set; }
    public List<IncidentRecord> Incidents { get; set; } = [];
    public List<CorrectionRecord> Corrections { get; set; } = [];
    public bool Muted { get; set; }
    public string Ticker { get; set; } = "";
    public DateTime SavedAt { get; set; }
}

