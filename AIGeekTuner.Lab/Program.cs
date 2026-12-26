using System.IO;
using System.Text.Json;
using AIGeekTuner.Lab;

if (args is ["record-child"])
{
    await RecorderExperiment.Child();
    return;
}

// 每次实验都有独占数据根，禁止回退到用户目录。
var scratch = Directory.CreateTempSubdirectory("AIGeekLab-");
Environment.SetEnvironmentVariable("AIGEEKTUNER_DATA_DIR", scratch.FullName);
try
{
    object result = args switch
    {
        ["interrupt"] => await RecorderExperiment.Interrupt(scratch.FullName),
        ["hold-writer"] => await RecorderExperiment.HoldWriter(),
        ["soak", var seconds, var ms, var mode] when mode is "hardware" or "synthetic"
            => await RecorderExperiment.Soak(int.Parse(seconds), int.Parse(ms), mode == "synthetic"),
        ["database"] => await DatabaseBenchmark.Run(scratch.FullName),
        ["windows"] => await DatabaseBenchmark.CompareWindows(scratch.FullName, 250),
        ["windows", var batch] => await DatabaseBenchmark.CompareWindows(scratch.FullName, int.Parse(batch)),
        ["navigate"] => await WindowReview.Run(NavigationExperiment.Measure),
        ["cursor"] => await WindowReview.Run(CursorExperiment.Measure),
        ["queue-loss"] => await QueueLossExperiment.Run(scratch.FullName),
        ["record-and-query"] => await ConcurrentRecording.Run(false),
        ["record-and-query", "--limit"] => await ConcurrentRecording.Run(true),
        ["deepseek-sample", "--allow-paid", var size] when size is "pair" or "all"
            => await ModelExperiment.Run(scratch.FullName, size == "all"),
        ["desktop-soak", var duration] => await WindowReview.Run(window => DesktopSoak.Run(window, int.Parse(duration))),
        ["interact", var pairs, var seconds] => await WindowReview.Run(window =>
            InteractionSoak.Run(window, int.Parse(pairs), int.Parse(seconds))),
        ["review", var output] => await WindowReview.Run(window => WindowReview.Inspect(window, output)),
        ["clip", var output] => await WindowReview.Run(window => WindowClip.Record(window, output)),
        ["evaluate"] => await Evaluation.Run(),
        ["analyzer"] => AnalyzerBenchmark.Run(scratch.FullName),
        _ => throw new ArgumentException("Usage: analyzer | database | windows [50|100|250|500] | evaluate | interrupt | hold-writer | review <dir> | clip <dir> | cursor | queue-loss | record-and-query [--limit] | navigate | interact <pairs> <seconds> | desktop-soak <seconds> | soak <seconds> <ms> hardware|synthetic")
    };
    Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
}
finally
{
    scratch.Delete(recursive: true);
}
