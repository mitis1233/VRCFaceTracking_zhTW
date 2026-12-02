using System.ComponentModel.DataAnnotations;
using CommunityToolkit.Mvvm.ComponentModel;
using VRCFaceTracking.Core.Contracts;
using VRCFaceTracking.Core.Contracts.Services;
using VRCFaceTracking.Core.Validation;

namespace VRCFaceTracking.Core.Models;

public partial class OscTarget : ObservableValidator, IOscTarget
{
    [ObservableProperty] private bool _isConnected;

    [ObservableProperty]
    [Range(1, 25535)]
    [property: SavedSetting("OSCInPort", 9001)]
    private int _inPort;

    [ObservableProperty]
    [Range(1, 25535)]
    [property: SavedSetting("OSCOutPort", 9000)]
    private int _outPort;

    [ObservableProperty]
    [ValidIpAddress]
    [property: SavedSetting("OSCAddress", "127.0.0.1")]
    private string _destinationAddress;

    public OscTarget(ILocalSettingsService localSettingsService)
    {
        PropertyChanged += (_, args) =>
        {
            // IsConnected 只是執行期狀態，不是儲存的設定；連線狀態每變一次就整組重存沒有意義
            if (args.PropertyName == nameof(IsConnected))
            {
                return;
            }

            localSettingsService.Save(this);
        };
    }
}
