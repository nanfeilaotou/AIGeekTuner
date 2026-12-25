using System.IO;
using System.Runtime.CompilerServices;

namespace AIGeekTuner.Tests.TestSupport;

internal static class IsolatedTestData
{
    // 必须早于第一次访问 ApplicationDataPaths.Default，覆盖真实 MainWindow 及异常日志。
    [ModuleInitializer]
    internal static void Initialize()
    {
        var root = Directory.CreateTempSubdirectory("AIGeekTuner-tests-");
        Environment.SetEnvironmentVariable("AIGEEKTUNER_DATA_DIR", root.FullName);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { root.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        };
    }
}
