using System.Collections.Concurrent;
using ClassIsland.Core.Abstractions.Services;
using ExamMode.Models;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

public enum BellKind { Prebell, Start, End }

public sealed class BellService(IAudioService audio, SettingsStore store, ILogger<BellService> logger)
{
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _playing = new();

    public bool IsPlaying => !_playing.IsEmpty;

    public string BuiltInPath(BellKind kind, string style) => Path.Combine(store.ConfigFolder, "Bells", $"{kind.ToString().ToLowerInvariant()}-{style}.wav");

    private string ResolvePath(BellKind kind)
    {
        var s = store.Settings;
        var custom = kind switch { BellKind.Start => s.StartBellPath, BellKind.End => s.EndBellPath, _ => s.PrebellBellPath };
        if (!string.IsNullOrWhiteSpace(custom) && File.Exists(custom)) return custom;
        var path = BuiltInPath(kind, s.BellStyle);
        if (!File.Exists(path)) CreateBell(path, kind, s.BellStyle);
        return path;
    }

    /// <summary>播放铃声并等待播放完成。<paramref name="token"/> 被取消（例如手动终止考试）时立刻停止出声。</summary>
    public async Task PlayAsync(BellKind kind, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = ResolvePath(kind);
        var s = store.Settings;
        var capped = false;
        // 自定义 WAV：裁剪过长铃声并加淡入淡出；其他格式只能按时长截断。
        if ((s.BellMaxSeconds > 0 || s.BellFadeSeconds > 0) && !path.StartsWith(Path.Combine(store.ConfigFolder, "Bells"), StringComparison.OrdinalIgnoreCase))
        {
            var processed = WavProcessor.TryProcess(path, Path.Combine(store.ConfigFolder, "Bells", "cache"), s.BellMaxSeconds, s.BellFadeSeconds);
            if (processed is not null) path = processed; else capped = s.BellMaxSeconds > 0;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var id = Guid.NewGuid();
        _playing[id] = cts;
        try
        {
            var repeat = Math.Clamp(s.BellRepeat, 1, 3);
            for (var i = 0; i < repeat; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                using var cap = new CancellationTokenSource();
                using var link = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, cap.Token);
                if (capped) cap.CancelAfter(TimeSpan.FromSeconds(s.BellMaxSeconds));
                try
                {
                    // 必须 await：调用方只有在这里返回后才发送开考/结束提示。
                    await audio.PlayAudioAsync(path, V14Audio.Scale(s.BellVolume), link.Token);
                }
                catch (OperationCanceledException) when (cap.IsCancellationRequested && !cts.IsCancellationRequested) { /* 到达最大时长，视为正常播放完毕 */ }
                if (i < repeat - 1) await Task.Delay(450, cts.Token);
            }
        }
        finally { _playing.TryRemove(id, out _); }
    }

