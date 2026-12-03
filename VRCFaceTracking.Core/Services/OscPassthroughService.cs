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

    // 眼追資料必須持續輸入這麼久才算數、才會轉發。有些軟體剛連線時只會送一小串眼追封包（通常是閉眼預設值）
    // 然後就不送了，轉發這一小串會讓 VRChat 一直停在閉眼。
    private const long EyeHoldMs = 1500;
    private const long EyeRunGapMs = 1000;
    private long _eyeRunStartTick = -1;
    private string _listenText = "";

    // 狀態文字最短更新間隔（毫秒）。只在設定頁展開時才會組文字。
    private const long StatusTextIntervalMs = 100;
    private long _lastStatusTextTick = -1;

    // 原生（Rust）直輸引擎：收發與過濾都在 Rust 執行緒，C# 只負責啟停、開關與讀取統計
    private const int NativePollMs = 100;
    private static readonly long[] SendErrorLogThresholds = [1, 100, 1000];
    private volatile NativePassthroughSession? _native;

    // 診斷用計數（每次工作階段重置）
    private long _rxPackets;
    private long _fwdPackets;
    private long _filteredPackets;
    private long _sendErrors;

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
            or nameof(OscPassthroughSettings.ForwardEye))
        {
            // 原生引擎自己持有一份開關，改了就立刻推過去（託管版每個封包直接讀設定）
            _native?.SetForward(_settings.ForwardEye, _settings.ForwardFace);
            return;
        }

        if (args.PropertyName is nameof(OscPassthroughSettings.IsActive)
            or nameof(OscPassthroughSettings.IsEyeActive)
            or nameof(OscPassthroughSettings.IsFaceActive)
            or nameof(OscPassthroughSettings.Status))
        {
            return;
        }

        // 展開 / 收闔狀態區塊：不用重開 socket，展開時立刻刷新一次狀態文字
        if (args.PropertyName == nameof(OscPassthroughSettings.IsStatusExpanded))
        {
            if (_settings.IsStatusExpanded)
            {
                RefreshStatusNow();
            }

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

        // 優先使用 Rust 原生引擎；載入失敗、位址格式不收、或引擎出錯時，下面的託管版仍可使用
        if (NativePassthrough.Enabled && await TryRunNativeSessionAsync(inPort, outPort, inEndpoint, outEndpoint, ct))
        {
            return;
        }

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

        // 其他軟體若把目標寫成 "localhost"，Windows 常會先解析成 ::1（IPv6），
        // 只監聽 127.0.0.1 就永遠收不到。這裡額外監聽 IPv6 回送位址；系統不支援或綁定失敗時不算錯誤。
        Socket? recvSocket6 = null;
        if (Socket.OSSupportsIPv6)
        {
            try
            {
                recvSocket6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                recvSocket6.Bind(new IPEndPoint(IPAddress.IPv6Loopback, inPort));
            }
            catch (SocketException ex)
            {
                _logger.LogDebug("直輸模式無法監聽 IPv6 回送位址（只使用 IPv4）：{Message}", ex.Message);
                recvSocket6?.Dispose();
                recvSocket6 = null;
            }
        }

        _logger.LogInformation("直輸模式已就緒：監聽 {In}{V6}，收到資料後轉送到 {Out}",
            inEndpoint, recvSocket6 != null ? $" 與 [::1]:{inPort}" : "", outEndpoint);

        Volatile.Write(ref _lastEyeTick, -1);
        Volatile.Write(ref _lastFaceTick, -1);
        Volatile.Write(ref _eyeRunStartTick, -1);
        Interlocked.Exchange(ref _rxPackets, 0);
        Interlocked.Exchange(ref _fwdPackets, 0);
        Interlocked.Exchange(ref _filteredPackets, 0);
        Interlocked.Exchange(ref _sendErrors, 0);
        _listenText = $"{inEndpoint}{(recvSocket6 != null ? $"、[::1]:{inPort}" : "")} → {outEndpoint}";
        UpdateActivity(forceText: true);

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

        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var loops = new List<Task> { ReceiveLoopAsync(recvSocket, _recvBuffer, sendSocket, outEndpoint, loopCts.Token) };
        if (recvSocket6 != null)
        {
            loops.Add(ReceiveLoopAsync(recvSocket6, new byte[65535], sendSocket, outEndpoint, loopCts.Token));
        }

        try
        {
            // 任何一個接收迴圈出錯就整個工作階段重來（外層會記錄並重試）
            await await Task.WhenAny(loops);
        }
        finally
        {
            loopCts.Cancel();
            monitorCts.Cancel();
            try
            {
                await Task.WhenAll(loops.Append(monitorTask));
            }
            catch
            {
                // 結束時的例外不重要
            }

            recvSocket6?.Dispose();
        }
    }

    private async Task ReceiveLoopAsync(Socket recvSocket, byte[] buffer, Socket sendSocket, IPEndPoint outEndpoint, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            int received;
            try
            {
                received = await recvSocket.ReceiveAsync(buffer, SocketFlags.None, ct);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                // Windows 上 UDP 收到 ICMP「連接埠不可達」時會丟這個例外，不影響後續接收
                continue;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.MessageSize or SocketError.NetworkReset or SocketError.Interrupted)
            {
                // 單一封包異常（過大或被中斷）不應讓整個直輸工作階段重啟
                _logger.LogDebug("直輸接收略過一個異常封包：{Message}", ex.Message);
                continue;
            }

            if (received <= 0)
            {
                continue;
            }

            var packet = buffer.AsMemory(0, received);
            var count = Interlocked.Increment(ref _rxPackets);
            if (count == 1)
            {
                _logger.LogInformation("直輸模式已收到第一個封包，開始轉送");
            }

            // 記錄這個封包帶來了哪一類資料，用來判斷「現在是否真的有輸入」
            OscPassthroughFilter.Detect(packet.Span, out var hasEye, out var hasFace);
            var now = Environment.TickCount64;
            if (hasEye)
            {
                var lastEye = Volatile.Read(ref _lastEyeTick);
                if (lastEye < 0 || now - lastEye > EyeRunGapMs)
                {
                    Volatile.Write(ref _eyeRunStartTick, now);
                }

                Volatile.Write(ref _lastEyeTick, now);
            }

            if (hasFace)
            {
                Volatile.Write(ref _lastFaceTick, now);
            }

            UpdateActivity();

            // 每個封包都即時讀取開關，切換時立刻生效
            var forward = OscPassthroughFilter.Filter(packet, _settings.ForwardEye && IsEyeEstablished(), _settings.ForwardFace);

            if (forward.IsEmpty)
            {
                Interlocked.Increment(ref _filteredPackets);
                continue;
            }

            try
            {
                // 同一個 await 完成後才會回頭收下一包，所以直接引用接收緩衝區是安全的
                await sendSocket.SendToAsync(forward, SocketFlags.None, outEndpoint, ct);
                Interlocked.Increment(ref _fwdPackets);
            }
            catch (SocketException ex)
            {
                // 之前只記 Debug，VRChat 沒收到時使用者完全看不到原因
                var errors = Interlocked.Increment(ref _sendErrors);
                if (errors is 1 or 100 or 1000)
                {
                    _logger.LogWarning("直輸轉送到 {Out} 失敗（第 {N} 次）：{Message}", outEndpoint, errors, ex.Message);
                }
            }
        }
    }

    private bool IsEyeEstablished()
    {
        var run = Volatile.Read(ref _eyeRunStartTick);
        var last = Volatile.Read(ref _lastEyeTick);
        return run >= 0 && last >= 0 && last - run >= EyeHoldMs;
    }

    private static bool IsRecent(long tick, long now) => tick >= 0 && now - tick < InputTimeoutMs;

    /// <summary>
    /// 依「最近有沒有收到資料」更新狀態。沒有資料輸入 = 視同未啟用，本軟體自己的資料照常輸出。
    /// </summary>
    private void UpdateActivity(bool forceText = false)
    {
        var now = Environment.TickCount64;
        ApplyActivity(
            IsEyeEstablished() && IsRecent(Volatile.Read(ref _lastEyeTick), now),
            IsRecent(Volatile.Read(ref _lastFaceTick), now),
            Interlocked.Read(ref _rxPackets),
            Interlocked.Read(ref _fwdPackets),
            Interlocked.Read(ref _filteredPackets),
            Interlocked.Read(ref _sendErrors),
            forceText);
    }

    /// <summary>
    /// 旗標（IsActive 等）一律更新；狀態文字只在設定頁展開時才組，並限制更新頻率。
    /// 託管版與原生版共用，差別只在計數與「最近有沒有資料」從哪裡來。
    /// </summary>
    private void ApplyActivity(bool eyeRecent, bool faceRecent, long rx, long fwd, long filtered, long errors, bool forceText)
    {
        var now = Environment.TickCount64;

        var eyeActive = _settings.ForwardEye && eyeRecent;
        var faceActive = _settings.ForwardFace && faceRecent;

        // 這幾個旗標會影響實際輸出，不論畫面有沒有展開都要維持正確（值沒變時不會觸發通知）
        _settings.IsEyeActive = eyeActive;
        _settings.IsFaceActive = faceActive;
        _settings.IsActive = eyeActive || faceActive;

        // 設定頁的直輸區塊收闔時完全不組狀態文字，省下字串配置與 UI 更新
        if (!_settings.IsStatusExpanded)
        {
            return;
        }

        // 展開時限制更新頻率，避免每個封包都刷一次 UI
        if (!forceText)
        {
            var last = Volatile.Read(ref _lastStatusTextTick);
            if (last >= 0 && now - last < StatusTextIntervalMs)
            {
                return;
            }
        }

        Volatile.Write(ref _lastStatusTextTick, now);

        if (!eyeRecent && !faceRecent)
        {
            var text = $"等待其他軟體輸入資料（尚未啟用）：{_listenText}";
            if (rx > 0)
            {
                text += $"（曾收到 {rx} 個封包，已逾時）";
            }

            _settings.Status = text;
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
            _settings.Status = $"運作中：正在轉發 {string.Join("、", parts)}（{_listenText}；收 {rx}／轉 {fwd}／濾掉 {filtered}／失敗 {errors}）";
        }
    }

    // ───────────────────────── 原生（Rust）引擎 ─────────────────────────

    /// <summary>
    /// 用 Rust 引擎跑一個工作階段。回傳 true = 這個工作階段已處理完（包含綁定失敗的錯誤狀態）；
    /// 回傳 false = 原生引擎不能用，呼叫端改走託管版。
    /// </summary>
    private async Task<bool> TryRunNativeSessionAsync(int inPort, int outPort, IPEndPoint inEndpoint, IPEndPoint outEndpoint, CancellationToken ct)
    {
        var session = NativePassthroughSession.TryStart(
            inPort, outEndpoint.Address.ToString(), outPort,
            _settings.ForwardEye, _settings.ForwardFace,
            out var status, out var nativeMessage);

        if (session == null)
        {
            if (status == NativePassthroughSession.StatusBindFailed)
            {
                var message = $"無法綁定直輸接收連接埠 {inPort}（可能已被其他程式占用）：{nativeMessage}";
                _logger.LogWarning(message);
                SetStatus(false, message);
                await Task.Delay(Timeout.Infinite, ct);
                return true;
            }

            if (status != NativePassthroughSession.StatusBadDestination)
            {
                // 原生引擎本身出問題：之後都改用託管版
                NativePassthrough.Disable();
            }

            _logger.LogWarning("原生直輸引擎無法啟動（代碼 {Status}：{Message}），改用託管版本", status, nativeMessage);
            return false;
        }

        using (session)
        {
            Interlocked.Exchange(ref _lastStatusTextTick, -1);
            var errorLogIndex = 0;
            var firstPacketLogged = false;
            var listenTextSet = false;

            _native = session;
            try
            {
                // 啟動到這裡之間若剛好改了開關，補推一次，確保兩邊一致
                session.SetForward(_settings.ForwardEye, _settings.ForwardFace);

                while (!ct.IsCancellationRequested)
                {
                    if (!session.TryGetStats(out var stats))
                    {
                        throw new InvalidOperationException("無法讀取原生直輸引擎的狀態");
                    }

                    if (!listenTextSet)
                    {
                        _listenText = $"{inEndpoint}{(stats.Ipv6 != 0 ? $"、[::1]:{inPort}" : "")} → {outEndpoint}";
                        _logger.LogInformation("直輸模式已就緒（原生引擎）：監聽 {Listen}，收到資料後轉送到 {Out}", inEndpoint, outEndpoint);
                        listenTextSet = true;
                    }

                    if (!firstPacketLogged && stats.Rx > 0)
                    {
                        _logger.LogInformation("直輸模式已收到第一個封包，開始轉送");
                        firstPacketLogged = true;
                    }

                    while (errorLogIndex < SendErrorLogThresholds.Length && stats.SendErrors >= (ulong)SendErrorLogThresholds[errorLogIndex])
                    {
                        _logger.LogWarning("直輸轉送到 {Out} 失敗（第 {N} 次）：{Message}", outEndpoint, SendErrorLogThresholds[errorLogIndex], session.LastError());
                        errorLogIndex++;
                    }

                    if (stats.Failed != 0)
                    {
                        // 接收執行緒掛了：丟出去，外層會記錄、等一秒、再開一個新的工作階段
                        throw new InvalidOperationException($"原生直輸接收執行緒異常結束：{session.LastError()}");
                    }

                    ApplyNativeStats(stats, forceText: false);
                    await Task.Delay(NativePollMs, ct);
                }
            }
            finally
            {
                _native = null;
            }
        }

        return true;
    }

    private void ApplyNativeStats(NativePassthroughStats stats, bool forceText)
    {
        ApplyActivity(
            stats.EyeAgeMs >= 0 && stats.EyeAgeMs < InputTimeoutMs,
            stats.FaceAgeMs >= 0 && stats.FaceAgeMs < InputTimeoutMs,
            (long)stats.Rx, (long)stats.Fwd, (long)stats.Filtered, (long)stats.SendErrors,
            forceText);
    }

    /// <summary>設定頁剛展開時立刻刷新一次狀態文字，不用等下一次輪詢。</summary>
    private void RefreshStatusNow()
    {
        var native = _native;
        if (native != null)
        {
            if (native.TryGetStats(out var stats))
            {
                ApplyNativeStats(stats, forceText: true);
            }

            return;
        }

        UpdateActivity(forceText: true);
    }

    private void SetStatus(bool active, string status)
    {
        _settings.IsEyeActive = false;
        _settings.IsFaceActive = false;
        _settings.IsActive = active;
        _settings.Status = status;
    }
}
