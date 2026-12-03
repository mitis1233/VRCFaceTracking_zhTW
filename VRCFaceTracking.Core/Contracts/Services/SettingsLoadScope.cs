namespace VRCFaceTracking.Core.Contracts.Services;

/// <summary>
/// 標記目前執行緒正在把設定檔的值套用到物件上，讓物件的 PropertyChanged 不要在載入中途把半成品寫回設定檔。
/// </summary>
public static class SettingsLoadScope
{
    [ThreadStatic] private static int _depth;

    public static bool IsLoading => _depth > 0;

    public static IDisposable Begin()
    {
        _depth++;
        return new Scope();
    }

    private sealed class Scope : IDisposable
    {
        public void Dispose() => _depth--;
    }
}
