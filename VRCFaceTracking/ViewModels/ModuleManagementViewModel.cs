using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using VRCFaceTracking.Core.Contracts.Services;
using VRCFaceTracking.Core.Models;

namespace VRCFaceTracking.ViewModels;

public partial class ModuleManagementViewModel : ObservableRecipient
{
    private readonly IModuleDataService _moduleDataService;
    private readonly IModuleConfigurationService _moduleConfigurationService;

    private readonly Dictionary<Guid, int> _applied = new();

    public ObservableCollection<ModuleConfigEntry> Modules { get; } = new();

    public bool HasModules => Modules.Count > 0;

    [ObservableProperty] private bool _hasPendingChanges;

    public ModuleManagementViewModel(
        IModuleDataService moduleDataService,
        IModuleConfigurationService moduleConfigurationService)
    {
        _moduleDataService = moduleDataService;
        _moduleConfigurationService = moduleConfigurationService;
    }

    /// <summary>重新列出所有已安裝的模組（切換到此頁面時呼叫）。</summary>
    public async Task LoadAsync()
    {
        foreach (var m in Modules)
        {
            m.PropertyChanged -= ModuleOnPropertyChanged;
        }
        Modules.Clear();

        var previouslyApplied = new Dictionary<Guid, int>(_applied);
        _applied.Clear();

        foreach (var module in _moduleDataService.GetInstalledModules())
        {
            var entry = await _moduleConfigurationService.LoadModule(module.ModuleId);
            if (entry == null) continue;

            entry.PropertyChanged += ModuleOnPropertyChanged;
            // 已經載入過的模組保留「上次套用」的基準，才能正確顯示尚未套用的變更
            _applied[entry.Id] = previouslyApplied.TryGetValue(entry.Id, out var baseline) ? baseline : entry.Mode;
            Modules.Add(entry);
        }

        OnPropertyChanged(nameof(HasModules));
        RecomputePending();
    }

    public void MarkApplied()
    {
        foreach (var m in Modules)
        {
            _applied[m.Id] = m.Mode;
        }
        HasPendingChanges = false;
    }

    private void ModuleOnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModuleConfigEntry.Mode))
        {
            RecomputePending();
        }
    }

    private void RecomputePending()
    {
        HasPendingChanges = Modules.Any(m => !_applied.TryGetValue(m.Id, out var baseline) || baseline != m.Mode);
    }
}
