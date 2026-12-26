using System.IO;
using System.Text.Json;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Tests.TestSupport;
using static AIGeekTuner.Tests.Services.Storage.Timeline.SessionDatabaseTests;

namespace AIGeekTuner.Tests.Services.Storage.Timeline;

public sealed class RecordingComparisonTests : IDisposable
{
    private readonly TempDirectory _root = new();
    private readonly SessionDatabase _db;
    public RecordingComparisonTests() => _db = new(_root.FullPath);
    public void Dispose() => _root.Dispose();

    private AnalysisRange Window(string id, int start, int last, int? anchor = null)
    {
        var entry = Assert.Single(_db.Page(onlyId: id));
        var signal = _db.ListMetrics(id).First(m => m.Metric == "gpu.core.utilization" || m.DeviceKey == "storage:ssd-A");
        return new(id, signal, entry.Start.AddSeconds(start), entry.Start.AddSeconds(last).AddTicks(1),
            anchor.HasValue ? entry.Start.AddSeconds(anchor.Value) : null);
    }

    [Fact]
    public async Task ApparentDrop_ShowsProviderAndCoverageDifferences()
    {
        await OfflineCase.SeedAsync(_db, OfflineCase.NoGap);
        await OfflineCase.SeedAsync(_db, OfflineCase.NoIncident);
        var a = Window(OfflineCase.NoGap, 0, 360);
        var b = Window(OfflineCase.NoIncident, 0, 360);
        var comparison = RecordingComparison.Read(_db, a, b);
        Assert.Equal(2, comparison.Metrics.Count);
        Assert.All(comparison.Metrics, m =>
        {
            Assert.Equal(m.A.Unit, m.B.Unit);
            Assert.Equal(m.A.Metric, m.B.Metric);
            Assert.Equal(a.Series.DeviceKey, m.A.DeviceKey);
            Assert.Equal(b.Series.DeviceKey, m.B.DeviceKey);
        });
        Assert.Equal(361, comparison.A.History.Valid);
        Assert.Equal(355, comparison.B.History.Valid);
        Assert.True(comparison.B.History.Average < comparison.A.History.Average);
        Assert.Contains("个百分点", comparison.Difference);
        Assert.Contains("采集来源不同", comparison.Limitations);
        Assert.Contains("存在缺测", comparison.Limitations);
        Assert.False(comparison.AnchorAvailable);
        Assert.Throws<InvalidDataException>(() => RecordingComparison.Read(_db, a, b, byEvent: true));
    }

    [Fact]
    public void Cursor_CanSelectEveryReadingOnEitherSide_AndNeverFillsALongPause()
    {
        var sparse = Example("sparse", 9);
        var frames = sparse.Samples.Where(s => s.Sequence is 1 or 3 or 9).ToArray();
        _db.Write(Finish(sparse with { Samples = frames, RequestedIntervalMs = 2000, Events = [] }));
        _db.Write(Example("dense", 9));
        var a = Window("sparse", 0, 9);
        var b = Window("dense", 0, 9);
        var pair = RecordingComparison.Read(_db, a, b);
        Assert.Equal(9, pair.CursorCount);
        for (int n = 1; n <= 9; n++)
        {
            var index = pair.NearestCursor(TimeSpan.FromSeconds(n - .1));
            var (offset, left, right) = pair.CursorAt(index);
            Assert.Equal(TimeSpan.FromSeconds(n), offset);
            Assert.Equal(n, pair.B.History.Frames[right].Sequence);
            if (n is 5 or 6 or 7) Assert.Equal(-1, left);
            else Assert.InRange(Math.Abs(pair.A.History.Frames[left].Sequence - n), 0, 1);
        }
        Assert.Equal("未知", RecordingComparison.Read(_db, a with
        {
            FromUtc = a.FromUtc.AddSeconds(5), UntilUtc = a.FromUtc.AddSeconds(7)
        }, b).Difference);
        var reverse = RecordingComparison.Read(_db, b, a);
        Assert.Equal((TimeSpan.FromSeconds(5), 4, -1), reverse.CursorAt(4));
        Assert.Equal(0, reverse.NearestCursor(TimeSpan.Zero));
    }

