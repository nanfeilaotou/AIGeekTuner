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

    // 长时间实验按真实时钟调度。每 10 分钟注入一帧缺测，每 5 分钟切换一次来源。
    private sealed class StabilityHub : ITelemetryHub
    {
        private int _sequence;
        private readonly TelemetryDeviceIdentity _cpu = TelemetryDeviceIdentity.Cpu("Synthetic CPU");
        private readonly TelemetryDeviceIdentity _gpu = TelemetryDeviceIdentity.GpuByIndex(0, "Synthetic GPU");

        public Task<TelemetrySnapshot> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var at = DateTimeOffset.UtcNow;
            var n = ++_sequence;
            var source = n / 300 % 2 == 0 ? TelemetrySourceKind.HwInfo : TelemetrySourceKind.Aida64;
            var wave = Math.Sin(n / 40d);
            TelemetryReading Reading(TelemetryDeviceIdentity device, TelemetryMetricKey metric,
                TelemetryUnit unit, double value) => new(metric, value, unit, device, source, metric.Value, "synthetic", at);
            TelemetryReading[] rows = n % 600 == 0 ? [] :
            [
                Reading(_cpu, TelemetryMetricKey.CpuTotalUtilization, TelemetryUnit.Percent, 55 + 33 * wave),
                Reading(_cpu, TelemetryMetricKey.CpuPackagePower, TelemetryUnit.Watt, 70 + 20 * wave),
                Reading(_cpu, TelemetryMetricKey.CpuPackageTemperature, TelemetryUnit.Celsius, 66 + 11 * wave),
                Reading(_cpu, TelemetryMetricKey.CpuClock, TelemetryUnit.Megahertz, 2800 + 800 * wave),
                Reading(_gpu, TelemetryMetricKey.GpuCoreUtilization, TelemetryUnit.Percent, 30 + 20 * wave),
                Reading(_gpu, TelemetryMetricKey.GpuCoreTemperature, TelemetryUnit.Celsius, 56 + 10 * wave),
                Reading(_gpu, TelemetryMetricKey.GpuBoardPower, TelemetryUnit.Watt, 50 + 20 * wave),
                Reading(_gpu, TelemetryMetricKey.GpuMemoryUsed, TelemetryUnit.Byte, 1_000_000_000 + 30_000_000 * wave)
            ];
            return Task.FromResult(new TelemetrySnapshot(at, rows,
                [new(source, rows.Length == 0 ? TelemetrySourceStatus.Unavailable : TelemetrySourceStatus.Ready,
                    "synthetic", rows.Length, at, rows.Length)], []));
        }
    }

    // 首帧时另一连接持有 SQLite 写事务。只操作本进程独享的临时库。
    public static async Task<object> HoldWriter()
    {
        const int period = 200, holdMs = 1300, count = 16;
        var archive = new SessionArchive(ApplicationDataPaths.Default);
        var db = archive.Database ?? throw new InvalidDataException("无法打开实验库。");
        var recorder = new TelemetryRecordingService(new FixtureHub(), archive, count);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.SampleCaptured += sample => { if (sample.Sequence == 1) first.TrySetResult(); };
        var clock = Stopwatch.StartNew();
        int captured;
        try
        {
            using (var connection = db.Open())
            using (var held = connection.BeginTransaction())
            {
                if (!recorder.Start(period)) throw new InvalidOperationException("未能启动录制。");
                await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(holdMs);
                captured = recorder.LiveSnapshot!.SampleCount;
                held.Rollback();
            }
            while (recorder.IsRecording && clock.Elapsed < TimeSpan.FromSeconds(12)) await Task.Delay(30);
        }
        finally { await recorder.StopAsync(); }
        var saved = db.Load(recorder.CurrentSession!.Id) ?? throw new InvalidDataException("未保存到数据库。");
        if (saved.Status != RecordingStatus.Completed || !saved.Samples.Select(f => f.Sequence)
                .SequenceEqual(Enumerable.Range(1, count)) || db.Usage().InProgressCount != 0)
            throw new InvalidDataException("丢帧、重复或录制未完成。");
        var deltas = saved.Samples.Skip(1).Select((f, i) =>
            Math.Round((f.CapturedAtUtc - saved.Samples[i].CapturedAtUtc).TotalMilliseconds, 2)).ToArray();
        return new { period, holdMs, capturedWhileLocked = captured, saved = saved.Samples.Count,
            maxGapMs = deltas.Max(), elapsedMs = clock.ElapsedMilliseconds, deltas };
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
        ITelemetryHub hub = synthetic ? new StabilityHub() : TelemetryHub.CreateDefault();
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

        var empty = saved.Samples.Count(s => s.Readings.Count == 0);
        var reachedLimit = saved.Samples.Count == TelemetryRecordingService.MaxSamples;
        if (synthetic && (empty != saved.Samples.Count / 600 ||
            saved.Summary!.Statistics.Any(s => s.SampleCount != saved.Samples.Count - empty)
            || (seconds >= 21900 && intervalMs == 1000 && !reachedLimit)))
            throw new InvalidDataException("长录制未达到上限或缺测统计有误。");

        var intervals = saved.Samples.Zip(saved.Samples.Skip(1),
            (a, b) => (b.CapturedAtUtc - a.CapturedAtUtc).TotalMilliseconds).Order().ToArray();
        var costs = saved.Samples.Select(s => (double)s.ReadDurationMs).Order().ToArray();
        return new
        {
            type = synthetic ? "synthetic" : "hardware",
            seconds, intervalMs, captured = saved.Samples.Count,
            empty, reachedLimit, recordedSeconds = saved.Summary!.Duration.TotalSeconds,
            finalState = saved.Status.ToString(), sourceChanges = saved.Events.Count(e =>
                e.Type == TelemetrySessionEventType.MetricSourceChanged),
            measurements = saved.Samples.Sum(s => s.Readings.Count),
            // 只按目录中的指标键统计覆盖，不输出设备名称、原始标签或读数。
            coverage = saved.Summary.Statistics.GroupBy(s => s.MetricKey)
                .ToDictionary(group => group.Key, group => group.Max(s => s.SampleCount)),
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
