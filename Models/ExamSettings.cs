using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace ExamMode.Models;

public sealed class ExamSettings : INotifyPropertyChanged
{
    // —— 自动识别 ——
    private bool _enabled = true;
    private string _keywords = "周测,考试,测验,月考,期中,期末";
    private string _excludeKeywords = "讲评,分析,订正,答疑";
    private int _minDurationMinutes;
    private string _activeWeekdays = "1,2,3,4,5,6,7";
    private string _subjectAliases = "";
    private string _manualExams = "";
    private int _armMinutes = 5;
    private int _recheckMinutes = 2;
    private int _autoCloseMinutes = 10;

    // —— 提醒计划 ——
    private string _beforeMinutes = "5,3,1";
    private string _duringMinutes = "60,30,15,5";
    private string _defaultSubject = "";
    private string _prepareTemplate = "{subject}考试将在{minutes}分钟后开始，请准备好文具，清理桌面。";
    private string _startTemplate = "{subject}考试现在开始，请开始作答。";
    private string _duringTemplate = "距离{subject}考试结束还有{minutes}分钟，请合理分配时间。";
    private string _endTemplate = "{subject}考试结束，请立即停止作答，按顺序整理试卷。";
    private int _prebellMinutes;
    private string _prebellTemplate = "预备铃已响，请考生就座，检查桌面，{subject}考试将在{minutes}分钟后开始。";
    private int _lateEntryMinutes;
    private string _lateEntryTemplate = "{subject}考试已开考{minutes}分钟，迟到考生不得再进入考场。";
    private int _earliestLeaveMinutes;
    private string _earliestLeaveTemplate = "{subject}考试已进行{minutes}分钟，现在起可举手示意提前交卷离场。";
    private string _pacingPlan = "";
    private string _extensionTemplate = "{subject}考试延时{minutes}分钟，新的结束时间 {end}。";
    private int _bannerSeconds = 8;

    // —— 铃声与语音 ——
    private string _startBellPath = "";
    private string _endBellPath = "";
    private string _prebellBellPath = "";
    private string _bellStyle = "chime";
    private int _bellRepeat = 1;
    private float _bellVolume = 0.8f;
    private bool _speechEnabled = true;

    // —— 免打扰 ——
    private bool _suppressOtherNotifications = true;
    private bool _suppressDuringArmed = true;
    private string _dndAllowList = "";

    // —— 网页与安全 ——
    private bool _autoOpenBrowser = true;
    private bool _autoFullscreen = true;
    private bool _browserKiosk;
    private string _browser = "auto";
    private bool _reopenBrowser = true;
    private bool _allowLan;
    private string _stopPin = "";
    private int _port = 45763;

    // —— 看板外观与考场信息 ——
    private string _examTitle = "";
    private string _examRoom = "";
    private string _invigilator = "";
    private string _motto = "诚信考试 · 从容作答";
    private string _rulesText = "考试期间请保持安静\n手机须关机并放入指定位置\n不得交头接耳、传递物品\n如需帮助请举手示意监考老师";
    private string _theme = "dark";
    private double _fontScale = 1.0;
    private int _warnMinutes = 15;
    private int _dangerMinutes = 5;

    // —— 日志 ——
    private bool _logToFile = true;
    private int _keepLogDays = 30;

    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public string Keywords { get => _keywords; set => Set(ref _keywords, value ?? ""); }
    public string ExcludeKeywords { get => _excludeKeywords; set => Set(ref _excludeKeywords, value ?? ""); }
    public int MinDurationMinutes { get => _minDurationMinutes; set => Set(ref _minDurationMinutes, Math.Clamp(value, 0, 600)); }
    public string ActiveWeekdays { get => _activeWeekdays; set => Set(ref _activeWeekdays, value ?? ""); }
    public string SubjectAliases { get => _subjectAliases; set => Set(ref _subjectAliases, value ?? ""); }
    public string ManualExams { get => _manualExams; set => Set(ref _manualExams, value ?? ""); }
    public int ArmMinutes { get => _armMinutes; set => Set(ref _armMinutes, Math.Clamp(value, 1, 120)); }
    public int RecheckMinutes { get => _recheckMinutes; set => Set(ref _recheckMinutes, Math.Clamp(value, 0, 120)); }
    public int AutoCloseMinutes { get => _autoCloseMinutes; set => Set(ref _autoCloseMinutes, Math.Clamp(value, 1, 120)); }

