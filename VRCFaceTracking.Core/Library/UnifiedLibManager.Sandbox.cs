using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using VRCFaceTracking.Core.Models;
using VRCFaceTracking.Core.Sandboxing;
using VRCFaceTracking.Core.Sandboxing.IPC;

namespace VRCFaceTracking.Core.Library;

public partial class UnifiedLibManager
{
    private void OnSandboxPacketReceived(in IpcPacket packet, in int port)
    {
        // Special cases for modules we don't know of yet
        var packetType = packet.GetPacketType();
        if (packetType == IpcPacket.PacketType.Handshake)
        {
            HandleHandshake((HandshakePacket)packet, port);
            return;
        }
        if (packetType == IpcPacket.PacketType.EventLog)
        {
            _moduleLogger.Log(((EventLogPacket)packet).LogLevel, ((EventLogPacket)packet).Message);
            return;
        }
        
        var moduleIndex = FindModuleIndexByPort(port);
        if (moduleIndex == null)
        {
            return;
        }

        switch (packet.GetPacketType())
        {
            case IpcPacket.PacketType.ReplyGetSupported:
                HandleReplyGetSupported((ReplySupportedPacket)packet, port, moduleIndex.Value);
                break;

            case IpcPacket.PacketType.ReplyInit:
                HandleReplyInit((ReplyInitPacket)packet, port, moduleIndex.Value);
                break;

            case IpcPacket.PacketType.ReplyUpdate:
                HandleReplyUpdate((ReplyUpdatePacket)packet, moduleIndex.Value);
                break;
        }
    }

    private int? FindModuleIndexByPort(int port)
    {
        for (var i = 0; i < AvailableSandboxModules.Count; i++)
        {
            if (AvailableSandboxModules[i].SandboxProcessPort == port)
            {
                return i;
            }
        }
        
        return null;
    }

    private void HandleHandshake(HandshakePacket pkt, int port)
    {
        lock (AvailableSandboxModules)
        {
            // Look for a module we already spawned with this PID.
            for (var i = 0; i < AvailableSandboxModules.Count; i++)
            {
                if (AvailableSandboxModules[i].SandboxProcessPID != pkt.PID)
                {
                    continue;
                }

                var existing = AvailableSandboxModules[i];
                existing.SandboxProcessPort = port;
                AvailableSandboxModules[i] = existing;

                _logger.LogInformation("正在初始化 {module}…", existing.ModuleClassName);
                AttemptSandboxedModuleInitialize(existing);
                return;
            }

            var runtimeInfo = new ModuleRuntimeInfo
            {
                SandboxProcessPID  = pkt.PID,
                SandboxProcessPort = port,
                SandboxModulePath  = pkt.ModulePath,
                IsActive           = true,
                Process            = Process.GetProcessById(pkt.PID),
                ModuleClassName    = Path.GetFileNameWithoutExtension(pkt.ModulePath),
                ModuleInformation  = new(),
                EventBus           = new(),
            };
            AvailableSandboxModules.Add(runtimeInfo);

            _logger.LogInformation("正在初始化 {module}…", runtimeInfo.ModuleClassName);
            AttemptSandboxedModuleInitialize(runtimeInfo);
        }
    }

    private async void HandleReplyGetSupported(ReplySupportedPacket reply, int port, int moduleIndex)
    {
        var module = AvailableSandboxModules[moduleIndex];
        var moduleConfig = await _moduleConfigurationService.LoadModule(module.ModuleMetadata.ModuleId);
        
        module.SupportsEyeTracking        = module.SupportsEyeTracking        && reply.eyeAvailable;
        module.SupportsExpressionTracking = module.SupportsExpressionTracking && reply.expressionAvailable;

        var forceEnabled = moduleConfig.ModeValue == ModuleMode.ForceEnabled;
        var initPacket = new EventInitPacket
        {
            // 強制開啟的模組：即使其他模組已經在使用，也一樣初始化
            expressionAvailable = (forceEnabled || ExpressionStatus == ModuleState.Uninitialized) && moduleConfig.ExpressionEnabled,
            eyeAvailable        = (forceEnabled || EyeStatus == ModuleState.Uninitialized) && moduleConfig.EyesEnabled,
        };
        _logger.LogInformation("已取得模組 {module} 的支援資訊。表情：{expr} 眼球：{eye}…",
            module.ModuleClassName, initPacket.expressionAvailable, initPacket.eyeAvailable);
        _sandboxServer.SendData(initPacket, port);
    }

