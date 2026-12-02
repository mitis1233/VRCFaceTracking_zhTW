namespace VRCFaceTracking.Core.Models;

/// <summary>
/// 模組管理頁面中，每個模組的啟用模式。
/// </summary>
public enum ModuleMode
{
    /// <summary>自動：有使用到才使用，沒使用到就不使用（原本的行為）。</summary>
    Auto = 0,
    /// <summary>關閉：不論有沒有使用到，都不載入。</summary>
    Disabled = 1,
    /// <summary>強制開啟：不論有沒有被其他模組使用，都載入並初始化。</summary>
    ForceEnabled = 2
}
