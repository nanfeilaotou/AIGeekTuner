using System.Diagnostics;
using System.IO;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;
using Microsoft.Data.Sqlite;

namespace AIGeekTuner.Lab;

internal static class DatabaseBenchmark
{
    private const int Seed = 20261226;
    private const int Width = 100;
    private const int BatchSize = 250;
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    public static async Task<object> Run(string root)
    {
        var rows = new List<object>();
        foreach (var size in new[] { 100_000, 1_000_000, 2_000_000 })
        {
            Console.Error.WriteLine($"measuring {size} metrics");
            rows.Add(await Measure(Path.Combine(root, size.ToString()), size));
        }
        return new
        {
            seed = Seed, runtime = Environment.Version.ToString(), sqlite = SQLitePCL.raw.sqlite3_libversion().utf8_to_string(),
            metricsPerFrame = Width, framesPerTransaction = BatchSize,
            transactions = CompareTransactions(Path.Combine(root, "transactions")), rows
        };
    }

    private static async Task<object> Measure(string folder, int size)
    {
        var watch = Stopwatch.StartNew();
        var database = new SessionDatabase(folder);
        var initializeMs = watch.Elapsed.TotalMilliseconds;
        using var process = Process.GetCurrentProcess();
        using var anchor = database.Open(); // 避免每批最后一个连接关闭时立刻回收 WAL，便于观测。
        var session = TelemetryRecordingSession.Start(1000, Epoch) with { Id = "bench" };
        var devices = Enumerable.Range(0, Width).Select(i =>
            TelemetryDeviceIdentity.Storage($"disk-{i:D3}", "Synthetic")).ToArray();
        var random = new Random(Seed);
        var frames = size / Width;
        var durations = new List<double>();
        var concurrent = new List<double>();
        long maxWal = 0;
        long startMemory = process.WorkingSet64, peakMemory = startMemory;
        var cpu = process.TotalProcessorTime;
        using var stop = new CancellationTokenSource();
        var reader = Task.Run(async () =>
        {
            long previous = 0;
            while (!stop.IsCancellationRequested)
            {
                var start = Stopwatch.GetTimestamp();
                using (var db = database.Open())
                using (var tx = db.BeginTransaction(deferred: true))
                using (var check = SessionDatabase.Command(db, tx, """
                    SELECT sample_count,(SELECT count(*) FROM samples) FROM sessions WHERE id='bench'
                    """))
                using (var result = check.ExecuteReader())
                {
                    if (result.Read())
                    {
                        var current = result.GetInt64(0);
                        if (current != result.GetInt64(1) || current < previous || current % BatchSize != 0)
                            throw new InvalidDataException("读到不完整的批次。");
                        previous = current;
                    }
                }
                concurrent.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                await Task.Delay(80);
            }
        });
        try
        {
            for (var i = 1; i <= frames; i++)
            {
                var at = Epoch.AddSeconds(i);
                var readings = new TelemetryReading[Width];
                for (var j = 0; j < Width; j++)
                    readings[j] = new(TelemetryMetricKey.StorageTemperature, 35 + random.NextDouble() * 25,
                        TelemetryUnit.Celsius, devices[j], TelemetrySourceKind.HwInfo, devices[j].DeviceKey, null, at);
                session.AddSample(new(i, at, 4, readings));
                if (i % BatchSize != 0) continue;
                watch.Restart();
                database.Write(session);
                durations.Add(watch.Elapsed.TotalMilliseconds);
                process.Refresh();
                peakMemory = Math.Max(peakMemory, process.WorkingSet64);
                maxWal = Math.Max(maxWal, database.Usage().WalBytes);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await reader;
        }
        var writeCpu = process.TotalProcessorTime - cpu;
        var elapsedMs = durations.Sum();
        var final = session with { Status = RecordingStatus.Completed, CompletedAtUtc = Epoch.AddSeconds(frames) };
        database.Write(final with { Summary = TelemetrySessionAnalyzer.Analyze(final) });
        if (SessionDatabase.Scalar(anchor, "SELECT count(*) FROM metric_samples") != size)
            throw new InvalidDataException("记录数不符合预期。");

        var usage = database.Usage();
        watch.Restart();
        var reopened = new SessionDatabase(folder);
        if (reopened.Page().Single().SampleCount != frames) throw new InvalidDataException();
        var reopenMs = watch.Elapsed.TotalMilliseconds;
        var series = database.ListMetrics("bench")[0];
        var indexed = Queries(database, series, frames);
        SessionDatabase.Execute(anchor, "DROP INDEX samples_by_time");
        var unindexed = Queries(database, series, frames);
        SessionDatabase.Execute(anchor, "CREATE INDEX samples_by_time ON samples(sid,at_utc,seq)");
        watch.Restart();
        if (database.DeleteFinished(["bench"]) != 1) throw new InvalidDataException();
        var deleteMs = watch.Elapsed.TotalMilliseconds;
        if (SessionDatabase.Scalar(anchor, "SELECT count(*) FROM metric_samples") != 0)
            throw new InvalidDataException("清理不完整。");

        return new
        {
            size, initializeMs, reopenMs, elapsedMs, rowsPerSecond = Math.Round(size * 1000 / elapsedMs),
            batch = Distribution(durations), writeCpuSeconds = writeCpu.TotalSeconds,
            startMemory, peakMemory, usage, maxWal, concurrentReads = Distribution(concurrent),
            indexed, unindexed, deleteMs, afterDelete = database.Usage()
        };
    }

    private static object Queries(SessionDatabase database, MetricSeries series, int frames)
    {
        var plan = new List<string>();
        using (var db = database.Open())
        using (var explain = SessionDatabase.Command(db, null, "EXPLAIN QUERY PLAN " + SessionDatabase.RangeSql,
            ("$sid", 1), ("$kind", (int)series.Kind), ("$key", series.DeviceKey), ("$metric", series.Metric),
            ("$unit", (int)series.Unit), ("$from", Epoch.UtcTicks), ("$until", Epoch.AddMinutes(1).UtcTicks)))
        using (var rows = explain.ExecuteReader())
            while (rows.Read()) plan.Add(rows.GetString(3));

        var random = new Random(Seed);
        var timings = new List<double>();
        for (var i = 0; i < 55; i++)
        {
            var start = Epoch.AddSeconds(random.Next(1, frames - 60));
            var watch = Stopwatch.StartNew();
            var window = database.Range("bench", series, start, start.AddMinutes(1));
            if (window.Valid != 60 || window.Total != 60) throw new InvalidDataException();
            if (i >= 5) timings.Add(watch.Elapsed.TotalMilliseconds);
        }
        var full = Stopwatch.StartNew();
        var history = database.Range("bench", series, Epoch, Epoch.AddSeconds(frames + 1));
        full.Stop();
        if (history.Valid != frames || history.Points.Count > 480) throw new InvalidDataException();
        return new { plan, range60s = Distribution(timings), fullMs = full.Elapsed.TotalMilliseconds,
            plotCount = history.Points.Count };
    }

    private static object CompareTransactions(string root)
    {
        var database = new SessionDatabase(root);
        using var db = database.Open();
        SessionDatabase.Execute(db, "CREATE TABLE probe(n INTEGER PRIMARY KEY,value REAL NOT NULL) STRICT");
        double Time(bool batch)
        {
            SessionDatabase.Execute(db, "DELETE FROM probe");
            var watch = Stopwatch.StartNew();
            using var tx = batch ? db.BeginTransaction() : null;
            using var command = SessionDatabase.Command(db, tx, "INSERT INTO probe VALUES($i,$v)");
            var n = command.Parameters.Add("$i", SqliteType.Integer);
            var value = command.Parameters.Add("$v", SqliteType.Real);
            for (var i = 0; i < 2000; i++)
            {
                n.Value = i;
                value.Value = i / 10d;
                command.ExecuteNonQuery();
            }
            tx?.Commit();
            return watch.Elapsed.TotalMilliseconds;
        }
        return new { rows = 2000, singleMs = Time(false), batchMs = Time(true) };
    }

    private static object Distribution(List<double> data)
    {
        var sorted = data.Order().ToArray();
        return new { n = data.Count,
            p50Ms = TelemetrySessionAnalyzer.PercentileNearestRank(sorted, 0.5),
            p95Ms = TelemetrySessionAnalyzer.PercentileNearestRank(sorted, 0.95),
            rawMs = data.Select(n => Math.Round(n, 4)).ToArray() };
    }
}
