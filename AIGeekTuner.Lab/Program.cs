using System.IO;
using System.Text.Json;
using AIGeekTuner.Lab;

// 每次实验都有独占数据根，禁止回退到用户目录。
var scratch = Directory.CreateTempSubdirectory("AIGeekLab-");
Environment.SetEnvironmentVariable("AIGEEKTUNER_DATA_DIR", scratch.FullName);
try
{
    object result = args switch
    {
        ["analyzer"] => AnalyzerBenchmark.Run(scratch.FullName),
        _ => throw new ArgumentException("Usage: dotnet run --project AIGeekTuner.Lab -c Release -- analyzer")
    };
    Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
}
finally
{
    scratch.Delete(recursive: true);
}
