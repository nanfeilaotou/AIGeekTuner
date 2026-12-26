using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;
using AIGeekTuner.Tests.TestSupport;
using static AIGeekTuner.Tests.Services.Storage.Timeline.SessionDatabaseTests;

namespace AIGeekTuner.Tests.Services.Storage.Timeline;

public sealed class SparseWindowTests
{
    [Fact]
    public void ConstantSensorAtRoundingBoundary_CannotProjectAMeanBelowItsMinimum()
    {
        using var root = new TempDirectory();
        var db = new SessionDatabase(root.FullPath);
        var session = Example("steady", 361);
        var input = session.Samples[0].Readings[0];
        const double level = 44.455;
        var frames = session.Samples.Select(f => f with
        {
            Readings = [input with { Value = level, CapturedAtUtc = f.CapturedAtUtc }]
        }).ToArray();
        db.Write(Finish(session with { Samples = frames, Events = [] }));
        var start = Start.ToUniversalTime();
        var signal = db.ListMetrics(session.Id).Single();
        var range = new AnalysisRange(session.Id, signal, start, start.AddSeconds(361).AddTicks(1), start);
        var facts = db.ReadSelection(range).Evidence();
        var stat = Assert.Single(facts.Telemetry.Statistics);
        Assert.InRange(stat.Avg, stat.Min, stat.Max);
        Assert.Equal(level, facts.Telemetry.Metadata.Selection!.Parts!.After.Average);
        Assert.Equal(level, db.Range(session.Id, signal, range.FromUtc, range.UntilUtc).Average);
    }

    [Fact]
    public async Task DifferentUnitsAcrossFrames_KeepDistinctCitationsInTheWholeReport()
    {
        using var root = new TempDirectory();
        var db = new SessionDatabase(root.FullPath);
        var session = Example("mixed", 5);
        var frames = session.Samples.Select((f, i) => f with
        {
            Readings = f.Readings.Take(1).Select(r => i < 3 ? r : r with { Unit = TelemetryUnit.None }).ToArray()
        }).ToArray();
        db.Write(Finish(session with { Samples = frames }));
        var facts = db.OpenReport(new(session.Id)).Facts;
        var context = facts.Evidence();
        var ids = context.Telemetry.Statistics.Select(s => s.EvidenceId).ToArray();
        Assert.Equal(2, ids.Distinct().Count());
        var projection = EvidenceProjection.From(context);
        Assert.All(ids, id => Assert.Contains(id, projection.Aliases.Values));
        var report = db.AppendReport(await SelectionTests.Analyze(facts), null);
        var saved = db.OpenReport(new(session.Id, Revision: report.Revision)).Saved;
        Assert.NotNull(saved);
        Assert.All(ids, id => Assert.Contains(saved.Analysis.Result.Findings, f => f.EvidenceIds.Contains(id)));
    }

