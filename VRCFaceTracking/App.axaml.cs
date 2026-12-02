using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.Logging;
using Avalonia.Data.Core.Plugins;
using CommunityToolkit.Mvvm.DependencyInjection;
using FluentAvalonia.Styling;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using VRCFaceTracking.Contracts.Services;
using VRCFaceTracking.Core.Contracts.Services;
using VRCFaceTracking.Core.Services;
using VRCFaceTracking.Views;

namespace VRCFaceTracking
{
    public partial class App : Application
    {
        private ILogger? _logger;

        public static MainWindow? MainWindow { get; private set; }
        private IHost? _host;

        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);

            // gsettings breaks gamescope on linux and system theme is unreliable on plasma anyways
            if (!OperatingSystem.IsLinux())
            {
                var faTheme = Styles.OfType<FluentAvaloniaTheme>().FirstOrDefault();
                if (faTheme is not null)
                    faTheme.PreferSystemTheme = true;
            }

#if DEBUG
            var loggerFactory = LoggerFactory.Create(b => b
                .SetMinimumLevel(LogLevel.Information)
                .AddConsole());

            this.AttachDeveloperTools(o =>
            {
                o.AddMicrosoftLoggerObservable(loggerFactory);
            });

            _logger = loggerFactory.CreateLogger("App");
#endif
        }

        public override void OnFrameworkInitializationCompleted()
        {
            // Remove duplicate Avalonia/CommunityToolkit data validation
            BindingPlugins.DataValidators.RemoveAt(0);

            _host = Host.CreateDefaultBuilder()
                // 不需要監看 appsettings.json 的變更，省下檔案監看器的建立
                .ConfigureHostConfiguration(config => config.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["hostBuilder:reloadConfigOnChange"] = "false" }))
                .ConfigureServices((_, services) =>services.AddCommonServices())
                .Build();
            Ioc.Default.ConfigureServices(_host.Services);

            // 重設檔必須在任何設定被讀取之前處理（包含下面建立視窗時的背景讀取）
            HandleResetFile();

            // 趁 UI 執行緒在載入 XAML 的時候，把不含 UI 物件的重量級初始化先在背景跑完
            _ = Task.Run(WarmUp);

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                MainWindow = new MainWindow();
                desktop.MainWindow = MainWindow;
                desktop.Exit += (_, _) =>
                {
                    Task.Run(async () =>
                    {
                        await Ioc.Default.GetRequiredService<IMainService>().Teardown();
                        await _host.StopAsync();
                    }).GetAwaiter().GetResult();
                };
            }

            // 設定檔已在 MainWindow 建構時於背景開始讀取，這裡只是等結果並套用視窗大小
            MainWindow?.ApplySavedSize();

            StartBackend();

            base.OnFrameworkInitializationCompleted();
        }

        /// <summary>
        /// 背景預熱：只做「不碰 UI 物件」的初始化，UI 執行緒之後第一次用到時就是現成的。
        /// </summary>
        private static void WarmUp()
        {
            try
            {
                // UnifiedTracking 的靜態欄位會一次建立所有輸出參數（數百個物件），冷啟動時相當耗時
                RuntimeHelpers.RunClassConstructor(typeof(UnifiedTracking).TypeHandle);

                // 首頁會用到的 OSC 服務相依鏈（參數送出、變異器、接收服務…），不含任何 UI 物件
                Ioc.Default.GetRequiredService<OscQueryService>();
            }
            catch
            {
                // 預熱失敗不影響功能，UI 執行緒第一次用到時會再正常建立並丟出真正的例外
            }
        }

        /// <summary>
        /// 後端啟動流程全部在背景執行，不再佔用 UI 執行緒，視窗可以先顯示出來。
        /// </summary>
        private void StartBackend()
        {
            var startupLogger = Ioc.Default.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
            var host = _host!;

            _ = Task.Run(async () =>
            {
                try
                {
                    var sw = Stopwatch.StartNew();

                    // 清掉舊的執行個體與殘留的模組處理程序。
                    // 這一步必須在綁定連接埠、啟動模組處理程序「之前」完成（否則會殺到新啟動的模組），
                    // 但不需要卡住視窗顯示，所以放在背景，並且一次處理兩種名稱。
                    Core.Utils.KillAllProcessesOfNames("VRCFaceTracking", "VRCFaceTracking.ModuleProcess");
                    startupLogger.LogInformation("[啟動計時] 清理舊處理程序耗時 {ms} ms", sw.ElapsedMilliseconds);

                    var hostTask = host.StartAsync();
                    await Ioc.Default.GetRequiredService<IActivationService>().ActivateAsync(null);
                    await hostTask;
                }
                catch (Exception ex)
                {
                    // 以前這裡是沒人接的 Task，失敗會完全無聲
                    startupLogger.LogError(ex, "啟動流程發生未預期的錯誤");
                }
            });
        }

        private void HandleResetFile()
        {
            var resetFile = Path.Combine(VRCFaceTracking.Core.Utils.PersistentDataDirectory, "reset");
            if (!File.Exists(resetFile)) return;

            try
            {
                foreach (var file in Directory.EnumerateFiles(
                             VRCFaceTracking.Core.Utils.PersistentDataDirectory, "*", SearchOption.AllDirectories))
                {
                    File.Delete(file);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "重設時清理資料夾失敗");
            }
            finally
            {
                try { File.Delete(resetFile); }
                catch {}
            }
        }
    }
}
