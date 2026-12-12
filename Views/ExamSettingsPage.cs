using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ExamMode.Models;
using ExamMode.Services;
using System.Diagnostics;

namespace ExamMode.Views;

[SettingsPageInfo("community.exammode.settings", "考试模式")]
public sealed class ExamSettingsPage : SettingsPageBase
{
    private readonly SettingsStore _store;
    private readonly ExamEngine _engine;
    private readonly BellService _bells;
    private readonly ExamSettings _settings;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray };
    private readonly TextBlock _log = new() { TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
    private readonly DispatcherTimer _timer;

    public ExamSettingsPage(SettingsStore store, ExamEngine engine, BellService bells)
    {
        _store = store; _engine = engine; _bells = bells; _settings = store.Settings;
        var root = new StackPanel { Spacing = 14, Margin = new Avalonia.Thickness(4, 4, 20, 30) };
        root.Children.Add(Title("考试模式", "ClassIsland 2.X · 自动识别周测 · 本地考试时钟 · 多轮提醒"));
        root.Children.Add(Card("运行状态", _status, _log,
            Buttons(("打开 / 重开考试网页", (_, _) => Safe(() => { _engine.OpenDashboard(); return Task.CompletedTask; })),
                    ("90 秒全链路演练", (_, _) => Safe(() => { _engine.StartDemo(); return Task.CompletedTask; })),
                    ("发送测试横幅", (_, _) => Safe(_engine.SendTestAsync)),
                    ("停止当前模式", (_, _) => { _engine.StopSession(); return Task.CompletedTask; }))));

        root.Children.Add(Card("自动识别与收尾",
            Toggle("启用自动考试模式", _settings.Enabled, v => _settings.Enabled = v, "关闭后仍可手动运行演练"),
            Input("考试识别关键词", _settings.Keywords, v => _settings.Keywords = v, "用逗号分隔；匹配科目名称，例如：周测,考试,月考"),
            Number("提前启用（分钟）", _settings.ArmMinutes, v => _settings.ArmMinutes = v, "默认 5 分钟；此时打开网页并启用免打扰"),
            Number("开考前再次自查（分钟）", _settings.RecheckMinutes, v => _settings.RecheckMinutes = v, "默认 2 分钟；重新读取课表并核对考试"),
            Number("结束后自动关闭（分钟）", _settings.AutoCloseMinutes, v => _settings.AutoCloseMinutes = v, "默认 10 分钟；停止本地网页并恢复普通状态"),
            Toggle("考试期间屏蔽其他 ClassIsland 提醒", _settings.SuppressOtherNotifications, v => _settings.SuppressOtherNotifications = v, "本插件的考试提醒不受影响；考试结束立即恢复")));

        root.Children.Add(Card("多轮提醒计划",
            Input("考前提醒时间点（分钟）", _settings.BeforeMinutes, v => _settings.BeforeMinutes = v, "可一轮或多轮，例如：10,5,3,1；支持 0.5 分钟"),
            Input("考前准备文案 / 语音", _settings.PrepareTemplate, v => _settings.PrepareTemplate = v, "变量：{subject} {minutes} {seconds} {start} {end}", true),
            Input("开考提示文案 / 语音", _settings.StartTemplate, v => _settings.StartTemplate = v, "开考铃播放完毕后显示并朗读", true),
            Input("考试中提醒时间点（距结束，分钟）", _settings.DuringMinutes, v => _settings.DuringMinutes = v, "例如：60,30,15,5；早于开考的无效时间点会自动跳过"),
            Input("考试中提醒文案 / 语音", _settings.DuringTemplate, v => _settings.DuringTemplate = v, "每轮均可使用相同模板，剩余分钟数会自动替换", true),
            Input("结束提示文案 / 语音", _settings.EndTemplate, v => _settings.EndTemplate = v, "结束铃播放完毕后显示并朗读", true),
            Number("横幅正文显示秒数", _settings.BannerSeconds, v => _settings.BannerSeconds = v, "3—120 秒；可在 ClassIsland 提醒设置中进一步调整四个渠道")));

        root.Children.Add(Card("铃声与网页",
            FileInput("开考铃声（留空使用内置铃声）", _settings.StartBellPath, v => _settings.StartBellPath = v),
            FileInput("结束铃声（留空使用内置铃声）", _settings.EndBellPath, v => _settings.EndBellPath = v),
            Volume(),
            Buttons(("试听开考铃", (_, _) => Safe(() => _bells.PlayAsync(true, CancellationToken.None))),
                    ("试听结束铃", (_, _) => Safe(() => _bells.PlayAsync(false, CancellationToken.None)))),
            Input("网页默认科目", _settings.DefaultSubject, v => _settings.DefaultSubject = v, "网页每次仍会要求确认；此处作为预选科目"),
            Number("本地网页端口", _settings.Port, v => _settings.Port = v, "仅监听 127.0.0.1；占用时自动尝试后续 9 个端口"),
            Toggle("自动打开考试网页", _settings.AutoOpenBrowser, v => _settings.AutoOpenBrowser = v, "启用考试模式时自动打开"),
            Toggle("尝试以全屏应用窗口打开", _settings.AutoFullscreen, v => _settings.AutoFullscreen = v, "优先使用 Edge --app --start-fullscreen；网页内也可按 F 手动全屏"),
            Buttons(("打开插件配置目录", (_, _) => { Process.Start(new ProcessStartInfo(_store.ConfigFolder) { UseShellExecute = true }); return Task.CompletedTask; }))));

        Content = new ScrollViewer { Content = root };
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => RefreshStatus();
        _timer.Start(); RefreshStatus();
        Unloaded += (_, _) => { _timer.Stop(); _store.Flush(); };
    }

    private void RefreshStatus()
    {
        _status.Text = _engine.StatusText;
        var events = _engine.Events.TakeLast(8).Reverse();
        _log.Text = string.Join(Environment.NewLine, events);
    }

    private async Task Safe(Func<Task> action)
    {
        try { await action(); RefreshStatus(); }
        catch (Exception ex) { _status.Text = "操作失败：" + ex.Message; }
    }

    private Control Volume()
    {
        var value = new TextBlock { Text = $"音量 {Math.Round(_settings.BellVolume * 100)}%", VerticalAlignment = VerticalAlignment.Center };
        var slider = new Slider { Minimum = 0, Maximum = 1, Value = _settings.BellVolume, Width = 280 };
        slider.ValueChanged += (_, _) => { _settings.BellVolume = (float)slider.Value; value.Text = $"音量 {Math.Round(slider.Value * 100)}%"; };
        return Labeled("铃声音量", new StackPanel { Spacing = 8, Children = { slider, value } }, "使用 ClassIsland 音频服务播放，开考 / 结束提示会等待播放完成");
    }

    private Control FileInput(string label, string value, Action<string> apply)
    {
        var box = new TextBox { Text = value, MinWidth = 330, Watermark = "留空使用内置 WAV 铃声" };
        box.LostFocus += (_, _) => apply(box.Text ?? "");
        var browse = new Button { Content = "浏览…" };
        browse.Click += async (_, _) =>
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = label, AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("音频文件") { Patterns = ["*.wav", "*.mp3", "*.flac", "*.ogg"] }]
            });
            if (files.Count > 0) { box.Text = files[0].Path.LocalPath; apply(box.Text); }
        };
        return Labeled(label, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { box, browse } }, "支持本地音频；路径无效时自动回退到内置铃声");
    }

    private Control Number(string label, int value, Action<int> apply, string help)
    {
        var box = new TextBox { Text = value.ToString(), Width = 330 };
        box.LostFocus += (_, _) =>
        {
            if (int.TryParse(box.Text, out var n)) apply(n);
            else { box.Text = value.ToString(); _status.Text = $"{label}：请输入整数"; }
        };
        return Labeled(label, box, help);
    }

    private Control Input(string label, string value, Action<string> apply, string help, bool multiline = false)
    {
        var box = new TextBox { Text = value, MinWidth = 330, AcceptsReturn = multiline, MinHeight = multiline ? 66 : 0, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap };
        box.LostFocus += (_, _) => apply(box.Text ?? "");
        return Labeled(label, box, help);
    }

    private static Control Toggle(string label, bool value, Action<bool> apply, string help)
    {
        var box = new CheckBox { IsChecked = value, Content = label };
        box.IsCheckedChanged += (_, _) => apply(box.IsChecked == true);
        return new StackPanel { Spacing = 5, Children = { box, Help(help) } };
    }

    private static Control Labeled(string label, Control input, string help) => new StackPanel
    { Spacing = 7, Children = { new TextBlock { Text = label, FontWeight = FontWeight.SemiBold }, input, Help(help) } };

    private static TextBlock Help(string text) => new() { Text = text, Foreground = Brushes.Gray, FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private static TextBlock Title(string title, string subtitle) => new() { Text = title + "\n" + subtitle, FontSize = 24, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };

    private static StackPanel Buttons(params (string Text, Func<object?, RoutedEventArgs, Task> Action)[] buttons)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var item in buttons)
        {
            var button = new Button { Content = item.Text, Padding = new Avalonia.Thickness(14, 8) };
            button.Click += async (s, e) => await item.Action(s, e);
            panel.Children.Add(button);
        }
        return panel;
    }

    private static Border Card(string title, params Control[] controls)
    {
        var panel = new StackPanel { Spacing = 17 };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeight.SemiBold });
        foreach (var control in controls) panel.Children.Add(control);
        return new Border
        {
            BorderBrush = Brushes.Gray,
            BorderThickness = new Avalonia.Thickness(1),
            CornerRadius = new Avalonia.CornerRadius(12),
            Padding = new Avalonia.Thickness(20),
            Child = panel
        };
    }
}
