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

    public static async Task<object> CompareWindows(string root, int batch)
    {
        if (batch is not (50 or 100 or 250 or 500)) throw new ArgumentException("批大小应取 50、100、250 或 500。");
        var measurement = await Measure(Path.Combine(root, "indexed"), 1_000_000, batch, paired: true);
        return new
        {
            seed = Seed, runtime = Environment.Version.ToString(), sqlite = SQLitePCL.raw.sqlite3_libversion().utf8_to_string(),
            metricsPerFrame = Width, framesPerTransaction = batch, measurement
        };
    }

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

    private static async Task<object> Measure(string folder, int size, int batch = BatchSize, bool paired = false)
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
                        if (current != result.GetInt64(1) || current < previous || current % batch != 0)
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
                if (i % batch != 0) continue;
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
        if (paired)
        {
            var replica = new SessionDatabase(Path.Combine(folder, "copy"));
            using var connection = replica.Open();
            anchor.BackupDatabase(connection);
            SessionDatabase.Execute(connection, "DROP INDEX samples_by_time");
            return new
            {
                size, initializeMs, reopenMs, elapsedMs, rowsPerSecond = Math.Round(size * 1000 / elapsedMs),
                batch = Distribution(durations), writeCpuSeconds = writeCpu.TotalSeconds,
                startMemory, peakMemory, usage, maxWal, concurrentReads = Distribution(concurrent),
                withIndex = Plan(database, series), withoutIndex = Plan(replica, series),
                copyUsage = replica.Usage(), windows = PairedQueries(database, replica, series, frames)
            };
        }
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

    private static List<string> Plan(SessionDatabase database, MetricSeries series)
    {
        var plan = new List<string>();
        using (var db = database.Open())
        using (var explain = SessionDatabase.Command(db, null, "EXPLAIN QUERY PLAN " + SessionDatabase.RangeSql,
            ("$sid", 1), ("$kind", (int)series.Kind), ("$key", series.DeviceKey), ("$metric", series.Metric),
            ("$unit", (int)series.Unit), ("$from", Epoch.UtcTicks), ("$until", Epoch.AddMinutes(1).UtcTicks)))
        using (var rows = explain.ExecuteReader())
            while (rows.Read()) plan.Add(rows.GetString(3));
        return plan;
    }

    private static object Queries(SessionDatabase database, MetricSeries series, int frames)
    {
        var plan = Plan(database, series);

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

    private static object PairedQueries(SessionDatabase indexed, SessionDatabase scan, MetricSeries series, int frames)
    {
        const int warmups = 5, repeats = 50;
        var random = new Random(Seed);
        var output = new List<object>();
        foreach (int count in new[] { 60, 61, frames })
        {
            // 同一字节快照，交替随机化顺序；两侧都走短连接、索引查询和实际统计抽稀。
            var order = Enumerable.Range(0, repeats).Select(i => i % 2 == 0).ToArray();
            random.Shuffle(order);
            var indexedMs = new List<double>();
            var scanMs = new List<double>();
            var indexedBytes = new List<long>();
            var scanBytes = new List<long>();
            var offsets = new List<int>();
            var first = new double[2];
            for (int i = -warmups - 1; i < repeats; i++)
            {
                var offset = random.Next(1, frames - count + 2);
                var start = Epoch.AddSeconds(offset);
                var until = count == 61 ? start.AddSeconds(60).AddTicks(1) : start.AddSeconds(count);
                var before = i < 0 ? i % 2 == 0 : order[i];
                MetricHistory? other = null;
                for (int pass = 0; pass < 2; pass++)
                {
                    var withIndex = pass == 0 ? before : !before;
                    var db = withIndex ? indexed : scan;
                    var bytes = GC.GetAllocatedBytesForCurrentThread();
                    var time = Stopwatch.GetTimestamp();
                    var window = db.Range("bench", series, start, until);
                    var ms = Stopwatch.GetElapsedTime(time).TotalMilliseconds;
                    var allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    if (window.Valid != count || window.Total != count || other != null &&
                        (window.Average != other.Average || window.Peak != other.Peak || window.P95 != other.P95
                        || !window.Points.SequenceEqual(other.Points)))
                        throw new InvalidDataException("两份查询的结果不同。");
                    other = window;
                    if (i == -warmups - 1) first[withIndex ? 0 : 1] = ms;
                    if (i < 0) continue;
                    (withIndex ? indexedMs : scanMs).Add(ms);
                    (withIndex ? indexedBytes : scanBytes).Add(allocated);
                }
                if (i >= 0) offsets.Add(offset);
            }
            output.Add(new
            {
                count, warmups, repeats, firstWithIndexMs = first[0], firstWithoutIndexMs = first[1],
                indexed = Distribution(indexedMs), withoutIndex = Distribution(scanMs),
                indexedBytes, scanBytes, offsets, indexFirst = order,
                indexedFaster = indexedMs.Zip(scanMs).Count(pair => pair.First < pair.Second)
            });
        }
        return output;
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
