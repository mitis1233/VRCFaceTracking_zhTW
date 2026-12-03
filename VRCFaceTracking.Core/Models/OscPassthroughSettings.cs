using CommunityToolkit.Mvvm.ComponentModel;
using VRCFaceTracking.Core.Contracts.Services;

namespace VRCFaceTracking.Core.Models;

/// <summary>
/// 「直輸模式」設定。
/// 其他軟體把 OSC 資料送到本軟體的「直輸接收連接埠」，本軟體再原封不動轉送到「直輸輸出連接埠」，
/// 這樣就不需要兩套軟體同時去搶 VRChat 的連接埠。
/// 臉追 / 眼追可以分開控制：開啟轉發的那一類，本軟體自己的同類資料會暫停輸出，避免兩邊的數值互相打架。
/// </summary>
public partial class OscPassthroughSettings : ObservableObject
{
    private readonly ILocalSettingsService _localSettingsService;
    private volatile bool _isLoading;

    /// <summary>直輸模式總開關</summary>
    [ObservableProperty]
    [property: SavedSetting("OSCPassthroughEnabled", false)]
    private bool _enabled;

    /// <summary>直輸接收連接埠（其他軟體要把資料送到這個連接埠）</summary>
    [ObservableProperty]
    [property: SavedSetting("OSCPassthroughInPort", 9002)]
    private int _inPort;

    /// <summary>直輸輸出目標 IP</summary>
    [ObservableProperty]
    [property: SavedSetting("OSCPassthroughAddress", "127.0.0.1")]
    private string _destinationAddress = "127.0.0.1";

    /// <summary>直輸輸出連接埠（通常是 VRChat 的 9000）</summary>
    [ObservableProperty]
    [property: SavedSetting("OSCPassthroughOutPort", 9000)]
    private int _outPort;

    /// <summary>轉發其他軟體的臉追資料（開啟時，本軟體自己的臉追資料不再輸出）</summary>
    [ObservableProperty]
    [property: SavedSetting("OSCPassthroughFace", true)]
    private bool _forwardFace = true;

    /// <summary>轉發其他軟體的眼追資料（開啟時，本軟體自己的眼追資料不再輸出）</summary>
    [ObservableProperty]
    [property: SavedSetting("OSCPassthroughEye", true)]
    private bool _forwardEye = true;

    /// <summary>目前是否真的有「眼追」資料輸入並被轉發中（不會儲存）</summary>
    [ObservableProperty]
    private bool _isEyeActive;

    /// <summary>目前是否真的有「臉追」資料輸入並被轉發中（不會儲存）</summary>
    [ObservableProperty]
    private bool _isFaceActive;

    /// <summary>直輸目前是否有任何資料被轉發中；沒有資料輸入時視同未啟用（不會儲存）</summary>
    [ObservableProperty]
    private bool _isActive;

    /// <summary>
    /// 設定頁的「直輸模式」區塊目前是否展開（不會儲存）。
    /// 收闔時服務不會組狀態文字，節省效能；展開時才即時更新，方便除錯。
    /// </summary>
    [ObservableProperty]
    private bool _isStatusExpanded;

    /// <summary>給使用者看的狀態文字（不會儲存）</summary>
    [ObservableProperty]
    private string _status = "未啟用";

    public OscPassthroughSettings(ILocalSettingsService localSettingsService)
    {
        _localSettingsService = localSettingsService;

        PropertyChanged += (_, args) =>
        {
            // 載入中、以及純執行期狀態的變更都不需要寫回設定檔
            if (_isLoading || args.PropertyName is nameof(IsActive) or nameof(IsEyeActive) or nameof(IsFaceActive) or nameof(Status) or nameof(IsStatusExpanded))
            {
                return;
            }

            _ = _localSettingsService.Save(this);
        };
    }

    /// <summary>
    /// 從設定檔載入。載入期間不會觸發儲存，避免尚未讀到的欄位被預設值覆蓋。
    /// </summary>
    public async Task LoadAsync()
    {
        _isLoading = true;
        try
        {
            await _localSettingsService.Load(this);

            // 載入完成後，通知監聽者（服務）依實際設定重新套用。
            // 這行必須在 _isLoading 還是 true 的時候送出：否則建構子裡的 PropertyChanged 處理會把
            // 「屬性名稱為空字串」當成一般變更，每次啟動都把所有直輸設定重新寫回檔案一輪。
            OnPropertyChanged(string.Empty);
        }
        finally
        {
            _isLoading = false;
        }
    }
}
