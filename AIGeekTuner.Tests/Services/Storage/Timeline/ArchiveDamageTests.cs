using System.IO;
using AIGeekTuner.Services.Incidents;
using AIGeekTuner.Services.Storage;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;
using AIGeekTuner.Tests.TestSupport;
using static AIGeekTuner.Tests.Services.Storage.Timeline.SessionDatabaseTests;

namespace AIGeekTuner.Tests.Services.Storage.Timeline;

public sealed class ArchiveDamageTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    public void Dispose() => _temp.Dispose();

    [Fact]
    public void ValidJson_MissingRequiredCollections_IsUnreadable()
    {
        var store = new TelemetrySessionStore(_temp.FullPath);
        var file = store.Save(Example());
        File.WriteAllText(file, """{"Id":"demo","StartedAtUtc":"2026-01-15T00:30:00Z","Samples":[null]}""");
        Assert.Null(store.Load("demo"));
        Assert.Empty(store.LoadAll(out var errors));
        Assert.Contains("demo", errors);
    }

    [Fact]
    public void MissingGapDetails_AreRejectedWithoutInvalidatingOlderEvents()
    {
        var original = Example();
        Assert.True(ArchiveValidation.Session(original));
        Assert.Null(Assert.Single(original.Events).Gap); // 旧录制没有结构化缺口。
        var summary = original.Summary!;
        var entry = Assert.Single(summary.TopEvents, e => e.Gap != null);
        foreach (var gap in new[] { entry.Gap! with { Signals = null! },
                     entry.Gap! with { Signals = [null!] }, entry.Gap! with { MissingFrames = 0 } })
        {
            var damaged = entry with { Gap = gap };
            Assert.False(ArchiveValidation.Session(original with { Events = [damaged] }));
            Assert.False(ArchiveValidation.Summary(summary with { TopEvents = [damaged] }));
        }
    }

    [Fact]
    public void InvalidSidecars_DoNotPreventOpeningSession()
    {
        var store = new TelemetrySessionStore(_temp.FullPath);
        var path = Path.GetDirectoryName(store.Save(Example()))!;
        File.WriteAllText(Path.Combine(path, "incidents.json"), """{"SessionId":"demo","Incidents":[null]}""");
        File.WriteAllText(Path.Combine(path, "analysis.json"), """{"SchemaVersion":1,"Analysis":{"SessionId":"demo"}}""");
        Assert.Null(new SessionIncidentStore(_temp.FullPath).Load("demo"));
        Assert.Null(new SessionAnalysisStore(_temp.FullPath).Load("demo"));
        Assert.Equal(4, store.Load("demo")!.Samples.Count);
    }

    [Fact]
    public void CorruptDbAnalysis_DoesNotPoisonTelemetryOrList()
    {
        var archive = new SessionArchive(new ApplicationDataPaths(_temp.FullPath));
        archive.Save(Example());
        archive.Database!.SaveAnalysis(Report());
        using (var db = archive.Database.Open())
            SessionDatabase.Execute(db, """UPDATE diagnoses SET envelope='{"SessionId":"demo","Result":null}'""");
        Assert.Null(archive.Database.LoadAnalysis("demo"));
        Assert.Equal(4, archive.LoadSummary("demo")!.Summary!.SampleCount);
        Assert.Single(archive.Database.Page());
    }

    [Fact]
    public void IdCollision_DoesNotOverwriteEarlierSession()
    {
        var archive = new SessionArchive(new ApplicationDataPaths(_temp.FullPath));
        archive.Save(Example());
        Assert.Throws<InvalidDataException>(() => archive.Save(Example() with
            { StartedAtUtc = Start.AddHours(-1) }));
        Assert.Equal(Start, archive.Load("demo")!.StartedAtUtc);
        Assert.False(File.Exists(_temp.Combine("Sessions/demo/session.json")));
    }
}