    [Fact]
    public async Task CroppingAnchoredSelections_RecomputesP95AndPreservesTheExactZero()
    {
        await OfflineCase.SeedAsync(_db);
        await OfflineCase.SeedAsync(_db, OfflineCase.NoGap);
        var a = Window(OfflineCase.Id, 100, 243, 213);
        var b = Window(OfflineCase.NoGap, 183, 320, 213);
        var comparison = RecordingComparison.Read(_db, a, b, true);
        Assert.Equal(TimeSpan.FromSeconds(-30), comparison.RelativeStart);
        Assert.True(comparison.Cropped);
        Assert.Equal(61, comparison.A.History.Total);
        Assert.Equal(61, comparison.B.History.Total);
        Assert.Equal(61, comparison.CursorCount);
        Assert.Equal((TimeSpan.FromSeconds(30), 30, 30), comparison.CursorAt(30));
        Assert.Null(comparison.A.History.Frames[30].Value);
        Assert.Equal(0, comparison.B.History.Frames[30].Value);
        Assert.Equal(98, comparison.A.History.P95);
        Assert.Equal(97, comparison.B.History.P95);
        Assert.Equal(55, comparison.A.History.Valid);
        Assert.Equal(61, comparison.B.History.Valid);
        var unaligned = RecordingComparison.Read(_db, a, b);
        Assert.False(unaligned.ByEvent);
        Assert.Equal(TimeSpan.Zero, unaligned.RelativeStart);
        Assert.Equal(138, unaligned.A.History.Total);
        Assert.Equal(138, unaligned.B.History.Total);
    }

    [Fact]
    public async Task IncompatibleOrExpiredData_CannotSilentlyDisplayAnotherSeries()
    {
        await OfflineCase.SeedAsync(_db);
        await OfflineCase.SeedAsync(_db, OfflineCase.NoGap);
        var a = Window(OfflineCase.Id, 210, 215);
        var b = Window(OfflineCase.NoGap, 210, 215);
        Assert.Throws<OperationCanceledException>(() => RecordingComparison.Read(_db, a, b, token: new CancellationToken(true)));
        Assert.Throws<InvalidDataException>(() => RecordingComparison.Read(_db, a, a));
        Assert.Throws<InvalidDataException>(() => RecordingComparison.Read(_db, a,
            b with { Series = b.Series with { Unit = TelemetryUnit.Megahertz } }));
        var blank = RecordingComparison.Read(_db, a, b);
        Assert.Null(blank.A.Median);
        Assert.Equal("未知", blank.Difference);
        _db.DeleteFinished([b.Id]);
        Assert.Throws<InvalidDataException>(() => RecordingComparison.Read(_db, a, b));
    }

    [Fact]
    public void LabelDuringRecording_SurvivesFinalSave_ButIsExcludedFromEvidence()
    {
        var session = Example("scene", 7);
        var live = session with { Status = RecordingStatus.Recording, CompletedAtUtc = null, Summary = null,
            Samples = session.Samples.Take(1).ToArray(), Events = [] };
        _db.Write(live);
        var tag = "仅限本机 对照 1440p";
        _db.SetScenario(session.Id, tag);
        _db.Write(session);
        var db = new SessionDatabase(_root.FullPath);
        Assert.Equal(tag, Assert.Single(db.Page(search: "1440P")).Scenario);
        var a = Window("scene", 1, 3);
        var b = Window("scene", 4, 7);
        Assert.DoesNotContain("1440p", JsonSerializer.Serialize(db.ReadSelection(a).Evidence()));
        Assert.DoesNotContain("1440p", JsonSerializer.Serialize(db.Load("scene")));
        Assert.Throws<ArgumentException>(() => db.SetScenario("scene", new string('x', 49)));
        Assert.Throws<ArgumentException>(() => db.SetScenario("scene", "bad\nlabel"));
        Assert.Throws<InvalidDataException>(() => db.SetScenario("absent", "demo"));
        var pair = RecordingComparison.Read(db, a, b);
        Assert.Equal("storage:ssd-A", Assert.Single(pair.Metrics).B.DeviceKey);
        Assert.True(pair.Cropped);
        Assert.Equal(1, pair.A.Switches);
        Assert.Equal(3, pair.A.History.Total);
        Assert.Equal(3, pair.B.History.Total);
        Assert.Contains("存在来源切换", pair.Limitations);
        db.SetScenario("scene", "");
        Assert.Empty(db.Page(search: "1440p"));
        db.SetScenario("scene", "ready");
        db.DeleteFinished(["scene"]);
        using var connection = db.Open();
        Assert.Equal(0, SessionDatabase.Scalar(connection, "SELECT count(*) FROM scenarios"));
    }
}
