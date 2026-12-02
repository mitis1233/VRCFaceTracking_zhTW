using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Valve.VR;

namespace VRCFaceTracking.Services;

public class OpenVRService(ILogger<OpenVRService> logger)
{
    private CVRSystem? _system;

    // 啟動時會在背景初始化，設定頁也可能同時呼叫；加鎖並且已初始化就直接返回，避免重複 Init / 重複註冊資訊清單
    private readonly object _initLock = new();
    private volatile bool _isInitialized;

    public bool Initialize()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return false;
        }

        lock (_initLock)
        {
            return InitializeLocked();
        }
    }

    private bool InitializeLocked()
    {
        if (_isInitialized)
        {
            return true;
        }

        try
        {
            EVRInitError error = EVRInitError.None;
            _system = OpenVR.Init(ref error, EVRApplicationType.VRApplication_Background);

            if (error != EVRInitError.None)
            {
                logger.LogWarning("初始化 OpenVR 失敗：{0}", error);
                IsInitialized = false;
                return false;
            }

            var currentDirectory = Path.GetDirectoryName(Assembly.GetEntryAssembly()?.Location);
            if (currentDirectory == null)
            {
                IsInitialized = false;
                return false;
            }

            var fullManifestPath = Path.Combine(currentDirectory, "app.vrmanifest");
            var manifestRegisterResult = OpenVR.Applications.AddApplicationManifest(fullManifestPath, false);
            if (manifestRegisterResult != EVRApplicationError.None)
            {
                logger.LogWarning("註冊資訊清單失敗：{0}", manifestRegisterResult);
                IsInitialized = false;
                return false;
            }

            logger.LogInformation("OpenVR 初始化成功");
            IsInitialized = true;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            logger.LogWarning("無法使用 OpenVR 原生函式庫：{Message}", ex.Message);
            IsInitialized = false;
            return false;
        }
    }

    public void InitIfNotAlready()
    {
        if (!IsInitialized)
            Initialize();
    }

    public bool IsInitialized
    {
        get => _isInitialized;
        private set => _isInitialized = value;
    }

    public bool AutoStart
    {
        get
        {
            try
            {
                return IsInitialized && OpenVR.Applications.GetApplicationAutoLaunch("benaclejames.vrcft");
            }
            catch
            {
                return false;
            }
        }
        set
        {
            if (!IsInitialized && !Initialize())
            {
                logger.LogWarning("設定自動啟動失敗，OpenVR 無法初始化。");
                return;
            }

            try
            {
                var result = OpenVR.Applications.SetApplicationAutoLaunch("benaclejames.vrcft", value);
                if (result != EVRApplicationError.None)
                    logger.LogError("設定自動啟動失敗：{0}", result);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "設定自動啟動時發生例外");
            }
        }
    }
}
