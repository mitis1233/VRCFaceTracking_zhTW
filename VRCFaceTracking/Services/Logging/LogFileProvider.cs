using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VRCFaceTracking.Core.Services;

namespace VRCFaceTracking.Services.Logging;

[ProviderAlias("Debug")]
public class LogFileProvider : ILoggerProvider
{
    private readonly StreamWriter? _writer;
    private readonly Timer? _flushTimer;
    
    public LogFileProvider()
    {
        try
        {
            if (!Directory.Exists(Core.Utils.UserAccessibleDataDirectory)) // Eat my ass windows
                Directory.CreateDirectory(Core.Utils.UserAccessibleDataDirectory);

            var logPath = Path.Combine(Core.Utils.UserAccessibleDataDirectory, "latest.log");

            // 不再使用 WriteThrough：它會讓每次 Flush 都等到資料真正落到磁碟
            var file = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 4096,
                FileOptions.None);
            _writer = new StreamWriter(file);

            // 一般等級的日誌由定時器批次寫出；結束時也補寫一次，避免最後幾行遺失
            _flushTimer = new Timer(_ => FlushWriter(), null, 250, 250);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushWriter();
            AppDomain.CurrentDomain.UnhandledException += (_, _) => FlushWriter();
        }
        catch
        {

        }
    }
    
    private readonly ConcurrentDictionary<string, LogFileLogger> _loggers =
        new(StringComparer.OrdinalIgnoreCase);

    public ILogger CreateLogger(string categoryName)
    {
        if (_writer != null)
        {
            return _loggers.GetOrAdd(categoryName, name => new LogFileLogger(name, _writer));
        }

        return NullLogger.Instance;
    }

    private void FlushWriter()
    {
        if (_writer == null)
        {
            return;
        }

        try
        {
            lock (_writer)
            {
                _writer.Flush();
            }
        }
        catch
        {
            // 檔案可能已被關閉，忽略
        }
    }

    public void Dispose()
    {
        _flushTimer?.Dispose();
        FlushWriter();
        _loggers.Clear();
    }
}