    /// <summary>播放最后 X 秒的轻微滴答 / 心跳音效（若正在响主铃声则自动跳过，避免干扰）。</summary>
    public async Task PlayTickAsync(string style, float volume, CancellationToken token)
    {
        if (IsPlaying || volume <= 0.005f) return;
        style = style is "heartbeat" or "both" ? style : "tick";
        var path = Path.Combine(store.ConfigFolder, "Bells", $"final-{style}.wav");
        if (!File.Exists(path)) CreateFinalSfx(path, style);
        try { await audio.PlayAudioAsync(path, Math.Clamp(volume, 0f, 1f), token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger.LogDebug(ex, "最后倒计时音效播放失败"); }
    }

    private static void CreateFinalSfx(string path, string style)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const int rate = 44100;
        var total = (int)(rate * 0.42);
        var buf = new double[total];
        if (style is "tick" or "both")
        {
            // 轻柔短促的木质/机械滴答
            var len = (int)(rate * 0.035);
            for (var i = 0; i < len; i++)
            {
                var t = (double)i / rate;
                var env = Math.Exp(-t * 140);
                buf[i] += (Math.Sin(2 * Math.PI * 1320 * t) * 0.55 + Math.Sin(2 * Math.PI * 2400 * t) * 0.25) * env * 0.42;
            }
        }
        if (style is "heartbeat" or "both")
        {
            // 柔和双脉冲 lub-dub 低频心跳
            void Pulse(double offsetSec, double freq, double amp, double decay)
            {
                var start = (int)(offsetSec * rate);
                var len = (int)(rate * 0.14);
                for (var i = 0; i < len && start + i < total; i++)
                {
                    var t = (double)i / rate;
                    var env = Math.Min(1, t / 0.012) * Math.Exp(-t * decay);
                    buf[start + i] += Math.Sin(2 * Math.PI * freq * t) * env * amp;
                }
            }
            Pulse(0.0, 68, 0.55, 22);
            Pulse(0.16, 56, 0.36, 26);
        }
        using var data = new MemoryStream();
        foreach (var s in buf) WriteSample(data, s);
        using var file = File.Create(path);
        using var writer = new BinaryWriter(file);
        var dataSize = (int)data.Length;
        writer.Write("RIFF"u8.ToArray()); writer.Write(36 + dataSize); writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray()); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
        writer.Write(rate); writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8.ToArray()); writer.Write(dataSize); writer.Write(data.ToArray());
    }

    /// <summary>立刻打断所有正在播放的铃声。</summary>
    public void StopAll()
    {
        foreach (var pair in _playing.ToArray())
        {
            try { pair.Value.Cancel(); }
            catch (ObjectDisposedException) { /* finished already */ }
            catch (Exception ex) { logger.LogDebug(ex, "打断铃声失败"); }
        }
    }

    // —— 内置铃声合成 ——

    private readonly record struct Note(double Frequency, double Seconds, double Gap = 0, double Volume = 1);

    private static Note[] Score(BellKind kind, string style) => (kind, style) switch
    {
        (BellKind.Start, "school") => Ring(880, 1175, 3),
        (BellKind.End, "school") => Ring(988, 784, 5),
        (BellKind.Prebell, "school") => Ring(784, 988, 2),
        (BellKind.Start, "soft") => [new(523.25, 0.55, 0.02), new(659.25, 0.55, 0.02), new(783.99, 0.55, 0.02), new(1046.5, 1.1)],
        (BellKind.End, "soft") => [new(1046.5, 0.55, 0.02), new(783.99, 0.55, 0.02), new(659.25, 0.55, 0.02), new(523.25, 1.1)],
        (BellKind.Prebell, "soft") => [new(659.25, 0.6, 0.1), new(523.25, 1.0)],
        (BellKind.Start, _) => [new(523.25, 0.32), new(659.25, 0.32), new(783.99, 0.68)],
        (BellKind.End, _) => [new(783.99, 0.30), new(659.25, 0.30), new(523.25, 0.72)],
        _ => [new(659.25, 0.28, 0.12), new(659.25, 0.28, 0.12), new(523.25, 0.7)]
    };

    private static Note[] Ring(double a, double b, int bursts)
    {
        var notes = new List<Note>();
        for (var burst = 0; burst < bursts; burst++)
        {
            for (var i = 0; i < 6; i++) notes.Add(new Note(i % 2 == 0 ? a : b, 0.075, 0));
            notes.Add(new Note(0, 0.28, 0, 0));
        }
        return notes.ToArray();
    }

    public static void CreateBell(string path, BellKind kind, string style)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const int rate = 44100;
        using var data = new MemoryStream();
        foreach (var note in Score(kind, style))
        {
            var count = (int)(rate * note.Seconds);
            for (var i = 0; i < count; i++)
            {
                var t = (double)i / rate;
                double envelope;
                if (style == "soft") envelope = Math.Min(1, t / 0.03) * Math.Exp(-2.4 * t / note.Seconds);
                else envelope = Math.Min(1, t / 0.018) * Math.Min(1, Math.Max(0, (note.Seconds - t) / 0.11));
                var sample = note.Frequency <= 0 ? 0
                    : (Math.Sin(2 * Math.PI * note.Frequency * t) + 0.22 * Math.Sin(4 * Math.PI * note.Frequency * t)) * envelope * 0.48 * note.Volume;
                WriteSample(data, sample);
            }
            var gap = (int)(rate * note.Gap);
            for (var i = 0; i < gap; i++) WriteSample(data, 0);
        }
        using var file = File.Create(path);
        using var writer = new BinaryWriter(file);
        var dataSize = (int)data.Length;
        writer.Write("RIFF"u8.ToArray()); writer.Write(36 + dataSize); writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray()); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
        writer.Write(rate); writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8.ToArray()); writer.Write(dataSize); writer.Write(data.ToArray());
    }

    private static void WriteSample(Stream stream, double sample)
    {
        var value = (short)Math.Clamp(sample * short.MaxValue, short.MinValue, short.MaxValue);
        stream.WriteByte((byte)(value & 0xff));
        stream.WriteByte((byte)((value >> 8) & 0xff));
    }
}

