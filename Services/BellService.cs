using ClassIsland.Core.Abstractions.Services;
using ExamMode.Models;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

public sealed class BellService(IAudioService audio, SettingsStore store, ILogger<BellService> logger)
{
    public string DefaultStartBell => Path.Combine(store.ConfigFolder, "start-bell.wav");
    public string DefaultEndBell => Path.Combine(store.ConfigFolder, "end-bell.wav");

    public async Task PlayAsync(bool isStart, CancellationToken token)
    {
        var custom = isStart ? store.Settings.StartBellPath : store.Settings.EndBellPath;
        var fallback = isStart ? DefaultStartBell : DefaultEndBell;
        var path = !string.IsNullOrWhiteSpace(custom) && File.Exists(custom) ? custom : fallback;
        if (!File.Exists(path)) CreateBell(path, isStart);
        // 必须 await：调用方只有在这里返回后才发送开考/结束提示。
        await audio.PlayAudioAsync(path, store.Settings.BellVolume, token);
    }

    public static void CreateBell(string path, bool isStart)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const int rate = 44100;
        var notes = isStart
            ? new[] { (523.25, 0.32), (659.25, 0.32), (783.99, 0.68) }
            : new[] { (783.99, 0.30), (659.25, 0.30), (523.25, 0.72) };
        using var data = new MemoryStream();
        foreach (var (frequency, seconds) in notes)
        {
            var count = (int)(rate * seconds);
            for (var i = 0; i < count; i++)
            {
                var t = (double)i / rate;
                var envelope = Math.Min(1, t / 0.018) * Math.Min(1, (seconds - t) / 0.11);
                var sample = (Math.Sin(2 * Math.PI * frequency * t) + 0.22 * Math.Sin(4 * Math.PI * frequency * t)) * envelope * 0.48;
                var value = (short)Math.Clamp(sample * short.MaxValue, short.MinValue, short.MaxValue);
                data.WriteByte((byte)(value & 0xff));
                data.WriteByte((byte)((value >> 8) & 0xff));
            }
        }
        using var file = File.Create(path);
        using var writer = new BinaryWriter(file);
        var dataSize = (int)data.Length;
        writer.Write("RIFF"u8.ToArray()); writer.Write(36 + dataSize); writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray()); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
        writer.Write(rate); writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8.ToArray()); writer.Write(dataSize); writer.Write(data.ToArray());
    }
}
