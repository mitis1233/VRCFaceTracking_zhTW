using CommunityToolkit.Mvvm.ComponentModel;
using VRCFaceTracking.Core.Contracts.Services;

namespace VRCFaceTracking.Core.Models;

public partial class ModuleConfigEntry : ObservableObject
{
    private readonly IModuleConfigurationService? _configService;

    public Guid Id { get; init; }
    public string ModuleName { get; init; } = string.Empty;
    public string AuthorName { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;

    [ObservableProperty]
    [property: SavedSetting("Priority", 0)]
    private int _priority;  //TODO: Deal with the mess that is the current system for module initialization
    
    [ObservableProperty]
    [property: SavedSetting("EyesEnabled", true)]
    private bool _eyesEnabled;

    [ObservableProperty]
    [property: SavedSetting("ExpressionEnabled", true)]
    private bool _expressionEnabled;

    // 模組啟用模式（0=自動、1=關閉、2=強制開啟），以整數儲存以相容設定檔讀寫
    [ObservableProperty]
    [property: SavedSetting("Mode", 0)]
    private int _mode;

    public ModuleMode ModeValue => Enum.IsDefined(typeof(ModuleMode), _mode) ? (ModuleMode)_mode : ModuleMode.Auto;

    public ModuleConfigEntry(
        TrackingModuleMetadata module,
        IModuleConfigurationService configService)
    {
        _configService = configService;
        Id = module.ModuleId;
        ModuleName = module.ModuleName;
        AuthorName = module.AuthorName;
        Version = module.Version;
    }

    partial void OnModeChanged(int value) => _ = Persist();
    partial void OnEyesEnabledChanged(bool value) => _ = Persist();
    partial void OnExpressionEnabledChanged(bool value) => _ = Persist();

    private Task Persist() =>
        _configService?.SaveModule(this) ?? Task.CompletedTask;
}
