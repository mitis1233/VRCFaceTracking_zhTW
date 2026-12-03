using System.Net;
using System.Net.Sockets;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using VRCFaceTracking.Core.Contracts;
using VRCFaceTracking.Core.Contracts.Services;
using VRCFaceTracking.Core.mDNS;
using VRCFaceTracking.Core.Models.ParameterDefinition;
using VRCFaceTracking.Core.OSC;
using VRCFaceTracking.Core.OSC.Query.mDNS;
using VRCFaceTracking.Core.Params;
using VRCFaceTracking.Core.Params.Data.Mutation;

namespace VRCFaceTracking.Core.Services;

public partial class OscQueryService(
    ILogger<OscQueryService> logger,
    OscQueryConfigParser oscQueryConfigParser,
    AvatarConfigParser avatarConfigParser,
    ParameterSenderService parameterSenderService,
    IOscTarget oscTarget,
    MulticastDnsService multicastDnsService,
    OscRecvService recvService,
    ILocalSettingsService settingsService,
    HttpHandler httpHandler,
    IDispatcherService dispatcherService,
    OscSendService sendService)
    : ObservableObject
{
    [ObservableProperty] private IAvatarInfo _avatarInfo = new NullAvatarDef("載入中…", "Loading...");
    [ObservableProperty] private List<Parameter> _avatarParameters;

    // Avatar parsing mutates shared OSC parameter state and the send queue. Concurrent parses
    // (FirstClientDiscovered + OnHostInfoQueried) can dispose messages that are already queued.
    private readonly SemaphoreSlim _avatarParseLock = new(1, 1);
    private int _avatarParseGeneration;

    public async Task InitializeAsync()
    {
        logger.LogDebug("OSC 服務初始化中");

        recvService.OnMessageReceived = HandleNewMessage;

        await settingsService.Load(oscTarget);

        // 設定載入完成，依實際設定（預設傳送連接埠 9000）建立傳送連線
        sendService.RefreshTarget();

        (bool listenerSuccess, bool senderSuccess) result = (false, false);

        if (string.IsNullOrWhiteSpace(oscTarget.DestinationAddress))
        {
            return;  // Return both false as we cant bind to anything without an address
        }

        multicastDnsService.OnVrcClientDiscovered += FirstClientDiscovered;

        multicastDnsService.SendQuery("_oscjson._tcp.local");

        logger.LogDebug("OSC 服務初始化完成，結果：{0}", result);
        await Task.CompletedTask;
    }

    private void FirstClientDiscovered()
    {
        multicastDnsService.OnVrcClientDiscovered -= FirstClientDiscovered;

        logger.LogInformation($"在 {multicastDnsService.VrchatClientEndpoint} 偵測到 OSCQuery，連接埠協商設為自動。");

        httpHandler.OnHostInfoQueried += HandleNewAvatarWrapper;

        var recvEndpoint = recvService.UpdateTarget(new IPEndPoint(IPAddress.Parse(oscTarget.DestinationAddress), 0));
        if (recvEndpoint == null)
        {
            logger.LogError("很奇怪，我們無法綁定到隨機連接埠。");
            recvEndpoint = new IPEndPoint(IPAddress.Parse(oscTarget.DestinationAddress), oscTarget.InPort);
        }

        var randomServiceSuffix = Utils.GetRandomChars(6);
        var httpPort = Utils.GetRandomFreePort();
        httpHandler.SetAppName("VRCFT-" + randomServiceSuffix);
        httpHandler.BindTo($"http://127.0.0.1:{httpPort}/", recvEndpoint.Port);

        // Advertise our OSC JSON and OSC endpoints (OSC JSON to display the silly lil popup in-game)
        multicastDnsService.Advertise("_oscjson._tcp", new AdvertisedService("VRCFT-"+randomServiceSuffix, httpPort, IPAddress.Loopback));
        multicastDnsService.Advertise("_osc._udp", new AdvertisedService("VRCFT-"+randomServiceSuffix, recvEndpoint.Port, IPAddress.Loopback));

        HandleNewAvatar();
    }

    private async void HandleNewAvatar(string newId = null)
    {
        var generation = Interlocked.Increment(ref _avatarParseGeneration);
        await _avatarParseLock.WaitAsync();
        try
        {
            // A newer avatar-change request arrived while we were waiting; drop this one.
            if (generation != Volatile.Read(ref _avatarParseGeneration))
            {
                return;
            }

            (IAvatarInfo avatarInfo, List<Parameter> relevantParameters)? newAvatar;
            if (multicastDnsService.VrchatClientEndpoint != null)
            {
                newAvatar = await oscQueryConfigParser.ParseAvatar("");
            }
            else
            {
                // handle normal osc
                newAvatar = await avatarConfigParser.ParseAvatar(newId);
            }

            if (!newAvatar.HasValue)
            {
                return;
            }

            // Parsing success. Deregister callback and update values
            httpHandler.OnHostInfoQueried -= HandleNewAvatarWrapper;
            dispatcherService.Run(() =>
            {
                AvatarInfo = newAvatar.Value.avatarInfo;
                AvatarParameters = newAvatar.Value.relevantParameters;
            });
        }
        finally
        {
            _avatarParseLock.Release();
        }
    }

    private void HandleNewAvatarWrapper() => HandleNewAvatar(); // Helper func used in callbacks
    

    private void HandleNewMessage(OscMessage msg)
    {
        switch (msg.Address)
        {
            case "/avatar/change":
                HandleNewAvatar(msg.Value as string);
                break;
            case "/avatar/parameters/AFK":
                if (msg.Value is bool afk)
                {
                    DisableOnAfk.IsAfk = afk;
                }
                break;
            case "/vrcft/settings/forceRelevant":   // Endpoint for external tools to force vrcft to send all parameters
                if (msg.Value is bool relevancy)
                {
                    parameterSenderService.AllParametersRelevant = relevancy;
                }

                break;
            /*
            case "/avatar/parameters/EyeTrackingActive":
                if (UnifiedLibManager.EyeStatus != ModuleState.Uninitialized)
                {
                    if (!msg.Value.BoolValue)
                        UnifiedLibManager.EyeStatus = ModuleState.Idle;
                    else UnifiedLibManager.EyeStatus = ModuleState.Active;
                }
                break;
            case "/avatar/parameters/LipTrackingActive":
            case "/avatar/parameters/ExpressionTrackingActive":
                {
                    if (!msg.Value.BoolValue)
                if (UnifiedLibManager.ExpressionStatus != ModuleState.Uninitialized)
                        UnifiedLibManager.ExpressionStatus = ModuleState.Idle;
                    else UnifiedLibManager.ExpressionStatus = ModuleState.Active;
                }
                break;
            */
        }
    }

    partial void OnAvatarParametersChanged(List<Parameter> value)
    {
        logger.LogDebug("設定已載入，正在檢查原生追蹤參數…");
        var hasLoadedNative = value.Any(p => p.GetParamNames().Any(t => t.paramName.StartsWith("/tracking/")));
        if (hasLoadedNative)
        {
            logger.LogWarning("偵測到原生追蹤參數。");
        }

        var deprecatedParams = value.Where(p => p.Deprecated).ToList();

        logger.LogInformation(value.Count + " 個參數已載入。");
        if (deprecatedParams.Any())
        {
            logger.LogWarning(
                deprecatedParams.Count +
                " 個舊版參數已偵測到。" +
                "建議更新虛擬化身，改用最新文件記載的參數。");
            logger.LogDebug($"已載入的已淘汰參數：{string.Join(", ", deprecatedParams.SelectMany(x => x.GetParamNames()).Select(y => y.paramName))}");
        }
    }
}
