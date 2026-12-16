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


    // —— v1.3：配置版本 ——
    public const int CurrentSchema = 3;
    private int _schemaVersion = CurrentSchema;
    private bool _setupDone;

    // —— v1.2：识别与排程 ——
    private string _examDayLabels = "";
    private int _examDayNoticeDays = 7;

    // —— v1.2：提醒与播报 ——
    private bool _fallbackBeep = true;
    private string _subjectTemplates = "";
    private string _subjectPlans = "";
    private bool _randomPool = true;
    private string _speechEngine = "edge";
    private string _edgeVoice = "zh-CN-XiaoxiaoNeural";
    private bool _edgeFallback = true;
    private string _speechVoice = "";
    private int _speechRate;
    private int _speechVolume = 100;
    private int _finalCountdownSeconds;
    private bool _noticeEnabled;
    private int _noticeLeadSeconds = 60;
    private string _noticeText = "考生须知：请核对姓名与座位号，手机关机并放入指定位置，考试期间不得交头接耳，如有疑问请举手示意。";
    private int _endRepeatSeconds;
    private int _mergeSeconds;
    private int _bellMaxSeconds;
    private double _bellFadeSeconds;

    // —— v1.2：看板 ——
    private int _displayIndex;
    private int _secondDisplayIndex;
    private string _secondLayout = "clock";
    private bool _projectorMode;
    private bool _touchMode;
    private bool _antiBurnIn = true;
    private string _clockStyle = "digital";
    private string _schoolName = "";
    private string _schoolMotto = "";
    private string _logoPath = "";
    private string _backgroundPath = "";
    private string _modules = "schedule,clock,close,rules,today,log";
    private string _colorNormal = "";
    private string _colorWarn = "";
    private string _colorDanger = "";
    private string _subjectThresholds = "";
    private bool _archiveScreenshot;

    // —— v1.2：系统联动 ——
    private bool _duckOtherAudio;
    private int _duckPercent = 20;
    private bool _suppressToasts;
    private bool _guardExit;
    private bool _preventSleep = true;

    // —— v1.2：安全 ——
    private string _academicPin = "";
    private string _adminPin = "";
    private int _extendConfirmMinutes = 15;
    private string _extendConfirmCode = "";
    private bool _lockSettingsDuringExam;
    private string _signPassphrase = "";
    private bool _useHttps;
    private bool _remoteEnabled;
    private string _remotePin = "";

    // —— v1.2：数据与运维 ——
    private string _semesterStart = "";
    private int _archiveLogDays = 7;
    private string _logArchivePassword = "";
    private bool _checkUpdates = true;

    // —— v1.3：排程、单双周、拆分、冲突、规则引擎 ——
    private string _weekParityMode = "all";       // all / odd / even
    private string _weekParitySource = "classisland"; // classisland / custom
    private string _weekParityBaseDate = "";
    private string _splitRules = "";
    private int _conflictMinGapMinutes = 10;
    private string _reminderRules = "";
    private int _defaultTotalPages;

    // —— v1.3：考场查询、总览大屏、最后音效 ——
    private string _seatDirectoryPath = "";
    private string _seatDirectoryData = "";
    private string _roomRoutes = "";
    private bool _lookupMaskName = true;
    private string _overviewPeers = "";
    private string _overviewToken = "";
    private int _finalTickSeconds;
    private string _finalTickStyle = "tick";      // tick / heartbeat / both
    private float _finalTickVolume = 0.35f;

    // —— v1.3：自定义事件、学期报告与邮件 ——
    private string _customIncidentTypes = "";
    private string _semesterEnd = "";
    private bool _autoSemesterReport;
    private string _lastSemesterReportKey = "";
    private string _smtpHost = "";
    private int _smtpPort = 587;
    private bool _smtpSsl = true;
    private string _smtpUser = "";
    private string _smtpPassword = "";
    private string _smtpFrom = "";
    private string _smtpTo = "";

    // —— v1.4：可视化周计划、看板设计、工作室 ——
    private string _weeklyPlanJson = "";
    private string _weeklyPlanBackup = "";
    private bool _plannerMigrated;
    private string _v14Json = "";
    private string _uiMode = "simple";
    private string _className = "";
    private int _punctualToleranceMinutes = 2;
    private string _exportHeader = "";
    private string _exportFooter = "";
    private string _paperSize = "A4";
    private string _favoriteSettings = "";
    private int _backupKeep = 20;
    private bool _studentDataConsent;
    private int _awayLimitMinutes = 5;
    private bool _sessionRecovery = true;

    public string WeeklyPlanJson { get => _weeklyPlanJson; set => Set(ref _weeklyPlanJson, value ?? ""); }
    public string WeeklyPlanBackup { get => _weeklyPlanBackup; set => Set(ref _weeklyPlanBackup, value ?? ""); }
    public bool PlannerMigrated { get => _plannerMigrated; set => Set(ref _plannerMigrated, value); }
    public string V14Json { get => _v14Json; set => Set(ref _v14Json, value ?? ""); }
    public string UiMode { get => _uiMode; set => Set(ref _uiMode, value == "pro" ? "pro" : "simple"); }
    public string ClassName { get => _className; set => Set(ref _className, (value ?? "").Trim()); }
    public int PunctualToleranceMinutes { get => _punctualToleranceMinutes; set => Set(ref _punctualToleranceMinutes, Math.Clamp(value, 1, 10)); }
    public string ExportHeader { get => _exportHeader; set => Set(ref _exportHeader, value ?? ""); }
    public string ExportFooter { get => _exportFooter; set => Set(ref _exportFooter, value ?? ""); }
    public string PaperSize { get => _paperSize; set => Set(ref _paperSize, value is "A5" or "compact" ? value : "A4"); }
    public string FavoriteSettings { get => _favoriteSettings; set => Set(ref _favoriteSettings, value ?? ""); }
    public int BackupKeep { get => _backupKeep; set => Set(ref _backupKeep, Math.Clamp(value, 3, 200)); }
    public bool StudentDataConsent { get => _studentDataConsent; set => Set(ref _studentDataConsent, value); }
    public int AwayLimitMinutes { get => _awayLimitMinutes; set => Set(ref _awayLimitMinutes, Math.Clamp(value, 1, 60)); }
    public bool SessionRecovery { get => _sessionRecovery; set => Set(ref _sessionRecovery, value); }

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


    public int SchemaVersion { get => _schemaVersion; set => Set(ref _schemaVersion, Math.Max(1, value)); }
    public bool SetupDone { get => _setupDone; set => Set(ref _setupDone, value); }

    public string ExamDayLabels { get => _examDayLabels; set => Set(ref _examDayLabels, value ?? ""); }
    public int ExamDayNoticeDays { get => _examDayNoticeDays; set => Set(ref _examDayNoticeDays, Math.Clamp(value, 0, 365)); }

    public bool FallbackBeep { get => _fallbackBeep; set => Set(ref _fallbackBeep, value); }
    public string SubjectTemplates { get => _subjectTemplates; set => Set(ref _subjectTemplates, value ?? ""); }
    public string SubjectPlans { get => _subjectPlans; set => Set(ref _subjectPlans, value ?? ""); }
    public bool RandomPool { get => _randomPool; set => Set(ref _randomPool, value); }
    public string SpeechEngine { get => _speechEngine; set => Set(ref _speechEngine, value is "classisland" or "sapi" or "edge" ? value : "edge"); }
    /// <summary>内置 EdgeTTS 的声线 ID，例如 zh-CN-XiaoxiaoNeural。</summary>
    public string EdgeVoice { get => _edgeVoice; set => Set(ref _edgeVoice, string.IsNullOrWhiteSpace(value) ? "zh-CN-XiaoxiaoNeural" : value.Trim()); }
    /// <summary>EdgeTTS 不可用（断网 / 被拦截）时，自动降级到 ClassIsland 语音服务或 Windows SAPI。</summary>
    public bool EdgeFallback { get => _edgeFallback; set => Set(ref _edgeFallback, value); }
    public string SpeechVoice { get => _speechVoice; set => Set(ref _speechVoice, value ?? ""); }
    public int SpeechRate { get => _speechRate; set => Set(ref _speechRate, Math.Clamp(value, -10, 10)); }
    public int SpeechVolume { get => _speechVolume; set => Set(ref _speechVolume, Math.Clamp(value, 0, 100)); }
    public int FinalCountdownSeconds { get => _finalCountdownSeconds; set => Set(ref _finalCountdownSeconds, Math.Clamp(value, 0, 60)); }
    public bool NoticeEnabled { get => _noticeEnabled; set => Set(ref _noticeEnabled, value); }
    public int NoticeLeadSeconds { get => _noticeLeadSeconds; set => Set(ref _noticeLeadSeconds, Math.Clamp(value, 10, 600)); }
    public string NoticeText { get => _noticeText; set => Set(ref _noticeText, value ?? ""); }
    public int EndRepeatSeconds { get => _endRepeatSeconds; set => Set(ref _endRepeatSeconds, Math.Clamp(value, 0, 600)); }
    public int MergeSeconds { get => _mergeSeconds; set => Set(ref _mergeSeconds, Math.Clamp(value, 0, 120)); }
    public int BellMaxSeconds { get => _bellMaxSeconds; set => Set(ref _bellMaxSeconds, Math.Clamp(value, 0, 120)); }
    public double BellFadeSeconds { get => _bellFadeSeconds; set => Set(ref _bellFadeSeconds, Math.Clamp(value, 0, 10)); }

    public int DisplayIndex { get => _displayIndex; set => Set(ref _displayIndex, Math.Clamp(value, 0, 16)); }
    public int SecondDisplayIndex { get => _secondDisplayIndex; set => Set(ref _secondDisplayIndex, Math.Clamp(value, 0, 16)); }
    public string SecondLayout { get => _secondLayout; set => Set(ref _secondLayout, value is "clock" or "full" or "rules" ? value : "clock"); }
    public bool ProjectorMode { get => _projectorMode; set => Set(ref _projectorMode, value); }
    public bool TouchMode { get => _touchMode; set => Set(ref _touchMode, value); }
    public bool AntiBurnIn { get => _antiBurnIn; set => Set(ref _antiBurnIn, value); }
    public string ClockStyle { get => _clockStyle; set => Set(ref _clockStyle, value is "digital" or "analog" or "both" ? value : "digital"); }
    public string SchoolName { get => _schoolName; set => Set(ref _schoolName, value ?? ""); }
    public string SchoolMotto { get => _schoolMotto; set => Set(ref _schoolMotto, value ?? ""); }
    public string LogoPath { get => _logoPath; set => Set(ref _logoPath, value ?? ""); }
    public string BackgroundPath { get => _backgroundPath; set => Set(ref _backgroundPath, value ?? ""); }
    public string Modules { get => _modules; set => Set(ref _modules, value ?? ""); }
    public string ColorNormal { get => _colorNormal; set => Set(ref _colorNormal, CleanColor(value)); }
    public string ColorWarn { get => _colorWarn; set => Set(ref _colorWarn, CleanColor(value)); }
    public string ColorDanger { get => _colorDanger; set => Set(ref _colorDanger, CleanColor(value)); }
    public string SubjectThresholds { get => _subjectThresholds; set => Set(ref _subjectThresholds, value ?? ""); }
    public bool ArchiveScreenshot { get => _archiveScreenshot; set => Set(ref _archiveScreenshot, value); }

    public bool DuckOtherAudio { get => _duckOtherAudio; set => Set(ref _duckOtherAudio, value); }
    public int DuckPercent { get => _duckPercent; set => Set(ref _duckPercent, Math.Clamp(value, 0, 100)); }
    public bool SuppressToasts { get => _suppressToasts; set => Set(ref _suppressToasts, value); }
    public bool GuardExit { get => _guardExit; set => Set(ref _guardExit, value); }
    public bool PreventSleep { get => _preventSleep; set => Set(ref _preventSleep, value); }

    public string AcademicPin { get => _academicPin; set => Set(ref _academicPin, (value ?? "").Trim()); }
    public string AdminPin { get => _adminPin; set => Set(ref _adminPin, (value ?? "").Trim()); }
    public int ExtendConfirmMinutes { get => _extendConfirmMinutes; set => Set(ref _extendConfirmMinutes, Math.Clamp(value, 1, 180)); }
    public string ExtendConfirmCode { get => _extendConfirmCode; set => Set(ref _extendConfirmCode, (value ?? "").Trim()); }
    public bool LockSettingsDuringExam { get => _lockSettingsDuringExam; set => Set(ref _lockSettingsDuringExam, value); }
    public string SignPassphrase { get => _signPassphrase; set => Set(ref _signPassphrase, value ?? ""); }
    public bool UseHttps { get => _useHttps; set => Set(ref _useHttps, value); }
    public bool RemoteEnabled { get => _remoteEnabled; set => Set(ref _remoteEnabled, value); }
    public string RemotePin { get => _remotePin; set => Set(ref _remotePin, (value ?? "").Trim()); }

    public string SemesterStart { get => _semesterStart; set => Set(ref _semesterStart, value ?? ""); }
    public int ArchiveLogDays { get => _archiveLogDays; set => Set(ref _archiveLogDays, Math.Clamp(value, 1, 365)); }
    public string LogArchivePassword { get => _logArchivePassword; set => Set(ref _logArchivePassword, value ?? ""); }
    public bool CheckUpdates { get => _checkUpdates; set => Set(ref _checkUpdates, value); }

    // —— v1.3 属性 ——
    public string WeekParityMode { get => _weekParityMode; set => Set(ref _weekParityMode, value is "all" or "odd" or "even" ? value : "all"); }
    public string WeekParitySource { get => _weekParitySource; set => Set(ref _weekParitySource, value is "classisland" or "custom" ? value : "classisland"); }
    public string WeekParityBaseDate { get => _weekParityBaseDate; set => Set(ref _weekParityBaseDate, value ?? ""); }
    public string SplitRules { get => _splitRules; set => Set(ref _splitRules, value ?? ""); }
    public int ConflictMinGapMinutes { get => _conflictMinGapMinutes; set => Set(ref _conflictMinGapMinutes, Math.Clamp(value, 0, 120)); }
    public string ReminderRules { get => _reminderRules; set => Set(ref _reminderRules, value ?? ""); }
    public int DefaultTotalPages { get => _defaultTotalPages; set => Set(ref _defaultTotalPages, Math.Clamp(value, 0, 100)); }

    public string SeatDirectoryPath { get => _seatDirectoryPath; set => Set(ref _seatDirectoryPath, value ?? ""); }
    public string SeatDirectoryData { get => _seatDirectoryData; set => Set(ref _seatDirectoryData, value ?? ""); }
    public string RoomRoutes { get => _roomRoutes; set => Set(ref _roomRoutes, value ?? ""); }
    public bool LookupMaskName { get => _lookupMaskName; set => Set(ref _lookupMaskName, value); }
    public string OverviewPeers { get => _overviewPeers; set => Set(ref _overviewPeers, value ?? ""); }
    public string OverviewToken { get => _overviewToken; set => Set(ref _overviewToken, (value ?? "").Trim()); }
    public int FinalTickSeconds { get => _finalTickSeconds; set => Set(ref _finalTickSeconds, Math.Clamp(value, 0, 120)); }
    public string FinalTickStyle { get => _finalTickStyle; set => Set(ref _finalTickStyle, value is "tick" or "heartbeat" or "both" ? value : "tick"); }
    public float FinalTickVolume { get => _finalTickVolume; set => Set(ref _finalTickVolume, Math.Clamp(value, 0f, 1f)); }

    public string CustomIncidentTypes { get => _customIncidentTypes; set => Set(ref _customIncidentTypes, value ?? ""); }
    public string SemesterEnd { get => _semesterEnd; set => Set(ref _semesterEnd, value ?? ""); }
    public bool AutoSemesterReport { get => _autoSemesterReport; set => Set(ref _autoSemesterReport, value); }
    public string LastSemesterReportKey { get => _lastSemesterReportKey; set => Set(ref _lastSemesterReportKey, value ?? ""); }
    public string SmtpHost { get => _smtpHost; set => Set(ref _smtpHost, (value ?? "").Trim()); }
    public int SmtpPort { get => _smtpPort; set => Set(ref _smtpPort, Math.Clamp(value, 1, 65535)); }
    public bool SmtpSsl { get => _smtpSsl; set => Set(ref _smtpSsl, value); }
    public string SmtpUser { get => _smtpUser; set => Set(ref _smtpUser, (value ?? "").Trim()); }
    public string SmtpPassword { get => _smtpPassword; set => Set(ref _smtpPassword, value ?? ""); }
    public string SmtpFrom { get => _smtpFrom; set => Set(ref _smtpFrom, (value ?? "").Trim()); }
    public string SmtpTo { get => _smtpTo; set => Set(ref _smtpTo, (value ?? "").Trim()); }

    private static string CleanColor(string? v)
    {
        v = (v ?? "").Trim();
        return System.Text.RegularExpressions.Regex.IsMatch(v, "^#[0-9a-fA-F]{6}$") ? v : "";
    }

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
