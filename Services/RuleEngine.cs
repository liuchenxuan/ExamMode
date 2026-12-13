using System.Globalization;
using System.Text.RegularExpressions;
using ExamMode.Models;

namespace ExamMode.Services;

/// <summary>
/// 提醒规则引擎：除固定时间点外，支持条件触发。
/// 每行一条：<c>条件 [&& 条件] =&gt; 提示文案</c>（可选末尾标签 <c>[仅横幅]</c> / <c>[静音]</c>）。
/// 支持的条件：
/// <list type="bullet">
///   <item><c>剩余&lt;=25%</c> / <c>remain&lt;=25%</c>（按净考试时长百分比）</item>
///   <item><c>已用&gt;=50%</c> / <c>elapsed&gt;=50%</c></item>
///   <item><c>剩余&lt;=10m</c> / <c>remain&lt;=10m</c>（分钟，也支持 s 秒）</item>
///   <item><c>已用&gt;=20m</c> / <c>elapsed&gt;=20m</c></item>
///   <item><c>进入最后一页</c> / <c>lastpage</c> / <c>page==last</c></item>
///   <item><c>页码&gt;=3</c> / <c>page&gt;=3</c></item>
///   <item><c>暂停恢复</c> / <c>resumed</c></item>
///   <item><c>科目=数学</c> / <c>subject=数学</c>（过滤条件）</item>
/// </list>
/// </summary>
public static partial class RuleEngine
{
    public sealed record Clause(string Field, string Op, double Value, string Raw);
    public sealed record Rule(string Id, string ConditionText, List<Clause> Clauses, string Message, bool Silent, string? SubjectFilter)
    {
        public bool IsTimeOnly => Clauses.All(c => c.Field is "remain_pct" or "elapsed_pct" or "remain_sec" or "elapsed_sec");
        public bool HasEvent(string kind) => Clauses.Any(c => c.Field == kind);
    }

    [GeneratedRegex(@"^(剩余|remain|已用|elapsed|页码|page)\s*(<=|>=|==|=|<|>)\s*(\d+(?:\.\d+)?)\s*(%|m|min|分|分钟|s|sec|秒)?$", RegexOptions.IgnoreCase)]
    private static partial Regex CmpRegex();

