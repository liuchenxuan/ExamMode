using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Services.NotificationProviders;
using ClassIsland.Core.Abstractions.Services.SpeechService;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Models.Notification;
using ClassIsland.Shared;
using ExamMode.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

/// <summary>引擎只依赖这个接口：显示横幅、撤回全部横幅与语音。</summary>
public interface IExamNotifier
{
    Task ShowAsync(string channel, string mask, string body, string speech, bool speak = true, CancellationToken token = default);
    void CancelAll();
}

[NotificationProviderInfo(ProviderId, "考试模式", description: "考前准备、开考、考试中、考场提示和考试结束提醒。")]
[NotificationChannelInfo(ChannelBefore, "考前准备", description: "考试开始前的多轮自定义提醒与预备铃。")]
[NotificationChannelInfo(ChannelStart, "考试开始", description: "开考铃播放完毕后的开考提示。")]
[NotificationChannelInfo(ChannelDuring, "考试中提醒", description: "距离考试结束的多轮自定义提醒。")]
[NotificationChannelInfo(ChannelEnd, "考试结束", description: "结束铃播放完毕后的结束提示。")]
[NotificationChannelInfo(ChannelNotice, "考场提示", description: "迟到截止、允许离场、答题节奏、考试延时等提示。")]
public sealed class ExamNotificationProvider(SettingsStore store, ILogger<ExamNotificationProvider> logger) : NotificationProviderBase, IExamNotifier
{
    public const string ProviderId = "5F79E0E4-1C14-4D6D-A375-90E2A0D6E801";
    public const string ChannelBefore = "1AB9DE84-E9B3-44B0-8D75-DA3CF207D801";
    public const string ChannelStart = "1AB9DE84-E9B3-44B0-8D75-DA3CF207D802";
    public const string ChannelDuring = "1AB9DE84-E9B3-44B0-8D75-DA3CF207D803";
    public const string ChannelEnd = "1AB9DE84-E9B3-44B0-8D75-DA3CF207D804";
    public const string ChannelNotice = "1AB9DE84-E9B3-44B0-8D75-DA3CF207D805";

    private readonly object _gate = new();
    private readonly List<NotificationRequest> _active = [];

    /// <summary>显示一条横幅。<paramref name="token"/> 已取消时直接放弃（手动终止后不再出现任何提醒）。</summary>
    public async Task ShowAsync(string channel, string mask, string body, string speech, bool speak = true, CancellationToken token = default)
    {
        if (token.IsCancellationRequested) return;
        var seconds = Math.Max(3, store.Settings.BannerSeconds);
        var speakNow = speak && store.Settings.SpeechEnabled && !string.IsNullOrWhiteSpace(speech);
        // 选择独立语音（SAPI）时，横幅不再让 ClassIsland 朗读，由 SpeechControl 按独立的声线 / 语速 / 音量朗读。
        var hostSpeech = speakNow && SpeechControl.HostSpeechForBanners;
        var request = new NotificationRequest
        {
            MaskContent = NotificationContent.CreateTwoIconsMask(mask, factory: x =>
            {
                x.Duration = TimeSpan.FromSeconds(Math.Min(5, seconds));
                x.IsSpeechEnabled = hostSpeech;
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
                if (token.IsCancellationRequested) return;
                lock (_gate) _active.Add(request);
                request.Completed += (_, _) => Forget(request);
                request.Canceled += (_, _) => Forget(request);
                using var bypass = ExamDndBypass.Enter();
                Channel(channel).ShowNotification(request);
            });
            if (speakNow && !hostSpeech && !token.IsCancellationRequested && !SpeechControl.Speak(speech))
                throw new InvalidOperationException("独立语音引擎不可用");
        }
        catch (Exception ex)
        {
            Forget(request);
            logger.LogError(ex, "发送考试提醒失败：{Mask}", mask);
            throw;
        }
    }

    private void Forget(NotificationRequest request)
    {
        lock (_gate) _active.Remove(request);
    }

    /// <summary>取消本插件已发出、仍在排队或显示中的全部横幅，并清空语音队列。</summary>
    public void CancelAll()
    {
        NotificationRequest[] pending;
        lock (_gate) { pending = _active.ToArray(); _active.Clear(); }
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var request in pending)
            {
                try { request.Cancel(); }
                catch (Exception ex) { logger.LogDebug(ex, "取消考试横幅失败"); }
            }
            SpeechControl.Clear();
        });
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
