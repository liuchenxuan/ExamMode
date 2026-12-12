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
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var id = Guid.NewGuid();
        _playing[id] = cts;
        try
        {
            var repeat = Math.Clamp(store.Settings.BellRepeat, 1, 3);
            for (var i = 0; i < repeat; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                // 必须 await：调用方只有在这里返回后才发送开考/结束提示。
                await audio.PlayAudioAsync(path, store.Settings.BellVolume, cts.Token);
                if (i < repeat - 1) await Task.Delay(450, cts.Token);
            }
        }
        finally { _playing.TryRemove(id, out _); }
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
