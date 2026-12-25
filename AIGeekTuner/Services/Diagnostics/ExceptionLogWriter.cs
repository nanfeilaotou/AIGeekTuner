using System.Diagnostics;
using System.Globalization;
using System.IO;
using AIGeekTuner.Services.Storage;

namespace AIGeekTuner.Services.Diagnostics;

/// <summary>source 只接受程序内操作名。异常消息、堆栈路径和内部异常文本均可能含用户输入。</summary>
public static class ExceptionLogWriter
{
    private static readonly object WriteGate = new();

    public static void Write(Exception exception, string source)
    {
        if (exception is null) return;
        try
        {
            var directory = ApplicationDataPaths.Default.LogsDirectory;
            var now = DateTimeOffset.Now;
            var path = Path.Combine(directory, $"exceptions-{now.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");
            var root = exception.GetBaseException();
            var operation = source.Replace('\r', ' ').Replace('\n', ' ');
            var line = $"[{now:O}] source={operation} type={root.GetType().FullName} hresult=0x{root.HResult:X8}";

            lock (WriteGate)
            {
                Directory.CreateDirectory(directory);
                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
        catch (Exception error)
        {
            Trace.WriteLine($"ExceptionLogWriter failed: {error.GetType().Name}");
        }
    }
}
