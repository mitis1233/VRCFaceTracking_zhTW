using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using VRCFaceTracking.Core.Contracts;
using VRCFaceTracking.Core.OSC;

namespace VRCFaceTracking.Core.Services;

/**
 * OscSendService is responsible for encoding osc messages and sending them over OSC
 */
public class OscSendService
{
    private readonly ILogger<OscSendService> _logger;
    private readonly IOscTarget _oscTarget;

    private volatile Socket? _sendSocket;
    private readonly byte[] _sendBuffer = new byte[4096];

    private CancellationTokenSource _cts;
    public Action<int> OnMessagesDispatched = _ => { };

    public OscSendService(
        ILogger<OscSendService> logger,
        IOscTarget oscTarget
    )
    {
        _logger = logger;
        _cts = new CancellationTokenSource();

        _oscTarget = oscTarget;

        _oscTarget.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is not (nameof(IOscTarget.OutPort) or nameof(IOscTarget.DestinationAddress)))
            {
                return;
            }

            RefreshTarget();
        };
    }

    /// <summary>
    /// 依目前的 OSC 目標設定（位址 / 傳送連接埠）建立傳送連線。
    /// 設定載入完成後必須主動呼叫一次：預設值和程式內建預設相同時不會觸發 PropertyChanged，
    /// 若只靠事件，第一次啟動（沒有設定檔）就永遠不會建立連線。
    /// </summary>
    public void RefreshTarget()
    {
        if (_oscTarget.OutPort is < 1 or > 65535)
        {
            return;
        }

        if (string.IsNullOrEmpty(_oscTarget.DestinationAddress) || !IPAddress.TryParse(_oscTarget.DestinationAddress, out var ipAddress))
        {
            _oscTarget.DestinationAddress = "127.0.0.1";
            IPAddress.TryParse(_oscTarget.DestinationAddress, out ipAddress);
        }

        UpdateTarget(new IPEndPoint(ipAddress!, _oscTarget.OutPort));
    }

    private void UpdateTarget(IPEndPoint endpoint)
    {
        _cts.Cancel();
        _sendSocket?.Close();
        _oscTarget.IsConnected = false;

        _sendSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

        try
        {
            _sendSocket.Connect(endpoint);
            _oscTarget.IsConnected = true;
        }
        catch (SocketException ex)
        {
            _logger.LogWarning($"無法綁定到傳送端點：{endpoint}。{ex.Message}");
        }
        finally
        {
            _cts = new CancellationTokenSource();
        }
    }

    public async Task Send(OscMessage message, CancellationToken ct)
    {
        var nextByteIndex =await  message.Encode(_sendBuffer, ct);
        if (nextByteIndex > 4096)
        {
            _logger.LogError("OSC 訊息過大無法傳送！已略過這批訊息。");
            return;
        }

        // 目標尚未設定（還沒有輸出埠）或正在切換時，socket 可能為 null，直接略過這次傳送
        var socket = _sendSocket;
        if (socket == null) return;

        try
        {
            await socket.SendAsync(_sendBuffer[..nextByteIndex]);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
        {
            return;
        }
        OnMessagesDispatched(1);
    }

    public async Task Send(IReadOnlyList<OscMessage> messages, CancellationToken ct)
    {
        // Skip disposed / incomplete messages. Leaving a freed Value pointer with ValueLength > 0
        // (or a null Address) in the native bundle path causes an Access Violation in fti_osc.
        var cbt = messages
            .Where(static m =>
                m is { IsDisposed: false, Address: not null } &&
                !(m._meta.ValueLength > 0 && m._meta.Value == IntPtr.Zero))
            .Select(static m => m._meta)
            .ToArray();

        if (cbt.Length == 0)
        {
            return;
        }

        // 目標尚未設定（還沒有輸出埠）或正在切換時，socket 可能為 null，直接略過這一批
        var socket = _sendSocket;
        if (socket == null)
        {
            return;
        }

        var index = 0;
        while (index < cbt.Length)
        {
            var length = await Task.Run(() => fti_osc.create_osc_bundle(_sendBuffer, cbt, cbt.Length, ref index), ct);
            try
            {
                await socket.SendAsync(_sendBuffer[..length]);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
            {
                // socket 剛好被 UpdateTarget 關閉或目標無法連線，略過這一批
                return;
            }
        }
        OnMessagesDispatched(index);
    }
}