/// <summary>对 16 位 PCM WAV 做时长裁剪与淡入淡出，结果缓存到 Bells/cache。其他格式返回 null。</summary>
public static class WavProcessor
{
    public static string? TryProcess(string source, string cacheFolder, int maxSeconds, double fadeSeconds)
    {
        try
        {
            if (!source.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) || !File.Exists(source)) return null;
            var info = new FileInfo(source);
            var key = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes($"{source}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{maxSeconds}|{fadeSeconds}")))[..16];
            var output = Path.Combine(cacheFolder, key + ".wav");
            if (File.Exists(output)) return output;
            var bytes = File.ReadAllBytes(source);
            if (!Process(bytes, maxSeconds, fadeSeconds, out var result)) return null;
            Directory.CreateDirectory(cacheFolder);
            File.WriteAllBytes(output, result);
            return output;
        }
        catch { return null; }
    }

    public static bool Process(byte[] wav, int maxSeconds, double fadeSeconds, out byte[] result)
    {
        result = wav;
        if (wav.Length < 44 || System.Text.Encoding.ASCII.GetString(wav, 0, 4) != "RIFF" || System.Text.Encoding.ASCII.GetString(wav, 8, 4) != "WAVE") return false;
        int pos = 12, channels = 0, rate = 0, bits = 0, dataStart = -1, dataLength = 0;
        short format = 0;
        while (pos + 8 <= wav.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(wav, pos, 4);
            var size = BitConverter.ToInt32(wav, pos + 4);
            if (size < 0) return false;
            if (id == "fmt ") { format = BitConverter.ToInt16(wav, pos + 8); channels = BitConverter.ToInt16(wav, pos + 10); rate = BitConverter.ToInt32(wav, pos + 12); bits = BitConverter.ToInt16(wav, pos + 22); }
            else if (id == "data") { dataStart = pos + 8; dataLength = Math.Min(size, wav.Length - dataStart); break; }
            pos += 8 + size + (size & 1);
        }
        if (format != 1 || bits != 16 || channels <= 0 || rate <= 0 || dataStart < 0) return false;
        var frame = channels * 2;
        var frames = dataLength / frame;
        if (maxSeconds > 0) frames = Math.Min(frames, rate * maxSeconds);
        var fade = (int)(fadeSeconds * rate);
        fade = Math.Min(fade, frames / 2);
        var data = new byte[frames * frame];
        Buffer.BlockCopy(wav, dataStart, data, 0, data.Length);
        if (fade > 0)
            for (var f = 0; f < frames; f++)
            {
                var gain = 1.0;
                if (f < fade) gain = (double)f / fade;
                else if (f >= frames - fade) gain = (double)(frames - 1 - f) / fade;
                if (gain >= 1) continue;
                for (var c = 0; c < channels; c++)
                {
                    var i = f * frame + c * 2;
                    var v = (short)(BitConverter.ToInt16(data, i) * gain);
                    data[i] = (byte)(v & 0xff); data[i + 1] = (byte)((v >> 8) & 0xff);
                }
            }
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8.ToArray()); w.Write(36 + data.Length); w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray()); w.Write(16); w.Write((short)1); w.Write((short)channels); w.Write(rate); w.Write(rate * frame); w.Write((short)frame); w.Write((short)16);
        w.Write("data"u8.ToArray()); w.Write(data.Length); w.Write(data);
        result = ms.ToArray();
        return true;
    }
}
