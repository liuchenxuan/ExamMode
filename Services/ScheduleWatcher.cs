using System.Collections.Specialized;
using System.ComponentModel;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared.Models.Profile;
using Microsoft.Extensions.Logging;

namespace ExamMode.Services;

/// <summary>
/// 事件驱动的课表联动：订阅 ClassIsland 的换课 / 调休 / 临时课表 / 覆盖课表 / 科目与课表集合变更事件，
/// 改课后经 50ms 去抖立即回调引擎重算，取代高频轮询。
/// </summary>
public sealed class ScheduleWatcher : IDisposable
{
    private static readonly HashSet<string> ProfileKeys = new(StringComparer.Ordinal)
    {
        nameof(Profile.TempClassPlanId),
        nameof(Profile.TempClassPlanSetupTime),
        nameof(Profile.OverlayClassPlanId),
        nameof(Profile.IsOverlayClassPlanEnabled),
        nameof(Profile.HasOverlayClassPlan),
        nameof(Profile.SelectedClassPlanGroupId),
        nameof(Profile.TempClassPlanGroupId),
        nameof(Profile.IsTempClassPlanGroupEnabled),
        nameof(Profile.TempClassPlanGroupType),
        nameof(Profile.OrderedSchedules),
        nameof(Profile.ClassPlans),
        nameof(Profile.Subjects),
        nameof(Profile.TimeLayouts)
    };

    private static readonly HashSet<string> SettingKeys = new(StringComparer.Ordinal)
    {
        "Enabled", "Keywords", "ExcludeKeywords", "MinDurationMinutes", "ActiveWeekdays",
        "SubjectAliases", "ManualExams", "SplitRules", "WeekParityMode", "WeekParitySource",
        "WeekParityBaseDate", "SemesterStart", "ArmMinutes", "ConflictMinGapMinutes"
    };

    private readonly ILessonsService _lessons;
    private readonly IProfileService _profile;
    private readonly SettingsStore _store;
    private readonly ILogger<ScheduleWatcher> _logger;
    private readonly object _gate = new();
    private readonly List<INotifyCollectionChanged> _collections = [];
    private ClassPlan? _watchedPlan;
    private Profile? _watchedProfile;
    private CancellationTokenSource? _debounce;
    private Action<string>? _onChanged;
    private bool _started;

    public int EventCount { get; private set; }
    public DateTime LastEventAt { get; private set; } = DateTime.MinValue;
    public string LastReason { get; private set; } = "";
    public bool IsSubscribed => _started;

    public ScheduleWatcher(ILessonsService lessons, IProfileService profile, SettingsStore store, ILogger<ScheduleWatcher> logger)
    {
        _lessons = lessons; _profile = profile; _store = store; _logger = logger;
    }

    public void Start(Action<string> onChanged)
    {
        lock (_gate)
        {
            if (_started) return;
            _started = true;
            _onChanged = onChanged;
        }
        try
        {
            _lessons.PropertyChanged += OnLessonsPropertyChanged;
            _lessons.CurrentTimeStateChanged += OnTimeStateChanged;
            _lessons.OnClass += OnLessonBoundary;
            _lessons.OnBreakingTime += OnLessonBoundary;
            _lessons.OnAfterSchool += OnLessonBoundary;
            _store.Settings.PropertyChanged += OnSettingsPropertyChanged;
            AttachProfile();
            AttachCurrentPlan(DateTime.Today);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "订阅 ClassIsland 课表事件时出现部分异常，将保留低频兜底同步"); }
    }

    public void RefreshPlanBinding(DateTime date) => AttachCurrentPlan(date);

    private void AttachProfile()
    {
        try
        {
            var p = _profile.Profile;
            if (ReferenceEquals(p, _watchedProfile)) return;
            if (_watchedProfile is not null) _watchedProfile.PropertyChanged -= OnProfilePropertyChanged;
            foreach (var c in _collections) c.CollectionChanged -= OnCollectionChanged;
            _collections.Clear();
            _watchedProfile = p;
            if (p is null) return;
            p.PropertyChanged += OnProfilePropertyChanged;
            foreach (var obj in new object?[] { p.OrderedSchedules, p.ClassPlans, p.Subjects, p.TimeLayouts })
            {
                if (obj is INotifyCollectionChanged ncc)
                {
                    ncc.CollectionChanged += OnCollectionChanged;
                    _collections.Add(ncc);
                }
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "绑定 Profile 事件失败"); }
    }

    private void AttachCurrentPlan(DateTime date)
    {
        try
        {
            var plan = _lessons.GetClassPlanByDate(date, out _);
            if (ReferenceEquals(plan, _watchedPlan)) return;
            if (_watchedPlan is not null)
            {
                _watchedPlan.ClassesChanged -= OnPlanClassesChanged;
                _watchedPlan.PropertyChanged -= OnPlanPropertyChanged;
            }
            _watchedPlan = plan;
            if (plan is not null)
            {
                plan.ClassesChanged += OnPlanClassesChanged;
                plan.PropertyChanged += OnPlanPropertyChanged;
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "绑定当日课表事件失败"); }
    }

    private void OnLessonsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "CurrentClassPlan" or "CurrentSelectedClassPlan" or "IsClassPlanLoaded")
            Raise("课表切换：" + e.PropertyName);
    }

    private void OnTimeStateChanged(object? sender, EventArgs e) => Raise("时间状态变化");
    private void OnLessonBoundary(object? sender, EventArgs e) => Raise("上下课边界");

    private void OnProfilePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null || ProfileKeys.Contains(e.PropertyName))
        {
            AttachProfile();
            Raise("档案/调课变更：" + (e.PropertyName ?? "Profile"));
        }
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Raise("课表/调休集合变更");
    private void OnPlanClassesChanged(object? sender, EventArgs e) => Raise("当日课程列表变更");
    private void OnPlanPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ClassPlan.TimeLayoutId) or nameof(ClassPlan.IsEnabled) or nameof(ClassPlan.IsOverlay))
            Raise("当日课表属性变更：" + e.PropertyName);
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not null && SettingKeys.Contains(e.PropertyName))
            Raise("排程设置变更：" + e.PropertyName);
    }

    private void Raise(string reason)
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            _debounce?.Cancel();
            cts = _debounce = new CancellationTokenSource();
        }
        _ = Task.Delay(50, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            EventCount++;
            LastEventAt = DateTime.Now;
            LastReason = reason;
            try { _onChanged?.Invoke(reason); }
            catch (Exception ex) { _logger.LogDebug(ex, "课表变更回调异常"); }
        }, TaskScheduler.Default);
    }

    public void Dispose()
    {
        lock (_gate) { _started = false; _debounce?.Cancel(); }
        try
        {
            _lessons.PropertyChanged -= OnLessonsPropertyChanged;
            _lessons.CurrentTimeStateChanged -= OnTimeStateChanged;
            _lessons.OnClass -= OnLessonBoundary;
            _lessons.OnBreakingTime -= OnLessonBoundary;
            _lessons.OnAfterSchool -= OnLessonBoundary;
            _store.Settings.PropertyChanged -= OnSettingsPropertyChanged;
            if (_watchedProfile is not null) _watchedProfile.PropertyChanged -= OnProfilePropertyChanged;
            foreach (var c in _collections) c.CollectionChanged -= OnCollectionChanged;
            if (_watchedPlan is not null)
            {
                _watchedPlan.ClassesChanged -= OnPlanClassesChanged;
                _watchedPlan.PropertyChanged -= OnPlanPropertyChanged;
            }
        }
        catch { /* ignored */ }
    }
}
