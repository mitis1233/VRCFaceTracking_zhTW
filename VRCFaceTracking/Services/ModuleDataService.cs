using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using VRCFaceTracking.Core.Contracts.Services;
using VRCFaceTracking.Core.Helpers;
using VRCFaceTracking.Core.Models;

namespace VRCFaceTracking.Services;

public class ModuleDataService : IModuleDataService
{
    // 共用同一個進行中的請求：啟動時的更新檢查與「模組庫」頁面不會各打一次 API；
    // 失敗（空清單）時不快取，下次再重試，避免離線啟動後整個執行期間模組庫都是空的
    private Task<List<InstallableTrackingModule>>? _remoteModulesTask;
    private readonly object _remoteModulesLock = new();
    private readonly Dictionary<Guid, int> _ratingCache = new();

    private readonly IIdentityService _identityService;
    private readonly ILogger<ModuleDataService> _logger;
    private readonly HttpClient _httpClient;

    private const string BaseUrl = "https://registry.vrcft.io/";

    public ModuleDataService(IIdentityService identityService, ILogger<ModuleDataService> logger)
    {
        _identityService = identityService;
        _logger = logger;
        _httpClient = HappyEyeballsHttp.CreateHttpClient();
        _httpClient.BaseAddress = new Uri(BaseUrl);
        // 預設逾時是 100 秒，網路不通時會讓依賴它的流程卡很久
        _httpClient.Timeout = TimeSpan.FromSeconds(15);
    }

    private async Task<List<InstallableTrackingModule>> AllModules()
    {
        try
        {
            // This is where we make the actual request to the API at modules and get the list of modules.
            var response = await _httpClient.GetAsync("modules");
            if (!response.IsSuccessStatusCode)
            {
                return new List<InstallableTrackingModule>();
            }
            
            var content = await response.Content.ReadAsStringAsync();
            return await Json.ToObjectAsync<List<InstallableTrackingModule>>(content) ?? new List<InstallableTrackingModule>();
        }
        catch (Exception e)
        {
            _logger.LogWarning("從模組庫取得模組時發生例外：{e}", e.Message);
            return new List<InstallableTrackingModule>();
        }
    }

    public async Task<IEnumerable<InstallableTrackingModule>> GetRemoteModules()
    {
        Task<List<InstallableTrackingModule>> task;
        lock (_remoteModulesLock)
        {
            task = _remoteModulesTask ??= AllModules();
        }

        var modules = await task;

        if (modules.Count == 0)
        {
            lock (_remoteModulesLock)
            {
                if (ReferenceEquals(_remoteModulesTask, task))
                {
                    _remoteModulesTask = null;
                }
            }
        }

        return new List<InstallableTrackingModule>(modules);
    }

    public async Task IncrementDownloadsAsync(TrackingModuleMetadata moduleMetadata)
    {
        // Send a PATCH request to the downloads endpoint with the module ID in the body
        var rating = new RatingObject
            { UserId = _identityService.GetUniqueUserId(), ModuleId = moduleMetadata.ModuleId.ToString() };
        var content = new StringContent(JsonConvert.SerializeObject(rating), Encoding.UTF8, "application/json");
        var response = await _httpClient.PatchAsync("downloads", content);
        
        if (response.StatusCode == HttpStatusCode.OK)
        {
            return;
        }

        _logger.LogError("無法增加 {ModuleId} 的下載次數。狀態碼：{StatusCode}", moduleMetadata.ModuleId, response.StatusCode);
    }

    public IEnumerable<InstallableTrackingModule> GetLegacyModules()
    {
        if (!Directory.Exists(Core.Utils.CustomLibsDirectory))
        {
            Directory.CreateDirectory(Core.Utils.CustomLibsDirectory);
        }

        var moduleDlls = Directory.GetFiles(Core.Utils.CustomLibsDirectory, "*.dll");

        return moduleDlls.Select(moduleDll => new InstallableTrackingModule
        {
            AssemblyLoadPath = moduleDll,
            DllFileName = Path.GetFileName(moduleDll),
            ModuleId = Guid.Empty,
            ModuleName = Path.GetFileNameWithoutExtension(moduleDll),
            ModuleDescription = "舊版模組",
            AuthorName = "Local",
            ModulePageUrl = "file:///" + Path.GetDirectoryName(moduleDll)
        });
    }

