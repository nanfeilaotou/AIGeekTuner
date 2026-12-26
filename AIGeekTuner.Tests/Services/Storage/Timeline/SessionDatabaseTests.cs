using System.IO;
using AIGeekTuner.Models.Incidents;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;
using AIGeekTuner.Tests.TestSupport;
using Microsoft.Data.Sqlite;

namespace AIGeekTuner.Tests.Services.Storage.Timeline;

public sealed class SessionDatabaseTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly SessionDatabase _db;

    public SessionDatabaseTests() => _db = new(_temp.FullPath);
    public void Dispose() => _temp.Dispose();

    internal static readonly DateTimeOffset Start =
        new(2026, 1, 15, 8, 30, 0, TimeSpan.FromHours(8));

    internal static TelemetryRecordingSession Example(string id = "demo", int count = 4)
    {
        var session = TelemetryRecordingSession.Start(1000, Start) with { Id = id };
        for (var i = 1; i <= count; i++)
        {
            var time = Start.AddSeconds(i);
            var disk = TelemetryDeviceIdentity.Storage("ssd-A", "M.2 SSD");
            var r = new TelemetryReading(TelemetryMetricKey.StorageTemperature, 40 + i,
                TelemetryUnit.Celsius, disk, i == 1 ? TelemetrySourceKind.HwInfo : TelemetrySourceKind.Aida64,
                "disk.temp", i == 1 ? null : "Temperature", time.AddTicks(-1));
            session.AddSample(new(i, time, 5, i == 2 ? [] :
                [r, r with { Device = TelemetryDeviceIdentity.Storage("ssd-B", "M.2 SSD"), Value = 55 }]));
        }
        session.AddEvent(TelemetrySessionEvent.Simple(TelemetrySessionEventType.SampleGap,
            Start.AddSeconds(2), "缺测"));
        return Finish(session);
    }

    internal static TelemetryRecordingSession Finish(TelemetryRecordingSession session)
    {
        var ended = session with { Status = RecordingStatus.Completed,
            CompletedAtUtc = session.Samples.LastOrDefault()?.CapturedAtUtc ?? Start };
        return ended with { Summary = TelemetrySessionAnalyzer.Analyze(ended) };
    }

    internal static SessionIncidentEnvelope Evidence(string id = "demo") =>
        new(1, id, Start.AddSeconds(6), Start, Start.AddSeconds(5), TimeSpan.Zero, TimeSpan.Zero,
            IncidentQueryStatus.Partial, [new("System", IncidentQueryStatus.Success, null, 1)],
            [new(Start.AddSeconds(3), IncidentCategory.DisplayDriver, IncidentSeverity.Warning,
                "Display", 4101, "System", 1, "显卡驱动已恢复（模拟）", null, "incident:0001")]);

    internal static SessionAnalysisEnvelope Report(string id = "demo") =>
        new(1, id, Start.AddSeconds(10), "fixture", 12, false,
            new("模拟", SessionOverallAssessment.Attention, 0.6,
                [new("驱动", SessionFindingCategory.Stability, "关注", "时间相近", ["incident:0001"])],
                [new("核对日志")], ["仅有单次事件"], "记录一次事件"), "{}");

    [Fact]
    public void RoundTrip_PreservesEmptyFramesIdsSourcesUnitsAndUtcPrecision()
    {
        var input = Example();
        Assert.True(_db.Write(input));
        var reopen = new SessionDatabase(_temp.FullPath);
        var result = reopen.Load(input.Id)!;
        Assert.Equal(4, result.Samples.Count);
        Assert.Empty(result.Samples[1].Readings);
        Assert.Equal(TimeSpan.Zero, result.StartedAtUtc.Offset);
        Assert.Equal(input.StartedAtUtc, result.StartedAtUtc);
        Assert.Equal(input.Events, result.Events);
        for (var i = 0; i < input.Samples.Count; i++)
            Assert.Equal(input.Samples[i].Readings, result.Samples[i].Readings);
        Assert.Equal(2, result.Summary!.Statistics.Count);
        Assert.All(result.Summary.Statistics, s => Assert.Equal(75, s.CoveragePercent));
        Assert.Null(_db.Load("DEMO"));
        Assert.False(_db.Write(input));
        Assert.Single(reopen.Page());
        Assert.Throws<ArgumentException>(() => _db.Load("../bad"));
        Assert.Throws<InvalidDataException>(() => _db.Write(input with { Id = "DEMO" }));
    }

    [Fact]
    public void UniquePagination_UsesHalfOpenDatesAndCursorAcrossInsert()
    {
        foreach (var id in new[] { "b", "a", "c" }) _db.Write(Example(id));
        var first = _db.Page(Start, Start.AddSeconds(1), limit: 2);
        Assert.Equal(new[] { "c", "b" }, first.Select(e => e.Id));
        _db.Write(Example("z") with { StartedAtUtc = Start.AddSeconds(1) });
        var second = _db.Page(before: first[^1].Cursor, limit: 2);
        Assert.Equal("a", Assert.Single(second).Id);
        Assert.Empty(_db.Page(until: Start));
        Assert.Throws<ArgumentOutOfRangeException>(() => _db.Page(limit: 201));
    }

    [Fact]
    public void DuplicateImport_IsIdempotentAndNeverReplacesLiveSessions()
    {
        var input = Example();
        Assert.True(_db.Write(input, "import", incidents: Evidence()));
        Assert.False(_db.Write(input, "import", incidents: Evidence()));
        Assert.Equal(1, Assert.Single(_db.Page()).IncidentCount);
        Assert.Throws<InvalidDataException>(() => _db.Write(input));
        using var db = _db.Open();
        Assert.Equal(6, SessionDatabase.Scalar(db, "SELECT count(*) FROM metric_samples"));
        Assert.Equal(4, SessionDatabase.Scalar(db, "SELECT count(*) FROM signals"));
        Assert.Equal(0, SessionDatabase.Scalar(db, "SELECT count(*) FROM pragma_foreign_key_check"));
    }

    [Fact]
    public void BrokenSuffix_RollsBackAllRowsAndCanRetry()
    {
        var session = Example();
        var partial = session with { Samples = session.Samples.Take(1).ToArray(),
            Status = RecordingStatus.Recording, CompletedAtUtc = null, Summary = null, Events = [] };
        Assert.True(_db.Write(partial));
        Assert.Empty(_db.Page());
        var failed = session with { Samples = [..session.Samples.Take(3), session.Samples[3] with { ReadDurationMs = -1 }] };
        var error = Assert.Throws<SqliteException>(() => _db.Write(failed));
        Assert.Equal(19, error.SqliteErrorCode);
        var previous = _db.Load(session.Id)!;
        Assert.Single(previous.Samples);
        Assert.Empty(previous.Events);
        Assert.Equal(RecordingStatus.Recording, previous.Status);
        Assert.True(_db.Write(session));
        Assert.Equal(4, Assert.Single(_db.Page()).SampleCount);
    }

    [Fact]
    public void ForeignKeysAndAtomicEvidence_KeepReferencesStable()
    {
        var evidence = Evidence();
        var bad = evidence with { Incidents = [evidence.Incidents[0], evidence.Incidents[0]] };
        Assert.Throws<SqliteException>(() => _db.Write(Example(), incidents: bad));
        Assert.Empty(_db.Page());
        _db.Write(Example(), incidents: evidence);
        Assert.Throws<SqliteException>(() => _db.SaveIncidents(bad));
        Assert.Equal(evidence.Incidents, _db.LoadIncidents("demo")!.Incidents);
        _db.SaveAnalysis(Report());
        Assert.Equal("模拟", _db.LoadAnalysis("demo")!.Result.Summary);
        Assert.Throws<InvalidOperationException>(() => _db.SaveIncidents(evidence));
        using var db = _db.Open();
        Assert.Equal(1, SessionDatabase.Scalar(db, "PRAGMA foreign_keys"));
        Assert.Equal(1, SessionDatabase.Scalar(db, """
            SELECT count(*) FROM citations JOIN incidents USING(sid,evidence_id)
            """));
        Assert.Throws<SqliteException>(() => SessionDatabase.Execute(db,
            "INSERT INTO samples VALUES(999,1,0,1)"));
    }

    [Fact]
    public void WalReader_HasSnapshotIsolationAndDoesNotBlockWriter()
    {
        _db.Write(Example("old"));
        using var db = _db.Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var count = SessionDatabase.Command(db, tx, "SELECT count(*) FROM sessions");
        Assert.Equal(1L, count.ExecuteScalar());
        _db.Write(Example("new"));
        Assert.Equal(1L, count.ExecuteScalar());
        tx.Commit();
        Assert.Equal(2, _db.Page().Count);
    }

    [Fact]
    public void FailedMigration_RollsBackDdlAndVersion()
    {
        _db.Write(Example());
        using (var db = _db.Open())
            SessionDatabase.Execute(db, """
                DROP VIEW citations; DROP TABLE diagnoses; DROP TABLE incidents; DROP TABLE incident_queries; DROP TABLE scenarios;
                CREATE TABLE incidents(dummy INTEGER); PRAGMA user_version=1;
                """);
        Assert.Throws<SqliteException>(() => new SessionDatabase(_temp.FullPath));
        using (var db = _db.Open())
        {
            Assert.Equal(1, SessionDatabase.Scalar(db, "PRAGMA user_version"));
            Assert.Equal(0, SessionDatabase.Scalar(db, "SELECT count(*) FROM sqlite_master WHERE name='incident_queries'"));
            SessionDatabase.Execute(db, "DROP TABLE incidents");
        }
        var upgraded = new SessionDatabase(_temp.FullPath);
        Assert.Equal(4, Assert.Single(upgraded.Page()).SampleCount);
    }

    [Fact]
    public void UnknownVersion_IsNotDowngraded()
    {
        using (var db = _db.Open()) SessionDatabase.Execute(db, "PRAGMA user_version=42");
        Assert.Throws<InvalidDataException>(() => new SessionDatabase(_temp.FullPath));
        Assert.Throws<InvalidDataException>(() => _db.Write(Example()));
    }
}