    [Fact]
    public void EverySubrange_AgreesWithInputFrames_WithoutReadingTheSummaryOrInterpolating()
    {
        using var root = new TempDirectory();
        var db = new SessionDatabase(root.FullPath);
        var start = Start.ToUniversalTime();
        var session = TelemetryRecordingSession.Start(1000, start) with { Id = "sparse" };
        var a = TelemetryDeviceIdentity.GpuByIndex(0, "Same");
        var b = TelemetryDeviceIdentity.GpuByIndex(1, "Same");
        // 空轮、仅 B、A 只有温度、真实零、切源及长停顿。逐个枚举所有含首尾的窗口。
        double?[] raw = [null, null, null, 0, 11, null, null, null, 9, 30, 91, null, 0, 2, 4, null, null, null];
        for (int i = 0; i < raw.Length; i++)
        {
            var at = start.AddSeconds(i + (i < 10 ? 0 : 4)).AddTicks(i * 7);
            var source = i < 8 ? TelemetrySourceKind.HwInfo : TelemetrySourceKind.Aida64;
            var other = new TelemetryReading(TelemetryMetricKey.GpuCoreUtilization, 100, TelemetryUnit.Percent,
                b, source, "B-only", null, at);
            List<TelemetryReading> values = [];
            if (i is not (0 or 1 or 6 or 11 or 17)) values.Add(other);
            if (i is 5 or 15) values.Add(new(TelemetryMetricKey.GpuCoreTemperature, 83, TelemetryUnit.Celsius,
                a, source, "other metric", null, at));
            if (raw[i] is { } load) values.Add(other with { Value = load, Device = a, SourceMetricId = "A-only" });
            session.AddSample(new(i + 1, at, 0, values));
        }
        db.Write(Finish(session));
        var signal = db.ListMetrics(session.Id).Single(m => m.DeviceKey == a.DeviceKey && m.Unit == TelemetryUnit.Percent);
        DateTimeOffset At(int i) => session.Samples[i].CapturedAtUtc;
        for (int first = 0; first < raw.Length; first++)
        for (int last = first; last < raw.Length; last++)
        {
            var anchor = At((first + last) / 2);
            var range = new AnalysisRange(session.Id, signal, At(first), At(last).AddTicks(1), anchor);
            // 五点的抽稀预算迫使长区间丢弃显示点，原始选区必须完整。
            var plot = db.Range(session.Id, signal, range.FromUtc, range.UntilUtc, 5);
            var facts = db.ReadSelection(range);
            var values = raw[first..(last + 1)];
            var sorted = values.OfType<double>().Order().ToArray();
            Assert.Equal(values, plot.Frames.Select(p => p.Value));
            Assert.Equal(values, facts.Session.Samples.Select(s => s.Readings.SingleOrDefault()?.Value));
            Assert.InRange(plot.Points.Count, 1, 5);
            Assert.Equal(Math.Clamp(3 - first, 0, values.Length), facts.BeforeFirstObservation);
            Assert.Equal(facts.BeforeFirstObservation, plot.BeforeFirstObservation);
            Assert.Equal(sorted.Length, plot.Valid);
            Assert.Equal(values.Average(), plot.Average);
            Assert.Equal(values.Max(), plot.Peak?.Value);
            var statistics = facts.Session.Summary!.Statistics.SingleOrDefault();
            if (sorted.Length == 0)
            {
                Assert.Null(statistics);
                Assert.Null(plot.P95);
            }
            else
            {
                var p95 = sorted[(sorted.Length * 95 - 1) / 100];
                Assert.Equal(p95, plot.P95);
                Assert.Equal(p95, statistics!.P95);
                Assert.Equal(plot.Average, statistics.Average);
                Assert.Contains(plot.Points, p => p.Value == sorted[^1]);
            }
            var scope = facts.Evidence().Telemetry.Metadata.Selection!;
            Assert.Equal(raw[(first + last) / 2], scope.Parts!.At.Average);
            Assert.Equal(values.Length, scope.Parts.Before.Frames + scope.Parts.After.Frames + 1);
            var events = facts.Session.Summary.TopEvents;
            Assert.All(events, e => Assert.True(range.Contains(e.TimestampUtc)));
            var gaps = events.Where(e => e.Gap != null).ToArray();
            foreach (var e in gaps)
            {
                var gap = e.Gap!;
                Assert.True(range.Contains(gap.LastMissingUtc));
                if (gap.ResumedUtc.HasValue) Assert.True(range.Contains(gap.ResumedUtc.Value));
                Assert.Equal(gap.MissingFrames, session.Samples.Count(s =>
                    s.CapturedAtUtc >= e.TimestampUtc && s.CapturedAtUtc <= gap.LastMissingUtc));
            }
            for (int i = first; i <= last; i++)
            {
                var empty = session.Samples[i].Readings.Count == 0;
                var covering = gaps.Where(e => e.TimestampUtc <= At(i) && e.Gap!.LastMissingUtc >= At(i)).ToArray();
                Assert.Equal(empty || i >= 3 && raw[i] == null, covering.Length > 0);
                Assert.Equal(empty, covering.Any(e => e.Gap!.Kind == GapKind.Capture));
            }
        }
    }
}
