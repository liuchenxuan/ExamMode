using System.Net.Http;
using System.Text.Json;
using ClassIsland.Core;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

/// <summary>检测宿主 ClassIsland 的版本与关键能力；缺失时降级为兼容实现而不是直接失效。</summary>
public static class HostCompat
{
    public sealed record Info(string Version, bool HasCompletedToken, bool HasSourceGuid, bool HasSpeech, bool HasLifetime, string Summary);

    private static Info? _cached;

    public static Info Detect()
    {
        if (_cached is not null) return _cached;
        string version;
        try { version = AppBase.AppVersion ?? "未知"; } catch { version = "未知"; }
        const System.Reflection.BindingFlags f = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var request = typeof(ClassIsland.Core.Models.Notification.NotificationRequest);
        var token = request.GetProperty("CompletedTokenSource", f) is not null;
        var source = request.GetProperty("NotificationSourceGuid", f) is not null;
        var speech = typeof(ClassIsland.Core.Abstractions.Services.SpeechService.ISpeechService).GetMethod("ClearSpeechQueue") is not null;
        bool lifetime;
        try { lifetime = AppBase.Current?.DesktopLifetime is not null; } catch { lifetime = false; }
        var notes = new List<string>();
        if (!token) notes.Add("提醒拦截使用兼容模式");
        if (!source) notes.Add("无法识别提醒来源，免打扰白名单不可用");
        if (!speech) notes.Add("语音队列控制不可用");
        if (!lifetime) notes.Add("退出保护与多显示器不可用");
        return _cached = new Info(version, token, source, speech, lifetime, notes.Count == 0 ? "全部能力可用" : string.Join("；", notes));
    }
}

/// <summary>崩溃报告：只记录与本插件相关的未处理异常，下次启动提示。</summary>
public static class CrashReporter
{
    private static bool _installed;

    public static void Install(string configFolder, ILogger logger)
    {
        if (_installed) return;
        _installed = true;
        var folder = Path.Combine(configFolder, "Crash");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Write(folder, e.ExceptionObject as Exception, "UnhandledException", logger);
        TaskScheduler.UnobservedTaskException += (_, e) => Write(folder, e.Exception, "UnobservedTaskException", logger);
    }

    private static void Write(string folder, Exception? ex, string source, ILogger logger)
    {
        try
        {
            if (ex is null || !ex.ToString().Contains("ExamMode", StringComparison.Ordinal)) return;   // 不接管宿主和其他插件的崩溃
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.txt"),
                $"时间：{DateTime.Now:O}\n来源：{source}\n插件版本：{typeof(CrashReporter).Assembly.GetName().Version}\n\n{ex}");
            logger.LogError(ex, "考试模式捕获到未处理异常");
        }
        catch { /* ignored */ }
    }

    public static int Pending(string configFolder)
    {
        var folder = Path.Combine(configFolder, "Crash");
        return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "crash-*.txt").Count() : 0;
    }

    public static void Acknowledge(string configFolder)
    {
        var folder = Path.Combine(configFolder, "Crash");
        if (!Directory.Exists(folder)) return;
        var seen = Path.Combine(folder, "seen");
        Directory.CreateDirectory(seen);
        foreach (var f in Directory.EnumerateFiles(folder, "crash-*.txt")) File.Move(f, Path.Combine(seen, Path.GetFileName(f)), true);
    }
}

/// <summary>检查 GitHub Releases 上是否有新版本。仅在空闲时、每天至多一次，失败静默。</summary>
public sealed class UpdateChecker(SettingsStore store, ILogger<UpdateChecker> logger)
{
    public const string Repo = "liuchenxuan/ExamMode";
    public sealed record Result(bool Checked, bool HasNew, string Latest, string Url, string Message);

    public Result Last { get; private set; } = new(false, false, "", "", "尚未检查更新");
    private DateTime _lastCheck = DateTime.MinValue;

    public static Version Current => typeof(UpdateChecker).Assembly.GetName().Version ?? new Version(0, 0);

    public async Task<Result> CheckAsync(bool force = false, CancellationToken token = default)
    {
        if (!force && (!store.Settings.CheckUpdates || DateTime.Now - _lastCheck < TimeSpan.FromHours(20))) return Last;
        _lastCheck = DateTime.Now;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ExamMode-ClassIsland-Plugin");
            using var response = await http.GetAsync($"https://api.github.com/repos/{Repo}/releases/latest", token);
            if (!response.IsSuccessStatusCode) return Last = new Result(true, false, "", "", $"检查更新失败（HTTP {(int)response.StatusCode}）");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
            var url = doc.RootElement.TryGetProperty("html_url", out var u) ? u.GetString() ?? "" : "";
            var parsed = Version.TryParse(tag.TrimStart('v', 'V'), out var latest) ? latest : null;
            var has = parsed is not null && parsed > Current;
            if (has) { try { UpdateGuard.Backup(store, tag); } catch { /* 备份失败不影响更新提示 */ } }
            return Last = new Result(true, has, tag, url, has ? $"发现新版本 {tag}（当前 {Current.ToString(3)}）" : $"已是最新版本（{Current.ToString(3)}）");
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "检查更新失败");
            return Last = new Result(true, false, "", "", "检查更新失败：网络不可用");
        }
    }
}
