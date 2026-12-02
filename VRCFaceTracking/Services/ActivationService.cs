using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Logging;

using VRCFaceTracking.Contracts.Services;
using VRCFaceTracking.Core.Contracts.Services;
using VRCFaceTracking.Core.Models;
using VRCFaceTracking.Core.Services;

namespace VRCFaceTracking.Services;

public class ActivationService(
    OscQueryService parameterOutputService,
    IMainService mainService,
    IModuleDataService moduleDataService,
    ModuleInstaller moduleInstaller,
    ILibManager libManager,
    ILogger<ActivationService> logger,
    OpenVRService openVrService)
    : IActivationService
{
    public async Task ActivateAsync(object activationArgs)
    {
        // Execute tasks before activation.
        await InitializeAsync();


        // Handle activation via ActivationHandlers.
        await HandleActivationAsync(activationArgs);


        // Execute tasks after activation.
        await StartupAsync();
    }

    private async Task HandleActivationAsync(object activationArgs)
    {
        
    }

    private async Task InitializeAsync()
    {

        await Task.CompletedTask;
    }

    private async Task StartupAsync()
    {
        var total = Stopwatch.StartNew();
        var step = Stopwatch.StartNew();

        logger.LogInformation("VRCFT 版本 {version} 正在初始化…", Assembly.GetExecutingAssembly().GetName().Version);

        // OpenVR 是原生函式庫初始化，SteamVR 沒開或正在啟動時可能卡很久。
        // 它跟 OSC / 模組啟動互不相依，所以丟到背景同時跑，不擋住模組。
        var openVrTask = Task.Run(() =>
        {
            logger.LogInformation("正在初始化 OpenVR…");
            if (!openVrService.Initialize())
            {
                logger.LogWarning("啟動時初始化 OpenVR 失敗，已略過。");
            }
        });

        logger.LogInformation("正在初始化 OSC…");
        await parameterOutputService.InitializeAsync();
        logger.LogInformation("[啟動計時] OSC 初始化完成，耗時 {ms} ms", step.ElapsedMilliseconds);

        step.Restart();
        logger.LogInformation("正在初始化主要服務…");
        await mainService.InitializeAsync();
        logger.LogInformation("[啟動計時] 主要服務初始化完成，耗時 {ms} ms", step.ElapsedMilliseconds);

        // 模組只依賴「本機已安裝」的內容，不必等網路。
        // 原本這裡會先連線到模組庫、必要時下載更新，之後才啟動模組，網路慢或不通時整個追蹤都跟著晚。
        step.Restart();
        logger.LogInformation("正在初始化模組…");
        await libManager.Initialize();
        logger.LogInformation("[啟動計時] 已送出模組啟動要求，耗時 {ms} ms（模組處理程序仍在各自初始化）", step.ElapsedMilliseconds);

        // 更新檢查放到背景。有更新時 InstallRemoteModule 本來就會自己重新初始化模組。
        _ = Task.Run(CheckModuleUpdatesAsync);

        try
        {
            await openVrTask;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "初始化 OpenVR 時發生例外，已略過。");
        }

        logger.LogInformation("[啟動計時] 啟動流程（不含背景更新檢查）共 {ms} ms", total.ElapsedMilliseconds);
    }

    private async Task CheckModuleUpdatesAsync()
    {
        try
        {
            var localModules = moduleDataService.GetInstalledModules()
                .Where(m => m.ModuleId != Guid.Empty)
                .ToList();

            // 沒有任何可更新的已安裝模組就不用連網（模組庫頁面自己會在需要時才載入清單）
            if (!localModules.Any(m => !m.IsLocal))
            {
                return;
            }

            logger.LogInformation("正在檢查已安裝模組的更新…");
            var step = Stopwatch.StartNew();
            var remoteModules = await moduleDataService.GetRemoteModules();
            logger.LogInformation("[啟動計時] 取得模組庫清單耗時 {ms} ms", step.ElapsedMilliseconds);

            var outdatedModules = remoteModules.Where(rm => localModules.Any(lm =>
            {
                if (rm.ModuleId != lm.ModuleId || lm.IsLocal)
                    return false;

                try
                {
                    var remoteVersion = new Version(rm.Version);
                    var localVersion = new Version(lm.Version);

                    return remoteVersion.CompareTo(localVersion) > 0;
                }
                catch
                {
                    // Fall back to just string matching
                    return string.CompareOrdinal(rm.Version, lm.Version) > 0;
                }
            })).ToList();

            foreach (var outdatedModule in outdatedModules)
            {
                logger.LogInformation($"正在更新 {outdatedModule.ModuleName}：{localModules.First(rm => rm.ModuleId == outdatedModule.ModuleId).Version} → {outdatedModule.Version}");
                await moduleInstaller.InstallRemoteModule(outdatedModule);
            }
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "檢查模組更新時發生例外，已略過。");
        }
    }
}
