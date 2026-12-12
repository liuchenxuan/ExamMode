using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExamMode.Models;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

public sealed class ExamWebServer(SettingsStore store, ILogger<ExamWebServer> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly string _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private ExamEngine? _engine;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private string? _html;
    private Process? _browser;
    private long _lastClientTicks;
    private long _lastOpenTicks;
    private int _reopenAttempts;
    private int _port;

    public string Url { get; private set; } = "";
    public string LanUrl { get; private set; } = "";
    public bool IsRunning => _listener is not null;
    /// <summary>仅统计本机浏览器的心跳；局域网只读看板不算。</summary>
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
            var address = store.Settings.AllowLan ? IPAddress.Any : IPAddress.Loopback;
            for (var port = store.Settings.Port; port < Math.Min(65535, store.Settings.Port + 10); port++)
            {
                try
                {
                    var listener = new TcpListener(address, port);
                    listener.Start();
                    _listener = listener;
                    _port = port;
                    Url = $"http://127.0.0.1:{port}/";
                    LanUrl = store.Settings.AllowLan && FindLanAddress() is { } lan ? $"http://{lan}:{port}/" : "";
                    started = true;
                    break;
                }
                catch (Exception ex) { last = ex; }
            }
            if (!started) throw new InvalidOperationException($"{store.Settings.Port} 起始的 10 个本地端口均不可用", last);
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            var current = _listener!;
            _acceptTask = Task.Run(() => AcceptLoopAsync(current, token));
            logger.LogInformation("考试网页已监听 {Url}{Lan}", Url, LanUrl.Length > 0 ? "，局域网只读：" + LanUrl : "（仅本机回环）");
        }
        finally { _lifecycle.Release(); }
    }

    private static string? FindLanAddress()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var props = nic.GetIPProperties();
                if (props.GatewayAddresses.Count == 0) continue;
                var ip = props.UnicastAddresses.FirstOrDefault(x => x.Address.AddressFamily == AddressFamily.InterNetwork)?.Address;
                if (ip is not null) return ip.ToString();
            }
        }
        catch { /* ignored */ }
        return null;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(token);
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
                var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                var isLocal = remote is not null && IPAddress.IsLoopback(remote);
                var path = request.Path.Split('?', '#')[0];

                // 未开启局域网时，只接受以 127.0.0.1 / localhost 访问，防止 DNS 重绑定。
                if (!store.Settings.AllowLan && !HostIsLocal(request.Host))
                {
                    await WriteAsync(stream, 403, "text/plain; charset=utf-8", "Forbidden host", token);
                    return;
                }

                if (request.Method == "GET" && path == "/")
                {
                    await WriteAsync(stream, 200, "text/html; charset=utf-8", LoadHtml(), token);
                    return;
                }
                if (request.Method == "GET" && path == "/api/state")
                {
                    if (isLocal) Interlocked.Exchange(ref _lastClientTicks, DateTime.UtcNow.Ticks);
                    var dto = _engine?.GetState() ?? new ExamStateDto();
                    dto.ReadOnly = !isLocal;
                    dto.PinRequired = !string.IsNullOrEmpty(store.Settings.StopPin);
                    dto.LanUrl = isLocal ? LanUrl : "";
                    await WriteAsync(stream, 200, "application/json; charset=utf-8", JsonSerializer.Serialize(dto, JsonOptions), token);
                    return;
                }
                if (request.Method == "GET" && path == "/api/log")
                {
                    if (!isLocal) { await WriteAsync(stream, 403, "text/plain; charset=utf-8", "Forbidden", token); return; }
                    var text = _engine?.ReadLog() ?? "";
                    await WriteAsync(stream, 200, "text/plain; charset=utf-8", text, token,
                        $"Content-Disposition: attachment; filename=\"exam-{DateTime.Now:yyyyMMdd}.log\"\r\n");
                    return;
                }
                if (request.Method == "POST")
                {
                    if (!isLocal || !HostIsLocal(request.Host))
                    {
                        await WriteAsync(stream, 403, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"只读看板不能执行操作\"}", token);
                        return;
                    }
                    request.Headers.TryGetValue("origin", out var origin);
                    request.Headers.TryGetValue("x-exam-token", out var sent);
                    if ((!string.IsNullOrEmpty(origin) && !string.Equals(origin, $"http://{request.Host}", StringComparison.OrdinalIgnoreCase)) || sent != _token)
                    {
                        await WriteAsync(stream, 403, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"请求被拒绝\"}", token);
                        return;
                    }
                    if (path == "/api/subject")
                    {
                        using var json = JsonDocument.Parse(request.Body);
                        var subject = json.RootElement.GetProperty("subject").GetString() ?? "";
                        _engine?.SetSubject(subject);
                        await WriteAsync(stream, 200, "application/json; charset=utf-8", "{\"ok\":true}", token);
                        return;
                    }
                    if (path == "/api/control")
                    {
                        using var json = JsonDocument.Parse(request.Body);
                        var result = HandleControl(json.RootElement);
                        await WriteAsync(stream, result.ok ? 200 : 400, "application/json; charset=utf-8",
                            JsonSerializer.Serialize(new { ok = result.ok, error = result.error }, JsonOptions), token);
                        return;
                    }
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

    private (bool ok, string error) HandleControl(JsonElement root)
    {
        var engine = _engine;
        if (engine is null) return (false, "引擎未就绪");
        var action = root.GetProperty("action").GetString();
        var pin = root.TryGetProperty("pin", out var p) ? p.GetString() ?? "" : "";
        var needPin = action is "stop" or "extend" or "endnow";
        if (needPin && !engine.CheckPin(pin)) return (false, "PIN 不正确");
        try
        {
            switch (action)
            {
                case "stop": engine.StopManually("网页手动终止"); break;
                case "demo": engine.StartDemo(); break;
                case "open": engine.OpenDashboard(); break;
                case "extend": engine.Extend(root.TryGetProperty("minutes", out var m) && m.TryGetInt32(out var n) ? n : 5); break;
                case "endnow": engine.EndNow(); break;
                case "mute": engine.SetMuted(root.TryGetProperty("on", out var on) && on.ValueKind == JsonValueKind.True); break;
                case "resume": engine.ResumeDismissed(); break;
                default: return (false, "未知操作");
            }
            return (true, "");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static bool HostIsLocal(string host)
    {
        var name = host.Split(':')[0].Trim().ToLowerInvariant();
        return name is "127.0.0.1" or "localhost" or "[::1]";
    }

    private string LoadHtml()
    {
        if (_html is null)
        {
            var assembly = Assembly.GetExecutingAssembly();
            var name = assembly.GetManifestResourceNames().FirstOrDefault(x => x.EndsWith("Web.index.html", StringComparison.OrdinalIgnoreCase))
                       ?? throw new InvalidOperationException("找不到嵌入的考试网页 index.html");
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            _html = reader.ReadToEnd();
        }
        return _html.Replace("__EXAM_TOKEN__", _token, StringComparison.Ordinal);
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
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var contentLength = 0;
        foreach (var line in lines.Skip(1))
        {
            var pair = line.Split(':', 2);
            if (pair.Length != 2) continue;
            headers[pair[0].Trim()] = pair[1].Trim();
            if (pair[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) int.TryParse(pair[1].Trim(), out contentLength);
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
        headers.TryGetValue("Host", out var host);
        return new RequestData(first[0].ToUpperInvariant(), first[1], Encoding.UTF8.GetString(body), headers, host ?? "");
    }

    private static async Task WriteAsync(NetworkStream stream, int status, string contentType, string content, CancellationToken token, string extraHeaders = "")
    {
        var body = Encoding.UTF8.GetBytes(content);
        var reason = status switch { 200 => "OK", 204 => "No Content", 403 => "Forbidden", 404 => "Not Found", _ => "Bad Request" };
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nX-Frame-Options: SAMEORIGIN\r\nReferrer-Policy: no-referrer\r\n{extraHeaders}Content-Security-Policy: default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; connect-src 'self'\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, token);
        if (body.Length > 0) await stream.WriteAsync(body, token);
        await stream.FlushAsync(token);
    }

    // —— 浏览器 ——

    public static string? FindBrowser(string kind)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pfx86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string? Edge() => new[]
        {
            Path.Combine(pfx86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe")
        }.FirstOrDefault(File.Exists);
        string? Chrome() => new[]
        {
            Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(pfx86, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(local, "Google", "Chrome", "Application", "chrome.exe")
        }.FirstOrDefault(File.Exists);
        return kind switch
        {
            "edge" => Edge(),
            "chrome" => Chrome(),
            "default" => null,
            _ => Edge() ?? Chrome()
        };
    }

    public void OpenDashboard()
    {
        if (string.IsNullOrWhiteSpace(Url)) return;
        Interlocked.Exchange(ref _lastOpenTicks, DateTime.UtcNow.Ticks);
        try
        {
            var settings = store.Settings;
            var exe = FindBrowser(settings.Browser);
            if (exe is not null)
            {
                var isEdge = exe.EndsWith("msedge.exe", StringComparison.OrdinalIgnoreCase);
                string args;
                if (settings.BrowserKiosk)
                    args = isEdge ? $"--kiosk \"{Url}\" --edge-kiosk-type=fullscreen --no-first-run" : $"--kiosk --app=\"{Url}\" --no-first-run";
                else
                {
                    args = $"--new-window --app=\"{Url}\"";
                    if (settings.AutoFullscreen) args += " --start-fullscreen";
                }
                _browser = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false });
                return;
            }
            Process.Start(new ProcessStartInfo(Url) { UseShellExecute = true });
        }
        catch (Exception ex) { logger.LogWarning(ex, "无法自动打开浏览器，请手动访问 {Url}", Url); }
    }

    /// <summary>看板窗口被关闭（网页长时间无心跳）时是否应当重新打开；最多连续重开 3 次。</summary>
    public bool ShouldReopen()
    {
        var s = store.Settings;
        if (!IsRunning || !s.AutoOpenBrowser || !s.ReopenBrowser) return false;
        if (HasActiveClient) { _reopenAttempts = 0; return false; }
        if (_reopenAttempts >= 3) return false;
        return DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastOpenTicks) > TimeSpan.FromSeconds(25).Ticks;
    }

    public int Reopen()
    {
        _reopenAttempts++;
        OpenDashboard();
        return _reopenAttempts;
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
            _acceptTask = null; _cts?.Dispose(); _cts = null; Url = ""; LanUrl = ""; _reopenAttempts = 0;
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

    public int Port => _port;

    private sealed record RequestData(string Method, string Path, string Body, Dictionary<string, string> Headers, string Host);
}
