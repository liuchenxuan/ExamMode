using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using ClassIsland.Core;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

/// <summary>考试期间的系统联动：阻止休眠 / 屏保、压低其他应用音量、关闭 Windows 弹窗通知、退出 ClassIsland 需 PIN。全部默认安全、可选、失败不影响考试，结束后一定还原。</summary>
public sealed class SystemGuards(SettingsStore store, ILogger<SystemGuards> logger)
{
    private readonly object _gate = new();
    private bool _active;
    private SleepGuard? _sleep;
    private AudioDucker? _ducker;
    private bool _toastOff;

    public bool IsActive { get { lock (_gate) return _active; } }

    public string Describe()
    {
        var parts = new List<string>();
        lock (_gate)
        {
            if (_sleep is not null) parts.Add("阻止休眠");
            if (_ducker is { Count: > 0 }) parts.Add($"已压低 {_ducker.Count} 个应用音量");
            if (_toastOff) parts.Add("已关闭系统弹窗通知");
        }
        if (ExitGuard.Enabled) parts.Add("退出需 PIN");
        return parts.Count == 0 ? "未启用系统联动" : string.Join("、", parts);
    }

    public void Enter()
    {
        var s = store.Settings;
        lock (_gate)
        {
            if (_active) return;
            _active = true;
            if (!OperatingSystem.IsWindows()) return;
            Try("阻止休眠", () => { if (s.PreventSleep) _sleep = new SleepGuard(); });
            Try("压低其他应用音量", () => { if (s.DuckOtherAudio) { _ducker = new AudioDucker(); _ducker.Duck(s.DuckPercent / 100f); } });
            Try("关闭系统弹窗通知", () => { if (s.SuppressToasts) _toastOff = ToastGuard.Disable(store.ConfigFolder); });
        }
        Try("退出保护", () => { if (s.GuardExit) ExitGuard.Enable(store); });
    }

    /// <summary>考试期间定期调用：补压新出现的音频会话。</summary>
    public void Tick()
    {
        lock (_gate)
        {
            if (!_active || _ducker is null) return;
            Try("压低其他应用音量", () => _ducker.Duck(store.Settings.DuckPercent / 100f));
        }
    }

    public void Leave()
    {
        lock (_gate)
        {
            if (!_active) return;
            _active = false;
            Try("还原休眠设置", () => { _sleep?.Dispose(); _sleep = null; });
            Try("还原其他应用音量", () => { _ducker?.Restore(); _ducker = null; });
            Try("还原系统弹窗通知", () => { if (_toastOff) { ToastGuard.Restore(store.ConfigFolder); _toastOff = false; } });
        }
        ExitGuard.Disable();
    }

    /// <summary>启动时检查上次异常退出遗留的弹窗通知开关并还原。</summary>
    public void Recover()
    {
        if (!OperatingSystem.IsWindows()) return;
        Try("恢复遗留的通知设置", () => ToastGuard.Restore(store.ConfigFolder));
    }

    private void Try(string what, Action action)
    {
        try { action(); }
        catch (Exception ex) { logger.LogWarning(ex, "系统联动失败：{What}", what); }
    }
}

/// <summary>系统提示音（提醒失败兜底使用）。</summary>
public static class SystemBeep
{
    [DllImport("user32.dll")] private static extern bool MessageBeep(uint type);

    public static void Play()
    {
        if (!OperatingSystem.IsWindows()) return;
        _ = Task.Run(() =>
        {
            try { MessageBeep(0x30); Thread.Sleep(250); MessageBeep(0x30); }
            catch { /* ignored */ }
        });
    }
}

[SupportedOSPlatform("windows")]
internal sealed class SleepGuard : IDisposable
{
    private const uint Continuous = 0x80000000, SystemRequired = 0x1, DisplayRequired = 0x2;
    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);
    private readonly ManualResetEventSlim _stop = new();
    private readonly Thread _thread;

    public SleepGuard()
    {
        _thread = new Thread(() =>
        {
            SetThreadExecutionState(Continuous | SystemRequired | DisplayRequired);
            _stop.Wait();
            SetThreadExecutionState(Continuous);
        }) { IsBackground = true, Name = "ExamMode.SleepGuard" };
        _thread.Start();
    }

    public void Dispose() { _stop.Set(); _thread.Join(1000); }
}

[SupportedOSPlatform("windows")]
internal static class ToastGuard
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\PushNotifications";
    private static string BackupPath(string folder) => Path.Combine(folder, "ToastBackup.json");

    public static bool Disable(string folder)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(KeyPath);
        var original = key.GetValue("ToastEnabled");
        if (!File.Exists(BackupPath(folder)))
            File.WriteAllText(BackupPath(folder), JsonSerializer.Serialize(new { had = original is not null, value = original is int i ? i : 1 }));
        key.SetValue("ToastEnabled", 0, Microsoft.Win32.RegistryValueKind.DWord);
        return true;
    }

    public static void Restore(string folder)
    {
        var path = BackupPath(folder);
        if (!File.Exists(path)) return;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(KeyPath);
        if (doc.RootElement.GetProperty("had").GetBoolean()) key.SetValue("ToastEnabled", doc.RootElement.GetProperty("value").GetInt32(), Microsoft.Win32.RegistryValueKind.DWord);
        else key.DeleteValue("ToastEnabled", false);
        File.Delete(path);
    }
}

