using System.Reflection;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared.Models.Profile;
using ExamMode.Models; using ExamMode.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;

class Proxy : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?>? Handler;
    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
        var r = Handler?.Invoke(m!, a);
        if (r is not null) return r;
        var t = m!.ReturnType;
        if (t == typeof(void)) return null;
        if (t == typeof(Task)) return Task.CompletedTask;
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Task<>)) return typeof(Task).GetMethod("FromResult")!.MakeGenericMethod(t.GetGenericArguments()[0]).Invoke(null, [t.GetGenericArguments()[0].IsValueType ? Activator.CreateInstance(t.GetGenericArguments()[0]) : null]);
        return t.IsValueType ? Activator.CreateInstance(t) : null;
    }
    public static T Make<T>(Func<MethodInfo, object?[]?, object?> h) where T : class { var p = DispatchProxy.Create<T, Proxy>(); ((Proxy)(object)p).Handler = h; return p; }
}

static class T
{
    public static int Fails;
    public static void Check(bool ok, string name) { Console.WriteLine((ok ? "PASS " : "FAIL ") + name); if (!ok) Fails++; }
}

class Program
{
    static DateTime Now = DateTime.Today.AddHours(9);
    static int speechCleared, audioStarted, audioCancelled, audioCompleted;

    static async Task Main()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exam-e2e-" + Guid.NewGuid().ToString("N"));
        var store = new SettingsStore(dir, NullLogger<SettingsStore>.Instance);
        var s = store.Settings;
        s.ManualExams = $"{DateTime.Today.AddHours(9).AddMinutes(10):HH:mm}-{DateTime.Today.AddHours(9).AddMinutes(50):HH:mm} 数学测验";
        s.AutoOpenBrowser = false; s.Port = 45900; s.RecheckMinutes = 0; s.PrebellMinutes = 0;
        s.PacingPlan = "5:先做选择题"; s.LateEntryMinutes = 3;

        var clock = Proxy.Make<IExactTimeService>((m, a) => m.Name == "GetCurrentLocalDateTime" ? Now : null);
        var audio = Proxy.Make<IAudioService>((m, a) =>
        {
            if (m.Name != "PlayAudioAsync") return null;
            var token = a![2] is CancellationToken ct ? ct : default;
            return Task.Run(async () =>
            {
                Interlocked.Increment(ref audioStarted);
                try { await Task.Delay(5000, token); Interlocked.Increment(ref audioCompleted); }
                catch (OperationCanceledException) { Interlocked.Increment(ref audioCancelled); throw; }
            });
        });
        
        ExamEngine NewEngine(ExamJournal j, ExamWebServer w)
        {
            var scanner = new FakeScanner(store);
            var bells = new BellService(audio, store, NullLogger<BellService>.Instance);
            var notif = new FakeNotifications();
            return new ExamEngine(clock, store, scanner, notif, bells, w, j, NullLogger<ExamEngine>.Instance);
        }
        var speech = Proxy.Make<ClassIsland.Core.Abstractions.Services.SpeechService.ISpeechService>((m, a) => { if (m.Name == "ClearSpeechQueue") Interlocked.Increment(ref speechCleared); return null; });
        ClassIsland.Shared.IAppHost.Host = Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder().ConfigureServices((ctx, sv) =>
        {
            sv.AddSingleton(speech);
        }).Build();
        var journal = new ExamJournal(store, NullLogger<ExamJournal>.Instance);
        var web = new ExamWebServer(store, NullLogger<ExamWebServer>.Instance);
        var engine = NewEngine(journal, web);
        await engine.StartAsync(default);

        Now = DateTime.Today.AddHours(9).AddMinutes(5).AddSeconds(1);
        await Task.Delay(1800);
        T.Check(engine.HasSession, "armed 5 min before start");
        T.Check(web.IsRunning, "web server started");

