using CommunityToolkit.Mvvm.ComponentModel;
using VRCFaceTracking.Core.Contracts;
using VRCFaceTracking.Core.Models;
using VRCFaceTracking.Models;
using VRCFaceTracking.Services;

namespace VRCFaceTracking.ViewModels;

public partial class SettingsViewModel : ObservableRecipient
{
    [ObservableProperty] private List<GithubContributor> _contributors = [];

    public IOscTarget OscTarget { get; }
    public OscPassthroughSettings OscPassthrough { get; }
    public RiskySettingsViewModel RiskySettings { get; }
    public WindowSettings WindowSettings { get; }

    private readonly OpenVRService _openVRService;

    public bool AutoStart
    {
        get => _openVRService.AutoStart;
        set
        {
            _openVRService.AutoStart = value;
            OnPropertyChanged();
        }
    }

    public bool IsOpenVREnabled => _openVRService.IsInitialized;

    public SettingsViewModel(
        GithubService githubService,
        OpenVRService openVRService,
        IOscTarget oscTarget,
        OscPassthroughSettings oscPassthrough,
        RiskySettingsViewModel riskySettingsViewModel,
        WindowSettings windowSettings)
    {
        _openVRService = openVRService;
        OscTarget = oscTarget;
        OscPassthrough = oscPassthrough;
        RiskySettings = riskySettingsViewModel;
        WindowSettings = windowSettings;

        // OpenVR 初始化是原生呼叫，SteamVR 沒開時可能卡很久；放到背景，避免開設定頁時凍結 UI
        if (!_openVRService.IsInitialized)
        {
            _ = Task.Run(() =>
            {
                try { _openVRService.InitIfNotAlready(); }
                catch { }

                // 結果出來後通知畫面更新「SteamVR 相關設定」是否可用
                Avalonia.Threading.Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(IsOpenVREnabled)));
            });
        }
        LoadContributors(githubService);
    }

    private async void LoadContributors(GithubService githubService)
    {
        try
        {
            Contributors = await githubService.GetContributors("benaclejames/VRCFaceTracking");
        }
        catch
        {
        }
    }
}