    public async Task<int?> GetMyRatingAsync(TrackingModuleMetadata moduleMetadata)
    {
        try
        {
            if (_ratingCache.TryGetValue(moduleMetadata.ModuleId, out var async))
            {
                _logger.LogDebug("{ModuleId} 的評分已快取為 {Rating}", moduleMetadata.ModuleId, async);
                return async;
            }

            var rating = new RatingObject
                { UserId = _identityService.GetUniqueUserId(), ModuleId = moduleMetadata.ModuleId.ToString() };
        
            var response = await _httpClient.SendAsync(new HttpRequestMessage
            {
                Method = HttpMethod.Get,
                RequestUri = new Uri("rating", UriKind.Relative),
                Content = new StringContent(JsonConvert.SerializeObject(rating), Encoding.UTF8, "application/json"),
            });

            // Deserialize the input content but extract the Rating property. Be careful though, we might 404 if the user hasn't rated the module yet.
            if (response.StatusCode != HttpStatusCode.OK)
            {
                _logger.LogDebug("無法取得模組 {ModuleId} 的使用者評分", moduleMetadata.ModuleId);
                return null;
            }

            var ratingResponse = await Json.ToObjectAsync<RatingObject>(await response.Content.ReadAsStringAsync());
            
            _logger.LogDebug("{ModuleId} 的評分為 {Rating}，正在快取…", moduleMetadata.ModuleId, ratingResponse.Rating);
            _ratingCache[moduleMetadata.ModuleId] = ratingResponse.Rating;
            return ratingResponse.Rating;
        }
        catch (Exception e)
        {
            _logger.LogWarning("無法取得模組 {ModuleId} 的使用者評分。例外：{Exception}", moduleMetadata.ModuleId, e.Message);
            return null;
        }
    }

    public async Task SetMyRatingAsync(TrackingModuleMetadata moduleMetadata, int rating)
    {
        try
        {
            // Same format as get but we PUT this time
            var ratingObject = new RatingObject
            {
                UserId = _identityService.GetUniqueUserId(), ModuleId = moduleMetadata.ModuleId.ToString(),
                Rating = rating
            };

            var content = new StringContent(JsonConvert.SerializeObject(ratingObject), Encoding.UTF8,
                "application/json");
            var response = await _httpClient.PutAsync("rating", content);

            if (response.StatusCode != HttpStatusCode.OK)
            {
                _logger.LogError("無法將 {ModuleId} 的評分設為 {Rating}。狀態碼：{StatusCode}",
                    moduleMetadata.ModuleId, rating, response.StatusCode);
                return;
            }

            _logger.LogDebug("{ModuleId} 的評分已設為 {Rating}，正在快取…", moduleMetadata.ModuleId, rating);
            _ratingCache[moduleMetadata.ModuleId] = rating;
        }
        catch (Exception e)
        {
            _logger.LogWarning("無法設定模組 {ModuleId} 的評分。例外：{Exception}", moduleMetadata.ModuleId, e.Message);
        }
    }

    public IEnumerable<InstallableTrackingModule> GetInstalledModules()
    {
        if (!Directory.Exists(Core.Utils.CustomLibsDirectory))
        {
            Directory.CreateDirectory(Core.Utils.CustomLibsDirectory);
        }

        // Check each folder in our CustomModulesDir folder and see if it has a module.json file.
        // If it does, deserialize it and add it to the list of installed modules.
        var installedModules = new List<InstallableTrackingModule>();
        var moduleFolders = Directory.GetDirectories(Core.Utils.CustomLibsDirectory);
        foreach (var moduleFolder in moduleFolders)
        {
            var moduleJsonPath = Path.Combine(moduleFolder, "module.json");
            if (!File.Exists(moduleJsonPath))
            {
                continue;
            }

            var moduleJson = File.ReadAllText(moduleJsonPath);
            try
            {
                var module = JsonConvert.DeserializeObject<InstallableTrackingModule>(moduleJson);
                module.AssemblyLoadPath = Path.Combine(moduleFolder, module.DllFileName);
                installedModules.Add(module);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "無法解析 {ModuleFolder} 的 module.json", moduleFolder);
            }
        }

        return installedModules;
    } 
}