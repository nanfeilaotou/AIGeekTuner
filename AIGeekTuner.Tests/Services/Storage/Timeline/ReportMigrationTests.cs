using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;
using AIGeekTuner.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using static AIGeekTuner.Tests.Services.Storage.Timeline.SessionDatabaseTests;

namespace AIGeekTuner.Tests.Services.Storage.Timeline;

public sealed class ReportMigrationTests : IDisposable
{
    private readonly TempDirectory _source = new(), _copy = new();
    public void Dispose() { _source.Dispose(); _copy.Dispose(); }

    // 在独立合成库还原旧 DDL，并用 SQLite 的备份 API 创建待迁移副本（不遗漏 WAL）。
    private string CopyVersionTwo(bool fail)
    {
        var source = new SessionDatabase(_source.FullPath);
        source.Write(Example(), incidents: Evidence());
        using var db = source.Open();
        using var sql = typeof(SessionDatabase).Assembly.GetManifestResourceStream("002-evidence.sql")!;
        using var script = new StreamReader(sql);
        var ddl = script.ReadToEnd();
        SessionDatabase.Execute(db, "DROP VIEW citations; DROP TABLE diagnoses; DROP TABLE scenarios;" +
            ddl[ddl.IndexOf("CREATE TABLE diagnoses", StringComparison.Ordinal)..] + "PRAGMA user_version=2;");
        var envelope = JsonSerializer.Serialize(Report(), new JsonSerializerOptions
            { Converters = { new JsonStringEnumConverter() } });
        using var add = SessionDatabase.Command(db, null,
            "INSERT INTO diagnoses SELECT sid,$at,$body FROM sessions",
            ("$at", Report().AnalyzedAtUtc.UtcTicks), ("$body", envelope));
        add.ExecuteNonQuery();
        if (fail) SessionDatabase.Execute(db, "CREATE INDEX reports_by_session ON samples(seq);");
        using var destination = OpenCopy();
        db.BackupDatabase(destination);
        return envelope;
    }

    private SqliteConnection OpenCopy()
    {
        var path = Path.Combine(_copy.FullPath, "timeline.sqlite");
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    [Fact]
    public void LegacyWholeReport_MigratesVerbatim_AndRemainsAfterNewRevision()
    {
        var original = CopyVersionTwo(false);
        var migrated = new SessionDatabase(_copy.FullPath);
        var first = Assert.Single(migrated.Reports("demo"));
        Assert.Null(first.Range);
        Assert.Null(first.Snapshot);
        Assert.Equal("模拟", migrated.LoadAnalysis("demo")!.Result.Summary);
        using (var db = OpenCopy())
        {
            Assert.Equal(4, SessionDatabase.Scalar(db, "PRAGMA user_version"));
            Assert.Equal(0, SessionDatabase.Scalar(db, "SELECT count(*) FROM scenarios"));
            using var read = SessionDatabase.Command(db, null, "SELECT envelope FROM diagnoses");
            Assert.Equal(original, read.ExecuteScalar());
        }
        var envelope = Report();
        migrated.SaveAnalysis(envelope with { Result = envelope.Result with { Summary = "新分析" } });
        var reopened = new SessionDatabase(_copy.FullPath);
        Assert.Equal("新分析", reopened.LoadAnalysis("demo")!.Result.Summary);
        Assert.Equal("模拟", reopened.ReadReport("demo", first.Revision)!.Analysis.Result.Summary);
        Assert.Equal(2, reopened.Reports("demo").Count);
        using var copy = OpenCopy();
        Assert.Equal(2, SessionDatabase.Scalar(copy, "SELECT count(DISTINCT report_id) FROM citations"));
        Assert.Equal(0, SessionDatabase.Scalar(copy, "SELECT count(*) FROM pragma_foreign_key_check"));
    }

    [Fact]
    public void MidMigrationFailure_LeavesOldTableViewVersionAndData_ThenRetries()
    {
        var original = CopyVersionTwo(true);
        Assert.Throws<SqliteException>(() => new SessionDatabase(_copy.FullPath));
        using (var db = OpenCopy())
        {
            Assert.Equal(2, SessionDatabase.Scalar(db, "PRAGMA user_version"));
            Assert.Equal(1, SessionDatabase.Scalar(db, "SELECT count(*) FROM citations"));
            Assert.Equal(0, SessionDatabase.Scalar(db, "SELECT count(*) FROM sqlite_master WHERE name='diagnoses_v2'"));
            using var read = SessionDatabase.Command(db, null, "SELECT envelope FROM diagnoses");
            Assert.Equal(original, read.ExecuteScalar());
            SessionDatabase.Execute(db, "DROP INDEX reports_by_session");
        }
        Assert.Single(new SessionDatabase(_copy.FullPath).Reports("demo"));
    }

    [Fact]
    public async Task ConcurrentWriters_NeverReplaceAnotherRevision_OrCrossSessions()
    {
        var database = new SessionDatabase(_source.FullPath);
        database.Write(Example(), incidents: Evidence());
        database.Write(Example("other"));
        database.SaveAnalysis(Report());
        var series = database.ListMetrics("demo").First();
        var ranges = Enumerable.Range(1, 2).Select(i => new AnalysisRange("demo", series,
            Start.AddSeconds(i).ToUniversalTime(), Start.AddSeconds(i+2).ToUniversalTime())).ToArray();
        var revisions = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            var report = Report();
            var selection = ranges[i % 2];
            var facts = database.ReadSelection(selection);
            var reference = facts.Evidence().Telemetry.Statistics.Single().EvidenceId;
            return database.AppendReport(report with
            {
                ContextJson = JsonSerializer.Serialize(facts.Evidence()),
                Result = report.Result with
                {
                    Summary = $"结果{i}",
                    Findings = [report.Result.Findings.Single() with { EvidenceIds = [reference] }]
                }
            }, selection);
        })));
        var reopen = new SessionDatabase(_source.FullPath);
        Assert.Equal(9, reopen.Reports("demo").Count);
        Assert.Equal("模拟", reopen.LoadAnalysis("demo")!.Result.Summary);
        Assert.Equal(8, revisions.Select(info => info.Revision).Distinct().Count());
        for (var i = 0; i < revisions.Length; i++)
        {
            var info = revisions[i];
            Assert.Null(reopen.ReadReport("other", info.Revision));
            var saved = reopen.ReadReport("demo", info.Revision)!;
            Assert.Equal(info, saved.Info);
            Assert.Equal($"结果{i}", saved.Analysis.Result.Summary);
        }
        Assert.Throws<InvalidDataException>(() => reopen.AppendReport(Report("other"), ranges[0]));
        using var connection = reopen.Open();
        SessionDatabase.Execute(connection, "UPDATE diagnoses SET snapshot=hex(zeroblob(32)) WHERE range_json IS NOT NULL");
        Assert.Null(reopen.ReadReport("demo", revisions[0].Revision));
        Assert.Equal(1, database.DeleteFinished(["demo"]));
        Assert.Equal(0, SessionDatabase.Scalar(connection, "SELECT count(*) FROM citations"));
        Assert.Equal(0, SessionDatabase.Scalar(connection, "SELECT count(*) FROM diagnoses"));
        Assert.Throws<InvalidDataException>(() => reopen.AppendReport(Report(), ranges[0]));
    }
}
