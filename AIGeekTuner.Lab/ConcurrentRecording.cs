using System.Diagnostics;
using System.IO;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.Lab;

/// <summary>低频真实时钟，隔离测试库。模拟同名设备的部分缺失，与旧录制的选区分析并行。</summary>
internal static class ConcurrentRecording
{
    private sealed class PairedDevices : ITelemetryHub
    {
        private int _next;
        private readonly TelemetryDeviceIdentity _a = TelemetryDeviceIdentity.GpuByIndex(0, "同名显卡");
        private readonly TelemetryDeviceIdentity _b = TelemetryDeviceIdentity.GpuByIndex(1, "同名显卡");
        public Task<TelemetrySnapshot> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var i = _next++ % 1200;
            var now = DateTimeOffset.UtcNow;
            var source = i < 18 ? TelemetrySourceKind.HwInfo : TelemetrySourceKind.Aida64;
            TelemetryReading Value(TelemetryDeviceIdentity device, bool temperature) =>
                new(temperature ? TelemetryMetricKey.GpuCoreTemperature : TelemetryMetricKey.GpuCoreUtilization,
                    temperature ? 65 : i == 20 ? 0 : 76, temperature ? TelemetryUnit.Celsius : TelemetryUnit.Percent,
                    device, source, temperature ? "temp" : "load", "synthetic", now);
            List<TelemetryReading> readings = [Value(_a, false)];
            if (i is < 12 or > 14) readings.Add(Value(_a, true));
            if (i is < 3 or > 8) { readings.Add(Value(_b, false)); readings.Add(Value(_b, true)); }
            if (i == 17) readings.Clear();
            return Task.FromResult(new TelemetrySnapshot(now, readings, [], []));
        }
    }

    public static async Task<object> Run(bool full)
    {
        var limit = full ? TelemetryRecordingService.MaxSamples : 24;
        var period = full ? 500 : 200; // 通过录制器内部接口缩短实验时钟，产品菜单仍为 1/2/5 秒。
        var archive = new SessionArchive(ApplicationDataPaths.Default);
        var db = archive.Database ?? throw new IOException("隔离库不可用。");
        await OfflineCase.SeedAsync(db);
        var metric = db.ListMetrics(OfflineCase.Id).Single(s => s.Metric == "gpu.core.utilization");
        var t = OfflineCase.Start;
        var near = new AnalysisRange(OfflineCase.Id, metric, t.AddSeconds(183), t.AddSeconds(243).AddTicks(1),
            t.AddSeconds(213));
        var quiet = new AnalysisRange(OfflineCase.Id, metric, t, t.AddSeconds(30).AddTicks(1));
        var recorder = new TelemetryRecordingService(new PairedDevices(), archive, limit);
        var stopAt = TimeSpan.FromSeconds(full ? 11100 : 30);
        var clock = Stopwatch.StartNew();
        var watch = new List<object>();
        using var process = Process.GetCurrentProcess();
        var readCosts = new List<double>();
        var reports = new List<ReportInfo>();
        int checks = 0, lastCount = 0;
        if (!recorder.Start(period)) throw new InvalidOperationException("录制未启动。");
        try
        {
            while (recorder.IsRecording)
            {
                if (clock.Elapsed > stopAt) throw new TimeoutException("未按采样上限正常停止。");
                await Task.Delay(TimeSpan.FromMilliseconds(full ? 15000 : 360));
                var tick = Stopwatch.GetTimestamp();
                using (var conn = db.Open())
                using (var query = SessionDatabase.Command(conn, null, """
                    SELECT sample_count,(SELECT count(*) FROM samples t WHERE t.sid=s.sid)
                    FROM sessions s WHERE origin='live'
                    """))
                using (var row = query.ExecuteReader())
                {
                    if (!row.Read()) continue;
                    var count = row.GetInt32(0);
                    if (count < lastCount || count != row.GetInt32(1))
                        throw new InvalidDataException("发现部分事务或检查点回退。");
                    lastCount = count;
                }
                var range = checks % 2 == 0 ? near : quiet;
                var facts = db.ReadSelection(range);
                if (facts.Session.Summary!.Statistics.Single().SampleCount != (range == near ? 55 : 31))
                    throw new InvalidDataException("并发范围查询不一致。");
                readCosts.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
                if (checks % (full ? 19 : 3) == 0)
                {
                    if (db.RecoverInterrupted() != 0) throw new InvalidDataException("抢占了活跃录制。");
                    var result = await new ObservationReport().AnalyzeAsync(facts.Evidence(), default);
                    reports.Add(db.AppendReport(new(1, facts.Session.Id, DateTimeOffset.UtcNow, result.ModelName,
                        0, false, result.Result!, result.EvidenceContextJson!, result.ProviderId, result.ProviderName), range));
                    process.Refresh();
                    if (process.WorkingSet64 > 512 * 1024 * 1024L) throw new InvalidOperationException("实验触发内存保护。");
                    var seconds = Math.Round(clock.Elapsed.TotalSeconds, 2);
                    watch.Add(new { seconds, committed = lastCount, workingSet = process.WorkingSet64,
                        cpu = process.TotalProcessorTime.TotalSeconds, storage = db.Usage().UsedBytes });
                    Console.Error.WriteLine($"{seconds:0}s  frames={lastCount}  reports={reports.Count}");
                }
                var old = reports[checks % reports.Count];
                var loaded = db.OpenReport(new(OfflineCase.Id, old.Range, old.Revision));
                if (loaded.Saved?.Info != old) throw new InvalidDataException("复查历史版本失败。");
                checks++;
            }
        }
        finally { await recorder.StopAsync(); }

        var saved = archive.Load(recorder.CurrentSession!.Id)!;
        var repetitions = full ? limit / 1200 : 1;
        var b = db.ListMetrics(saved.Id).Single(s => s.DeviceKey == "gpu:1" && s.Metric == "gpu.core.utilization");
        var samples = saved.Samples;
        var history = db.Range(saved.Id, b, saved.StartedAtUtc, saved.CompletedAtUtc!.Value.AddTicks(1));
        var gaps = saved.Summary!.TopEvents.Where(e => e.Gap?.Kind == GapKind.Device).ToArray();
        var zeros = history.Frames.Count(p => p.Value == 0);
        if (recorder.LastError != null || saved.Status != RecordingStatus.Completed || samples.Count != limit ||
            history.Total != limit || history.Valid != limit - 7 * repetitions || zeros != repetitions ||
            gaps.Length != repetitions || gaps.Any(g => g.DeviceKey != "gpu:1" || g.Gap!.MissingFrames != 6))
            throw new InvalidDataException("录制回读与合成输入不符。");
        readCosts.Sort();
        var intervals = samples.Skip(1).Select((sample, i) =>
            (sample.CapturedAtUtc - samples[i].CapturedAtUtc).TotalMilliseconds).Order().ToArray();
        return new
        {
            input = "synthetic two GPUs, live clock", period, limit, elapsed = clock.Elapsed.TotalSeconds,
            intervalP95Ms = TelemetrySessionAnalyzer.PercentileNearestRank(intervals, .95),
            maxIntervalMs = intervals[^1], over1p5 = intervals.Count(ms => ms > 1.5 * period),
            checks, archivedRevisions = reports.Count, committed = samples.Count, empty = samples.Count(s => s.Readings.Count == 0),
            valid = history.Valid, zeros, deviceGaps = gaps.Length, changes = saved.Summary.TopEvents.Count,
            readP95Ms = TelemetrySessionAnalyzer.PercentileNearestRank(readCosts, .95), watch
        };
    }
}