/// <summary>通过 Windows Core Audio 把「其他进程」的音频会话音量压低，考试结束逐个还原。ClassIsland 自身（铃声与语音）不受影响。</summary>
[SupportedOSPlatform("windows")]
internal sealed class AudioDucker
{
    private readonly Dictionary<string, float> _original = new();
    public int Count => _original.Count;

    public void Duck(float keep)
    {
        var self = Environment.ProcessId;
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        enumerator.GetDefaultAudioEndpoint(0, 1, out var device);
        var iid = typeof(IAudioSessionManager2).GUID;
        device.Activate(ref iid, 23, IntPtr.Zero, out var obj);
        var manager = (IAudioSessionManager2)obj;
        manager.GetSessionEnumerator(out var sessions);
        sessions.GetCount(out var count);
        for (var i = 0; i < count; i++)
        {
            sessions.GetSession(i, out var control);
            var control2 = (IAudioSessionControl2)control;
            control2.GetProcessId(out var pid);
            if (pid == 0 || pid == (uint)self) continue;
            control2.GetSessionInstanceIdentifier(out var id);
            var volume = (ISimpleAudioVolume)control;
            volume.GetMasterVolume(out var current);
            if (!_original.ContainsKey(id)) _original[id] = current;
            var ctx = Guid.Empty;
            volume.SetMasterVolume(Math.Min(current, _original[id] * keep), ref ctx);
        }
    }

    public void Restore()
    {
        if (_original.Count == 0) return;
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        enumerator.GetDefaultAudioEndpoint(0, 1, out var device);
        var iid = typeof(IAudioSessionManager2).GUID;
        device.Activate(ref iid, 23, IntPtr.Zero, out var obj);
        ((IAudioSessionManager2)obj).GetSessionEnumerator(out var sessions);
        sessions.GetCount(out var count);
        for (var i = 0; i < count; i++)
        {
            sessions.GetSession(i, out var control);
            ((IAudioSessionControl2)control).GetSessionInstanceIdentifier(out var id);
            if (!_original.TryGetValue(id, out var volumeValue)) continue;
            var ctx = Guid.Empty;
            ((ISimpleAudioVolume)control).SetMasterVolume(volumeValue, ref ctx);
        }
        _original.Clear();
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] private class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, int stateMask, [MarshalAs(UnmanagedType.IUnknown)] out object devices);
        void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        void Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        void GetAudioSessionControl_();
        void GetSimpleAudioVolume_();
        void GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        void GetCount(out int count);
        void GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        void GetState();
        void GetDisplayName();
        void SetDisplayName();
        void GetIconPath();
        void SetIconPath();
        void GetGroupingParam();
        void SetGroupingParam();
        void RegisterAudioSessionNotification();
        void UnregisterAudioSessionNotification();
        void GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetProcessId(out uint pid);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        void SetMasterVolume(float level, ref Guid eventContext);
        void GetMasterVolume(out float level);
    }
}

/// <summary>考试期间退出 ClassIsland 需要输入 PIN（拦截 Avalonia 的 ShutdownRequested；程序被强制结束不在此列）。</summary>
internal static class ExitGuard
{
    private static bool _hooked, _enabled, _bypass;
    private static SettingsStore? _store;
    private static Window? _dialog;
    public static bool Enabled => _enabled;

    public static void Enable(SettingsStore store)
    {
        if (!Access.AnyPin(store.Settings)) return;   // 没有设置任何 PIN 时没有意义
        _store = store; _enabled = true;
        if (_hooked) return;
        var lifetime = AppBase.Current?.DesktopLifetime;
        if (lifetime is null) return;
        lifetime.ShutdownRequested += (_, e) =>
        {
            if (!_enabled || _bypass) return;
            e.Cancel = true;
            Dispatcher.UIThread.Post(() => Prompt(lifetime));
        };
        _hooked = true;
    }

    public static void Disable() => _enabled = false;

    private static void Prompt(Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime lifetime)
    {
        if (_dialog is not null) { _dialog.Activate(); return; }
        var pin = new TextBox { PasswordChar = '●', Watermark = "输入 PIN 以退出", MinWidth = 240 };
        var error = new TextBlock { Foreground = Avalonia.Media.Brushes.OrangeRed, Text = "" };
        var ok = new Button { Content = "退出 ClassIsland" };
        var cancel = new Button { Content = "取消" };
        var window = new Window
        {
            Title = "考试进行中", Width = 360, Height = 210, CanResize = false, Topmost = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(20), Spacing = 10,
                Children =
                {
                    new TextBlock { Text = "考试模式正在运行，退出需要输入 PIN。", TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    pin, error,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { ok, cancel } }
                }
            }
        };
        ok.Click += (_, _) =>
        {
            var check = Access.Check(_store!.Settings, pin.Text, Access.Admin);
            if (!check.Ok) { error.Text = check.Error; return; }
            _bypass = true; window.Close(); lifetime.Shutdown();
        };
        cancel.Click += (_, _) => window.Close();
        window.Closed += (_, _) => _dialog = null;
        _dialog = window;
        window.Show();
    }
}
