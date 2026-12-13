using ExamMode.Models;

namespace ExamMode.Services;

/// <summary>考试事件参数，供其他插件订阅。</summary>
public sealed record ExamEventArgs(string ExamId, string Subject, DateTime Start, DateTime End, string Reason, bool IsDemo);

/// <summary>
/// 考试模式对外公开的开发者接口。其他 ClassIsland 插件可以通过依赖注入（<c>IAppHost.GetService&lt;IExamModeApi&gt;()</c>）获取它，
/// 订阅「装载 / 开考 / 结束 / 终止」事件，或查询当前是否处于考试中。详见 docs/DEVELOPER.md。
/// </summary>
public interface IExamModeApi
{
    bool IsExamActive { get; }
    ExamEventArgs? Current { get; }
    event EventHandler<ExamEventArgs>? ExamArmed;
    event EventHandler<ExamEventArgs>? ExamStarted;
    event EventHandler<ExamEventArgs>? ExamPaused;
    event EventHandler<ExamEventArgs>? ExamResumed;
    event EventHandler<ExamEventArgs>? ExamEnded;
    /// <summary>考试模式关闭时触发（含手动终止、课表移除、自动关闭），<see cref="ExamEventArgs.Reason"/> 说明原因。</summary>
    event EventHandler<ExamEventArgs>? ExamStopped;
}

public sealed class ExamEvents : IExamModeApi
{
    private ExamEventArgs? _current;
    public bool IsExamActive => _current is not null;
    public ExamEventArgs? Current => _current;
    public event EventHandler<ExamEventArgs>? ExamArmed;
    public event EventHandler<ExamEventArgs>? ExamStarted;
    public event EventHandler<ExamEventArgs>? ExamPaused;
    public event EventHandler<ExamEventArgs>? ExamResumed;
    public event EventHandler<ExamEventArgs>? ExamEnded;
    public event EventHandler<ExamEventArgs>? ExamStopped;

    internal static ExamEventArgs From(ExamSession s, string reason = "") =>
        new(s.Exam.Id, s.Subject, s.Exam.Start, s.Exam.End, reason, s.IsDemo);

    internal void RaiseArmed(ExamSession s) { _current = From(s); Safe(ExamArmed, _current); }
    internal void RaiseStarted(ExamSession s) { _current = From(s); Safe(ExamStarted, _current); }
    internal void RaisePaused(ExamSession s, string reason) { _current = From(s, reason); Safe(ExamPaused, _current); }
    internal void RaiseResumed(ExamSession s, string reason) { _current = From(s, reason); Safe(ExamResumed, _current); }
    internal void RaiseEnded(ExamSession s) { _current = From(s); Safe(ExamEnded, _current); }
    internal void RaiseStopped(ExamSession s, string reason) { var e = From(s, reason); _current = null; Safe(ExamStopped, e); }

    private void Safe(EventHandler<ExamEventArgs>? handler, ExamEventArgs args)
    {
        if (handler is null) return;
        foreach (var d in handler.GetInvocationList().Cast<EventHandler<ExamEventArgs>>())
        {
            try { d(this, args); } catch { /* 订阅者的异常不能影响考试 */ }
        }
    }
}