    private async void HandleReplyInit(ReplyInitPacket reply, int port, int moduleIndex)
    {
        var module = AvailableSandboxModules[moduleIndex];
        var moduleConfig = await _moduleConfigurationService.LoadModule(module.ModuleMetadata.ModuleId);

        module.ModuleInformation.Name = reply.ModuleInformationName;
        module.SupportsEyeTracking = module.SupportsEyeTracking && reply.eyeSuccess;
        module.SupportsExpressionTracking =
            module.SupportsExpressionTracking && reply.expressionSuccess;

        _logger.LogInformation("已取得模組 {module} 的初始化結果。眼球：{eye} 表情：{expr}…",
            module.ModuleClassName, reply.eyeSuccess, reply.expressionSuccess);

        NoteInitReply();

        // Skip modules that failed to init anything
        if (!reply.eyeSuccess && !reply.expressionSuccess)
        {
            RefreshLoadedModulesUi();
            return;
        }

        if (EyeStatus != ModuleState.Active) EyeStatus = reply.eyeSuccess ? ModuleState.Active : ModuleState.Uninitialized;
        if (ExpressionStatus != ModuleState.Active) ExpressionStatus = reply.expressionSuccess ? ModuleState.Active : ModuleState.Uninitialized;

        module.ModuleInformation.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is not (nameof(ModuleMetadataInternal.Active)
                                       or nameof(ModuleMetadataInternal.UsingEye)
                                       or nameof(ModuleMetadataInternal.UsingExpression)))
            {
                return;
            }

