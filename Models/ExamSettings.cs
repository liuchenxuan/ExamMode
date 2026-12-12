using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace ExamMode.Models;

public sealed class ExamSettings : INotifyPropertyChanged
{
    private bool _enabled = true;
    private string _keywords = "周测,考试,测验,月考,期中,期末";
    private int _armMinutes = 5;
    private int _recheckMinutes = 2;
    private int _autoCloseMinutes = 10;
    private string _beforeMinutes = "5,3,1";
    private string _duringMinutes = "60,30,15,5";
    private string _defaultSubject = "";
    private string _prepareTemplate = "{subject}考试将在{minutes}分钟后开始，请准备好文具，清理桌面。";
    private string _startTemplate = "{subject}考试现在开始，请开始作答。";
    private string _duringTemplate = "距离{subject}考试结束还有{minutes}分钟，请合理分配时间。";
    private string _endTemplate = "{subject}考试结束，请立即停止作答，按顺序整理试卷。";
    private string _startBellPath = "";
    private string _endBellPath = "";
    private float _bellVolume = 0.8f;
    private bool _suppressOtherNotifications = true;
    private bool _autoOpenBrowser = true;
    private bool _autoFullscreen = true;
    private int _port = 45763;
    private int _bannerSeconds = 8;

    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public string Keywords { get => _keywords; set => Set(ref _keywords, value); }
    public int ArmMinutes { get => _armMinutes; set => Set(ref _armMinutes, Math.Clamp(value, 1, 120)); }
    public int RecheckMinutes { get => _recheckMinutes; set => Set(ref _recheckMinutes, Math.Clamp(value, 0, 120)); }
    public int AutoCloseMinutes { get => _autoCloseMinutes; set => Set(ref _autoCloseMinutes, Math.Clamp(value, 1, 120)); }
    public string BeforeMinutes { get => _beforeMinutes; set => Set(ref _beforeMinutes, value); }
    public string DuringMinutes { get => _duringMinutes; set => Set(ref _duringMinutes, value); }
    public string DefaultSubject { get => _defaultSubject; set => Set(ref _defaultSubject, value); }
    public string PrepareTemplate { get => _prepareTemplate; set => Set(ref _prepareTemplate, value); }
    public string StartTemplate { get => _startTemplate; set => Set(ref _startTemplate, value); }
    public string DuringTemplate { get => _duringTemplate; set => Set(ref _duringTemplate, value); }
    public string EndTemplate { get => _endTemplate; set => Set(ref _endTemplate, value); }
    public string StartBellPath { get => _startBellPath; set => Set(ref _startBellPath, value); }
    public string EndBellPath { get => _endBellPath; set => Set(ref _endBellPath, value); }
    public float BellVolume { get => _bellVolume; set => Set(ref _bellVolume, Math.Clamp(value, 0f, 1f)); }
    public bool SuppressOtherNotifications { get => _suppressOtherNotifications; set => Set(ref _suppressOtherNotifications, value); }
    public bool AutoOpenBrowser { get => _autoOpenBrowser; set => Set(ref _autoOpenBrowser, value); }
    public bool AutoFullscreen { get => _autoFullscreen; set => Set(ref _autoFullscreen, value); }
    public int Port { get => _port; set => Set(ref _port, Math.Clamp(value, 1024, 65535)); }
    public int BannerSeconds { get => _bannerSeconds; set => Set(ref _bannerSeconds, Math.Clamp(value, 3, 120)); }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