        using var http = new HttpClient { BaseAddress = new Uri(web.Url) };
        var stateJson = await http.GetStringAsync("/api/state");
        T.Check(stateJson.Contains("\"active\":true") && (stateJson.Contains("数学测验") || stateJson.Contains("\\u6570\\u5B66")), "GET /api/state while armed");
        var html = await http.GetStringAsync("/");
        var token = System.Text.RegularExpressions.Regex.Match(html, @"const TOKEN='([0-9A-F]+)'").Groups[1].Value;
        T.Check(token.Length == 32, "token injected into page");
        var bad = await http.PostAsync("/api/control", new StringContent("{\"action\":\"mute\",\"on\":true}"));
        T.Check((int)bad.StatusCode == 403, "POST without token rejected (403)");
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/control") { Content = new StringContent("{\"action\":\"mute\",\"on\":true}") };
        req.Headers.Add("X-Exam-Token", token);
        var ok = await http.SendAsync(req);
        T.Check(ok.IsSuccessStatusCode && engine.IsMuted, "POST with token accepted; mute on");
        var evil = new HttpRequestMessage(HttpMethod.Post, "/api/control") { Content = new StringContent("{\"action\":\"mute\",\"on\":false}") };
        evil.Headers.Add("X-Exam-Token", token); evil.Headers.Add("Origin", "http://evil.example");
        T.Check((int)(await http.SendAsync(evil)).StatusCode == 403 && engine.IsMuted, "cross-origin POST rejected");
        var hostEvil = new HttpRequestMessage(HttpMethod.Get, "/api/state"); hostEvil.Headers.Host = "evil.example";
        T.Check((int)(await http.SendAsync(hostEvil)).StatusCode == 403, "foreign Host header rejected");
        engine.SetMuted(false);

        // —— 开考铃：开始播放 ——
        Now = DateTime.Today.AddHours(9).AddMinutes(10).AddSeconds(1);
        await Task.Delay(1500);
        T.Check(audioStarted == 1, $"start bell began playing (started={audioStarted})");
        var phase = (await http.GetStringAsync("/api/state"));
        T.Check(phase.Contains("\"phase\":\"Running\""), "phase Running");

        // —— 手动终止：声音立即停止 ——
        var sw = System.Diagnostics.Stopwatch.StartNew();
        engine.StopManually("测试终止");
        while (audioCancelled == 0 && sw.ElapsedMilliseconds < 3000) await Task.Delay(10);
        T.Check(audioCancelled == 1 && audioCompleted == 0, $"audio cancelled {sw.ElapsedMilliseconds} ms after manual stop (completed={audioCompleted})");
        T.Check(!engine.HasSession, "session cleared");
        T.Check(speechCleared >= 1, $"speech queue cleared (calls={speechCleared})");
        T.Check(FakeNotifications.CancelCalls >= 1, "banners cancelled");
        T.Check(journal.IsDismissed(journal.Recent(1).Count >= 0 ? ExamIdOf(engine) : ""), "exam recorded as dismissed");
        await Task.Delay(1200);
        T.Check(!web.IsRunning, "web server stopped after manual stop");
        T.Check(journal.Recent(1)[0].Result == "手动终止", "history says 手动终止");

        // —— 不再触发 ——
        foreach (var minute in new[] { 10, 11, 20, 30 })
        {
            Now = DateTime.Today.AddHours(9).AddMinutes(minute).AddSeconds(5);
            await Task.Delay(1500);
            T.Check(!engine.HasSession, $"not re-armed at 09:{minute:00}");
        }
        T.Check(audioStarted == 1, $"no further audio started (started={audioStarted})");
        T.Check(engine.CanResume, "engine offers resume");

        // —— 重启插件后仍不触发 ——
        var journal2 = new ExamJournal(store, NullLogger<ExamJournal>.Instance);
        var engine2 = NewEngine(journal2, new ExamWebServer(store, NullLogger<ExamWebServer>.Instance));
        await engine2.StartAsync(default);
        await Task.Delay(1500);
        T.Check(!engine2.HasSession, "restarted engine does not re-arm dismissed exam");
        await engine2.StopAsync(default);

        // —— 恢复 ——
        engine.ResumeDismissed();
        await Task.Delay(2000);
        T.Check(engine.HasSession, "resume re-arms the exam");

        // —— 延时 / 提前结束 / 静音 ——
        var endBefore = engine.GetState().EndIso;
        engine.Extend(10);
        T.Check(DateTime.Parse(engine.GetState().EndIso) == DateTime.Parse(endBefore).AddMinutes(10) && engine.GetState().ExtendedMinutes == 10, "extend +10 min");
        engine.SetMuted(true);
        var startedBefore = audioStarted;
        engine.EndNow();
        await Task.Delay(1800);
        T.Check(engine.GetState().Phase == "Cooldown", "EndNow -> Cooldown");
        T.Check(audioStarted == startedBefore, "muted: end bell not played");
        engine.SetMuted(false);
        engine.StopManually();
        await Task.Delay(500);
        await engine.StopAsync(default);


        // —— 90 秒演练：预备铃、开考、节奏、入场截止、允许离场、考试中、结束 ——
        s.PrebellMinutes = 1; s.LateEntryMinutes = 1; s.EarliestLeaveMinutes = 1; s.BellRepeat = 1;
        lock (FakeNotifications.Shown) FakeNotifications.Shown.Clear();
        var engine3 = NewEngine(new ExamJournal(store, NullLogger<ExamJournal>.Instance), new ExamWebServer(store, NullLogger<ExamWebServer>.Instance));
        s.ManualExams = ""; // 不再有手动考试
        await engine3.StartAsync(default);
        Now = DateTime.Today.AddHours(15);
        await Task.Delay(600);
        engine3.StartDemo();
        var bellsBefore = audioStarted;
        for (var i = 0; i < 112; i++) { Now = Now.AddSeconds(1); await Task.Delay(280); }
        List<string> shown; lock (FakeNotifications.Shown) shown = FakeNotifications.Shown.ToList();
        foreach (var x in shown) Console.WriteLine("  demo banner: " + x);
        T.Check(shown.Count(x => x.StartsWith("考试准备")) == 3, "demo: 3 before reminders");
        T.Check(shown.Any(x => x.StartsWith("预备铃")), "demo: prebell banner");
        T.Check(shown.Any(x => x.Contains("开考")), "demo: start banner");
        T.Check(shown.Any(x => x.StartsWith("答题节奏")), "demo: pacing banner");
        T.Check(shown.Any(x => x.StartsWith("入场截止")), "demo: late-entry banner");
        T.Check(shown.Any(x => x.StartsWith("允许离场")), "demo: earliest-leave banner");
        T.Check(shown.Count(x => x.StartsWith("考试时间提醒")) == 3, "demo: 3 during reminders");
        T.Check(shown.Any(x => x.Contains("考试结束")), "demo: end banner");
        T.Check(audioStarted - bellsBefore == 3, $"demo: prebell+start+end bells played (n={audioStarted - bellsBefore})");
        T.Check(!engine3.HasSession, "demo: auto closed after cooldown");
        await engine3.StopAsync(default);

        Console.WriteLine(T.Fails == 0 ? "ALL PASSED" : $"{T.Fails} FAILED");
        foreach (var l in engine.Events.TakeLast(25)) Console.WriteLine("  | " + l);
        try { Directory.Delete(dir, true); } catch { }
        Environment.Exit(T.Fails == 0 ? 0 : 1);
    }

    static string ExamIdOf(ExamEngine e) => e.TodayExams.FirstOrDefault()?.Id ?? "";
}

class FakeScanner(SettingsStore store) : ExamScanner(null!, null!, store)
{
    protected override IEnumerable<ExamDefinition> ScanLessons(DateTime date, ExamSettings s, Dictionary<string, string> aliases) => [];
    public override string[] GetSubjects(string? detected = null) => ["数学", "其他 / 自定义"];
}

class FakeNotifications : IExamNotifier
{
    public static int CancelCalls; public static List<string> Shown = [];
    public Task ShowAsync(string channel, string mask, string body, string speech, bool speak = true, CancellationToken token = default)
    { if (!token.IsCancellationRequested) lock (Shown) Shown.Add($"{mask}|{body}|speak={speak}"); return Task.CompletedTask; }
    public void CancelAll() => Interlocked.Increment(ref CancelCalls);
}
