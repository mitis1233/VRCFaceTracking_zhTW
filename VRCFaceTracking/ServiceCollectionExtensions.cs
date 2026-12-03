using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VRCFaceTracking.Contracts.Services;
using VRCFaceTracking.Core;
using VRCFaceTracking.Core.Contracts.Services;
using VRCFaceTracking.Core.Services;
using VRCFaceTracking.Services;
using VRCFaceTracking.Models;
using VRCFaceTracking.Services.Logging;
using VRCFaceTracking.ViewModels;

namespace VRCFaceTracking;

public static class ServiceCollectionExtensions
{
    public static void AddCommonServices(this IServiceCollection services)
    {
        Core.ServiceCollectionExtensions.AddCommonServices(services);

        var logBuffer = new LogBufferProvider();
        services.AddSingleton(logBuffer);
        services.AddLogging(logging =>
        {
            logging.ClearProviders();

            logging.SetMinimumLevel(LogLevel.Debug);
#if DEBUG
            // WinExe 沒有主控台，Release 版加 Console / Debug 日誌只會在每行日誌（啟動時有上百行）白白多一次同步輸出
            logging.AddConsole();
            logging.AddDebug();
#endif
            logging.AddProvider(new OutputPageLogProvider());
            logging.AddProvider(new LogFileProvider());
            logging.AddProvider(logBuffer);
            logging.AddSentry(o =>
            {
                o.Dsn = VrcftSentry.Dsn;
                o.MinimumBreadcrumbLevel = LogLevel.Error;
                o.MinimumEventLevel = LogLevel.Critical;
                o.MaxBreadcrumbs = 50;
            });

            logging.AddFilter<OutputPageLogProvider>(null, LogLevel.Information);
        });

        services.AddTransient<GithubService>();
        services.AddTransient<IFileService, FileService>();
        services.AddSingleton<ILocalSettingsService, LocalSettingsService>();
        services.AddSingleton<IDispatcherService, DispatcherService>();
        services.AddTransient<IIdentityService, IdentityService>();
        
        services.AddSingleton<IActivationService, ActivationService>();
        services.AddSingleton<OpenVRService>();
        services.AddSingleton<WindowSettings>();
        services.AddSingleton<IModuleDataService, ModuleDataService>();

        services.AddSingleton<MainViewModel>();
        services.AddSingleton<OutputViewModel>();
        services.AddSingleton<ModuleRegistryViewModel>();
        services.AddSingleton<MutatorViewModel>();
        services.AddSingleton<RiskySettingsViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<ModuleConfigViewModel>();
        services.AddSingleton<ModuleManagementViewModel>();

        services.AddTransient<ParameterViewModel>();
        services.AddTransient<ParametersViewModel>(); 
    }
}