using System.IO;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using static AIGeekTuner.Tests.Services.Storage.Timeline.SessionDatabaseTests;

namespace AIGeekTuner.Tests.Services.Storage.Timeline;

public sealed class MetricHistoryTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly SessionDatabase _db;
    public MetricHistoryTests() => _db = new(_temp.FullPath);
    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Query_PreservesEmptyFramesMixedSourcesAndHalfOpenRange()
    {
        _db.Write(Example());
        var series = _db.ListMetrics("demo");
        Assert.Equal(2, series.Count);
        var slice = _db.Range("demo", series[0], Start, Start.AddSeconds(4));
        Assert.Equal(3, slice.Total);
        Assert.Equal(2, slice.Valid);
        Assert.Equal(100d / 3, slice.MissingPercent!.Value, 5);
        Assert.Equal(42, slice.Average);
        Assert.Equal(43, slice.P95);
        Assert.Equal(3, slice.Peak!.Value.Sequence);
        Assert.Null(slice.Points[1].Value);
        Assert.True(slice.Points[2].BreakBefore);
        Assert.Equal(new[] { TelemetrySourceKind.HwInfo, TelemetrySourceKind.Aida64 }, slice.Sources);
        var missing = _db.Range("demo", series[0], Start.AddSeconds(2), Start.AddSeconds(3));
        Assert.Null(missing.Peak);
        Assert.Null(missing.Average);
        Assert.Equal(100, missing.MissingPercent);
        var empty = _db.Range("demo", series[0], Start.AddHours(1), Start.AddHours(2));
        Assert.Empty(empty.Points);
        Assert.Null(empty.P95);
        Assert.Null(empty.MissingPercent);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(33)]
    [InlineData(480)]
    public void Reduction_BoundsPointsAndPreservesExtremesAndGaps(int limit)
    {
        var points = Enumerable.Range(1, 10000)
            .Select(i => new HistoryPoint(i, Start.AddSeconds(i),
                i switch { 10 => 999, 45 => -30, 20 or 30 => null, _ => 60 }, TelemetrySourceKind.HwInfo))
            .ToArray();
        var result = MetricHistory.Reduce(points, limit);
        Assert.InRange(result.Count, 5, limit);
        Assert.Equal(points[0], result[0]);
        Assert.Equal(10000, result[^1].Sequence);
        Assert.Contains(result, p => p.Value == 999);
        Assert.Contains(result, p => p.Value == -30);
        Assert.Contains(result, p => p.Value == null);
        Assert.True(result.First(p => p.Sequence > 30).BreakBefore);
        Assert.True(result.Zip(result.Skip(1)).All(pair => pair.First.At < pair.Second.At));
    }

    [Fact]
    public void ActiveLease_IsNotRecoveredOrPruned_ThenLastCommittedTimeWins()
    {
        var partial = Example() with { Status = RecordingStatus.Recording, CompletedAtUtc = null, Summary = null };
        using (var lease = _db.AcquireLease(partial.Id))
        {
            _db.Write(partial);
            var other = new SessionDatabase(_temp.FullPath);
            Assert.Equal(0, other.RecoverInterrupted());
            Assert.Empty(other.Expired(Start.AddDays(30)));
            Assert.Equal(0, other.DeleteFinished([partial.Id]));
        }
        Assert.Equal(1, _db.RecoverInterrupted());
        Assert.Equal(0, _db.RecoverInterrupted());
        var result = _db.Load(partial.Id)!;
        Assert.Equal(RecordingStatus.Interrupted, result.Status);
        Assert.Equal(Start.AddSeconds(4), result.CompletedAtUtc);
        Assert.Equal(4, result.Summary!.SampleCount);
    }

    [Fact]
    public void Cleanup_IsTransactionalAndCascadesOnlyPreviewedSessions()
    {
        _db.Write(Example(), incidents: Evidence());
        _db.SaveAnalysis(Report());
        var expired = _db.Expired(Start.AddDays(30));
        _db.Write(Example("later"));
        Assert.Throws<ArgumentException>(() => _db.DeleteFinished(["demo", "../x"]));
        Assert.True(_db.HasAnalysis("demo"));
        Assert.Equal(1, _db.DeleteFinished(expired));
        Assert.Null(_db.Load("demo"));
        Assert.Null(_db.LoadIncidents("demo"));
        Assert.False(_db.HasAnalysis("demo"));
        Assert.Equal("later", Assert.Single(_db.Page()).Id);
        using var db = _db.Open();
        Assert.Equal(0, SessionDatabase.Scalar(db, "SELECT count(*) FROM pragma_foreign_key_check"));
        Assert.Equal(6, SessionDatabase.Scalar(db, "SELECT count(*) FROM metric_samples"));
    }

    [Fact]
    public void Capacity_RollsBackBatchWithoutLosingPriorHistory()
    {
        using var temp = new TempDirectory();
        var tiny = new SessionDatabase(temp.FullPath, 192 * 1024);
        tiny.Write(Example());
        var error = Assert.Throws<SqliteException>(() => tiny.Write(Example("huge", 5000)));
        Assert.Equal(13, error.SqliteErrorCode);
        Assert.Single(tiny.Page());
        Assert.Null(tiny.Load("huge"));
        Assert.True(tiny.Usage().UsedBytes <= tiny.Usage().CapacityBytes);
    }

    [Fact]
    public void CancellationAndInvalidTimeRange_DoNotChangeRows()
    {
        _db.Write(Example());
        var series = _db.ListMetrics("demo")[0];
        Assert.Throws<ArgumentOutOfRangeException>(() => _db.Range("demo", series, Start, Start));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => _db.Range("demo", series, Start,
            Start.AddSeconds(5), cancellation: stop.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => _db.DeleteFinished(["demo"], stop.Token));
        Assert.True(_db.Contains("demo"));
    }
}
