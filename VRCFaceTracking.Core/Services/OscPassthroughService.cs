using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VRCFaceTracking.Core.Contracts;
using VRCFaceTracking.Core.Models;
using VRCFaceTracking.Core.OSC;

namespace VRCFaceTracking.Core.Services;

/// <summary>
/// 直輸模式：在「直輸接收連接埠」收其他軟體送來的 OSC 封包，
/// 依臉追 / 眼追開關過濾後，原封不動轉送到「直輸輸出連接埠」。
/// 這是獨立的一組 socket，不會動到本軟體原本的 OSC 接收 / 傳送連接埠。
/// </summary>
public sealed class OscPassthroughService : BackgroundService
{
    private readonly ILogger<OscPassthroughService> _logger;
    private readonly OscPassthroughSettings _settings;
    private readonly IOscTarget _oscTarget;

    private readonly object _gate = new();
    private CancellationTokenSource? _sessionCts;

    // UDP 單一封包上限約 64 KB
    private readonly byte[] _recvBuffer = new byte[65535];

    // 超過這段時間沒收到某一類資料，就視為該類沒有輸入，恢復輸出本軟體自己的資料
    private const long InputTimeoutMs = 1500;
    private long _lastEyeTick = -1;
    private long _lastFaceTick = -1;
    private string _listenText = "";

    public OscPassthroughService(
        ILogger<OscPassthroughService> logger,
        OscPassthroughSettings settings,
        IOscTarget oscTarget)
    {
        _logger = logger;
        _settings = settings;
        _oscTarget = oscTarget;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await _settings.LoadAsync();
        await base.StartAsync(cancellationToken);
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        // 臉追 / 眼追開關每個封包都會即時讀取，不需要重開 socket；執行期狀態也不用理
        if (args.PropertyName is nameof(OscPassthroughSettings.ForwardFace)
            or nameof(OscPassthroughSettings.ForwardEye)
            or nameof(OscPassthroughSettings.IsActive)
            or nameof(OscPassthroughSettings.IsEyeActive)
            or nameof(OscPassthroughSettings.IsFaceActive)
            or nameof(OscPassthroughSettings.Status))
        {
            return;
        }

        RestartSession();
    }

