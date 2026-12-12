using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Services.NotificationProviders;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Models.Notification;
using ExamMode.Models;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

[NotificationProviderInfo(ProviderId, "考试模式", description: "考前准备、开考、考试中和考试结束提醒。")]
[NotificationChannelInfo(ChannelBefore, "考前准备", description: "考试开始前的多轮自定义提醒。")]
[NotificationChannelInfo(ChannelStart, "考试开始", description: "开考铃播放完毕后的开考提示。")]
[NotificationChannelInfo(ChannelDuring, "考试中提醒", description: "距离考试结束的多轮自定义提醒。")]
[NotificationChannelInfo(ChannelEnd, "考试结束", description: "结束铃播放完毕后的结束提示。")]
public sealed class ExamNotificationProvider(SettingsStore store, ILogger<ExamNotificationProvider> logger) : NotificationProviderBase
{
    public const string ProviderId = "5F79E0E4-1C14-4D6D-A375-90E2A0D6E801";
    public const string ChannelBefore = "1AB9DE84-E9B3-44B0-8D75-DA3CF207D801";
    public const string ChannelStart = "1AB9DE84-E9B3-44B0-8D75-DA3CF207D802";
    public const string ChannelDuring = "1AB9DE84-E9B3-44B0-8D75-DA3CF207D803";
    public const string ChannelEnd = "1AB9DE84-E9B3-44B0-8D75-DA3CF207D804";

    public async Task ShowAsync(string channel, string mask, string body, string speech)
    {
        var seconds = Math.Max(3, store.Settings.BannerSeconds);
        var request = new NotificationRequest
        {
            MaskContent = NotificationContent.CreateTwoIconsMask(mask, factory: x =>
            {
                x.Duration = TimeSpan.FromSeconds(Math.Min(5, seconds));
                x.IsSpeechEnabled = !string.IsNullOrWhiteSpace(speech);
                x.SpeechContent = speech;
            }),
            OverlayContent = NotificationContent.CreateSimpleTextContent(body, x =>
            {
                x.Duration = TimeSpan.FromSeconds(seconds);
                x.IsSpeechEnabled = false;
            })
        };
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                using var bypass = ExamDndBypass.Enter();
                Channel(channel).ShowNotification(request);
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "发送考试提醒失败：{Mask}", mask);
            throw;
        }
    }
}

internal static class ExamDndBypass
{
    private static readonly AsyncLocal<int> Depth = new();
    public static bool IsActive => Depth.Value > 0;
    public static IDisposable Enter()
    {
        Depth.Value++;
        return new Scope();
    }
    private sealed class Scope : IDisposable
    {
        public void Dispose() { if (Depth.Value > 0) Depth.Value--; }
    }
}
