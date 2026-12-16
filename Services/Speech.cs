using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Abstractions.Services.SpeechService;
using ClassIsland.Shared;
using ExamMode.Models;
using Microsoft.Extensions.DependencyInjection;

namespace ExamMode.Services;

/// <summary>
/// 统一的语音出口，三种引擎：
/// <list type="bullet">
/// <item><b>edge</b>：插件内置 EdgeTTS（微软 Edge 在线 Neural 声线），自带声线 / 语速 / 音量，合成结果本地缓存；失败自动降级。</item>
/// <item><b>classisland</b>：交给 ClassIsland 语音服务，使用宿主「语音设置」里选定的引擎。</item>
/// <item><b>sapi</b>：Windows SAPI 本地声线。</item>
/// </list>
/// </summary>
internal static class SpeechControl
{
    public static ExamSettings? Settings { get; set; }
    /// <summary>EdgeTTS 合成结果的缓存目录（倒计时数字、重复提醒第二次起秒播，断网时也能播已缓存的句子）。</summary>
    public static string CacheFolder { get; set; } = "";
    /// <summary>最近一次 EdgeTTS 失败的原因（空 = 正常），设置页「试听」会显示。</summary>
    public static string LastError { get; private set; } = "";

    private sealed record Item(string Text, DateTime Deadline, int Epoch);

    private static SapiSpeaker? _sapi;
    private static readonly ConcurrentQueue<Item> Queue = new();
    private static readonly SemaphoreSlim Signal = new(0);
    private static readonly object Gate = new();
    private static CancellationTokenSource _playCts = new();
    private static int _epoch;
    private static int _workerStarted;
    private static string _prewarmKey = "";

    private static string Engine => Settings?.SpeechEngine ?? "classisland";
    private static bool UseEdge => Engine == "edge";
    private static bool UseSapi => Engine == "sapi" && OperatingSystem.IsWindows();

    /// <summary>横幅自带的语音是否应交给 ClassIsland 处理（仅「ClassIsland 语音服务」引擎）。</summary>
    public static bool HostSpeechForBanners => !UseSapi && !UseEdge;

    public static void Clear()
    {
        lock (Gate)
        {
            Interlocked.Increment(ref _epoch);
            while (Queue.TryDequeue(out _)) { }
            try { _playCts.Cancel(); } catch { /* ignored */ }
            _playCts = new CancellationTokenSource();
        }
        try { (IAppHost.Host?.Services.GetService(typeof(ISpeechService)) as ISpeechService)?.ClearSpeechQueue(); }
        catch { /* speech service optional */ }
        try { if (OperatingSystem.IsWindows()) _sapi?.Clear(); } catch { /* ignored */ }
    }

    /// <summary>朗读一句话；返回是否已交给语音引擎。<paramref name="maxAge"/>：排队超过这么久仍没轮到就丢弃（用于倒计时数字，避免念过时的数字）。</summary>
    public static bool Speak(string text, TimeSpan? maxAge = null)
    {
        if (string.IsNullOrWhiteSpace(text) || Settings is not { SpeechEnabled: true } s) return false;
        try
        {
            if (UseEdge)
            {
                Enqueue(text, maxAge);
                return true;
            }
            if (UseSapi)
            {
                _sapi ??= new SapiSpeaker();
                return _sapi.Speak(text, s.SpeechVoice, s.SpeechRate, s.SpeechVolume);
            }
            return HostSpeak(text);
        }
        catch { /* 语音失败由调用方兜底 */ }
        return false;
    }

    private static bool HostSpeak(string text)
    {
        if (IAppHost.Host?.Services.GetService(typeof(ISpeechService)) is ISpeechService host) { host.EnqueueSpeechQueue(text); return true; }
        return false;
    }

    // ───────────────────────── EdgeTTS 队列 ─────────────────────────

    private static void Enqueue(string text, TimeSpan? maxAge)
    {
        Queue.Enqueue(new Item(text, maxAge is { } age ? DateTime.UtcNow + age : DateTime.MaxValue, Volatile.Read(ref _epoch)));
        Signal.Release();
        if (Interlocked.Exchange(ref _workerStarted, 1) == 0) _ = Task.Run(WorkerAsync);
    }

    private static async Task WorkerAsync()
    {
        TrimCache(400);
        while (true)
        {
            await Signal.WaitAsync();
            if (!Queue.TryDequeue(out var item)) continue;
            if (item.Epoch != Volatile.Read(ref _epoch) || item.Deadline < DateTime.UtcNow) continue;
            CancellationToken token;
            lock (Gate) token = _playCts.Token;
            try { await SpeakEdgeAsync(item.Text, token); }
            catch (OperationCanceledException) { /* 被终止 / 清空队列 */ }
            catch (Exception ex)
            {
                LastError = ex.Message;
                if (item.Epoch == Volatile.Read(ref _epoch)) Fallback(item.Text);
            }
        }
    }

