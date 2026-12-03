using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using VRCFaceTracking.Core.Contracts.Services;
using VRCFaceTracking.Core.Helpers;
using VRCFaceTracking.Helpers;
using VRCFaceTracking.Models;

namespace VRCFaceTracking.Services;

public class LocalSettingsService : ILocalSettingsService
{
    private const string _defaultApplicationDataFolder = "VRCFaceTracking/ApplicationData";
    private const string _defaultLocalSettingsFile = "LocalSettings.json";

    private readonly IFileService _fileService;
    private readonly LocalSettingsOptions _options;
    private readonly ILogger<LocalSettingsService> _logger;
    
    private readonly string _localApplicationData = Core.Utils.PersistentDataDirectory;
    private readonly string _applicationDataFolder;
    private readonly string _localSettingsFile;

    private IDictionary<string, object> _settings;

    private volatile bool _isInitialized;

    // 啟動時會有多條路徑（視窗設定、OSC 設定、主機服務…）同時第一次讀設定；
    // 沒有鎖的話會同時做「讀檔 + 複製備份」，彼此踩到檔案甚至各自換掉 _settings
    private readonly SemaphoreSlim _initLock = new(1, 1);
    // 保護 _settings 本身：讀取、寫入與序列化快照都要持有
    private readonly object _settingsLock = new();
    
    // Save debouncing
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private CancellationTokenSource? _cts = new();
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);
    
    public LocalSettingsService(IFileService fileService, IOptions<LocalSettingsOptions> options, ILogger<LocalSettingsService> logger)
    {
        _fileService = fileService;
        _options = options.Value;
        _logger = logger;

        _applicationDataFolder = Path.Combine(_localApplicationData, _options.ApplicationDataFolder ?? _defaultApplicationDataFolder);
        _localSettingsFile = _options.LocalSettingsFile ?? _defaultLocalSettingsFile;

        _settings = new Dictionary<string, object>();
    }

    private async Task InitializeAsync()
    {
        if (_isInitialized)
        {
            return;
        }

        await _initLock.WaitAsync();
        try
        {
            if (_isInitialized)
            {
                return;
            }

            var backupFile = _localSettingsFile + ".bak";
            var mainPath = Path.Combine(_applicationDataFolder, _localSettingsFile);
            var backupPath = Path.Combine(_applicationDataFolder, backupFile);

            var loaded = await Task.Run(() => TestSettingsFileRead(_localSettingsFile));
            if (loaded == null)
            {
                // If our primary settings file is unreadable or corrupt
                _logger.LogWarning("主要設定檔已損毀");
                loaded = await Task.Run(() => TestSettingsFileRead(backupFile));
                if (loaded != null)
                {
                    // But our backup settings file isn't corrupt then restore it
                    _logger.LogWarning("正在從工作階段備份還原主要設定");
                    Directory.CreateDirectory(_applicationDataFolder);
                    File.Copy(backupPath, mainPath, overwrite: true);
                }
            }

            lock (_settingsLock)
            {
                _settings = loaded ?? new Dictionary<string, object>();
            }

            if (loaded == null)
            {
                // Neither file was usable. Restore defaults
                _logger.LogWarning("正在還原預設設定");
                await WriteSettingsFileAsync();
            }

            if (File.Exists(mainPath))
            {
                // Copy current main file to backup file
                Directory.CreateDirectory(_applicationDataFolder);
                File.Copy(mainPath, backupPath, overwrite: true);
            }

            _isInitialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>
    /// 把目前的設定寫進檔案。寫檔一律排隊（避免兩個寫入同時開同一個檔案），
    /// 並且在拿到鎖「之後」才取快照，確保最後寫入的一定是最新內容。
    /// </summary>
    private async Task WriteSettingsFileAsync()
    {
        await _semaphore.WaitAsync();
        try
        {
            Dictionary<string, object> snapshot;
            lock (_settingsLock)
            {
                snapshot = new Dictionary<string, object>(_settings);
            }

            await _fileService.Save(_applicationDataFolder, _localSettingsFile, snapshot);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private IDictionary<string, object>? TestSettingsFileRead(string fileName)
    {
        try
        {
            return _fileService.Read<IDictionary<string, object>>(_applicationDataFolder, fileName);
        }
        catch
        {
            return null;
        }
    }

    public async Task<T?> ReadSettingAsync<T>(string key, T? defaultValue = default, bool forceLocal = false)
    {
        await InitializeAsync();

        object? obj = null;
        var found = false;
        lock (_settingsLock)
        {
            if (_settings != null)
            {
                found = _settings.TryGetValue(key, out obj);
            }
        }

        if (found)
        {
            // 這些都是幾十個位元組的小字串，直接反序列化；
            // 原本每個設定項都 Task.Run 一次，載入一個物件就是好幾次執行緒切換
            return JsonConvert.DeserializeObject<T>((string)obj!);
        }

        return defaultValue;
    }

    public async Task SaveSettingAsync<T>(string key, T value, bool forceLocal = false)
    {
        await InitializeAsync();

        var json = await Json.StringifyAsync(value);
        lock (_settingsLock)
        {
            _settings[key] = json;
        }

        await WriteSettingsFileAsync();
        
        await FlushSaveSettings();
        //await _fileService.Save(_applicationDataFolder, _localSettingsFile, _settings);
    }

    public async Task Load<T>(T instance, string prefix = "")
    {
        var type = instance.GetType();
        var properties = type.GetProperties();
        
        // 先全部讀完，再一次同步套用，套用期間不允許物件把半成品存回檔案
        var loaded = new List<(System.Reflection.PropertyInfo Property, object? Value)>();

        foreach (var property in properties)
        {
            var attributes = property.GetCustomAttributes(typeof(SavedSettingAttribute), false);

            if (attributes.Length <= 0)
            {
                continue;
            }

            var savedSettingAttribute = (SavedSettingAttribute)attributes[0];
            var settingName = prefix + savedSettingAttribute.GetName();
            var defaultValue = savedSettingAttribute.Default();

            var setting = await ReadSettingAsync(settingName, defaultValue, savedSettingAttribute.ForceLocal());
            object? convertedSetting;
            try
            {
                convertedSetting = Convert.ChangeType(setting, property.PropertyType);
            }
            catch
            {
                convertedSetting = defaultValue;
            }

            loaded.Add((property, convertedSetting));
        }

        using (SettingsLoadScope.Begin())
        {
            foreach (var (property, value) in loaded)
            {
                property.SetValue(instance, value);
            }
        }
    }

    public async Task Save<T>(T instance, string prefix = "")
    {
        var type = instance.GetType();
        var properties = type.GetProperties();

        foreach (var property in properties)
        {
            var attributes = property.GetCustomAttributes(typeof(SavedSettingAttribute), false);

            if (attributes.Length <= 0)
            {
                continue;
            }

            var savedSettingAttribute = (SavedSettingAttribute)attributes[0];
            var settingName = prefix + savedSettingAttribute.GetName();

            await SaveSettingAsync(settingName, property.GetValue(instance), savedSettingAttribute.ForceLocal());
        }
    }

    private async Task FlushSaveSettings()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        
        var cts = new CancellationTokenSource();
        _cts = cts;

        try
        {
            await Task.Delay(Debounce, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Newer save req came in. Skip this one and let the new one do the write.
            return;
        }
        
        await WriteSettingsFileAsync();
    }
}
