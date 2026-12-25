using System.Diagnostics;
using System.IO;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Storage;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.Lab;

internal static class RecorderExperiment
{
    private sealed class FixtureHub : ITelemetryHub
    {
        public Task<TelemetrySnapshot> ReadAsync(CancellationToken cancellationToken = default)
        {
            var at = DateTimeOffset.UtcNow;
            return Task.FromResult(new TelemetrySnapshot(at,
                [new(TelemetryMetricKey.CpuTotalUtilization, 42, TelemetryUnit.Percent,
                    TelemetryDeviceIdentity.Cpu("Demo CPU"), TelemetrySourceKind.HwInfo, "load", null, at)],
                [], []));
        }
    }

    public static async Task Child()
    {
        var root = Environment.GetEnvironmentVariable("AIGEEKTUNER_DATA_DIR");
        if (root == null || !Path.GetFileName(root).StartsWith("AIGeekLab-", StringComparison.Ordinal)
            || !File.Exists(Path.Combine(root, "child.marker")))
            throw new InvalidOperationException("仅允许从隔离恢复实验启动子进程。");

        var archive = new SessionArchive(ApplicationDataPaths.Default);
        var recorder = new TelemetryRecordingService(new FixtureHub(), archive);
        recorder.SampleCaptured += sample =>
        {
            if (sample.Sequence != 10) return;
            Console.WriteLine("READY");
            Console.Out.Flush();
            // 让父进程在第 10 帧、下一次检查点前终止这个实验子进程。
            Thread.Sleep(TimeSpan.FromSeconds(15));
        };
        recorder.Start(200);
        await Task.Delay(TimeSpan.FromSeconds(20));
        await recorder.StopAsync();
    }

    public static async Task<object> Interrupt(string root)
    {
        File.WriteAllText(Path.Combine(root, "child.marker"), "fixture");
        using var process = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(RecorderExperiment).Assembly.Location, "record-child" },
            RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
        }) ?? throw new InvalidOperationException("无法启动实验进程。");

        try
        {
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(12));
            if (line != "READY") throw new InvalidOperationException("子进程未就绪。");
            if (new SessionDatabase(Path.Combine(root, "Timeline")).RecoverInterrupted() != 0)
                throw new InvalidOperationException("仍存活的会话被错误恢复。");
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
        }

        var archive = new SessionArchive(ApplicationDataPaths.Default);
        var history = archive.Database!.Page().Single();
        var restored = archive.Load(history.Id)!;
        if (archive.Recovered != 1 || history.Status != RecordingStatus.Interrupted
            || restored.Samples.Count != 8 || restored.Summary?.SampleCount != 8
            || restored.CompletedAtUtc != restored.Samples[^1].CapturedAtUtc)
            throw new InvalidDataException("恢复结果不符合已提交边界。");
        return new { type = "isolated-child", observed = 10, recovered = restored.Samples.Count,
            state = restored.Status.ToString(), retryRecovered = archive.Database.RecoverInterrupted() };
    }

    public static async Task<object> Soak(int seconds, int intervalMs, bool synthetic)
    {
        if (seconds is < 10 or > 28800 || intervalMs is < 1000 or > 5000)
            throw new ArgumentOutOfRangeException(nameof(seconds));
        var archive = new SessionArchive(ApplicationDataPaths.Default);
        ITelemetryHub hub = synthetic ? new FixtureHub() : TelemetryHub.CreateDefault();
        var recorder = new TelemetryRecordingService(hub, archive);
        using var process = Process.GetCurrentProcess();
        var points = new List<object>();
        var clock = Stopwatch.StartNew();
        var cpu = process.TotalProcessorTime;
        if (!recorder.Start(intervalMs)) throw new InvalidOperationException("无法启动录制。");
        try
        {
            while (clock.Elapsed.TotalSeconds < seconds && recorder.IsRecording)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, Math.Max(0.1, seconds - clock.Elapsed.TotalSeconds))));
                process.Refresh();
                var elapsed = clock.Elapsed.TotalSeconds;
                var sampleCount = recorder.LiveSnapshot?.SampleCount ?? 0;
                var memory = process.WorkingSet64;
                var cpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds;
                var usage = archive.Database!.Usage();
                points.Add(new { elapsed = Math.Round(elapsed, 3), sampleCount, memory, cpuSeconds, usage.UsedBytes,
                    usage.FileBytes, usage.WalBytes });
                Console.Error.WriteLine($"{elapsed:F0}s, frames={sampleCount}, working_set={memory}, cpu_s={cpuSeconds:F2}");
                if (memory > 900L * 1024 * 1024 || usage.UsedBytes > 384L * 1024 * 1024)
                    throw new InvalidOperationException("实验触发资源上限。");
            }
        }
        finally
        {
            await recorder.StopAsync();
        }
        var session = recorder.CurrentSession!;
        var saved = archive.Load(session.Id)!;
        if (saved.Samples.Count != session.Samples.Count || saved.Status != RecordingStatus.Completed
            || saved.Samples.Count == 0 || recorder.LastError != null)
            throw new InvalidDataException("录制无法完整回读。");

        var intervals = saved.Samples.Zip(saved.Samples.Skip(1),
            (a, b) => (b.CapturedAtUtc - a.CapturedAtUtc).TotalMilliseconds).Order().ToArray();
        var costs = saved.Samples.Select(s => (double)s.ReadDurationMs).Order().ToArray();
        return new
        {
            type = synthetic ? "synthetic" : "hardware",
            seconds, intervalMs, captured = saved.Samples.Count,
            empty = saved.Samples.Count(s => s.Readings.Count == 0),
            measurements = saved.Samples.Sum(s => s.Readings.Count),
            gapsOver1p5Intervals = intervals.Count(g => g > intervalMs * 1.5),
            maxGapMs = intervals.DefaultIfEmpty().Max(),
            readP50Ms = TelemetrySessionAnalyzer.PercentileNearestRank(costs, 0.5),
            readP95Ms = TelemetrySessionAnalyzer.PercentileNearestRank(costs, 0.95),
            sources = saved.LatestSources.Select(s => new { source = s.Source.ToString(),
                status = s.Status.ToString(), s.CanonicalReadingCount }),
            archive = archive.Database!.Usage(), points
        };
    }
}
