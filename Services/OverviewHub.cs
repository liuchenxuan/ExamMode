using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;
using ExamMode.Models;

namespace ExamMode.Services;

public sealed class RoomOverviewDto
{
    public string Id { get; set; } = "";
    public string Room { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Invigilator { get; set; } = "";
    /// <summary>idle / armed / running / paused / cooldown / offline / anomaly</summary>
    public string Status { get; set; } = "idle";
    public string StatusText { get; set; } = "未开始";
    public string StartIso { get; set; } = "";
    public string EndIso { get; set; } = "";
    public double Progress { get; set; }
    public int ExtendedMinutes { get; set; }
    public int IncidentCount { get; set; }
    public bool Muted { get; set; }
    public bool IsLocal { get; set; }
    public string Note { get; set; } = "";
    public string Url { get; set; } = "";
    public long UpdatedUnixMs { get; set; }
}

/// <summary>全校考场总览大屏聚合器：汇总本机状态 + 局域网对等考场轮询 + 外部上报心跳。</summary>
public sealed class OverviewHub(SettingsStore store)
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = (_, _, _, _) => true
    }) { Timeout = TimeSpan.FromSeconds(2.5) };

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private readonly ConcurrentDictionary<string, RoomOverviewDto> _pushed = new(StringComparer.OrdinalIgnoreCase);

    public void Report(RoomOverviewDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Room)) return;
        dto.Id = string.IsNullOrWhiteSpace(dto.Id) ? "push:" + dto.Room : dto.Id;
        dto.UpdatedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        dto.IsLocal = false;
        _pushed[dto.Id] = dto;
    }

    public async Task<List<RoomOverviewDto>> SnapshotAsync(ExamStateDto local, CancellationToken token)
    {
        var list = new List<RoomOverviewDto> { FromState(local, "local", string.IsNullOrWhiteSpace(local.Room) ? "本机考场" : local.Room, "", true) };
        var peers = ParsePeers(store.Settings.OverviewPeers);
        var tasks = peers.Select(p => FetchPeerAsync(p.Label, p.Url, token)).ToArray();
        var results = await Task.WhenAll(tasks);
        list.AddRange(results);

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var kv in _pushed)
        {
            var item = kv.Value;
            if (nowMs - item.UpdatedUnixMs > 60_000)
            {
                item.Status = "offline";
                item.StatusText = "心跳超时";
            }
            list.Add(item);
        }
        return list.OrderByDescending(x => x.IsLocal).ThenBy(x => x.Room, StringComparer.CurrentCulture).ToList();
    }

    private static async Task<RoomOverviewDto> FetchPeerAsync(string label, string baseUrl, CancellationToken token)
    {
        var clean = baseUrl.TrimEnd('/');
        try
        {
            using var resp = await Http.GetAsync(clean + "/api/state?hb=0", token);
            if (!resp.IsSuccessStatusCode)
                return Offline(label, clean, $"HTTP {(int)resp.StatusCode}");
            var text = await resp.Content.ReadAsStringAsync(token);
            var dto = JsonSerializer.Deserialize<ExamStateDto>(text, JsonOpts);
            if (dto is null) return Offline(label, clean, "响应为空");
            var room = label.Length > 0 ? label : (dto.Room.Length > 0 ? dto.Room : clean);
            return FromState(dto, "peer:" + clean, room, clean, false);
        }
        catch (Exception ex)
        {
            return Offline(label, clean, ex is TaskCanceledException ? "连接超时" : "无法连接");
        }
    }

    private static RoomOverviewDto Offline(string label, string url, string reason) => new()
    {
        Id = "peer:" + url,
        Room = label.Length > 0 ? label : url,
        Status = "offline",
        StatusText = "离线 / " + reason,
        Url = url,
        UpdatedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
    };

    private static RoomOverviewDto FromState(ExamStateDto s, string id, string room, string url, bool isLocal)
    {
        var (status, text) = !s.Active ? ("idle", "未开始")
            : s.Phase == "Paused" ? ("paused", "已暂停")
            : s.Phase == "Armed" ? ("armed", "考前准备")
            : s.Phase == "Running" ? ("running", "进行中")
            : ("cooldown", "已结束");
        if (s.IncidentCount > 0 && status == "running") { status = "anomaly"; text = $"进行中 · {s.IncidentCount} 异常"; }
        return new RoomOverviewDto
        {
            Id = id,
            Room = room,
            Subject = s.Active ? s.Subject : s.NextExamText,
            Invigilator = s.Invigilator,
            Status = status,
            StatusText = text,
            StartIso = s.StartIso,
            EndIso = s.EndIso,
            Progress = s.Progress,
            ExtendedMinutes = s.ExtendedMinutes,
            IncidentCount = s.IncidentCount,
            Muted = s.Muted,
            IsLocal = isLocal,
            Note = s.PauseReason.Length > 0 ? "暂停原因：" + s.PauseReason : (s.SplitLabel.Length > 0 ? s.SplitLabel : ""),
            Url = url,
            UpdatedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
    }

    private static List<(string Label, string Url)> ParsePeers(string? text)
    {
        var list = new List<(string, string)>();
        foreach (var line in Parsing.Lines(text))
        {
            var i = line.IndexOf('=');
            string label = "", url = line;
            if (i > 0 && !line[..i].Contains("://")) { label = line[..i].Trim(); url = line[(i + 1)..].Trim(); }
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                list.Add((label, url));
        }
        return list;
    }
}
