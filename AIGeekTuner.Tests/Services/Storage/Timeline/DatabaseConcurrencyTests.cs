using System.IO;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Storage;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using static AIGeekTuner.Tests.Services.Storage.Timeline.SessionDatabaseTests;

namespace AIGeekTuner.Tests.Services.Storage.Timeline;

public sealed class DatabaseConcurrencyTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task SimultaneousImport_OnlyOneTransactionWins()
    {
        var store = new SessionDatabase(_temp.FullPath);
        var data = Example();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actions = Enumerable.Range(0, 6).Select(async _ =>
        {
            await gate.Task;
            return store.Write(data, "import");
        }).ToArray();
        gate.SetResult();
        Assert.Single(await Task.WhenAll(actions), written => written);
        Assert.Equal(4, Assert.Single(store.Page()).SampleCount);
    }

    [Fact]
    public void ContendedWriter_FailsWithoutPartialCommit_ThenRetries()
    {
        var store = new SessionDatabase(_temp.FullPath);
        using var db = store.Open();
        using var transaction = db.BeginTransaction();
        var error = Assert.Throws<SqliteException>(() => store.Write(Example()));
        Assert.Equal(5, error.SqliteErrorCode);
        transaction.Rollback();
        Assert.Empty(store.Page());
        Assert.True(store.Write(Example()));
    }

    [Fact]
    public void OneBrokenCheckpoint_DoesNotHideOthers()
    {
        var paths = new ApplicationDataPaths(_temp.FullPath);
        var db = new SessionDatabase(Path.Combine(paths.RootDirectory, "Timeline"));
        foreach (var id in new[] { "a", "b", "c" })
            db.Write(Example(id) with { Status = RecordingStatus.Recording, CompletedAtUtc = null, Summary = null });
        using (var connection = db.Open())
            SessionDatabase.Execute(connection, "UPDATE sessions SET sample_count=42 WHERE id='a'");
        var reopened = new SessionArchive(paths);
        Assert.Equal(2, reopened.Database!.Page().Count);
        Assert.Equal(2, reopened.Recovered);
        Assert.NotNull(reopened.Warning);
        Assert.All(reopened.Database.Page(), row => Assert.Equal(RecordingStatus.Interrupted, row.Status));
        Assert.Equal(1, reopened.Database.Usage().InProgressCount);
    }

    [Fact]
    public void NonexistentIdCannotRemoveVoiceOutsideDeletionSet()
    {
        var paths = new ApplicationDataPaths(_temp.FullPath);
        var archive = new SessionArchive(paths);
        archive.Save(Example());
        var orphan = Directory.CreateDirectory(Path.Combine(paths.SessionsDirectory, "unrelated"));
        var voice = Path.Combine(orphan.FullName, "voice.wav");
        File.WriteAllText(voice, "fixture");
        Assert.Equal(1, archive.DeleteIndexed(["demo", "unrelated"]));
        Assert.True(File.Exists(voice));
    }

    [Fact]
    public void ConflictingSamplesFromTwoSources_CannotInflateCoverage()
    {
        var db = new SessionDatabase(_temp.FullPath);
        var session = Example();
        var first = session.Samples[0];
        var duplicate = first.Readings[0] with { Source = TelemetrySourceKind.LibreHardwareMonitor };
        var broken = session with { Samples = [first with { Readings = [.. first.Readings, duplicate] }, .. session.Samples.Skip(1)] };
        Assert.Throws<InvalidDataException>(() => db.Write(broken, "import"));
        Assert.Empty(db.Page());
    }

    [Fact]
    public void NonProjectDatabase_IsNotAdopted()
    {
        var path = _temp.Combine("timeline.sqlite");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        SessionDatabase.Execute(db, "CREATE TABLE other(n INTEGER); INSERT INTO other VALUES(19)");
        Assert.Throws<InvalidDataException>(() => new SessionDatabase(_temp.FullPath));
        Assert.Equal(19, SessionDatabase.Scalar(db, "SELECT n FROM other"));
        Assert.Equal(0, SessionDatabase.Scalar(db, "PRAGMA application_id"));
    }
}
