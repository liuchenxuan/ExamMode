using ClassIsland.Core;
using ClassIsland.Core.Abstractions;
using ClassIsland.Core.Abstractions.Services.NotificationProviders;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Extensions.Registry;
using ExamMode.Services;
using ExamMode.Views;
using ClassIsland.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ExamMode;

[PluginEntrance]
public sealed class Plugin : PluginBase
{
    public override void Initialize(HostBuilderContext context, IServiceCollection services)
    {
        StartupTimings.Mark("插件初始化开始");
        Directory.CreateDirectory(PluginConfigFolder);
        CrashReporter.Install(PluginConfigFolder, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        services.AddSingleton(sp => new SettingsStore(PluginConfigFolder, sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SettingsStore>>()));
        services.AddSingleton(sp => { var st = sp.GetRequiredService<SettingsStore>().Settings; V14Audio.Settings = st; return st; });
        services.AddSingleton<ExamJournal>();
        services.AddSingleton<AuditLog>();
        services.AddSingleton<SystemGuards>();
        services.AddSingleton<UpdateChecker>();
        services.AddSingleton<ExamEvents>();
        services.AddSingleton<IExamModeApi>(sp => sp.GetRequiredService<ExamEvents>());
        services.AddSingleton<ExamScanner>();
        services.AddSingleton<ScheduleWatcher>();
        services.AddSingleton<OverviewHub>();
        services.AddSingleton<SemesterReportService>();
        services.AddSingleton<SelfCheck>();
        services.AddSingleton<BellService>();
        AddSharedNotificationProvider<ExamNotificationProvider>(services);
        services.AddSingleton<IExamNotifier>(sp => sp.GetRequiredService<ExamNotificationProvider>());
        services.AddSingleton<ExamWebServer>();
        services.AddSingleton<ExamEngine>();
        services.AddHostedService(sp => sp.GetRequiredService<ExamEngine>());
        services.AddSingleton<ExamDndConsumer>();
        services.AddHostedService(sp => sp.GetRequiredService<ExamDndConsumer>());
        services.AddSettingsPage<ExamSettingsPage>();
        StartupTimings.Mark("服务注册完成");
        AppBase.Current.AppStopping += (_, _) =>
        {
            if (IAppHost.Host?.Services.GetService(typeof(SettingsStore)) is SettingsStore store) store.Flush();
        };
    }

    private static void AddSharedNotificationProvider<T>(IServiceCollection services) where T : NotificationProviderBase
    {
        services.AddNotificationProvider<T>();
        for (var i = services.Count - 1; i >= 0; i--)
        {
            var d = services[i];
            if (d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(T)) services.RemoveAt(i);
        }
        services.AddSingleton<T>();
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<T>());
    }
}
