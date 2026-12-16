using ExamMode.Models;
using ExamMode.Services;

namespace ExamMode.Services { public sealed record ParityInfo(string Parity, string Source, string SourceText, int? WeekNo, bool Reliable, string Note); }

internal static class Program
{
    private static int _fail, _pass;
    private static void Check(bool ok, string name) { if (ok) _pass++; else { _fail++; Console.WriteLine("  ✗ " + name); } }

    // 自定义基准日 2026-03-02（周一）= 单周
    private static ParityInfo InfoOf(DateTime d)
    {
        var monday = d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7));
        var weeks = (int)Math.Floor((monday - new DateTime(2026, 3, 2)).TotalDays / 7.0);
        return new(((weeks % 2) + 2) % 2 == 0 ? "odd" : "even", "custom", "", weeks + 1, true, "");
    }

    private static async Task<int> Main()
    {
        // —— EdgeTTS 令牌：与 edge-tts（Python）参考实现逐字符一致 ——
        Check(EdgeTts.GenerateSecMsGec(1767225600.0) == "723A6EBC411B23BB-214991EA6B1E401F3D777A699DDDEE75E29740EA7A5DCD1007366FA1090DD267", "Sec-MS-GEC 向量 1");
        Check(EdgeTts.GenerateSecMsGec(1700000000.0) == "2CD23A2CA0B2595A-F3C846C370E05F9CC83ACC5F995C5F5D87A4D0F14CE8936A0F902E64099E38A2", "Sec-MS-GEC 向量 2");
        Check(EdgeTts.GenerateSecMsGec(1700000050.0) == EdgeTts.GenerateSecMsGec(1700000000.0), "同一 5 分钟窗口令牌相同");
        Check(EdgeTts.EscapeText("a<b>&\"'\u0007") == "a&lt;b&gt;&amp;&quot;&apos; ", "SSML 转义与控制字符");
        Check(EdgeTts.SafeVoice("x'><evil") == EdgeTts.DefaultVoice && EdgeTts.SafeVoice("zh-CN-YunxiNeural") == "zh-CN-YunxiNeural", "声线名净化");
        Check(EdgeTts.RateText(0) == "+0%" && EdgeTts.RateText(4) == "+20%" && EdgeTts.RateText(-10) == "-50%" && EdgeTts.RateText(99) == "+50%", "语速映射");

        // —— 单双周：同一时间段，单周与双周考不同科目 ——
        var doc = new WeeklyPlanDoc();
        doc.Slots.Add(new WeekSlot { Id = "m", Weekday = 3, Start = "14:00", Duration = 45, Subject = "数学", Parity = "odd" });
        doc.Slots.Add(new WeekSlot { Id = "e", Weekday = 3, Start = "14:00", Duration = 45, Subject = "英语", Parity = "even" });
        WeeklyPlanner.Normalize(doc);
        var issues = WeeklyPlanner.Validate(doc, 5, d => InfoOf(d).Parity);
        Check(!issues.Any(i => i.Level == "error"), "单双周同一时间不同科目不算冲突");
        var oddWed = new DateTime(2026, 3, 4); var evenWed = new DateTime(2026, 3, 11);
        Check(InfoOf(oddWed).Parity == "odd" && InfoOf(evenWed).Parity == "even", "测试基准日判定");
        Check(WeeklyPlanner.Occurrences(doc, oddWed, "odd").Select(x => x.Subject).SequenceEqual(["数学"]), "单周只考数学");
        Check(WeeklyPlanner.Occurrences(doc, evenWed, "even").Select(x => x.Subject).SequenceEqual(["英语"]), "双周只考英语");
        Check(WeeklyPlanner.Summarize(doc).Contains("单周：数学 ｜ 双周：英语"), "概览并排显示单双周");

        doc.Slots.Add(new WeekSlot { Id = "a", Weekday = 3, Start = "14:30", Duration = 30, Subject = "物理", Parity = "all" });
        Check(WeeklyPlanner.Validate(doc, 0, d => InfoOf(d).Parity).Count(i => i.Level == "error") == 2, "「每周」与单 / 双周重叠各报一次冲突");

        var same = new WeeklyPlanDoc();
        same.Slots.Add(new WeekSlot { Id = "o", Weekday = 1, Start = "08:00", Duration = 40, Subject = "语文", Parity = "odd" });
        same.Slots.Add(new WeekSlot { Id = "v", Weekday = 1, Start = "08:00", Duration = 40, Subject = "语文", Parity = "even" });
        var merge = WeeklyPlanner.Validate(same).FirstOrDefault(i => i.FixKind == "merge");
        Check(merge is { SlotId: "o", FixArg: "v" }, "完全相同的单双周提示合并");

        // —— WeekView：每天按实际周型取安排，并标注是否中途换周 ——
        var view = System.Text.Json.JsonSerializer.Serialize(WeeklyPlanner.WeekView(doc, oddWed, InfoOf), WeeklyPlanner.Json);
        Check(view.Contains("\"mixed\":false") && view.Contains("数学") && !view.Contains("英语"), "周视图只含本周型安排");
        var mixedView = System.Text.Json.JsonSerializer.Serialize(WeeklyPlanner.WeekView(doc, oddWed, d => d.DayOfWeek == DayOfWeek.Sunday ? InfoOf(d.AddDays(7)) : InfoOf(d)), WeeklyPlanner.Json);
        Check(mixedView.Contains("\"mixed\":true"), "ClassIsland 周起点非周一时标注 mixed");

        // —— 一键校准 ——
        var s = new ExamSettings();
        WeeklyPlanner.CalibrateParity(s, new DateTime(2026, 3, 5), "even");   // 周四所在周 = 双周 → 基准日（单周）为上一周周一
        Check(s.WeekParitySource == "custom" && s.WeekParityBaseDate == "2026-02-23", "校准为双周：基准日 = 上周一");
        WeeklyPlanner.CalibrateParity(s, new DateTime(2026, 3, 5), "odd");
        Check(s.WeekParityBaseDate == "2026-03-02", "校准为单周：基准日 = 本周一");

        // —— 标签解析 ——
        var t = "数学周测[单]"; var tag = Parsing.ExtractParity(ref t);
        Check(tag == "odd" && t == "数学周测", "科目名 [单] 标签提取");
        var u = "英语 [双周]"; Check(Parsing.ExtractParity(ref u) == "even" && u == "英语", "[双周] 标签提取");

        // —— 内置 EdgeTTS 联网合成（离线环境自动跳过）——
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var mp3 = await EdgeTts.SynthesizeAsync("测试", EdgeTts.DefaultVoice, 0, cts.Token);
            Check(mp3.Length > 1000 && (mp3[0] == 0xFF || (mp3[0] == 0x49 && mp3[1] == 0x44)), "EdgeTTS 联网合成返回 MP3");
        }
        catch (Exception ex) { Console.WriteLine("  (跳过联网合成：" + ex.Message + ")"); }

        Console.WriteLine($"通过 {_pass} 项，失败 {_fail} 项");
        return _fail == 0 ? 0 : 1;
    }
}
