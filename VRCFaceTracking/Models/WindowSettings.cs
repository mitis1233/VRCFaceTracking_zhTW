using CommunityToolkit.Mvvm.ComponentModel;
using VRCFaceTracking.Core.Contracts.Services;

namespace VRCFaceTracking.Models;

/// <summary>
/// 視窗大小設定。
/// 「記住視窗大小」開啟時，關閉程式會把目前視窗大小存起來，下次啟動直接還原；
/// 關閉時每次啟動都使用初始大小。
/// </summary>
public partial class WindowSettings : ObservableObject
{
    private readonly ILocalSettingsService _localSettingsService;

    /// <summary>是否記住視窗大小</summary>
    [ObservableProperty]
    [property: SavedSetting("WindowRememberSize", false)]
    private bool _rememberSize;

    /// <summary>上次記住的視窗寬度（0 代表尚未記錄）</summary>
    [ObservableProperty]
    [property: SavedSetting("WindowSavedWidth", 0.0)]
    private double _savedWidth;

    /// <summary>上次記住的視窗高度（0 代表尚未記錄）</summary>
    [ObservableProperty]
    [property: SavedSetting("WindowSavedHeight", 0.0)]
    private double _savedHeight;

    /// <summary>是否在啟動時最小化視窗</summary>
    [ObservableProperty]
    [property: SavedSetting("WindowStartMinimized", false)]
    private bool _startMinimized;

    public WindowSettings(ILocalSettingsService localSettingsService)
    {
        _localSettingsService = localSettingsService;
    }

    public Task LoadAsync() => _localSettingsService.Load(this);

    public Task SaveAsync() => _localSettingsService.Save(this);
}
