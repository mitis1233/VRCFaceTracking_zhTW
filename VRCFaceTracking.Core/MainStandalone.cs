using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using VRCFaceTracking.Core.Contracts.Services;
using VRCFaceTracking.Core.Library;
using VRCFaceTracking.Core.Params.Data;

[assembly: TypeForwardedTo(typeof(VRCFaceTracking.ExtTrackingModule))]
[assembly: TypeForwardedTo(typeof(VRCFaceTracking.ModuleMetadata))]
[assembly: TypeForwardedTo(typeof(ModuleState))]

namespace VRCFaceTracking.Core;

public class MainStandalone : IMainService
{
    private readonly ILogger<MainStandalone> _logger;
    private readonly ILibManager _libManager;
    private readonly UnifiedTrackingMutator _mutator;

    public Action<string, float> ParameterUpdate { get; set; } = (_, _) => { };

    public MainStandalone(
        ILogger<MainStandalone> logger,
        ILibManager libManager,
        UnifiedTrackingMutator mutator
        )
    {
        _logger = logger;
        _libManager = libManager;
        _mutator = mutator;
    }

    public async Task Teardown()
    {
        _logger.LogInformation("VRCFT 獨立版正在結束！");
        await _mutator.Save();

        await _libManager.TeardownAllModules();

        if (OperatingSystem.IsWindows())
        {
            _logger.LogDebug("正在重設計時器週期…");
            var timeEndRes = Utils.TimeEndPeriod(1);
            if (timeEndRes != 0)
            {
                _logger.LogWarning($"TimeEndPeriod 失敗，HRESULT：{timeEndRes}");
            }
        }

        _logger.LogDebug("關閉完成，等待結束…");
    }

    public Task InitializeAsync()
    {
        VRChat.EnsureVRCOSCDirectory();

        // Ensure OSC is enabled
        var isWindows = OperatingSystem.IsWindows();

        if (isWindows && VRChat.ForceEnableOsc()) // If osc was previously not enabled
        {
            _logger.LogWarning("VRCFT 偵測到 OSC 已被停用，並已自動啟用。");
            // If we were launched after VRChat
            if (VRChat.IsVrChatRunning())
                _logger.LogError(
                    "不過，此變更發生時 VRChat 正在執行。\n" +
                    "若參數沒有更新，請重新啟動 VRChat，或自行在虛擬化身的表情選單中手動啟用 OSC。");
        }

        _mutator.Load();

        if (isWindows)
        {
            Utils.TimeBeginPeriod(1);
        }

        return Task.CompletedTask;
    }
}
