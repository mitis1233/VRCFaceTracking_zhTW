using System.IO.Compression;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using VRCFaceTracking.Core.Contracts.Services;
using VRCFaceTracking.Core.Helpers;
using VRCFaceTracking.Core.Models;

namespace VRCFaceTracking.Core.Services;

public class ModuleInstaller(ILogger<ModuleInstaller> logger, ILibManager libManager)
{
    private void EnsureCustomLibsDirectoryExists()
    {
        if (!Directory.Exists(Utils.CustomLibsDirectory))
        {
            Directory.CreateDirectory(Utils.CustomLibsDirectory);
        }
    }
    
    // Move a directory using just Copy and Remove as MoveDirectory is not usable across drives
    private static void MoveDirectory(string source, string dest)
    {
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(dest))
        {
            return;
        }

        if (!Directory.Exists(dest))
        {
            Directory.CreateDirectory(dest);
        }

        // Get files recursively and preserve directory structure
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var path = Path.GetDirectoryName(file);
            var newPath = path?.Replace(source, dest);
            if (newPath == null)
            {
                continue;
            }

            Directory.CreateDirectory(newPath);
            File.Copy(file, Path.Combine(newPath, Path.GetFileName(file)), true);
        }

        // Now we delete the source directory
        Directory.Delete(source, true);
    }

    private static async Task DownloadModuleToFile(TrackingModuleMetadata moduleMetadata, string filePath, string md5Hash = null)
    {
        using var client = HappyEyeballsHttp.CreateHttpClient();

        var response = await client.GetAsync(moduleMetadata.DownloadUrl);
        var content = await response.Content.ReadAsByteArrayAsync();
        if (!string.IsNullOrEmpty(md5Hash))
        {
            using var md5 = MD5.Create();
            var hash = md5.ComputeHash(content);
            var hashStr = BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant();

            if (!string.Equals(hashStr, md5Hash.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"MD5 hash mismatch. Expected {md5Hash}, got {hashStr}");
            }
        }
        
        await File.WriteAllBytesAsync(filePath, content);
        await Task.CompletedTask;
    }

    /* Removes the 'downloaded from the internet' attribute from a module
     * @param DLL file path
     * @return error; if true then the module should be skipped
     */
    [SupportedOSPlatform("windows")]
    private bool RemoveZoneIdentifier(string path)
    {
        string zoneFile = path + ":Zone.Identifier";

        if (Utils.GetFileAttributes(zoneFile) == 0xffffffff) // INVALID_FILE_ATTRIBUTES
            //zone file doesn't exist, everything's good
            return false;

        if (Utils.DeleteFile(zoneFile))
            logger.LogDebug("正在移除下載檔案的識別標記：" + path);
        else
        {
            logger.LogError("無法移除模組 " + path + " 的「下載自網際網路」標記！請手動解除封鎖該檔案");
            return true;
        }

        return false;
    }

    private string TryFindModuleDll(string moduleDirectory, TrackingModuleMetadata moduleMetadata)
    {
        // Attempt to find the first DLL. If there's more than one, try find the one with the same name as the module
        var dllFiles = Directory.GetFiles(moduleDirectory, "*.dll");

        switch (dllFiles.Length)
        {
            case 0:
                return null;
            // If there's only one, just return it
            case 1:
                return Path.GetFileName(dllFiles[0]);
        }

        // Else we'll try find the one with the closest name to the module using Levenshtein distance
        var targetFileName = Path.GetFileNameWithoutExtension(moduleMetadata.DownloadUrl);
        var dllFile = dllFiles.Select(x => new { FileName = Path.GetFileNameWithoutExtension(x), Distance = LevenshteinDistance.Calculate(targetFileName, Path.GetFileNameWithoutExtension(x)) }).MinBy(x => x.Distance);

        if (dllFile == null)
        {
            logger.LogError(
                "模組 {module} 未指定 .dll 檔名，且解壓縮後的 zip 中找不到任何 .dll 檔案",
                moduleMetadata.ModuleId);
            return null;
        }

        logger.LogDebug("模組 {module} 未指定目標 dll 且包含多個 dll。因 {dll} 的距離 {distance} 與模組名稱最接近，故使用該檔案",
            moduleMetadata.ModuleId, dllFile.FileName, dllFile.Distance);
        return Path.GetFileName(dllFile.FileName);
    }

    public async Task<string?> InstallLocalModule(string zipPath)
    {
        if (!Path.Exists(zipPath)) return null;
        
        EnsureCustomLibsDirectoryExists();
        
        // First, we copy the zip to our custom libs directory
        var fileName = Path.GetFileName(zipPath);
        var newZipPath = Path.Combine(Utils.CustomLibsDirectory, fileName);
        File.Copy(zipPath, newZipPath, true);

        // Second, we unzip it 
        var tempDirectory = Path.Combine(Path.GetTempPath(), Path.GetFileNameWithoutExtension(zipPath));
        if (Directory.Exists(tempDirectory))
        {
            Directory.Delete(tempDirectory, true);
        }
        Directory.CreateDirectory(tempDirectory);
        await ZipFile.ExtractToDirectoryAsync(newZipPath, tempDirectory);
        File.Delete(newZipPath);

        // Now, we need to find the module.json file and deserialize it
        var moduleJsonPath = Path.Combine(tempDirectory, "module.json");
        if (!File.Exists(moduleJsonPath))
        {
            logger.LogError("模組 {module} 不包含 module.json 檔案", fileName);
            Directory.Delete(tempDirectory, true);
            return null;
        }

        var moduleMetadata = await Json.ToObjectAsync<TrackingModuleMetadata>(await File.ReadAllTextAsync(moduleJsonPath));
        if (moduleMetadata == null)
        {
            logger.LogError("模組 {module} 的 module.json 檔案無效", fileName);
            Directory.Delete(tempDirectory, true);
            return null;
        }
        moduleMetadata.IsLocal = true;

        // Now we move to a directory named after the module id and delete the temp directory
        var moduleDirectory = Path.Combine(Utils.CustomLibsDirectory, moduleMetadata.ModuleId.ToString());
        if (Directory.Exists(moduleDirectory))
        {
            Directory.Delete(moduleDirectory, true);
        }

        MoveDirectory(tempDirectory, moduleDirectory);

        // Now we need to find the module's dll
        moduleMetadata.DllFileName ??= TryFindModuleDll(moduleDirectory, moduleMetadata);
        if (moduleMetadata.DllFileName == null)
        {
            logger.LogError("模組 {module} 未指定 .dll 檔名，且解壓縮後的 zip 中找不到任何 .dll 檔案", moduleMetadata.ModuleId);
            return null;
        }

        // Now we write the module.json file to the module directory
        await File.WriteAllTextAsync(Path.Combine(moduleDirectory, "module.json"), JsonConvert.SerializeObject(moduleMetadata, Formatting.Indented));

        // Finally, we return the module's dll file name
        return Path.Combine(moduleDirectory, moduleMetadata.DllFileName);
    }

    public async Task<string?> InstallRemoteModule(TrackingModuleMetadata moduleMetadata)
    {
        // If our download type is not a .dll, we'll download to a temp directory and then extract to the modules directory
        // The module will be contained within a directory corresponding to the module's id which will contain the root of the zip, or the .dll directly
        // as well as a module.json file containing the metadata for the module so we can identify the currently installed version, as well as
        // still support unofficial modules.
        
        EnsureCustomLibsDirectoryExists();

        // First we need to create the directory for the module. If it already exists, we'll delete it and start fresh.
        var moduleDirectory = Path.Combine(Utils.CustomLibsDirectory, moduleMetadata.ModuleId.ToString());
        await UninstallModule(moduleMetadata);

        // Time to download the main files
        var downloadExtension = Path.GetExtension(moduleMetadata.DownloadUrl);
        if (downloadExtension != ".dll")
        {
            // Create the temp directory for the .zip
            logger.LogDebug($"正在為 {moduleMetadata.ModuleName} 建立暫存下載資料夾");
            string tempDirectory;
            try
            {
                tempDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
                if (Directory.Exists(tempDirectory))
                {
                    Directory.Delete(tempDirectory, true);
                }

                Directory.CreateDirectory(tempDirectory);
            }
            catch (Exception e)
            {
                logger.LogError($"無法為 {moduleMetadata.ModuleName} 建立下載資料夾。{e}");
                return null;
            }

            // Download the zip into the tempDirectory and save as module.zip
            logger.LogInformation($"正在下載 {moduleMetadata.ModuleName} 到暫存資料夾 {tempDirectory}");
            string tempZipPath;
            try
            {
                tempZipPath = Path.Combine(tempDirectory, "module.zip");
                await DownloadModuleToFile(moduleMetadata, tempZipPath, moduleMetadata.FileHash);
            }
            catch (Exception e)
            {
                logger.LogError($"無法下載 {moduleMetadata.ModuleName} 的模組資料。{e}");
                return null;
            }

            // Extract the zip to the temp directory and delete the zip afterwards
            logger.LogInformation($"正在將 zip 解壓縮到 {tempDirectory}");
            try
            {
                await ZipFile.ExtractToDirectoryAsync(tempZipPath, tempDirectory);
                File.Delete(tempZipPath);
            }
            catch (Exception e)
            {
                logger.LogError($"無法解壓縮 {moduleMetadata.ModuleName}。{e}");
                return null;
            }

            // Move the contents of this directory to our newly made module directory
            logger.LogInformation($"正在將 {moduleMetadata.ModuleName} 解壓縮的檔案從 {tempDirectory} 移至 {moduleDirectory}");
            try
            {
                MoveDirectory(tempDirectory, moduleDirectory);
            }
            catch (Exception e)
            {
                logger.LogError($"無法移動 {moduleMetadata.ModuleName} 的檔案。{e}");
                return null;
            }

            // Remove zone identifiers (unblock dlls) on Windows
            if (OperatingSystem.IsWindows())
            {
                foreach (var dll in Directory.GetFiles(moduleDirectory, "*.dll", SearchOption.AllDirectories))
                {
                    RemoveZoneIdentifier(dll);
                }
            }

            // We need to ensure a .dll name is valid in the RemoteTrackingModule model
            moduleMetadata.DllFileName ??= TryFindModuleDll(moduleDirectory, moduleMetadata);
            if (moduleMetadata.DllFileName == null)
            {
                logger.LogError("模組 {module} 未指定 .dll 檔名，且解壓縮後的 zip 中找不到任何 .dll 檔案", moduleMetadata.ModuleId);
                return null;
            }
        }
        else
        {
            moduleMetadata.DllFileName = string.IsNullOrEmpty(moduleMetadata.DllFileName)
                ? Path.GetFileName(moduleMetadata.DownloadUrl)
                : moduleMetadata.DllFileName;

            var dllPath = Path.Combine(
                moduleDirectory,
                moduleMetadata.DllFileName);

            if (Directory.Exists(moduleDirectory))
            {
                Directory.Delete(moduleDirectory, true);
            }
            Directory.CreateDirectory(moduleDirectory);

            try
            {
                await DownloadModuleToFile(moduleMetadata, dllPath, moduleMetadata.FileHash);
            }
            catch (Exception e)
            {
                logger.LogError($"無法下載 {moduleMetadata.ModuleName} 的模組資料。{e}");
                return null;
            }

            logger.LogDebug("已將模組 {module} 下載到 {dllPath}", moduleMetadata.ModuleId, dllPath);
        }

        // Now we can overwrite the module.json file with the latest metadata
        var moduleJsonPath = Path.Combine(moduleDirectory, "module.json");
        await File.WriteAllTextAsync(moduleJsonPath, JsonConvert.SerializeObject(moduleMetadata, Formatting.Indented));

        logger.LogInformation("已將模組 {module} 安裝到 {moduleDirectory}", moduleMetadata.ModuleId, moduleDirectory);

        await libManager.TeardownAllModules();
        await libManager.Initialize();

        return Path.Combine(moduleDirectory, moduleMetadata.DllFileName);
    }

    public async Task UninstallModule(TrackingModuleMetadata moduleMetadata)
    {
        logger.LogDebug("正在解除安裝模組 {module}", moduleMetadata.ModuleId);
        await libManager.TeardownAllModules();
        
        var moduleDirectory = Path.Combine(Utils.CustomLibsDirectory, moduleMetadata.ModuleId.ToString());
        if (Directory.Exists(moduleDirectory))
        {
            try
            {
                Directory.Delete(moduleDirectory, true);
                logger.LogInformation("已從 {moduleDirectory} 解除安裝模組 {module}", moduleMetadata.ModuleId, moduleDirectory);
            }
            catch (Exception e)
            {
                logger.LogError(e, "無法從 {moduleDirectory} 解除安裝模組 {module}", moduleMetadata.ModuleId, moduleDirectory);
            }
        }
        else
        {
            logger.LogDebug("在 {moduleDirectory} 找不到預期的模組 {module}", moduleMetadata.ModuleId, moduleDirectory);
        }

        await libManager.Initialize();
    }
}
