using Microsoft.Extensions.Logging;

namespace VRCFaceTracking.Core.Services;

public class LogFileLogger : ILogger
{
    private readonly string _categoryName;
    private readonly StreamWriter _file;

    public LogFileLogger(string categoryName, StreamWriter file)
    {
        _categoryName = categoryName;
        _file = file;
    }

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => default!;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception exception,
        Func<TState, Exception, string> formatter)
    {
        // 所有分類共用同一個 StreamWriter，用它自己當鎖即可（比跨處理程序的 Mutex 便宜很多）
        lock (_file)
        {
            try
            {
                // Log events from sub-processes have the unique category name "\0VRCFT\0"
                if ( _categoryName == "\0VRCFT\0" )
                {
                    _file.Write($"{formatter(state, exception)}\n");
                }
                else
                {
                    _file.Write($"[{_categoryName}] {logLevel}: {formatter(state, exception)}\n");
                }

                // 以前每一行都 Flush（再加上 WriteThrough），啟動時上百行日誌就是上百次同步寫碟。
                // 現在只有警告以上才立刻寫出，其餘交給 LogFileProvider 的定時器每 250ms 一起寫。
                if (logLevel >= LogLevel.Warning)
                {
                    _file.Flush();
                }
            }
            catch
            {
                // Ignore cus sandboxing causes a lot of issues here
            }
        }
    }
}