using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using ClassIsland.Core;
using ExamMode.Models;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

public sealed record ScreenDto(int Index, int X, int Y, int Width, int Height, bool Primary)
{
    public override string ToString() => $"{Index}：{Width}×{Height}{(Primary ? "（主屏）" : "")} @({X},{Y})";
}

/// <summary>读取 ClassIsland 主窗口所在的显示器列表，用于把看板放到副屏 / 投影仪上。主屏排第一。</summary>
public static class ScreenInfo
{
    public static IReadOnlyList<ScreenDto> List()
    {
        try
        {
            if (AppBase.Current is null) return [];
            if (Dispatcher.UIThread.CheckAccess()) return Read();
            var task = Dispatcher.UIThread.InvokeAsync(Read).GetTask();
            return task.Wait(2000) ? task.Result : [];
        }
        catch { return []; }
    }

    private static IReadOnlyList<ScreenDto> Read()
    {
        var all = AppBase.Current?.MainWindow?.Screens?.All;
        if (all is null) return [];
        var ordered = all.OrderByDescending(s => s.IsPrimary).ThenBy(s => s.Bounds.X).ThenBy(s => s.Bounds.Y).ToList();
        return ordered.Select((s, i) => new ScreenDto(i + 1, s.Bounds.X, s.Bounds.Y, s.Bounds.Width, s.Bounds.Height, s.IsPrimary)).ToList();
    }

    public static ScreenDto? Get(int index) => index <= 0 ? null : List().FirstOrDefault(s => s.Index == index);
}

/// <summary>局域网 HTTPS 使用的本地自签名证书（有效期 2 年，到期前 30 天自动重建）。</summary>
internal static class LocalCert
{
    private const string Password = "exammode-local";

    public static X509Certificate2 GetOrCreate(string folder, IEnumerable<string> ips)
    {
        var path = Path.Combine(folder, "Certs", "exam.pfx");
        try
        {
            if (File.Exists(path))
            {
                var existing = new X509Certificate2(path, Password, X509KeyStorageFlags.Exportable);
                if (existing.NotAfter > DateTime.Now.AddDays(30)) return existing;
            }
        }
        catch { /* 重新生成 */ }
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=ExamMode Local", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        try { san.AddDnsName(Dns.GetHostName()); } catch { /* ignored */ }
        foreach (var ip in ips) if (IPAddress.TryParse(ip, out var parsed)) san.AddIpAddress(parsed);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var created = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(2));
        var pfx = created.Export(X509ContentType.Pfx, Password);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, pfx);
        return new X509Certificate2(pfx, Password, X509KeyStorageFlags.Exportable);
    }
}