    private void RestartSession()
    {
        lock (_gate)
        {
            try
            {
                _sessionCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 工作階段剛好結束，忽略
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _settings.PropertyChanged += OnSettingsChanged;
        _oscTarget.PropertyChanged += OnOscTargetChanged;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                lock (_gate)
                {
                    _sessionCts = sessionCts;
                }

                try
                {
                    await RunSessionAsync(sessionCts.Token);
                }
                catch (OperationCanceledException)
                {
                    // 設定變更或程式關閉，重新來過
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "直輸模式發生錯誤");
                    SetStatus(false, $"直輸模式發生錯誤：{e.Message}");

                    try
                    {
                        await Task.Delay(1000, stoppingToken);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
                finally
                {
                    lock (_gate)
                    {
                        _sessionCts = null;
                    }
                }
            }
        }
        finally
        {
            _settings.PropertyChanged -= OnSettingsChanged;
            _oscTarget.PropertyChanged -= OnOscTargetChanged;
            SetStatus(false, "未啟用");
        }
    }

    private void OnOscTargetChanged(object? sender, PropertyChangedEventArgs args)
    {
        // 一般 OSC 接收連接埠被改動時，要重新檢查是否與直輸接收連接埠衝突
        if (args.PropertyName is nameof(IOscTarget.InPort))
        {
            RestartSession();
        }
    }

    private async Task RunSessionAsync(CancellationToken ct)
    {
        if (!_settings.Enabled)
        {
            SetStatus(false, "未啟用");
            await Task.Delay(Timeout.Infinite, ct);
            return;
        }

        var inPort = _settings.InPort;
        var outPort = _settings.OutPort;

        if (inPort is < 1 or > 65535)
        {
            SetStatus(false, "直輸接收連接埠必須介於 1 ~ 65535");
            await Task.Delay(Timeout.Infinite, ct);
            return;
        }

        if (outPort is < 1 or > 65535)
        {
            SetStatus(false, "直輸輸出連接埠必須介於 1 ~ 65535");
            await Task.Delay(Timeout.Infinite, ct);
            return;
        }

        if (!IPAddress.TryParse(_settings.DestinationAddress, out var destinationIp))
        {
            SetStatus(false, "直輸輸出 IP 格式不正確");
            await Task.Delay(Timeout.Infinite, ct);
            return;
        }

        // 與本軟體原本的 OSC 接收連接埠撞到的話，兩邊一定有一邊綁不上，先擋下來
        if (inPort == _oscTarget.InPort)
        {
            var message = $"直輸接收連接埠（{inPort}）不能和一般 OSC 接收連接埠相同";
            _logger.LogWarning(message);
            SetStatus(false, message);
            await Task.Delay(Timeout.Infinite, ct);
            return;
        }

        var inEndpoint = new IPEndPoint(IPAddress.Loopback, inPort);
        var outEndpoint = new IPEndPoint(destinationIp, outPort);

        using var recvSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var sendSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

        try
        {
            recvSocket.Bind(inEndpoint);
        }
        catch (SocketException ex)
        {
            var message = $"無法綁定直輸接收連接埠 {inPort}（可能已被其他程式占用）：{ex.Message}";
            _logger.LogWarning(message);
            SetStatus(false, message);
            await Task.Delay(Timeout.Infinite, ct);
            return;
        }

        _logger.LogInformation("直輸模式已就緒：監聽 {In}，收到資料後轉送到 {Out}", inEndpoint, outEndpoint);

        Volatile.Write(ref _lastEyeTick, -1);
        Volatile.Write(ref _lastFaceTick, -1);
        _listenText = $"{inEndpoint} → {outEndpoint}";
        UpdateActivity();

        var firstPacketLogged = false;

        // 定時檢查：其他軟體停止輸入後，要自動回到「未啟用」狀態
        using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var monitorTask = Task.Run(async () =>
        {
            while (!monitorCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(250, monitorCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                UpdateActivity();
            }
        });

        try
        {
            await ReceiveLoopAsync(recvSocket, sendSocket, outEndpoint, firstPacketLogged, ct);
        }
        finally
        {
            monitorCts.Cancel();
            try
            {
                await monitorTask;
            }
            catch
            {
                // 監控工作結束時的例外不重要
            }
        }
    }

    private async Task ReceiveLoopAsync(Socket recvSocket, Socket sendSocket, IPEndPoint outEndpoint, bool firstPacketLogged, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            int received;
            try
            {
                received = await recvSocket.ReceiveAsync(_recvBuffer, SocketFlags.None, ct);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                // Windows 上 UDP 收到 ICMP「連接埠不可達」時會丟這個例外，不影響後續接收
                continue;
            }

            if (received <= 0)
            {
                continue;
            }

            if (!firstPacketLogged)
            {
                firstPacketLogged = true;
                _logger.LogInformation("直輸模式已收到第一個封包，開始轉送");
            }

            // 記錄這個封包帶來了哪一類資料，用來判斷「現在是否真的有輸入」
            OscPassthroughFilter.Detect(_recvBuffer.AsSpan(0, received), out var hasEye, out var hasFace);
            var now = Environment.TickCount64;
            if (hasEye)
            {
                Volatile.Write(ref _lastEyeTick, now);
            }

            if (hasFace)
            {
                Volatile.Write(ref _lastFaceTick, now);
            }

            UpdateActivity();

            // 每個封包都即時讀取開關，切換時立刻生效
            var forward = OscPassthroughFilter.Filter(
                _recvBuffer.AsMemory(0, received),
                _settings.ForwardEye,
                _settings.ForwardFace);

            if (forward.IsEmpty)
            {
                continue;
            }

            try
            {
                // 同一個 await 完成後才會回頭收下一包，所以直接引用接收緩衝區是安全的
                await sendSocket.SendToAsync(forward, SocketFlags.None, outEndpoint, ct);
            }
            catch (SocketException ex)
            {
                _logger.LogDebug("直輸轉送失敗：{Message}", ex.Message);
            }
        }
    }

    private static bool IsRecent(long tick, long now) => tick >= 0 && now - tick < InputTimeoutMs;

    /// <summary>
    /// 依「最近有沒有收到資料」更新狀態。沒有資料輸入 = 視同未啟用，本軟體自己的資料照常輸出。
    /// </summary>
    private void UpdateActivity()
    {
        var now = Environment.TickCount64;
        var eyeRecent = IsRecent(Volatile.Read(ref _lastEyeTick), now);
        var faceRecent = IsRecent(Volatile.Read(ref _lastFaceTick), now);

        var eyeActive = _settings.ForwardEye && eyeRecent;
        var faceActive = _settings.ForwardFace && faceRecent;

        _settings.IsEyeActive = eyeActive;
        _settings.IsFaceActive = faceActive;
        _settings.IsActive = eyeActive || faceActive;

        if (!eyeRecent && !faceRecent)
        {
            _settings.Status = $"等待其他軟體輸入資料（尚未啟用）：{_listenText}";
        }
        else if (!eyeActive && !faceActive)
        {
            _settings.Status = "已收到資料，但對應的直輸臉追 / 眼追開關沒有開啟，尚未啟用";
        }
        else
        {
            var parts = new List<string>();
            if (faceActive) parts.Add("臉追");
            if (eyeActive) parts.Add("眼追");
            _settings.Status = $"運作中：正在轉發 {string.Join("、", parts)}（{_listenText}）";
        }
    }

    private void SetStatus(bool active, string status)
    {
        _settings.IsEyeActive = false;
        _settings.IsFaceActive = false;
        _settings.IsActive = active;
        _settings.Status = status;
    }
}
