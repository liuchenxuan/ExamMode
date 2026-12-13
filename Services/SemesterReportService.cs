using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Text;
using ExamMode.Models;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

/// <summary>学期报告自动生成与邮件发送。</summary>
public sealed class SemesterReportService(SettingsStore store, ExamJournal journal, ILogger<SemesterReportService> logger)
{
    public string ReportFolder => Path.Combine(store.ConfigFolder, "Reports");

    public string GenerateHtml(DateTime? since = null, DateTime? until = null)
    {
        var s = store.Settings;
        var from = since ?? (DateTime.TryParse(s.SemesterStart, CultureInfo.InvariantCulture, DateTimeStyles.None, out var sd) ? sd.Date : DateTime.Today.AddDays(-180));
        var to = until ?? (DateTime.TryParse(s.SemesterEnd, CultureInfo.InvariantCulture, DateTimeStyles.None, out var ed) ? ed.Date : DateTime.Today);
        var records = journal.Query(from: from, to: to).Where(r => r.Result != "演练").ToList();
        var stats = journal.Stats(from);
        return Reports.ToSemesterHtml(records, stats, from, to, s);
    }

    public string ExportToFile(string? path = null)
    {
        Directory.CreateDirectory(ReportFolder);
        path ??= Path.Combine(ReportFolder, $"semester-report-{DateTime.Now:yyyyMMdd-HHmm}.html");
        File.WriteAllText(path, GenerateHtml(), new UTF8Encoding(false));
        return path;
    }

    public async Task<string> SendEmailAsync(string? htmlPath = null, CancellationToken token = default)
    {
        var s = store.Settings;
        if (string.IsNullOrWhiteSpace(s.SmtpHost) || string.IsNullOrWhiteSpace(s.SmtpTo))
            throw new InvalidOperationException("请先配置 SMTP 服务器与收件人邮箱");
        htmlPath ??= ExportToFile();
        var html = await File.ReadAllTextAsync(htmlPath, token);
        var fromAddr = string.IsNullOrWhiteSpace(s.SmtpFrom) ? s.SmtpUser : s.SmtpFrom;
        if (string.IsNullOrWhiteSpace(fromAddr))
            throw new InvalidOperationException("请填写发件人邮箱或 SMTP 用户名");

        using var msg = new MailMessage
        {
            From = new MailAddress(fromAddr),
            Subject = $"{(s.SchoolName.Length > 0 ? s.SchoolName + " · " : "")}考试模式学期统计报告（{DateTime.Now:yyyy-MM-dd}）",
            Body = html,
            IsBodyHtml = true,
            BodyEncoding = Encoding.UTF8
        };
        foreach (var addr in Parsing.Terms(s.SmtpTo)) msg.To.Add(addr);
        msg.Attachments.Add(new Attachment(htmlPath, "text/html"));

        using var client = new SmtpClient(s.SmtpHost, s.SmtpPort)
        {
            EnableSsl = s.SmtpSsl,
            Timeout = 15_000,
            DeliveryMethod = SmtpDeliveryMethod.Network
        };
        var pwd = PinCrypto.UnprotectSecret(s.SmtpPassword);
        if (!string.IsNullOrWhiteSpace(s.SmtpUser))
            client.Credentials = new NetworkCredential(s.SmtpUser, pwd);

        await client.SendMailAsync(msg, token);
        return $"学期报告已发送至 {s.SmtpTo}";
    }

    /// <summary>若开启自动生成且已到达学期结束日期，自动生成（并在配置了 SMTP 时发送邮件），每学期仅触发一次。</summary>
    public async Task<string?> MaybeAutoGenerateAsync(DateTime now)
    {
        var s = store.Settings;
        if (!s.AutoSemesterReport) return null;
        if (!DateTime.TryParse(s.SemesterEnd, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)) return null;
        if (now.Date < end.Date) return null;
        var key = $"{s.SemesterStart}~{end:yyyy-MM-dd}";
        if (s.LastSemesterReportKey == key) return null;

        try
        {
            var path = ExportToFile();
            s.LastSemesterReportKey = key;
            store.Flush("自动生成学期报告");
            var note = $"已自动生成学期报告：{Path.GetFileName(path)}";
            if (!string.IsNullOrWhiteSpace(s.SmtpHost) && !string.IsNullOrWhiteSpace(s.SmtpTo))
            {
                try { note += "；" + await SendEmailAsync(path); }
                catch (Exception ex) { logger.LogWarning(ex, "学期报告邮件发送失败"); note += "；邮件发送失败：" + ex.Message; }
            }
            return note;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "自动生成学期报告失败");
            return null;
        }
    }
}