            module.Status = module.ModuleInformation.Active ? ModuleState.Active : ModuleState.Idle;
            _sandboxServer.SendData(
                new EventStatusUpdatePacket
                {
                    ModuleState     = module.Status,
                    UsingEye        = module.ModuleInformation.UsingEye,
                    UsingExpression = module.ModuleInformation.UsingExpression,
                },
                port);
        };

        module.ModuleInformation.InitializedEye = (moduleConfig?.EyesEnabled ?? true) && reply.eyeSuccess;
        module.ModuleInformation.InitializedExpression = (moduleConfig?.ExpressionEnabled ?? true) && reply.expressionSuccess;
        module.ModuleInformation.Active          = true;
        module.ModuleInformation.StaticImages    = reply.IconDataStreams;
        ReassessPriorityUsings();
        
        _sendCoordinator.RegisterModule(port);
        EnsureModuleThreadStartedSandboxed(module);

        _logger.LogInformation("已透過 {module} 初始化追蹤，正在重新評估優先順序", module.ModuleClassName);
        RefreshLoadedModulesUi();
    }

    private void ReassessPriorityUsings()
    {
        foreach (var module in AvailableSandboxModules)
        {
            module.ModuleInformation.UsingEye = false;
            module.ModuleInformation.UsingExpression = false;
        }

        foreach (var module in AvailableSandboxModules.OrderBy(x => x.ModuleInformation.Priority))
        {
            // I wouldn't otherwise check moduleConfig for this, but we can't trust modules for accuracy
            module.ModuleInformation.UsingEye = module.ModuleInformation.InitializedEye &&
                                                AvailableSandboxModules.All(x => !x.ModuleInformation.UsingEye);
            module.ModuleInformation.UsingExpression = module.ModuleInformation.InitializedExpression &&
                                                       AvailableSandboxModules.All(x =>
                                                           !x.ModuleInformation.UsingExpression);
        }
    }

    private void NoteInitReply()
    {
        if (_pendingInits > 0)
        {
            _pendingInits--;
        }

        if (_pendingInits <= 0)
        {
            _isInitializing = false;
        }
    }

    private void HandleReplyUpdate(ReplyUpdatePacket reply, int moduleIndex)
    {
        var module = AvailableSandboxModules[moduleIndex];
        if (module.Status != ModuleState.Active || !module.ModuleInformation.Active)
        {
            return;
        }

        if (module.ModuleInformation.UsingEye)
        {
            reply.UpdateGlobalEyeState();
        }
        if (module.ModuleInformation.UsingExpression)
        {
            reply.UpdateGlobalExpressionState();
        }
        reply.UpdateHeadState();

        _sendCoordinator.NotifyReply(module.SandboxProcessPort);
    }

    private async Task InitialiseSandboxesBase(IEnumerable<InstallableTrackingModule> modules)
    {
        foreach (var module in modules)
        {
            var dll = module.AssemblyLoadPath;
            var config = await _moduleConfigurationService.LoadModule(module.ModuleId);
            if (config is { ModeValue: ModuleMode.Disabled })
            {
                _logger.LogInformation("模組 {module} 已在模組管理中關閉，略過載入", Path.GetFileNameWithoutExtension(dll));
                continue;
            }
            if (config is { ExpressionEnabled: false, EyesEnabled: false }) continue;
            
            try
            {
                var sandboxProcess = Process.Start(new ProcessStartInfo(
                    _sandboxProcessPath,
                    $"--port {_sandboxServer.Port} --module-path \"{dll}\" --parent-pid {Environment.ProcessId}")
                {
                    // 模組處理程序是背景工作，不論 Debug / Release 都不要跳出 CMD 視窗
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
#if DEBUG
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
#endif
                });

#if DEBUG
                new Thread(() =>
                {
                    var output = sandboxProcess.StandardOutput.ReadToEnd()
                               + sandboxProcess.StandardError.ReadToEnd();
                    sandboxProcess.WaitForExit();
                    Debug.WriteLine(output);
                }).Start();
#endif

                var runtimeInfo = new ModuleRuntimeInfo
                {
                    SandboxProcessPID  = sandboxProcess.Id,
                    SandboxProcessPort = -1,
                    SandboxModulePath  = dll,
                    IsActive           = true,
                    Process            = sandboxProcess,
                    ModuleClassName    = Path.GetFileNameWithoutExtension(dll),
                    ModuleInformation  = new() {Priority = config.Priority},
                    ModuleMetadata     = module,
                    EventBus           = new(),
                };
                lock (AvailableSandboxModules)
                {
                    _logger.LogDebug("已使用 dll {dllPath} 啟動沙盒處理程序", dll);
                    AvailableSandboxModules.Add(runtimeInfo);
                }
            }
            catch (Exception e)
            {
                _logger.LogWarning("{error} 無法為 {path} 啟動沙盒處理程序，已略過…", e.Message, dll);
            }
        }
    }

    private void EnsureModuleThreadStartedSandboxed(ModuleRuntimeInfo module)
    {
        if (_moduleThreads.Any(existing =>
                existing.SandboxProcessPID  == module.SandboxProcessPID &&
                existing.SandboxProcessPort == module.SandboxProcessPort))
        {
            return;
        }

        var port = module.SandboxProcessPort;
        var cts = new CancellationTokenSource();
        var thread = new Thread(() =>
        {
            _logger.LogDebug("正在啟動 {module} 的執行緒", module.GetType().Name);
            var updatePacket = new EventUpdatePacket();
            while (!cts.IsCancellationRequested)
            {
                Thread.Sleep(10); // 100Hz
                _sandboxServer.SendData(updatePacket, port);
            }
            _logger.LogDebug("{module} 的執行緒已結束", module.GetType().Name);
        });
        thread.Start();

        module.UpdateCancellationToken = cts;
        module.UpdateThread = thread;
        _moduleThreads.Add(module);
    }

    private void AttemptSandboxedModuleInitialize(ModuleRuntimeInfo module)
    {
        var packet = new EventInitGetSupported();

        if (module.SandboxProcessPID != -1 && module.SandboxProcessPort > 0)
        {
            _sandboxServer.SendData(packet, module.SandboxProcessPort);
        }
        else
        {
            module.EventBus.Enqueue(new QueuedPacket
            {
                packet = packet,
                destinationPort = module.SandboxProcessPort,
            });
        }
    }

    private async Task<bool> TeardownModuleSandboxed(ModuleRuntimeInfo module)
    {
        _logger.LogInformation("正在關閉 {module} ", module.ModuleClassName);

        _sendCoordinator.UnregisterModule(module.SandboxProcessPort);
        _sandboxServer.SendData(new EventTeardownPacket(), module.SandboxProcessPort);

        if (module.UpdateCancellationToken != null)
        {
            await module.UpdateCancellationToken.CancelAsync();
        }

        if (!(module.Process?.HasExited ?? true))
        {
            _logger.LogDebug("模組處理程序尚未結束");
            try
            {
                if (!(module.Process?.WaitForExit(200) ?? false))
                {
                    _logger.LogDebug("模組 {id} 未正常結束，正在強制終止…", module.Process?.Id ?? -1);
                    module.Process?.Kill(entireProcessTree: true);

                    if (!(module.Process?.WaitForExit(2000) ?? false))
                    {
                        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                        {
                            // taskkill /F /T has a higher success rate than Process.Kill for stubborn processes.
                            using var killer = Process.Start(new ProcessStartInfo
                            {
                                FileName = "taskkill",
                                Arguments = $"/F /T /PID {module.Process.Id}",
                                CreateNoWindow = true,
                                UseShellExecute = false,
                            });
                            killer?.WaitForExit(2000);
                        }
                        else
                        {
                            _logger.LogCritical("處理程序 {id} 已成殭屍或卡在核心 I/O，需要手動處理。", module.Process.Id);
                        }
                        return false;
                    }
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                // OpenProcessEx can fail with ACCESS_DENIED (e.g. process has higher privileges).
                _logger.LogError($"嘗試終止 PID {module.Process.Id} 的處理程序時發生 win32 錯誤 ({ex})");
            }
            catch (Exception ex)
            {
                _logger.LogError($"嘗試終止 PID {module.Process.Id} 的處理程序時發生例外 ({ex.HResult}) {ex.Message}");
            }
        }

        if (module.UpdateThread?.IsAlive ?? false)
        {
            var moduleName = module.ModuleInformation?.Name ?? module.ModuleClassName ?? "Unknown";
            _logger.LogDebug("正在等待 {module} 的執行緒結束…", moduleName);
            module.UpdateThread?.Join(500);
        }

        return true;
    }
}