    public string BeforeMinutes { get => _beforeMinutes; set => Set(ref _beforeMinutes, value ?? ""); }
    public string DuringMinutes { get => _duringMinutes; set => Set(ref _duringMinutes, value ?? ""); }
    public string DefaultSubject { get => _defaultSubject; set => Set(ref _defaultSubject, value ?? ""); }
    public string PrepareTemplate { get => _prepareTemplate; set => Set(ref _prepareTemplate, value ?? ""); }
    public string StartTemplate { get => _startTemplate; set => Set(ref _startTemplate, value ?? ""); }
    public string DuringTemplate { get => _duringTemplate; set => Set(ref _duringTemplate, value ?? ""); }
    public string EndTemplate { get => _endTemplate; set => Set(ref _endTemplate, value ?? ""); }
    public int PrebellMinutes { get => _prebellMinutes; set => Set(ref _prebellMinutes, Math.Clamp(value, 0, 60)); }
    public string PrebellTemplate { get => _prebellTemplate; set => Set(ref _prebellTemplate, value ?? ""); }
    public int LateEntryMinutes { get => _lateEntryMinutes; set => Set(ref _lateEntryMinutes, Math.Clamp(value, 0, 600)); }
    public string LateEntryTemplate { get => _lateEntryTemplate; set => Set(ref _lateEntryTemplate, value ?? ""); }
    public int EarliestLeaveMinutes { get => _earliestLeaveMinutes; set => Set(ref _earliestLeaveMinutes, Math.Clamp(value, 0, 600)); }
    public string EarliestLeaveTemplate { get => _earliestLeaveTemplate; set => Set(ref _earliestLeaveTemplate, value ?? ""); }
    public string PacingPlan { get => _pacingPlan; set => Set(ref _pacingPlan, value ?? ""); }
    public string ExtensionTemplate { get => _extensionTemplate; set => Set(ref _extensionTemplate, value ?? ""); }
    public int BannerSeconds { get => _bannerSeconds; set => Set(ref _bannerSeconds, Math.Clamp(value, 3, 120)); }

    public string StartBellPath { get => _startBellPath; set => Set(ref _startBellPath, value ?? ""); }
    public string EndBellPath { get => _endBellPath; set => Set(ref _endBellPath, value ?? ""); }
    public string PrebellBellPath { get => _prebellBellPath; set => Set(ref _prebellBellPath, value ?? ""); }
    public string BellStyle { get => _bellStyle; set => Set(ref _bellStyle, value is "chime" or "school" or "soft" ? value : "chime"); }
    public int BellRepeat { get => _bellRepeat; set => Set(ref _bellRepeat, Math.Clamp(value, 1, 3)); }
    public float BellVolume { get => _bellVolume; set => Set(ref _bellVolume, Math.Clamp(value, 0f, 1f)); }
    public bool SpeechEnabled { get => _speechEnabled; set => Set(ref _speechEnabled, value); }

    public bool SuppressOtherNotifications { get => _suppressOtherNotifications; set => Set(ref _suppressOtherNotifications, value); }
    public bool SuppressDuringArmed { get => _suppressDuringArmed; set => Set(ref _suppressDuringArmed, value); }
    public string DndAllowList { get => _dndAllowList; set => Set(ref _dndAllowList, value ?? ""); }

    public bool AutoOpenBrowser { get => _autoOpenBrowser; set => Set(ref _autoOpenBrowser, value); }
    public bool AutoFullscreen { get => _autoFullscreen; set => Set(ref _autoFullscreen, value); }
    public bool BrowserKiosk { get => _browserKiosk; set => Set(ref _browserKiosk, value); }
    public string Browser { get => _browser; set => Set(ref _browser, value is "auto" or "edge" or "chrome" or "default" ? value : "auto"); }
    public bool ReopenBrowser { get => _reopenBrowser; set => Set(ref _reopenBrowser, value); }
    public bool AllowLan { get => _allowLan; set => Set(ref _allowLan, value); }
    public string StopPin { get => _stopPin; set => Set(ref _stopPin, (value ?? "").Trim()); }
    public int Port { get => _port; set => Set(ref _port, Math.Clamp(value, 1024, 65535)); }

    public string ExamTitle { get => _examTitle; set => Set(ref _examTitle, value ?? ""); }
    public string ExamRoom { get => _examRoom; set => Set(ref _examRoom, value ?? ""); }
    public string Invigilator { get => _invigilator; set => Set(ref _invigilator, value ?? ""); }
    public string Motto { get => _motto; set => Set(ref _motto, value ?? ""); }
    public string RulesText { get => _rulesText; set => Set(ref _rulesText, value ?? ""); }
    public string Theme { get => _theme; set => Set(ref _theme, value is "dark" or "light" or "contrast" or "eye" ? value : "dark"); }
    public double FontScale { get => _fontScale; set => Set(ref _fontScale, Math.Clamp(value, 0.7, 1.8)); }
    public int WarnMinutes { get => _warnMinutes; set => Set(ref _warnMinutes, Math.Clamp(value, 0, 600)); }
    public int DangerMinutes { get => _dangerMinutes; set => Set(ref _dangerMinutes, Math.Clamp(value, 0, 600)); }

    public bool LogToFile { get => _logToFile; set => Set(ref _logToFile, value); }
    public int KeepLogDays { get => _keepLogDays; set => Set(ref _keepLogDays, Math.Clamp(value, 1, 365)); }

    /// <summary>把另一份配置的全部可写属性复制进来（导入、恢复默认、应用预设时使用）。</summary>
    public void CopyFrom(ExamSettings other)
    {
        foreach (var p in typeof(ExamSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            if (p.CanRead && p.CanWrite) p.SetValue(this, p.GetValue(other));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
