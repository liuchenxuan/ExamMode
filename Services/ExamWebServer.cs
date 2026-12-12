using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ExamMode.Models;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

public sealed class ExamWebServer(SettingsStore store, ILogger<ExamWebServer> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private ExamEngine? _engine;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private string? _html;
    private Process? _browser;
    private long _lastClientTicks;
    public string Url { get; private set; } = "";
    public bool IsRunning => _listener is not null;
    public bool HasActiveClient => IsRunning && DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastClientTicks) < TimeSpan.FromSeconds(5).Ticks;

    public void Attach(ExamEngine engine) => _engine = engine;

    public async Task StartAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (_listener is not null) return;
            var started = false;
            Exception? last = null;
            for (var port = store.Settings.Port; port < Math.Min(65535, store.Settings.Port + 10); port++)
            {
                try
                {
                    var listener = new TcpListener(IPAddress.Loopback, port);
                    listener.Start();
                    _listener = listener;
                    Url = $"http://127.0.0.1:{port}/";
                    started = true;
                    break;
                }
                catch (Exception ex) { last = ex; }
            }
            if (!started) throw new InvalidOperationException("45763 起始的 10 个本地端口均不可用", last);
            _cts = new CancellationTokenSource();
            _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
            logger.LogInformation("考试网页已监听 {Url}（仅本机回环）", Url);
        }
        finally { _lifecycle.Release(); }
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener is not null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(token);
                _ = Task.Run(() => HandleClientAsync(client, token), token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex) { logger.LogDebug(ex, "接收本地网页连接失败"); }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            client.ReceiveTimeout = 5000; client.SendTimeout = 5000;
            await using var stream = client.GetStream();
            try
            {
                var request = await ReadRequestAsync(stream, token);
                if (request is null) return;
                var path = request.Path.Split('?', '#')[0];
                if (request.Method == "GET" && path == "/")
                {
                    await WriteAsync(stream, 200, "text/html; charset=utf-8", LoadHtml(), token);
                    return;
                }
                if (request.Method == "GET" && path == "/api/state")
                {
                    Interlocked.Exchange(ref _lastClientTicks, DateTime.UtcNow.Ticks);
                    var json = JsonSerializer.Serialize(_engine?.GetState() ?? new ExamStateDto(), JsonOptions);
                    await WriteAsync(stream, 200, "application/json; charset=utf-8", json, token);
                    return;
                }
                if (request.Method == "POST" && path == "/api/subject")
                {
                    using var json = JsonDocument.Parse(request.Body);
                    var subject = json.RootElement.GetProperty("subject").GetString() ?? "";
                    _engine?.SetSubject(subject);
                    await WriteAsync(stream, 200, "application/json; charset=utf-8", "{\"ok\":true}", token);
                    return;
                }
                if (request.Method == "POST" && path == "/api/control")
                {
                    using var json = JsonDocument.Parse(request.Body);
                    var action = json.RootElement.GetProperty("action").GetString();
                    if (action == "stop") _engine?.StopSession("网页手动停止");
                    else if (action == "demo") _engine?.StartDemo();
                    else if (action == "open") _engine?.OpenDashboard();
                    await WriteAsync(stream, 200, "application/json; charset=utf-8", "{\"ok\":true}", token);
                    return;
                }
                if (request.Method == "OPTIONS")
                {
                    await WriteAsync(stream, 204, "text/plain", "", token);
                    return;
                }
                await WriteAsync(stream, 404, "text/plain; charset=utf-8", "Not found", token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "处理本地网页请求失败");
                try { await WriteAsync(stream, 400, "application/json; charset=utf-8", JsonSerializer.Serialize(new { ok = false, error = ex.Message }), token); } catch { /* disconnected */ }
            }
        }
    }

    private string LoadHtml()
    {
        if (_html is not null) return _html;
        var assembly = Assembly.GetExecutingAssembly();
        var name = assembly.GetManifestResourceNames().FirstOrDefault(x => x.EndsWith("Web.index.html", StringComparison.OrdinalIgnoreCase))
                   ?? throw new InvalidOperationException("找不到嵌入的考试网页 index.html");
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return _html = reader.ReadToEnd();
    }

    private static async Task<RequestData?> ReadRequestAsync(NetworkStream stream, CancellationToken token)
    {
        var header = new MemoryStream();
        var buffer = new byte[1];
        while (header.Length < 32768)
        {
            var read = await stream.ReadAsync(buffer, token);
            if (read == 0) return null;
            header.WriteByte(buffer[0]);
            var length = (int)header.Length;
            if (length >= 4)
            {
                var bytes = header.GetBuffer();
                if (bytes[length - 4] == 13 && bytes[length - 3] == 10 && bytes[length - 2] == 13 && bytes[length - 1] == 10) break;
            }
        }
        var lines = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var first = lines.FirstOrDefault()?.Split(' ');
        if (first is null || first.Length < 2) return null;
        var contentLength = 0;
        foreach (var line in lines.Skip(1))
        {
            var pair = line.Split(':', 2);
            if (pair.Length == 2 && pair[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) int.TryParse(pair[1].Trim(), out contentLength);
        }
        if (contentLength is < 0 or > 65536) throw new InvalidDataException("请求体过大");
        var body = new byte[contentLength];
        var offset = 0;
        while (offset < contentLength)
        {
            var read = await stream.ReadAsync(body.AsMemory(offset), token);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
        return new RequestData(first[0].ToUpperInvariant(), first[1], Encoding.UTF8.GetString(body));
    }

    private static async Task WriteAsync(NetworkStream stream, int status, string contentType, string content, CancellationToken token)
    {
        var body = Encoding.UTF8.GetBytes(content);
        var reason = status switch { 200 => "OK", 204 => "No Content", 404 => "Not Found", _ => "Bad Request" };
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nContent-Security-Policy: default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; connect-src 'self'\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, token);
        if (body.Length > 0) await stream.WriteAsync(body, token);
        await stream.FlushAsync(token);
    }

    public void OpenDashboard()
    {
        if (string.IsNullOrWhiteSpace(Url)) return;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var edge = new[]
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe")
                }.FirstOrDefault(File.Exists);
                if (edge is not null)
                {
                    var args = $"--new-window --app=\"{Url}\"";
                    if (store.Settings.AutoFullscreen) args += " --start-fullscreen";
                    _browser = Process.Start(new ProcessStartInfo(edge, args) { UseShellExecute = false });
                    return;
                }
            }
            Process.Start(new ProcessStartInfo(Url) { UseShellExecute = true });
        }
        catch (Exception ex) { logger.LogWarning(ex, "无法自动打开浏览器，请手动访问 {Url}", Url); }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            _cts?.Cancel();
            _listener?.Stop();
            _listener = null;
            try { if (_acceptTask is not null) await _acceptTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { /* stopping */ }
            _acceptTask = null; _cts?.Dispose(); _cts = null; Url = "";
            try
            {
                if (_browser is { HasExited: false })
                {
                    _browser.CloseMainWindow();
                    logger.LogInformation("已向考试专用浏览器窗口发送关闭请求");
                }
                _browser?.Dispose(); _browser = null;
            }
            catch { /* browser may already be closed */ }
        }
        finally { _lifecycle.Release(); }
    }

    private sealed record RequestData(string Method, string Path, string Body);
}
