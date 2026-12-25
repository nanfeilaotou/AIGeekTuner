global using static AIGeekTuner.Tests.TestSupport.RepositoryFiles;
using System.IO;

namespace AIGeekTuner.Tests.TestSupport;

internal static class RepositoryFiles
{
    internal static string FindRepositoryFile(string relativePath)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "AIGeekTuner.sln")))
                continue;

            var file = Path.Combine(dir.FullName, relativePath);
            return File.Exists(file) ? file : throw new FileNotFoundException(relativePath);
        }
        throw new DirectoryNotFoundException("找不到 AIGeekTuner.sln 所在目录。");
    }
}