    private static string CachePath(string text, string voice, int rate)
    {
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes($"{voice}|{rate}|{text}")))[..24];
        return Path.Combine(CacheFolder, hash + ".mp3");
    }

    /// <summary>取得（必要时合成并缓存）一句话的 MP3 文件路径。</summary>
    private static async Task<string> EnsureAudioAsync(string text, CancellationToken token)
    {
        var s = Settings ?? throw new InvalidOperationException("设置尚未加载");
        var voice = EdgeTts.SafeVoice(s.EdgeVoice);
        var path = CachePath(text, voice, s.SpeechRate);
        if (File.Exists(path) && new FileInfo(path).Length > 0) return path;
        var mp3 = await EdgeTts.SynthesizeAsync(text, voice, s.SpeechRate, token);
        Directory.CreateDirectory(CacheFolder);
        var temp = path + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
        await File.WriteAllBytesAsync(temp, mp3, token);
        File.Move(temp, path, true);
        return path;
    }

    private static async Task SpeakEdgeAsync(string text, CancellationToken token)
    {
        var path = await EnsureAudioAsync(text, token);
        var audio = IAppHost.Host?.Services.GetService(typeof(IAudioService)) as IAudioService
                    ?? throw new InvalidOperationException("ClassIsland 音频服务不可用");
        var volume = V14Audio.Scale((Settings?.SpeechVolume ?? 100) / 100f, "speech");
        await audio.PlayAudioAsync(path, volume, token);
        LastError = "";
    }

    /// <summary>EdgeTTS 失败时的降级：ClassIsland 语音服务 → Windows SAPI。</summary>
    private static void Fallback(string text)
    {
        if (Settings is not { EdgeFallback: true } s) return;
        try { if (HostSpeak(text)) return; } catch { /* try next */ }
        try
        {
            if (OperatingSystem.IsWindows()) { _sapi ??= new SapiSpeaker(); _sapi.Speak(text, s.SpeechVoice, s.SpeechRate, s.SpeechVolume); }
        }
        catch { /* 没有任何可用语音：横幅仍会显示 */ }
    }

    /// <summary>预先合成并缓存一批短句（最后 N 秒倒计时数字），避免现场合成造成延迟。</summary>
    public static void Prewarm(IReadOnlyList<string> texts)
    {
        if (!UseEdge || Settings is not { SpeechEnabled: true } s || texts.Count == 0) return;
        var key = $"{EdgeTts.SafeVoice(s.EdgeVoice)}|{s.SpeechRate}|{string.Join(',', texts)}";
        if (key == _prewarmKey) return;
        _prewarmKey = key;
        _ = Task.Run(async () =>
        {
            foreach (var t in texts)
            {
                try { await EnsureAudioAsync(t, CancellationToken.None); }
                catch (Exception ex) { LastError = ex.Message; return; }   // 离线就不再重试，现场会走降级
            }
        });
    }

    public static void PrewarmCountdown(int seconds) =>
        Prewarm(Enumerable.Range(1, Math.Clamp(seconds, 0, 30)).Select(x => x.ToString()).ToList());

    private static void TrimCache(int keep)
    {
        try
        {
            if (!Directory.Exists(CacheFolder)) return;
            foreach (var f in new DirectoryInfo(CacheFolder).GetFiles().OrderByDescending(x => x.LastWriteTimeUtc).Skip(keep))
                try { f.Delete(); } catch { /* ignored */ }
        }
        catch { /* ignored */ }
    }

    /// <summary>设置页「试听」：真正合成并播放，返回成功与否和原因（不降级，便于发现问题）。</summary>
    public static async Task<(bool Ok, string Message)> TestAsync(string text)
    {
        if (Settings is null) return (false, "设置尚未加载");
        try
        {
            if (UseEdge)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var path = await EnsureAudioAsync(text, CancellationToken.None);
                var ms = sw.ElapsedMilliseconds;
                var audio = IAppHost.Host?.Services.GetService(typeof(IAudioService)) as IAudioService;
                if (audio is null) return (false, "ClassIsland 音频服务不可用，无法播放");
                await audio.PlayAudioAsync(path, V14Audio.Scale(Settings.SpeechVolume / 100f, "speech"), CancellationToken.None);
                LastError = "";
                return (true, $"EdgeTTS（{EdgeTts.SafeVoice(Settings.EdgeVoice)}）播放成功，合成耗时 {ms} ms");
            }
            if (UseSapi) return Speak(text) ? (true, "已交给 Windows SAPI 朗读") : (false, "SAPI 不可用");
            return HostSpeak(text) ? (true, "已交给 ClassIsland 语音服务（使用宿主「语音设置」里选择的引擎）") : (false, "ClassIsland 语音服务不可用");
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return (false, ex.Message + (Settings.EdgeFallback ? "；正式播报时会自动降级到 ClassIsland / 系统语音" : ""));
        }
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
