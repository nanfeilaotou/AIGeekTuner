using System.Diagnostics;
using System.IO;
using System.Reflection;
using AIGeekTuner.Services.Storage;

namespace AIGeekTuner.Services.SessionAnalysis;

internal static class DemoLauncher
{
    public const string Compare = "compare";
    public static bool NeedsIsolatedWindow => !ApplicationDataPaths.IsDemoLaunch &&
        Assembly.GetEntryAssembly() == typeof(App).Assembly;

    public static string Requested => Environment.GetCommandLineArgs().FirstOrDefault(
        arg => arg is OfflineCase.NoGap or OfflineCase.NoIncident or Compare) ?? OfflineCase.Id;

    // 正常运行时不把合成数据写入用户历史。只允许当前桌面可执行文件和固定案例名。
    public static void Start(string id)
    {
        if (id is not (OfflineCase.Id or OfflineCase.NoGap or OfflineCase.NoIncident or Compare))
            throw new ArgumentException("未知示例。");
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("未找到程序入口。");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(App).Assembly.Location);
        start.ArgumentList.Add("--demo");
        start.ArgumentList.Add(id);
        start.Environment.Remove("AIGEEKTUNER_SERVICE_TOKEN");
        start.Environment.Remove("AIGEEKTUNER_SERVICE_PORT");
        start.Environment.Remove("AIGEEKTUNER_OLLAMA_MODEL");
        using var child = Process.Start(start) ?? throw new InvalidOperationException("无法打开独立示例窗口。");
    }
}
