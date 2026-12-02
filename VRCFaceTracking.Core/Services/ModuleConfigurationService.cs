using System.Collections.Concurrent;
using VRCFaceTracking.Core.Contracts.Services;
using VRCFaceTracking.Core.Models;

namespace VRCFaceTracking.Core.Services;

public class ModuleConfigurationService(ILocalSettingsService settingsService, IModuleDataService dataService) : IModuleConfigurationService
{
    // 啟動時模組初始化改在背景執行，會和 UI 的頁面同時呼叫 LoadModule，因此改用執行緒安全的快取，
    // 並用鎖確保同一個模組只會建立一個設定實例
    private readonly ConcurrentDictionary<Guid, ModuleConfigEntry> _cachedConfigs = new();
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    
    public Task SaveModule(ModuleConfigEntry module) =>
        settingsService.Save(module, Prefix(module.Id));

    public async Task<ModuleConfigEntry?> LoadModule(Guid id)
    {
        if (_cachedConfigs.TryGetValue(id, out var cachedConfig)) return cachedConfig;

        await _loadLock.WaitAsync();
        try
        {
            if (_cachedConfigs.TryGetValue(id, out cachedConfig)) return cachedConfig;

            var module = dataService.GetInstalledModules().FirstOrDefault(x => x.ModuleId == id);
            if (module == null) return null;

            var newConfig = new ModuleConfigEntry(module, this);
            await settingsService.Load(newConfig, Prefix(id));

            // 快取同一個實例，讓「模組設定」「模組管理」與載入流程共用，避免互相以舊值覆蓋設定
            _cachedConfigs[id] = newConfig;
            return newConfig;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    private static string Prefix(Guid id) => $"Module:{id}:";
}