public sealed class ExamWebServer(SettingsStore store, OverviewHub overview, ILogger<ExamWebServer> logger, ExamScanner scanner, ExamJournal journal, AuditLog audit)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly string _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private readonly List<Process> _browsers = [];
    private readonly Dictionary<string, (int Count, DateTime Until)> _failures = new();
    private ExamEngine? _engine;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private X509Certificate2? _cert;
    private bool _tls;
    private string? _html, _remoteHtml, _lookupHtml, _overviewHtml, _annualHtml, _studioHtml;
    private StudioApi? _studio;
    private StudioApi Studio => _studio ??= new StudioApi(store, scanner, journal, audit);
    private long _lastClientTicks;
    private long _lastOpenTicks;
    private int _reopenAttempts;
    private int _port;

    public string Url { get; private set; } = "";
    public string LanUrl { get; private set; } = "";
    public string RemoteUrl { get; private set; } = "";
    public bool IsRunning => _listener is not null;
    public bool IsHttps => _tls;
    public string Token => _token;
    /// <summary>仅统计本机主看板窗口的心跳；局域网只读看板、副屏窗口、截图不算。</summary>
    public bool HasActiveClient => IsRunning && DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastClientTicks) < TimeSpan.FromSeconds(5).Ticks;

    public void Attach(ExamEngine engine) => _engine = engine;

    private bool NetworkExposed => store.Settings.AllowLan || store.Settings.RemoteEnabled;

    public async Task StartAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (_listener is not null) return;
            var started = false;
            Exception? last = null;
            var settings = store.Settings;
            var address = NetworkExposed ? IPAddress.Any : IPAddress.Loopback;
            var lan = NetworkExposed ? FindLanAddress() : null;
            _tls = settings.UseHttps;
            if (_tls) _cert = LocalCert.GetOrCreate(store.ConfigFolder, lan is null ? [] : [lan]);
            var scheme = _tls ? "https" : "http";
            for (var port = settings.Port; port < Math.Min(65535, settings.Port + 10); port++)
            {
                try
                {
                    var listener = new TcpListener(address, port);
                    listener.Start();
                    _listener = listener;
                    _port = port;
                    Url = $"{scheme}://127.0.0.1:{port}/";
                    LanUrl = settings.AllowLan && lan is not null ? $"{scheme}://{lan}:{port}/" : "";
                    RemoteUrl = settings.RemoteEnabled && settings.RemotePin.Length > 0 && lan is not null ? $"{scheme}://{lan}:{port}/remote" : "";
                    started = true;
                    break;
                }
                catch (Exception ex) { last = ex; }
            }
            if (!started) throw new InvalidOperationException($"{settings.Port} 起始的 10 个本地端口均不可用", last);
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
            Stream stream = client.GetStream();
            try
            {
                if (_tls)
                {
                    var ssl = new SslStream(stream, false);
                    using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
                    handshake.CancelAfter(TimeSpan.FromSeconds(6));
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    { ServerCertificate = _cert, ClientCertificateRequired = false, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, handshake.Token);
                    stream = ssl;
                }
                await using var _ = stream;
                var request = await ReadRequestAsync(stream, token);
                if (request is null) return;
                var remoteAddress = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                await RouteAsync(stream, request, remoteAddress, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "处理本地网页请求失败");
                try { await WriteAsync(stream, 400, "application/json; charset=utf-8", JsonSerializer.Serialize(new { ok = false, error = ex.Message }), token); } catch { /* disconnected */ }
            }
        }
    }

    private static (string Path, Dictionary<string, string> Query) SplitPath(string raw)
    {
        var clean = raw.Split('#')[0];
        var i = clean.IndexOf('?');
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (i >= 0)
        {
            foreach (var pair in clean[(i + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                query[WebUtility.UrlDecode(kv[0])] = kv.Length > 1 ? WebUtility.UrlDecode(kv[1]) : "";
            }
            clean = clean[..i];
        }
        return (clean, query);
    }

    private async Task RouteAsync(Stream stream, RequestData request, IPAddress? remote, CancellationToken token)
    {
        var settings = store.Settings;
        var isLocal = remote is not null && IPAddress.IsLoopback(remote);
        var (path, query) = SplitPath(request.Path);
        const string json = "application/json; charset=utf-8";

        // 未对网络开放时，只接受以 127.0.0.1 / localhost 访问，防止 DNS 重绑定。
        if (!NetworkExposed && !HostIsLocal(request.Host))
        {
            await WriteAsync(stream, 403, "text/plain; charset=utf-8", "Forbidden host", token);
            return;
        }

        if (request.Method == "GET" && (path is "/studio" or "/studio/"))
        {
            if (!isLocal) { await WriteAsync(stream, 403, "text/plain; charset=utf-8", "工作室仅限本机访问", token); return; }
            await WriteAsync(stream, 200, "text/html; charset=utf-8", LoadStudioHtml(), token);
            return;
        }
        if (request.Method == "GET" && (path.StartsWith("/api/v14/", StringComparison.Ordinal) || path.StartsWith("/api/studio/", StringComparison.Ordinal) || path.StartsWith("/api/planner", StringComparison.Ordinal)))
        {
            var res = Studio.Handle("GET", path, query, request.Body, isLocal, _engine);
            if (res is not null) { await WriteAsync(stream, res.Status, res.Type, res.Body, token, res.Extra); return; }
        }
        if (request.Method == "GET")
        {
            switch (path)
            {
                case "/":
                    await WriteAsync(stream, 200, "text/html; charset=utf-8", LoadHtml(), token);
                    return;
                case "/remote":
                    if (!settings.RemoteEnabled || settings.RemotePin.Length == 0) { await WriteAsync(stream, 404, "text/plain; charset=utf-8", "Remote disabled", token); return; }
                    await WriteAsync(stream, 200, "text/html; charset=utf-8", LoadRemoteHtml(), token);
                    return;
                case "/lookup":
                    await WriteAsync(stream, 200, "text/html; charset=utf-8", LoadLookupHtml(), token);
                    return;
                case "/overview":
                    await WriteAsync(stream, 200, "text/html; charset=utf-8", LoadOverviewHtml(), token);
                    return;
                case "/annual":
                    await WriteAsync(stream, 200, "text/html; charset=utf-8", LoadAnnualHtml(), token);
                    return;
                case "/api/state":
                {
                    var hb = !query.TryGetValue("hb", out var h) || h != "0";
                    if (isLocal && hb) Interlocked.Exchange(ref _lastClientTicks, DateTime.UtcNow.Ticks);
                    var dto = _engine?.GetState() ?? new ExamStateDto();
                    dto.ReadOnly = !isLocal;
                    dto.PinRequired = Access.AnyPin(settings);
                    dto.LanUrl = isLocal ? LanUrl : "";
                    dto.RemoteUrl = isLocal ? RemoteUrl : "";
                    dto.Https = _tls;
                    if (!isLocal) { dto.Incidents = []; dto.V14.Away = []; }   // 考场事件含座位号与说明，不向局域网只读看板暴露
                    await WriteAsync(stream, 200, json, JsonSerializer.Serialize(dto, JsonOptions), token);
                    return;
                }
                case "/api/log":
                    if (!isLocal) { await WriteAsync(stream, 403, "text/plain; charset=utf-8", "Forbidden", token); return; }
                    await WriteAsync(stream, 200, "text/plain; charset=utf-8", _engine?.ReadLog() ?? "", token,
                        $"Content-Disposition: attachment; filename=\"exam-{DateTime.Now:yyyyMMdd}.log\"\r\n");
                    return;
                case "/api/plan":
                    await WriteAsync(stream, 200, json, JsonSerializer.Serialize(_engine?.PlanForDashboard() ?? new PlanDto(), JsonOptions), token);
                    return;
                case "/api/replay":
                {
                    var index = query.TryGetValue("i", out var i) && int.TryParse(i, out var n) ? n : 0;
                    await WriteAsync(stream, 200, json, JsonSerializer.Serialize(_engine?.ReplayPlan(index) ?? new PlanDto(), JsonOptions), token);
                    return;
                }
                case "/api/report":
                case "/api/history":
                    if (!isLocal) { await WriteAsync(stream, 403, "text/plain; charset=utf-8", "Forbidden", token); return; }
                    await ServeReportAsync(stream, path, query, token);
                    return;
                case "/asset/logo":
                    await ServeAssetAsync(stream, settings.LogoPath, token);
                    return;
                case "/asset/bg":
                    await ServeAssetAsync(stream, settings.BackgroundPath, token);
                    return;
                case "/api/lookup":
                {
                    var q = query.GetValueOrDefault("q") ?? "";
                    await WriteAsync(stream, 200, json, JsonSerializer.Serialize(new { results = SeatDirectory.Search(settings, q), title = settings.ExamTitle, school = settings.SchoolName }, JsonOptions), token);
                    return;
                }
                case "/api/lookup/rooms":
                    await WriteAsync(stream, 200, json, JsonSerializer.Serialize(new { rooms = SeatDirectory.Rooms(settings) }, JsonOptions), token);
                    return;
                case "/api/overview":
                {
                    var local = _engine?.GetState() ?? new ExamStateDto();
                    var rooms = await overview.SnapshotAsync(local, token);
                    await WriteAsync(stream, 200, json, JsonSerializer.Serialize(new { rooms, title = settings.ExamTitle, school = settings.SchoolName, serverNowUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }, JsonOptions), token);
                    return;
                }
                case "/api/conflicts":
                    await WriteAsync(stream, 200, json, JsonSerializer.Serialize(new { conflicts = _engine?.Conflicts ?? [] }, JsonOptions), token);
                    return;
                case "/api/calendar.ics":
                {
                    var days = query.TryGetValue("days", out var ds) && int.TryParse(ds, out var dn) ? Math.Clamp(dn, 1, 180) : 30;
                    var ics = _engine?.ExportIcs(days) ?? "";
                    await WriteAsync(stream, 200, "text/calendar; charset=utf-8", ics, token,
                        "Content-Disposition: attachment; filename=\"exammode-schedule.ics\"\r\n");
                    return;
                }
                case "/api/report/semester":
                    if (!isLocal) { await WriteAsync(stream, 403, "text/plain; charset=utf-8", "Forbidden", token); return; }
                    await WriteAsync(stream, 200, "text/html; charset=utf-8", _engine?.SemesterHtml() ?? "", token);
                    return;
                case "/api/report/retrospective":
                {
                    if (!isLocal) { await WriteAsync(stream, 403, "text/plain; charset=utf-8", "Forbidden", token); return; }
                    var idx = query.TryGetValue("i", out var ri) && int.TryParse(ri, out var rn) ? rn : -1;
                    await WriteAsync(stream, 200, "text/html; charset=utf-8", _engine?.RetrospectiveHtml(idx) ?? "", token);
                    return;
                }
                case "/api/annual":
                {
                    var year = query.TryGetValue("year", out var ys) && int.TryParse(ys, out var yn) ? yn : DateTime.Now.Year;
                    if (query.GetValueOrDefault("fmt") == "html")
                    {
                        var html = _engine?.AnnualHtml(year) ?? "";
                        await WriteAsync(stream, 200, "text/html; charset=utf-8", html, token,
                            $"Content-Disposition: attachment; filename=\"exam-annual-{year}.html\"\r\n");
                    }
                    else
                        await WriteAsync(stream, 200, json, JsonSerializer.Serialize(_engine?.AnnualData(year) ?? new { year }, JsonOptions), token);
                    return;
                }
                case "/api/settings/history":
                    if (!isLocal) { await WriteAsync(stream, 403, "text/plain; charset=utf-8", "Forbidden", token); return; }
                    await WriteAsync(stream, 200, json, JsonSerializer.Serialize(new { revisions = store.History.List() }, JsonOptions), token);
                    return;
                case "/api/schedule/template":
                {
                    var fmt = query.GetValueOrDefault("fmt") == "xlsx" ? "xlsx" : "csv";
                    var data = fmt == "xlsx" ? ScheduleImporter.TemplateXlsx() : ScheduleImporter.TemplateCsv();
                    var ct = fmt == "xlsx" ? "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" : "text/csv; charset=utf-8";
                    await WriteAsync(stream, 200, ct, data, token, $"Content-Disposition: attachment; filename=\"exam-schedule-template.{fmt}\"\r\n");
                    return;
                }
            }
        }
        else if (request.Method == "POST")
        {
            var scheme = _tls ? "https" : "http";
            request.Headers.TryGetValue("origin", out var origin);
            var sameOrigin = string.IsNullOrEmpty(origin) || string.Equals(origin, $"{scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);

            // 全校总览大屏外部考场上报心跳（可选 OverviewToken 校验）
            if (path == "/api/overview/report")
            {
                request.Headers.TryGetValue("x-overview-token", out var ovToken);
                if (settings.OverviewToken.Length > 0 && !PinCrypto.Verify(settings.OverviewToken, ovToken))
                { await WriteAsync(stream, 403, json, "{\"ok\":false,\"error\":\"上报口令错误\"}", token); return; }
                var dto = JsonSerializer.Deserialize<RoomOverviewDto>(request.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (dto is not null) overview.Report(dto);
                await WriteAsync(stream, 200, json, "{\"ok\":true}", token);
                return;
            }

            // 手机遥控：允许局域网访问，但每个请求都必须带遥控 PIN，并有失败锁定。
            if (path == "/api/remote")
            {
                if (!settings.RemoteEnabled || settings.RemotePin.Length == 0 || !sameOrigin)
                { await WriteAsync(stream, 403, json, "{\"ok\":false,\"error\":\"遥控未启用或请求被拒绝\"}", token); return; }
                using var doc = JsonDocument.Parse(request.Body);
                var ip = remote?.ToString() ?? "?";
                var result = HandleRemote(doc.RootElement, ip);
                await WriteAsync(stream, result.ok ? 200 : 400, json, JsonSerializer.Serialize(new { result.ok, result.error, result.needConfirm, result.hint }, JsonOptions), token);
                return;
            }

            if (!isLocal || !HostIsLocal(request.Host))
            {
                await WriteAsync(stream, 403, json, "{\"ok\":false,\"error\":\"只读看板不能执行操作\"}", token);
                return;
            }
            request.Headers.TryGetValue("x-exam-token", out var sent);
            if (!sameOrigin || sent != _token)
            {
                await WriteAsync(stream, 403, json, "{\"ok\":false,\"error\":\"请求被拒绝\"}", token);
                return;
            }
            if (path.StartsWith("/api/v14/", StringComparison.Ordinal) || path.StartsWith("/api/studio/", StringComparison.Ordinal) || path.StartsWith("/api/planner", StringComparison.Ordinal))
            {
                var res = Studio.Handle("POST", path, query, request.Body, true, _engine);
                if (res is not null) { await WriteAsync(stream, res.Status, res.Type, res.Body, token, res.Extra); return; }
            }
            if (path == "/api/subject")
            {
                using var doc = JsonDocument.Parse(request.Body);
                _engine?.SetSubject(doc.RootElement.GetProperty("subject").GetString() ?? "");
                await WriteAsync(stream, 200, json, "{\"ok\":true}", token);
                return;
            }
            if (path == "/api/control")
            {
                using var doc = JsonDocument.Parse(request.Body);
                var result = HandleControl(doc.RootElement, null);
                await WriteAsync(stream, result.ok ? 200 : 400, json, JsonSerializer.Serialize(new { result.ok, result.error, result.needConfirm, result.hint }, JsonOptions), token);
                return;
            }
            if (path == "/api/schedule/import")
            {
                using var doc = JsonDocument.Parse(request.Body);
                var fileName = doc.RootElement.TryGetProperty("name", out var fn) ? fn.GetString() ?? "import.csv" : "import.csv";
                var b64 = doc.RootElement.GetProperty("data").GetString() ?? "";
                var replace = doc.RootElement.TryGetProperty("replace", out var rp) && rp.ValueKind == JsonValueKind.True;
                var res = ScheduleImporter.ImportBytes(Convert.FromBase64String(b64), fileName);
                if (res.Imported > 0)
                {
                    settings.ManualExams = ScheduleImporter.Merge(settings.ManualExams, res.Lines, replace);
                    store.Flush($"批量导入考试安排（{res.Imported} 条）");
                    _engine?.TriggerScheduleReload("批量导入考试安排");
                }
                await WriteAsync(stream, 200, json, JsonSerializer.Serialize(new { ok = true, res.Imported, res.Skipped, res.Errors }, JsonOptions), token);
                return;
            }
        }
        else if (request.Method == "OPTIONS")
        {
            await WriteAsync(stream, 204, "text/plain", "", token);
            return;
        }
        await WriteAsync(stream, 404, "text/plain; charset=utf-8", "Not found", token);
    }

    private async Task ServeReportAsync(Stream stream, string path, Dictionary<string, string> query, CancellationToken token)
    {
        var fmt = query.TryGetValue("fmt", out var f) ? f.ToLowerInvariant() : "html";
        byte[] data; string type, name;
        if (path == "/api/history")
        {
            var list = _engine?.QueryHistory(query.GetValueOrDefault("q"), query.GetValueOrDefault("result")) ?? [];
            if (fmt == "xlsx") { data = Reports.ToXlsx(list); type = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"; name = $"exam-history-{DateTime.Now:yyyyMMdd}.xlsx"; }
            else { data = Reports.ToCsv(list); type = "text/csv; charset=utf-8"; name = $"exam-history-{DateTime.Now:yyyyMMdd}.csv"; }
        }
        else
        {
            var record = _engine?.ReportSource(query.TryGetValue("i", out var i) && int.TryParse(i, out var n) ? n : -1);
            if (record is null) { await WriteAsync(stream, 404, "text/plain; charset=utf-8", "没有可导出的考试记录", token); return; }
            if (fmt == "docx") { data = Reports.ToDocx(record); type = "application/vnd.openxmlformats-officedocument.wordprocessingml.document"; name = $"监考记录单-{record.Subject}-{record.Start:yyyyMMdd}.docx"; }
            else { data = Encoding.UTF8.GetBytes(Reports.ToHtml(record)); type = "text/html; charset=utf-8"; name = $"监考记录单-{record.Subject}-{record.Start:yyyyMMdd}.html"; }
        }
        var disposition = fmt == "html" && path == "/api/report" ? "inline" : "attachment";
        await WriteAsync(stream, 200, type, data, token, $"Content-Disposition: {disposition}; filename*=UTF-8''{Uri.EscapeDataString(name)}\r\n");
    }

    private async Task ServeAssetAsync(Stream stream, string file, CancellationToken token)
    {
        try
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            var type = ext switch { ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", ".bmp" => "image/bmp", _ => "" };
            if (type.Length == 0 || string.IsNullOrWhiteSpace(file) || !File.Exists(file) || new FileInfo(file).Length > 12 * 1024 * 1024)
            { await WriteAsync(stream, 404, "text/plain; charset=utf-8", "Not found", token); return; }
            await WriteAsync(stream, 200, type, await File.ReadAllBytesAsync(file, token), token);
        }
        catch { await WriteAsync(stream, 404, "text/plain; charset=utf-8", "Not found", token); }
    }

    // —— 控制 ——

    private readonly record struct ControlResult(bool ok, string error, bool needConfirm = false, string hint = "");

    private static int RequiredLevel(string? action, int minutes, int threshold) => action switch
    {
        "rollback" => Access.Admin,
        "stop" or "endnow" or "resume" or "pause" or "unpause" => Access.Academic,
        "extend" => minutes > threshold ? Access.Academic : Access.Invigilator,
        "incident" or "ticker" or "correction" or "page" or "quick" or "notice" or "noticeclear" or "corrEdit" or "corrRevoke" or "corrPin" or "away" or "awayEnd" or "setEnd" or "undo" or "incidents" => Access.Invigilator,
        "adjust" => Math.Abs(minutes) > threshold ? Access.Academic : Access.Invigilator,
        "cancel" => Access.Academic,
        _ => Access.None
    };

    private ControlResult HandleControl(JsonElement root, string? remoteActor)
    {
        var engine = _engine;
        if (engine is null) return new(false, "引擎未就绪");
        var settings = store.Settings;
        var action = root.GetProperty("action").GetString();
        var pin = root.TryGetProperty("pin", out var p) ? p.GetString() ?? "" : "";
        var minutes = root.TryGetProperty("minutes", out var m) && m.TryGetInt32(out var n) ? n : 5;
        string actor;
        if (remoteActor is not null) actor = remoteActor;   // 遥控已用遥控 PIN 认证
        else
        {
            var check = Access.Check(settings, pin, RequiredLevel(action, minutes, settings.ExtendConfirmMinutes));
            if (!check.Ok) return new(false, check.Error);
            actor = "看板·" + check.Actor;
        }
        string Str(string name) => root.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";
        int Int(string name, int d) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : d;
        try
        {
            switch (action)
            {
                case "stop": engine.StopManually("网页手动终止", actor); break;
                case "demo": engine.StartDemo(); break;
                case "open": engine.OpenDashboard(); break;
                case "extend": engine.Extend(minutes, actor, Str("confirm"), enforceConfirm: remoteActor is null); break;
                case "endnow": engine.EndNow(actor); break;
                case "mute": engine.SetMuted(root.TryGetProperty("on", out var on) && on.ValueKind == JsonValueKind.True, actor); break;
                case "resume": engine.ResumeDismissed(actor); break;
                case "pause": engine.Pause(Str("reason"), actor); break;
                case "unpause": engine.ResumeTimer(actor); break;
                case "page":
                {
                    var cur = root.TryGetProperty("current", out var cv) && cv.TryGetInt32(out var cn) ? cn : 1;
                    var tot = root.TryGetProperty("total", out var tv) && tv.TryGetInt32(out var tn) ? tn : 0;
                    engine.SetPage(cur, tot, actor);
                    break;
                }
                case "rollback":
                    if (!store.Rollback(Str("id"))) return new(false, "找不到指定的历史版本");
                    engine.TriggerScheduleReload("回滚设置");
                    break;
                case "incident": engine.AddIncident(Str("type"), Str("note"), Str("seat"), actor); break;
                case "ticker": engine.SetTicker(Str("text"), actor); break;
                case "correction": engine.PostCorrection(Str("text"), actor); break;
                case "quick": engine.StartQuick(Str("subject"), Int("minutes", 45), Int("delay", 0)); break;
                case "notice": engine.PostNotice(Str("text"), Str("level"), Int("seconds", 0), actor); break;
                case "noticeclear": engine.ClearNotice(Int("id", 0), actor); break;
                case "corrEdit": engine.EditCorrection(Int("id", 0), Str("text"), actor); break;
                case "corrRevoke": engine.RevokeCorrection(Int("id", 0), actor); break;
                case "corrPin": engine.PinCorrection(Int("id", 0), root.TryGetProperty("on", out var pinOn) && pinOn.ValueKind == JsonValueKind.True, actor); break;
                case "away": engine.StartAway(Str("seat"), Str("kind"), actor); break;
                case "awayEnd": engine.EndAway(Str("seat"), actor); break;
                case "adjust": engine.AdjustEnd(minutes, actor); break;
                case "setEnd": engine.SetEndAt(Str("hhmm"), actor); break;
                case "undo": engine.Undo(actor); break;
                case "incidents": engine.AddIncidents(Str("type"), Str("note"), Str("seats"), actor); break;
                case "cancel": engine.CancelUpcoming(Str("id"), Str("reason"), actor); break;
                default: return new(false, "未知操作");
            }
            return new(true, "");
        }
        catch (ConfirmRequiredException ex) { return new(false, "需要确认码", true, ex.Message); }
        catch (Exception ex) { return new(false, ex.Message); }
    }

    private ControlResult HandleRemote(JsonElement root, string ip)
    {
        var settings = store.Settings;
        lock (_failures)
        {
            if (_failures.TryGetValue(ip, out var f) && f.Until > DateTime.Now)
                return new(false, $"尝试次数过多，请 {(int)(f.Until - DateTime.Now).TotalSeconds} 秒后再试");
        }
        var pin = root.TryGetProperty("pin", out var p) ? p.GetString() ?? "" : "";
        var ok = PinCrypto.Verify(settings.RemotePin, pin);
        if (!ok)
        {
            lock (_failures)
            {
                var count = (_failures.TryGetValue(ip, out var f) ? f.Count : 0) + 1;
                _failures[ip] = count >= 5 ? (0, DateTime.Now.AddSeconds(60)) : (count, DateTime.MinValue);
            }
            _engine?.AuditRemoteFailure(ip);
            return new(false, "遥控 PIN 不正确");
        }
        lock (_failures) _failures.Remove(ip);
        var action = root.GetProperty("action").GetString();
        if (action is not ("mute" or "extend" or "ticker" or "correction" or "incident" or "pause" or "unpause" or "page" or "ping"))
            return new(false, "遥控不支持此操作");
        if (action == "ping") return new(true, "");
        if (action == "extend" && (!root.TryGetProperty("minutes", out var m) || !m.TryGetInt32(out var minutes) || minutes > settings.ExtendConfirmMinutes))
            return new(false, $"遥控最多延时 {settings.ExtendConfirmMinutes} 分钟，更长的延时请在看板上操作");
        return HandleControl(root, $"遥控({ip})");
    }

    private static bool HostIsLocal(string host)
    {
        var name = host.Split(':')[0].Trim().ToLowerInvariant();
        return name is "127.0.0.1" or "localhost" or "[::1]";
    }

    private static string ReadResource(string suffix)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var name = assembly.GetManifestResourceNames().FirstOrDefault(x => x.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                   ?? throw new InvalidOperationException($"找不到嵌入的网页资源 {suffix}");
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private string LoadHtml()
    {
        if (_html is null)
        {
            var h = ReadResource("Web.index.html");
            var i = h.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
            var layer = "<style>" + ReadResource("Web.v14.css") + "</style><script>" + ReadResource("Web.v14.js") + "</script>";
            _html = i >= 0 ? h.Insert(i, layer) : h + layer;
        }
        return _html.Replace("__EXAM_TOKEN__", _token, StringComparison.Ordinal);
    }
    private string LoadStudioHtml() => (_studioHtml ??= ReadResource("Web.studio.html")).Replace("__EXAM_TOKEN__", _token, StringComparison.Ordinal);
    private string LoadRemoteHtml() => _remoteHtml ??= ReadResource("Web.remote.html");
    private string LoadLookupHtml() => _lookupHtml ??= ReadResource("Web.lookup.html");
    private string LoadOverviewHtml() => _overviewHtml ??= ReadResource("Web.overview.html");
    private string LoadAnnualHtml() => _annualHtml ??= ReadResource("Web.annual.html");

    private static async Task<RequestData?> ReadRequestAsync(Stream stream, CancellationToken token)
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
        if (contentLength is < 0 or > 2_097_152) throw new InvalidDataException("请求体过大");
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

    private static Task WriteAsync(Stream stream, int status, string contentType, string content, CancellationToken token, string extraHeaders = "") =>
        WriteAsync(stream, status, contentType, Encoding.UTF8.GetBytes(content), token, extraHeaders);

    private static async Task WriteAsync(Stream stream, int status, string contentType, byte[] body, CancellationToken token, string extraHeaders = "")
    {
        var reason = status switch { 200 => "OK", 204 => "No Content", 403 => "Forbidden", 404 => "Not Found", _ => "Bad Request" };
        var header = Encoding.UTF8.GetBytes($"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nX-Frame-Options: SAMEORIGIN\r\nReferrer-Policy: no-referrer\r\n{extraHeaders}Content-Security-Policy: default-src 'self'; img-src 'self' data:; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; connect-src 'self'\r\nConnection: close\r\n\r\n");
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

    /// <summary>打开主看板（可指定显示器）；若配置了第二块屏幕，同时在那里打开另一种布局的看板。</summary>
    public void OpenDashboard()
    {
        if (string.IsNullOrWhiteSpace(Url)) return;
        Interlocked.Exchange(ref _lastOpenTicks, DateTime.UtcNow.Ticks);
        var settings = store.Settings;
        try
        {
            Launch(Url, settings.DisplayIndex, 0);
            if (settings.SecondDisplayIndex > 0 && settings.SecondDisplayIndex != settings.DisplayIndex)
                Launch($"{Url}?layout={settings.SecondLayout}", settings.SecondDisplayIndex, 1);
        }
        catch (Exception ex) { logger.LogWarning(ex, "无法自动打开浏览器，请手动访问 {Url}", Url); }
    }

    public void OpenPage(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) { OpenDashboard(); return; }
        if (string.IsNullOrWhiteSpace(Url)) return;
        var target = Url.TrimEnd('/') + "/" + relativePath.TrimStart('/');
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { logger.LogWarning(ex, "无法打开页面 {Url}", target); }
    }

    private void Launch(string url, int displayIndex, int slot)
    {
        var settings = store.Settings;
        var exe = FindBrowser(settings.Browser);
        if (exe is null) { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); return; }
        var isEdge = exe.EndsWith("msedge.exe", StringComparison.OrdinalIgnoreCase);
        var screen = ScreenInfo.Get(displayIndex);
        var position = screen is null ? "" : $" --window-position={screen.X},{screen.Y} --window-size={screen.Width},{screen.Height}";
        // 指定显示器、第二块屏幕或 HTTPS 时使用独立的浏览器配置，保证窗口位置生效且进程可被跟踪、可被关闭。
        var isolate = screen is not null || slot > 0 || _tls;
        var profile = isolate ? $" --user-data-dir=\"{Path.Combine(store.ConfigFolder, "Browser", slot.ToString())}\" --no-first-run --no-default-browser-check" : "";
        var tls = _tls ? " --ignore-certificate-errors" : "";
        string args;
        if (settings.BrowserKiosk)
            args = isEdge ? $"--kiosk \"{url}\" --edge-kiosk-type=fullscreen --no-first-run" : $"--kiosk --app=\"{url}\" --no-first-run";
        else
        {
            args = $"--new-window --app=\"{url}\"";
            if (settings.AutoFullscreen) args += " --start-fullscreen";
        }
        var process = Process.Start(new ProcessStartInfo(exe, args + position + profile + tls) { UseShellExecute = false });
        if (process is not null) lock (_browsers) _browsers.Add(process);
    }

    /// <summary>用无头浏览器给当前看板截一张图（考试结束存档）。</summary>
    public async Task<bool> CaptureAsync(string outputPath)
    {
        var exe = FindBrowser(store.Settings.Browser == "default" ? "auto" : store.Settings.Browser);
        if (exe is null || string.IsNullOrWhiteSpace(Url)) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var args = $"--headless=new --disable-gpu --hide-scrollbars --window-size=1600,900 --virtual-time-budget=4000 --screenshot=\"{outputPath}\" --user-data-dir=\"{Path.Combine(store.ConfigFolder, "Browser", "shot")}\" --no-first-run{(_tls ? " --ignore-certificate-errors" : "")} \"{Url}?snapshot=1&hb=0\"";
        using var process = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true });
        if (process is null) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { try { process.Kill(true); } catch { /* ignored */ } }
        return File.Exists(outputPath);
    }

    /// <summary>看板窗口被关闭（网页长时间无心跳）时是否应当重新打开：先连续重开 3 次；之后每 5 分钟再尝试一次，实现无人值守自恢复。</summary>
    public bool ShouldReopen()
    {
        var s = store.Settings;
        if (!IsRunning || !s.AutoOpenBrowser || !s.ReopenBrowser) return false;
        if (HasActiveClient) { _reopenAttempts = 0; return false; }
        var sinceOpen = DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastOpenTicks);
        if (_reopenAttempts >= 3)
        {
            if (sinceOpen < TimeSpan.FromMinutes(5).Ticks) return false;
            _reopenAttempts = 0;
        }
        return sinceOpen > TimeSpan.FromSeconds(25).Ticks;
    }

    /// <summary>系统休眠恢复 / 时间跳变后调用：重置重开计数，让看板尽快恢复。</summary>
    public void ResetReopen() { _reopenAttempts = 0; Interlocked.Exchange(ref _lastOpenTicks, 0); }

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
            _acceptTask = null; _cts?.Dispose(); _cts = null; Url = ""; LanUrl = ""; RemoteUrl = ""; _reopenAttempts = 0;
            lock (_browsers)
            {
                foreach (var browser in _browsers)
                {
                    try
                    {
                        if (!browser.HasExited) { browser.CloseMainWindow(); logger.LogInformation("已向考试专用浏览器窗口发送关闭请求"); }
                        browser.Dispose();
                    }
                    catch { /* browser may already be closed */ }
                }
                _browsers.Clear();
            }
        }
        finally { _lifecycle.Release(); }
    }

    public int Port => _port;

    private sealed record RequestData(string Method, string Path, string Body, Dictionary<string, string> Headers, string Host);
}