    public static List<Rule> Parse(string? text, List<string>? errors = null)
    {
        var list = new List<Rule>();
        var idx = 0;
        foreach (var raw in Parsing.Lines(text))
        {
            if (raw.StartsWith('#') || raw.StartsWith("//")) continue;
            var sep = raw.IndexOf("=>", StringComparison.Ordinal);
            var sepLen = 2;
            if (sep < 0) { sep = raw.IndexOf('→'); sepLen = 1; }
            if (sep <= 0 || sep >= raw.Length - sepLen) { errors?.Add(raw); continue; }
            var cond = raw[..sep].Trim();
            var msg = raw[(sep + sepLen)..].Trim();
            var silent = false;
            if (msg.EndsWith("[仅横幅]") || msg.EndsWith("[静音]"))
            {
                silent = true;
                msg = msg[..msg.LastIndexOf('[')].Trim();
            }
            if (msg.Length == 0) { errors?.Add(raw); continue; }

            string? subject = null;
            var clauses = new List<Clause>();
            var ok = true;
            foreach (var part in cond.Split(["&&", "且", "并且"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var p = part.Trim();
                if (p.StartsWith("科目=", StringComparison.OrdinalIgnoreCase) || p.StartsWith("subject=", StringComparison.OrdinalIgnoreCase))
                {
                    subject = p[(p.IndexOf('=') + 1)..].Trim();
                    continue;
                }
                if (p is "进入最后一页" or "最后一页" || p.Equals("lastpage", StringComparison.OrdinalIgnoreCase) || p.Equals("page==last", StringComparison.OrdinalIgnoreCase))
                {
                    clauses.Add(new("lastpage", "==", 1, p));
                    continue;
                }
                if (p is "暂停恢复" or "恢复计时" || p.Equals("resumed", StringComparison.OrdinalIgnoreCase))
                {
                    clauses.Add(new("resumed", "==", 1, p));
                    continue;
                }
                var m = CmpRegex().Match(p);
                if (!m.Success) { ok = false; break; }
                var key = m.Groups[1].Value.ToLowerInvariant();
                var op = m.Groups[2].Value == "=" ? "==" : m.Groups[2].Value;
                var val = double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                var unit = m.Groups[4].Value.ToLowerInvariant();
                string field;
                if (key is "页码" or "page") field = "page";
                else if (unit == "%") field = key is "剩余" or "remain" ? "remain_pct" : "elapsed_pct";
                else
                {
                    field = key is "剩余" or "remain" ? "remain_sec" : "elapsed_sec";
                    if (unit is not ("s" or "sec" or "秒")) val *= 60;
                }
                clauses.Add(new(field, op, val, p));
            }
            if (!ok || clauses.Count == 0) { errors?.Add(raw); continue; }
            list.Add(new Rule($"rule:{idx++}:{cond}", cond, clauses, msg, silent, subject));
        }
        return list;
    }

    public static bool MatchesSubject(Rule rule, string subject) =>
        string.IsNullOrEmpty(rule.SubjectFilter) || subject.Contains(rule.SubjectFilter, StringComparison.OrdinalIgnoreCase);

    /// <summary>计算纯时间规则在本场考试中的预计触发时刻（用于进度条刻度与预览）。</summary>
    public static DateTime? EstimateAt(Rule rule, DateTime start, DateTime end, TimeSpan paused)
    {
        if (!rule.IsTimeOnly) return null;
        var net = (end - start - paused).TotalSeconds;
        if (net <= 0) return null;
        DateTime? latest = null;
        foreach (var c in rule.Clauses)
        {
            var t = c.Field switch
            {
                "remain_pct" => end - TimeSpan.FromSeconds(net * Math.Clamp(c.Value, 0, 100) / 100.0),
                "elapsed_pct" => start + paused + TimeSpan.FromSeconds(net * Math.Clamp(c.Value, 0, 100) / 100.0),
                "remain_sec" => end - TimeSpan.FromSeconds(c.Value),
                "elapsed_sec" => start + paused + TimeSpan.FromSeconds(c.Value),
                _ => (DateTime?)null
            };
            if (t is null) return null;
            if (latest is null || t > latest) latest = t;
        }
        return latest is { } at && at >= start && at < end ? at : null;
    }

    /// <summary>评估某条规则在当前上下文下是否满足。</summary>
    public static bool Evaluate(Rule rule, ExamSession session, DateTime now, bool justResumed = false)
    {
        if (!MatchesSubject(rule, session.Subject)) return false;
        var net = Math.Max(1, (session.Exam.End - session.Exam.Start - session.TotalPaused).TotalSeconds);
        var remainSec = Math.Max(0, (session.Exam.End - now).TotalSeconds);
        var elapsedSec = Math.Max(0, (now - session.Exam.Start - session.TotalPaused).TotalSeconds);
        var remainPct = remainSec / net * 100.0;
        var elapsedPct = elapsedSec / net * 100.0;

        foreach (var c in rule.Clauses)
        {
            var hit = c.Field switch
            {
                "remain_pct" => Compare(remainPct, c.Op, c.Value),
                "elapsed_pct" => Compare(elapsedPct, c.Op, c.Value),
                "remain_sec" => Compare(remainSec, c.Op, c.Value),
                "elapsed_sec" => Compare(elapsedSec, c.Op, c.Value),
                "page" => session.TotalPages > 0 && Compare(session.CurrentPage, c.Op, c.Value),
                "lastpage" => session.TotalPages > 0 && session.CurrentPage >= session.TotalPages,
                "resumed" => justResumed,
                _ => false
            };
            if (!hit) return false;
        }
        return true;
    }

    private static bool Compare(double actual, string op, double target) => op switch
    {
        "<=" => actual <= target + 0.0001,
        ">=" => actual >= target - 0.0001,
        "<" => actual < target,
        ">" => actual > target,
        "==" => Math.Abs(actual - target) < 0.5,
        _ => false
    };
}
