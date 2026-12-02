using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using VRCFaceTracking.Core.Contracts.Services;
using VRCFaceTracking.Core.Sandboxing;
using VRCFaceTracking.Core.Services;

namespace VRCFaceTracking.Core.Library;

public partial class UnifiedLibManager : ILibManager
{
    private readonly ILogger<UnifiedLibManager> _logger;
    private readonly ILogger _moduleLogger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IDispatcherService _dispatcherService;
    private readonly IModuleDataService _moduleDataService;
    private readonly IModuleConfigurationService _moduleConfigurationService;
    private readonly SendCoordinator _sendCoordinator;

    public ObservableCollection<ModuleMetadataInternal> LoadedModulesMetadata { get; set; }

    public static ModuleState EyeStatus { get; private set; }
    public static ModuleState ExpressionStatus { get; private set; }

    // Sandbox stuff
    private readonly string _sandboxProcessPath;
    private readonly List<ModuleRuntimeInfo> AvailableSandboxModules = new();
    private readonly List<ModuleRuntimeInfo> _moduleThreads = new();
    private static VrcftSandboxServer _sandboxServer;

    private bool _isInitializing;
    private int _pendingInits;

    private static readonly ModuleMetadataInternal InitializingPlaceholder =
        new() { Active = false, Name = "正在初始化模組…" };

    private static readonly ModuleMetadataInternal NoModulesPlaceholder =
        new() { Active = false, Name = "尚未載入任何模組" };

    public UnifiedLibManager(ILoggerFactory factory, IDispatcherService dispatcherService, IModuleDataService moduleDataService, IModuleConfigurationService moduleConfigurationService, SendCoordinator sendCoordinator)
    {
        _loggerFactory = factory;
        _logger = factory.CreateLogger<UnifiedLibManager>();
        _moduleLogger = factory.CreateLogger("\0VRCFT\0");
        _dispatcherService = dispatcherService;
        _moduleDataService = moduleDataService;
        _moduleConfigurationService = moduleConfigurationService;
        _sendCoordinator = sendCoordinator;

        LoadedModulesMetadata = new ObservableCollection<ModuleMetadataInternal>();
        _sandboxProcessPath = Path.GetFullPath(RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "VRCFaceTracking.ModuleProcess.exe" : "VRCFaceTracking.ModuleProcess");
        if ( !File.Exists(_sandboxProcessPath) )
        {
            // @TODO: Better error handling
            throw new FileNotFoundException($"Failed to find sandbox process at \"{_sandboxProcessPath}\"!");
        }

        // @TODO: Kill any lingering sub-modules to eliminate any conflicts
    }

    public async Task Initialize()
    {
        _isInitializing = true;
        _pendingInits = 0;
        RefreshLoadedModulesUi();

        // Spawn sandbox server if it's null
        if (_sandboxServer == null )
        {
            // @TODO: Figure out an elegant way to ask the GUI for the ports the user assigned to the OSCTarget.
            var reservedPorts = new[] { 9000, 9001 };
            _sandboxServer = new VrcftSandboxServer(_loggerFactory, reservedPorts);
            _sandboxServer.OnPacketReceived += OnSandboxPacketReceived;
        }

        _logger.LogInformation("開始追蹤初始化");

        await TeardownAllModules();

        var modules = _moduleDataService.GetInstalledModules().Concat(_moduleDataService.GetLegacyModules());

        AvailableSandboxModules.Clear();
        await InitialiseSandboxesBase(modules);

        _pendingInits = AvailableSandboxModules.Count;

        if (_pendingInits > 0)
        {
            _logger.LogDebug("正在初始化所要求的執行環境…");
            return;
        }

        _isInitializing = false;
        _logger.LogWarning("尚未載入任何模組。");
        RefreshLoadedModulesUi();
    }

    private void RefreshLoadedModulesUi()
    {
        _dispatcherService.Run(() =>
        {
            LoadedModulesMetadata.Clear();

            foreach (var module in AvailableSandboxModules)
            {
                if (module.ModuleInformation?.Active == true)
                {
                    LoadedModulesMetadata.Add(module.ModuleInformation);
                }
            }

            if (LoadedModulesMetadata.Count > 0)
            {
                return;
            }

            LoadedModulesMetadata.Add(_isInitializing ? InitializingPlaceholder : NoModulesPlaceholder);
        });
    }

    // Signal all active modules to gracefully shut down their respective runtimes.
    public async Task TeardownAllModules()
    {
        _logger.LogInformation("正在關閉所有模組…");

        foreach (var module in _moduleThreads)
        {
            await TryTeardownModule(module);
        }
        _moduleThreads.Clear();

        foreach (var module in AvailableSandboxModules)
        {
            await TryTeardownModule(module);
        }
        AvailableSandboxModules.Clear();

        EyeStatus = ModuleState.Uninitialized;
        ExpressionStatus = ModuleState.Uninitialized;

        _pendingInits = 0;
        if (!_isInitializing)
        {
            RefreshLoadedModulesUi();
        }
    }

    private async Task TryTeardownModule(ModuleRuntimeInfo module)
    {
        if (module == null || (module.Process?.HasExited ?? true))
        {
            return;
        }

        var success = false;
        try
        {
            success = await TeardownModuleSandboxed(module);
        }
        finally
        {
            if (!success)
            {
                var moduleName = module.ModuleInformation?.Name ?? module.ModuleClassName ?? "Unknown";
                _logger.LogWarning($"模組 {moduleName} 無法關閉，正在強制終止其執行緒。");
                module.UpdateThread?.Interrupt();
            }
        }
    }
}
