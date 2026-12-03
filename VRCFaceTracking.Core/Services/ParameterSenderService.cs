using VRCFaceTracking.Core.Contracts;
using VRCFaceTracking.Core.Library;
using VRCFaceTracking.Core.Models;
using VRCFaceTracking.Core.Models.ParameterDefinition;
using VRCFaceTracking.Core.OSC;
using VRCFaceTracking.Core.Params.Data;

namespace VRCFaceTracking.Core.Services;

public class ParameterSenderService
{
    // We probably don't need a queue since we use osc message bundles, but for now, we're keeping it as
    // we might want to allow a way for the user to specify bundle or single message sends in the future
    private static readonly object QueueLock = new();
    private static readonly Queue<OscMessage> SendQueue = new();

    private readonly OscSendService _sendService;
    private readonly UnifiedTrackingMutator _mutator; // We don't use this but we do want DI to run its constructor
    private readonly OscPassthroughSettings _passthrough;

    private readonly SemaphoreSlim _flushLock = new(1, 1);

    public static bool AllParametersRelevantStatic
    {
        get; set;
    }
    public bool AllParametersRelevant
    {
        get => AllParametersRelevantStatic;
        set
        {
            if (AllParametersRelevantStatic == value) return;
            AllParametersRelevantStatic = value;
            Clear();
            foreach (var parameter in UnifiedTracking.AllParameters)
            {
                parameter.ResetParam(Array.Empty<IParameterDefinition>(), new NullAvatarDef("永遠相關", "alwaysrelevant"));
            }
        }
    }

    public ParameterSenderService(OscSendService sendService, UnifiedTrackingMutator mutator, OscPassthroughSettings passthrough)
    {
        _sendService = sendService;
        _mutator = mutator;
        _passthrough = passthrough;
    }

    public static void Enqueue(OscMessage message)
    {
        lock (QueueLock)
        {
            SendQueue.Enqueue(message);
        }
    }

    public static void Clear()
    {
        lock (QueueLock)
        {
            SendQueue.Clear();
        }
    }

    private OscMessage[] SuppressForwardedCategories(OscMessage[] messages)
    {
        // 只有「該類資料真的有從直輸進來」時才壓掉自己的資料；
        // 沒有資料輸入（或綁定失敗）時，本軟體自己的資料照常輸出。
        if (!_passthrough.Enabled)
        {
            return messages;
        }

        // 該類別沒有載入任何本地模組時，本軟體自己的那一類資料只是預設值（例如眼睛睜開度 0 → 原生
        // /tracking/eye/EyesClosedAmount 變成 1，VRChat 就會一直閉眼）。直輸模式啟用時一律不送，
        // 這樣與「對方軟體直接輸出到 VRChat」的結果相同，不會被本軟體的預設值干擾。
        var noEyeModule = UnifiedLibManager.EyeStatus == ModuleState.Uninitialized;
        var noFaceModule = UnifiedLibManager.ExpressionStatus == ModuleState.Uninitialized;
        var dropEye = noEyeModule || (_passthrough.ForwardEye && _passthrough.IsEyeActive);
        var dropFace = noFaceModule || (_passthrough.ForwardFace && _passthrough.IsFaceActive);
        if (!dropEye && !dropFace)
        {
            return messages;
        }

        return messages
            .Where(m =>
            {
                if (m.IsDisposed || m.Address == null) return true;
                return OscPassthroughFilter.IsEyeAddress(m.Address) ? !dropEye : !dropFace;
            })
            .ToArray();
    }

    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        await _flushLock.WaitAsync(cancellationToken);
        try
        {
            OscMessage[] messages;
            lock (QueueLock)
            {
                if (SendQueue.Count == 0) return;
                messages = SendQueue.ToArray();
                SendQueue.Clear();
            }

            // 直輸模式：該類資料已經由其他軟體提供並轉發，本軟體自己的同類資料就不再輸出，
            // 否則兩邊會同時對同一個虛擬化身寫入同一批參數、數值互相打架。
            messages = SuppressForwardedCategories(messages);
            if (messages.Length == 0) return;

            await _sendService.Send(messages, cancellationToken);
        }
        catch (Exception e)
        {
            SentrySdk.CaptureException(e);
        }
        finally
        {
            _flushLock.Release();
        }
    }
}
