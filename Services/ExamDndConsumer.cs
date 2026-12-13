using System.Reflection;
using ClassIsland.Core.Abstractions;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Models.Notification;
using ClassIsland.Shared;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

/// <summary>先于主界面消费者接收提醒；考试期间拦下来源并非本次考试提醒的请求（白名单来源除外）。</summary>
public sealed class ExamDndConsumer(ExamEngine engine, SettingsStore store, ILogger<ExamDndConsumer> logger) : INotificationConsumer, IHostedService
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly PropertyInfo? CompletedProperty = typeof(NotificationRequest).GetProperty("CompletedTokenSource", Flags);
    private static readonly PropertyInfo? SourceProperty = typeof(NotificationRequest).GetProperty("NotificationSourceGuid", Flags);
    private INotificationHostService? _host;
    private volatile bool _passingThrough;

    public int QueuedNotificationCount => 0;
    public bool AcceptsNotificationRequests => _host is not null && engine.IsSuppressionActive && !_passingThrough;

    public void ReceiveNotifications(IReadOnlyList<NotificationPlayingTicket> tickets)
    {
        foreach (var ticket in tickets)
        {
            try
            {
                if (!engine.IsSuppressionActive || ExamDndBypass.IsActive) { PassThrough(ticket); continue; }
                var source = SourceProperty?.GetValue(ticket.Request) is Guid id ? id.ToString() : "unknown";
                if (IsAllowed(source)) { PassThrough(ticket); continue; }
                // 先完成请求，防止 ticket.Cancel 触发宿主重新排队；再取消正在播放的票据。
                if (CompletedProperty?.GetValue(ticket.Request) is CancellationTokenSource completed)
                {
                    try { completed.Cancel(); } catch (ObjectDisposedException) { }
                    try { ticket.Cancel(); } catch { /* already completed */ }
                    logger.LogInformation("考试免打扰已拦截提醒，来源 {ProviderId}", source);
                }
                else
                {
                    logger.LogWarning("当前 ClassIsland 未公开 CompletedTokenSource，提醒拦截进入兼容模式");
                    try { ticket.Cancel(); } catch { /* ignored */ }
                }
                engine.NoteBlocked(source);
            }
            catch (Exception ex) { logger.LogWarning(ex, "处理考试免打扰提醒失败"); }
        }
    }

    private bool IsAllowed(string source)
    {
        if (source == "unknown") return false;
        return Parsing.Terms(store.Settings.DndAllowList).Any(x => string.Equals(x.Trim('{', '}'), source, StringComparison.OrdinalIgnoreCase));
    }

    private void PassThrough(NotificationPlayingTicket ticket)
    {
        _passingThrough = true;
        try { ticket.Cancel(); } catch { /* ignored */ }
        finally { _passingThrough = false; }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            _host = IAppHost.GetService<INotificationHostService>();
            _host.RegisterNotificationConsumer(this, int.MinValue);
            logger.LogInformation("考试免打扰消费者已注册；宿主兼容性：{Compat}", HostCompat.Detect().Summary);
        }
        catch (Exception ex)
        {
            // 宿主 API 变更时降级：考试提醒与看板照常工作，只是不再屏蔽其他提醒。
            _host = null;
            logger.LogError(ex, "注册考试免打扰消费者失败，已降级为不屏蔽其他提醒");
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _host?.UnregisterNotificationConsumer(this);
        return Task.CompletedTask;
    }
}
