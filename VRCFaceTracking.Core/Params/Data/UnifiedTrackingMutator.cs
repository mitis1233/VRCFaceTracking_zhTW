using System.Collections.ObjectModel;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using VRCFaceTracking.Core.Contracts.Services;
using VRCFaceTracking.Core.Params.Data.Mutation;

namespace VRCFaceTracking.Core.Params.Data;

/// <summary>
/// Container of all functions and structures retaining to mutating the incoming Expression Data to be usable for output parameters.
/// </summary>
public partial class UnifiedTrackingMutator : ObservableObject
{
    [ObservableProperty]
    [property: SavedSetting("MutatorEnabled", true)]
    private bool _enabled;

    private readonly ILogger<UnifiedTrackingMutator> _logger;
    private readonly ILocalSettingsService _localSettingsService;
    private readonly object _mutationsLock = new();
    private UnifiedTrackingData _inputBuffer;
    public ObservableCollection<TrackingMutation> _mutations = new();

    public UnifiedTrackingMutator(ILogger<UnifiedTrackingMutator> logger, ILocalSettingsService localSettingsService)
    {
        UnifiedTracking.Mutator = this;
        _logger = logger;
        _localSettingsService = localSettingsService;
            
        Enabled = false;
        _inputBuffer = new UnifiedTrackingData();
    }

    /// <summary>
    /// Takes in the latest base expression Weight data from modules and mutates into the Weight data for output parameters.
    /// </summary>
    /// <returns> Mutated Expression Data. </returns>
    public UnifiedTrackingData MutateData(UnifiedTrackingData input)
    {
        if (!Enabled)
        {
            return input;
        }

        _inputBuffer.CopyPropertiesOf(input);

        lock (_mutationsLock)
        {
            // 索引迴圈：避免每幀為 LINQ Where 與集合列舉器配置物件（語意不變，仍在鎖內依序執行）。
            for (var i = 0; i < _mutations.Count; i++)
            {
                var mutator = _mutations[i];
                if (mutator.IsActive)
                {
                    mutator.MutateData(ref _inputBuffer);
                }
            }
        }

        return _inputBuffer;
    }

    public async Task Save()
    {
        _logger.LogDebug("正在儲存變異器設定…");
        await _localSettingsService.Save(this);

        // This is cringe but since the collection can change mid-save, we'll just make a quick copy of em
        List<TrackingMutation> mutationsToSave;
        lock (_mutationsLock)
        {
            mutationsToSave = _mutations.ToList();
        }

        foreach (var mutation in mutationsToSave)
        {
            _logger.LogInformation($"正在儲存 {mutation.Name} 資料。");
            await _localSettingsService.SaveSettingAsync(mutation.Name, mutation, true);
        }

        _logger.LogDebug("變異器資料已儲存。");
    }

    public void Initialize()
    {
        // Try to load config and propogate data into Unified if they exist.
        _logger.LogDebug("正在初始化變異器…");
        lock (_mutationsLock)
        {
            foreach (var mutation in _mutations)
            {
                _logger.LogInformation($"正在初始化 {mutation.Name}");
                mutation.Initialize(UnifiedTracking.Data);
            }
        }

        _logger.LogDebug("變異器初始化成功。");
    }
    
    private async void CreateMutation(TrackingMutation mutation) 
    {
        try
        {
            _logger.LogInformation($"正在載入 {mutation.Name}");

            Type mutationType = mutation.GetType();

            MethodInfo readSettingMethod = typeof(ILocalSettingsService)
                .GetMethod("ReadSettingAsync")
                .MakeGenericMethod(mutationType);

            var task = (Task)readSettingMethod.Invoke(_localSettingsService, new object[] { mutation.Name, mutation, true });
            await task.ConfigureAwait(false);

            PropertyInfo resultProperty = task.GetType().GetProperty("Result");
            var typedMutation = resultProperty.GetValue(task);

            mutation = (TrackingMutation)typedMutation;

            mutation.Logger = _logger;
            mutation.LocalSettingsService =  _localSettingsService;
            mutation.CreateProperties();
            lock (_mutationsLock) _mutations.Add(mutation);
        }
        catch (Exception ex)
        {
            _logger.LogError($"正在建立新的變異器資料。{ex.Message}");
            mutation.Logger = _logger;
            mutation.LocalSettingsService =  _localSettingsService;
            mutation.CreateProperties();
            lock (_mutationsLock) _mutations.Add(mutation);
        }
    }

    public async void Load()
    {
        // Try to load config and propogate data into Unified if they exist.
        _logger.LogDebug("正在載入變異器資料…");
        var mutations = TrackingMutation.GetImplementingMutations(true);
        await _localSettingsService.Load(this);

        lock (_mutationsLock)
        {
            foreach (var mutation in mutations)
            {
                CreateMutation(mutation);
            }
        }

        _logger.LogDebug("變異器資料已載入。");
        Initialize();
    }
}