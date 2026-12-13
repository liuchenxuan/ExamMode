using System.Runtime.Versioning;
using ClassIsland.Core.Abstractions.Services.SpeechService;
using ClassIsland.Shared;
using ExamMode.Models;
using Microsoft.Extensions.DependencyInjection;

namespace ExamMode.Services;

/// <summary>统一的语音出口：默认使用 ClassIsland 语音服务；选择「独立语音」时走 Windows SAPI，可单独设置声线、语速、音量。</summary>
internal static class SpeechControl
{
    public static ExamSettings? Settings { get; set; }
    private static SapiSpeaker? _sapi;

    private static bool UseSapi => Settings?.SpeechEngine == "sapi" && OperatingSystem.IsWindows();

    /// <summary>横幅自带的语音是否应交给 ClassIsland 处理。</summary>
    public static bool HostSpeechForBanners => !UseSapi;

    public static void Clear()
    {
        try { (IAppHost.Host?.Services.GetService(typeof(ISpeechService)) as ISpeechService)?.ClearSpeechQueue(); }
        catch { /* speech service optional */ }
        try { if (OperatingSystem.IsWindows()) _sapi?.Clear(); } catch { /* ignored */ }
    }

    /// <summary>朗读一句话；返回是否已交给语音引擎。</summary>
    public static bool Speak(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || Settings is not { SpeechEnabled: true } s) return false;
        try
        {
            if (UseSapi)
            {
                _sapi ??= new SapiSpeaker();
                return _sapi.Speak(text, s.SpeechVoice, s.SpeechRate, s.SpeechVolume);
            }
            if (IAppHost.Host?.Services.GetService(typeof(ISpeechService)) is ISpeechService host) { host.EnqueueSpeechQueue(text); return true; }
        }
        catch { /* 语音失败由调用方兜底 */ }
        return false;
    }

    public static string[] ListVoices()
    {
        try { return OperatingSystem.IsWindows() ? SapiSpeaker.Voices() : []; }
        catch { return []; }
    }
}

/// <summary>Windows SAPI（SAPI.SpVoice）的晚绑定封装，不引入额外依赖。</summary>
[SupportedOSPlatform("windows")]
internal sealed class SapiSpeaker
{
    private dynamic? _voice;

    private dynamic Voice
    {
        get
        {
            if (_voice is null)
            {
                var type = Type.GetTypeFromProgID("SAPI.SpVoice") ?? throw new InvalidOperationException("系统没有 SAPI 语音引擎");
                _voice = Activator.CreateInstance(type);
            }
            return _voice!;
        }
    }

    public bool Speak(string text, string voiceName, int rate, int volume)
    {
        var v = Voice;
        if (voiceName.Length > 0)
        {
            foreach (var token in v.GetVoices())
                if ((string)token.GetDescription() is { } d && d.Contains(voiceName, StringComparison.OrdinalIgnoreCase)) { v.Voice = token; break; }
        }
        v.Rate = Math.Clamp(rate, -10, 10);
        v.Volume = Math.Clamp(volume, 0, 100);
        v.Speak(text, 1);   // SVSFlagsAsync：排队朗读，不阻塞
        return true;
    }

    public void Clear() { if (_voice is not null) ((dynamic)_voice).Speak("", 3); }   // 异步 + 清空队列

    public static string[] Voices()
    {
        var type = Type.GetTypeFromProgID("SAPI.SpVoice");
        if (type is null) return [];
        dynamic v = Activator.CreateInstance(type)!;
        var list = new List<string>();
        foreach (var token in v.GetVoices()) list.Add((string)token.GetDescription());
        return list.ToArray();
    }
}
