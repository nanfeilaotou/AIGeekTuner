using System.Diagnostics;
using System.IO;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.Lab;

internal static class AnalyzerBenchmark
{
    public static object Run(string root)
    {
        var store = new TelemetrySessionStore(root);
        var warmup = Create(100);
        for (var i = 0; i < 4; i++)
            TelemetrySessionAnalyzer.Analyze(warmup);
        store.Save(warmup);
        store.LoadMetadata(out _);

        var rows = new List<object>();
        foreach (var count in new[] { 1000, 5000, 10000, 21600 })
        {
            var session = Create(count);
            var summary = TelemetrySessionAnalyzer.Analyze(session);
            var analyze = Measure(() => summary = TelemetrySessionAnalyzer.Analyze(session));
            var completed = session with { Summary = summary };
            var save = Measure(() => store.Save(completed));
            var metadata = Measure(() => store.LoadMetadata(out _));
            var bytes = new FileInfo(store.PathOf(session.Id)).Length;
            rows.Add(new { count, series = 2, top = summary.TopEvents.Count, analyze, save, metadata, bytes });
            store.Delete(session.Id);
        }
        return new { runtime = Environment.Version.ToString(), rows };
    }

    private static object Measure(Action action)
    {
        var durations = new List<double>();
        var allocations = new List<long>();
        for (var i = 0; i < 5; i++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            action();
            durations.Add(Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 3));
            allocations.Add(GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return new { ms = durations, allocated = allocations };
    }

    private static TelemetryRecordingSession Create(int count)
    {
        var start = DateTimeOffset.UnixEpoch;
        var session = TelemetryRecordingSession.Start(1000, start);
        var device = TelemetryDeviceIdentity.Cpu("Demo CPU");
        for (var i = 1; i <= count; i++)
        {
            var at = start.AddSeconds(i);
            var peak = i % 2 == 0;
            session.AddSample(new TelemetrySample(i, at, 10,
            [
                new(TelemetryMetricKey.CpuTotalUtilization, peak ? 90 : 30, TelemetryUnit.Percent,
                    device, TelemetrySourceKind.HwInfo, "load", null, at),
                new(TelemetryMetricKey.CpuPackageTemperature, peak ? 70 : 64, TelemetryUnit.Celsius,
                    device, TelemetrySourceKind.HwInfo, "temp", null, at)
            ]));
        }
        return session with { Status = RecordingStatus.Completed, CompletedAtUtc = start.AddSeconds(count) };
    }
}
