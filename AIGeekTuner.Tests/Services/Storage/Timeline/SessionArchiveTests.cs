using System.IO;
using System.IO.Compression;
using System.Text.Json;
using AIGeekTuner.Services.Incidents;
using AIGeekTuner.Services.Storage;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;
using AIGeekTuner.Tests.TestSupport;
using static AIGeekTuner.Tests.Services.Storage.Timeline.SessionDatabaseTests;

namespace AIGeekTuner.Tests.Services.Storage.Timeline;

public sealed class SessionArchiveTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly ApplicationDataPaths _paths;
    public SessionArchiveTests() => _paths = new ApplicationDataPaths(_temp.FullPath);
    public void Dispose() => _temp.Dispose();

    [Fact]
    public void LegacyJson_ExplicitImportPreservesFileAndSkipsCorruption()
    {
        var old = new TelemetrySessionStore(_paths);
        var source = old.Save(Example());
        var bytes = File.ReadAllBytes(source);
        var broken = old.Save(Example("broken"));
        File.WriteAllText(broken, "{");
        var archive = new SessionArchive(_paths);
        Assert.Single(archive.LoadMetadata(out var errors));
        Assert.Single(errors);
        Assert.Empty(archive.Database!.Page());
        Assert.Equal((1, 0, 1), archive.ImportLegacy(default));
        Assert.Equal((0, 1, 1), archive.ImportLegacy(default));
        Assert.Equal(4, archive.Load("demo")!.Samples.Count);
        Assert.Equal("import", Assert.Single(archive.Database.Page()).Origin);
        Assert.Equal(1, archive.DeleteIndexed(["demo"]));
        Assert.Equal(bytes, File.ReadAllBytes(source));
        Assert.Equal(4, archive.Load("demo")!.Samples.Count);
    }

    [Fact]
    public void IncompatibleDatabase_StillAllowsLegacySaveAndRead()
    {
        var folder = Directory.CreateDirectory(_temp.Combine("Timeline"));
        var path = Path.Combine(folder.FullName, "timeline.sqlite");
        File.WriteAllText(path, "do not overwrite");
        var archive = new SessionArchive(_paths);
        Assert.EndsWith("session.json", archive.Save(Example()));
        Assert.NotNull(archive.Warning);
        Assert.Null(archive.Database);
        Assert.Equal("do not overwrite", File.ReadAllText(path));
        Assert.Equal(4, archive.Load("demo")!.Samples.Count);
    }

    [Fact]
    public void FullDatabase_FinalWriteFallsBackToWholeJson()
    {
        var archive = new SessionArchive(_paths, 192 * 1024);
        var session = Example("large", 5000);
        var partial = session with { Status = AIGeekTuner.Models.Sessions.RecordingStatus.Recording, CompletedAtUtc = null,
            Samples = session.Samples.Take(2).ToArray(), Summary = null };
        using (archive.Acquire("large"))
        {
            archive.Checkpoint(partial);
            Assert.EndsWith("session.json", archive.Save(session));
        }
        Assert.NotNull(archive.Warning);
        var restarted = new SessionArchive(_paths, 192 * 1024);
        Assert.Equal(5000, restarted.Load("large")!.Samples.Count);
        Assert.Equal(5000, Assert.Single(restarted.LoadMetadata(out _)).SampleCount);
        Assert.Empty(restarted.Database!.Page());
        Assert.False(restarted.Database.Contains("large"));
    }

    [Fact]
    public async Task DatabaseEvidenceZip_IsScopedAndPortable()
    {
        var archive = new SessionArchive(_paths);
        var analysis = new SessionAnalysisStore(_paths.SessionsDirectory, archive);
        archive.Save(Example());
        archive.Save(Example("other"));
        ((ISessionIncidentStore)archive).Save(Evidence());
        analysis.Save(Report());
        Assert.False(File.Exists(new TelemetrySessionStore(_paths).PathOf("demo")));
        Assert.True(analysis.AnalysisExists("demo"));
        Assert.True(analysis.TrySaveVoiceWav("demo", "RIFF1234WAVE"u8.ToArray(),
            analysis.TryGetAnalysisIdentity("demo")!));
        var zip = _temp.Combine("export.zip");
        var exporter = new SessionExportService(archive, analysis, archive);
        await exporter.ExportEvidencePackageAsync("demo", zip);
        using var bundle = ZipFile.OpenRead(zip);
        Assert.Equal(new[] { "README.md", "analysis.json", "incidents.json", "report.md", "session.json" },
            bundle.Entries.Select(e => e.Name).Order(StringComparer.Ordinal));
        using var session = JsonDocument.Parse(bundle.GetEntry("session.json")!.Open());
        Assert.Equal("demo", session.RootElement.GetProperty("Id").GetString());
        Assert.Equal(4, session.RootElement.GetProperty("Samples").GetArrayLength());
        Assert.True(archive.Delete("demo"));
        Assert.False(analysis.AnalysisExists("demo"));
        Assert.False(analysis.VoiceWavExists("demo"));
        Assert.NotNull(archive.Load("other"));
    }
}
