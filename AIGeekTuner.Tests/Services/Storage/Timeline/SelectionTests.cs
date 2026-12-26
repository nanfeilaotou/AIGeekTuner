using System.IO;
using System.IO.Compression;
using System.Text.Json;
using AIGeekTuner.Models.Incidents;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;
using AIGeekTuner.Tests.TestSupport;
using static AIGeekTuner.Tests.Services.Storage.Timeline.SessionDatabaseTests;

namespace AIGeekTuner.Tests.Services.Storage.Timeline;

public sealed class SelectionTests : IDisposable
{
    private readonly TempDirectory _root = new();
    private readonly SessionDatabase _db;
    public SelectionTests() => _db = new(_root.FullPath);
    public void Dispose() => _root.Dispose();
    private AnalysisRange Slice(int first, int last, string id = OfflineCase.Id, int? anchor = null)
    {
        var gpu = _db.ListMetrics(id).Single(m => m.Metric == "gpu.core.utilization");
        var start = _db.Page(onlyId: id).Single().Start;
        return new(id, gpu, start.AddSeconds(first), start.AddSeconds(last).AddTicks(1),
            anchor == null ? null : start.AddSeconds(anchor.Value));
    }

    internal static async Task<SessionAnalysisEnvelope> Analyze(ReportFacts facts)
    {
        var run = await new ObservationReport().AnalyzeAsync(facts.Evidence(), default);
        Assert.True(run.Success);
        return new(1, facts.Session.Id, DateTimeOffset.UtcNow, run.ModelName, 0, false,
            run.Result!, run.EvidenceContextJson!, run.ProviderId, run.ProviderName);
    }

    [Fact]
    public async Task FullReport_CannotAttachAStaleRequestAfterIncidentUpdate()
    {
        var sample = Example("stale");
        _db.Write(sample, incidents: Evidence("stale"));
        var initial = _db.OpenReport(new("stale"));
        var report = await Analyze(initial.Facts);
        var revised = Evidence("stale");
        _db.SaveIncidents(revised with { Incidents = [revised.Incidents[0] with { Summary = "new incident" }] });
        Assert.Throws<InvalidDataException>(() => _db.AppendReport(report, null));
        Assert.Empty(_db.Reports("stale"));
    }

    [Fact]
    public async Task UnknownSnapshotFields_AreNotForwardedToExports()
    {
        await OfflineCase.SeedAsync(_db);
        var range = Slice(0, 30);
        var report = await Analyze(_db.ReadSelection(range));
        var changed = report with { ContextJson = "{\"Unexpected\":\"should-never-ship\"," + report.ContextJson[1..] };
        Assert.Throws<InvalidDataException>(() => _db.AppendReport(changed, range));
    }

    [Fact]
    public async Task LocalWindow_IsRecomputedFromItsOwnRawReadingsAndCorrelatedEvents()
    {
        await OfflineCase.SeedAsync(_db);
        var range = Slice(183, 243, anchor: 213) with { AnchorId = "incident:0001" };
        var facts = _db.ReadSelection(range);
        var evidence = facts.Evidence();
        Assert.Equal(61, evidence.Telemetry.Metadata.SampleCount);
        Assert.Equal(61, facts.Session.Samples.Count);
        Assert.Equal(6, facts.Session.Samples.Count(s => s.Readings.Count == 0));
        Assert.Equal(55, Assert.Single(evidence.Telemetry.Statistics).Samples);
        Assert.Equal(98, Assert.Single(evidence.Telemetry.Statistics).P95);
        Assert.Equal(90, _db.Load(OfflineCase.Id)!.Summary!.Statistics.Single(s => s.MetricKey == range.Series.Metric).P95);
        var gap = Assert.Single(evidence.Telemetry.Events).Gap!;
        Assert.Equal(GapKind.Device, gap.Kind);
        Assert.Equal(6, gap.MissingFrames);
        Assert.Single(gap.Signals);
        Assert.Equal(30000, Assert.Single(evidence.WindowsIncidents!.Incidents).OffsetFromSessionStartMs);
        var direct = new SessionAnalysisPromptBuilder().BuildUserPrompt(evidence);
        Assert.Contains("单指标选区", direct);
        Assert.Contains("27/30 帧有效", direct);
        Assert.Contains("28/30 帧有效", direct);
        var split = evidence.Telemetry.Metadata.Selection!.Parts!;
        Assert.Equal(1, split.At.Frames);
        Assert.Equal(0, split.At.Valid);
        Assert.Null(split.At.Peak);
        Assert.Equal(98, split.Before.P95);
        Assert.Equal(7, split.After.P95);
        Assert.DoesNotContain("temperature", direct);
        Assert.DoesNotContain("cpu.", direct);
        var http = EvidenceProjection.From(evidence);
        Assert.DoesNotContain("gpu:0", http.Payload);
        Assert.DoesNotContain("2026-", http.Payload);
        Assert.DoesNotContain("temperature", http.Payload);
        Assert.Contains("\"last_ms\":60000", http.Payload);
        Assert.Contains("\"anchor_ms\":30000", http.Payload);
        Assert.Contains("\"anchor_id\":\"i1\"", http.Payload);
        Assert.Contains("\"before\":{\"frames\":30,\"valid\":27", http.Payload);
        Assert.DoesNotContain("incident:0001", http.Payload);
        var report = await Analyze(facts);
        Assert.True(facts.Matches(report));
        var revision = _db.AppendReport(report, range);
        var reopened = new SessionDatabase(_root.FullPath);
        var saved = reopened.ReadReport(OfflineCase.Id, revision.Revision)!;
        Assert.Equal(range, saved.Info.Range);
        Assert.True(facts.Matches(saved.Analysis));
        Assert.Null(reopened.LoadAnalysis(OfflineCase.Id));
        Assert.Throws<InvalidDataException>(() => _db.AppendReport(report, Slice(0, 60)));
        Assert.Throws<InvalidDataException>(() => _db.ReadSelection(range with { AnchorId = "incident:0002" }));
    }

    [Fact]
    public void CrowdedWindow_PreservesSelectedId_EvenAtASharedTimestamp()
    {
        var session = Example("crowded", 60);
        var source = Evidence(session.Id);
        var incidents = Enumerable.Range(1, 24).Select(i => source.Incidents[0] with
        {
            OccurredAtUtc = Start.AddSeconds(i < 23 ? i : 23).AddMilliseconds(500),
            EvidenceId = $"incident:{i:D4}", RecordId = i
        }).ToArray();
        _db.Write(session, incidents: source with { Incidents = incidents });
        var window = new AnalysisRange(session.Id, _db.ListMetrics(session.Id)[0], Start.ToUniversalTime(),
            Start.ToUniversalTime().AddSeconds(30), incidents[^1].OccurredAtUtc.ToUniversalTime(), AnchorId: "incident:0024");
        var context = _db.ReadSelection(window).Evidence();
        Assert.Equal(20, context.WindowsIncidents!.IncludedIncidentCount);
        Assert.Equal("incident:0024", context.WindowsIncidents.Incidents[0].EvidenceId);
        var parts = context.Telemetry.Metadata.Selection!.Parts!;
        Assert.Equal(0, parts.At.Frames);
        Assert.Null(parts.At.Average);
        Assert.Equal(23, parts.Before.Frames);
        Assert.Equal(6, parts.After.Frames);
        var http = EvidenceProjection.From(context);
        Assert.Equal("incident:0024", http.Aliases["i1"]);
        Assert.DoesNotContain("incident:0024", http.Payload);
    }

    [Theory]
    [InlineData(210, 215, false, false, 6)]
    [InlineData(211, 214, true, true, 4)]
    [InlineData(210, 214, false, true, 5)]
    [InlineData(211, 215, true, false, 5)]
    public async Task MissingOnly_PreservesBoundaryButNeverExportsFutureRecovery(
        int from, int through, bool left, bool right, int frames)
    {
        await OfflineCase.SeedAsync(_db);
        var range = Slice(from, through);
        var facts = _db.ReadSelection(range);
        var context = facts.Evidence();
        Assert.Empty(context.Telemetry.Statistics);
        Assert.Empty(context.Telemetry.Metadata.Selection!.Sources);
        var entry = Assert.Single(context.Telemetry.Events);
        Assert.Equal(range.FromUtc, entry.TimestampUtc);
        var gap = entry.Gap!;
        Assert.Equal(left, gap.CutLeft);
        Assert.Equal(right, gap.CutRight);
        Assert.Equal(frames, gap.MissingFrames);
        Assert.Null(gap.ResumedUtc);
        Assert.Null(gap.Signals.Single().PreviousSource);
        Assert.Null(gap.Signals.Single().ResumedSource);
        Assert.Equal(range.UntilUtc.AddTicks(-1), gap.LastMissingUtc);
        var report = await Analyze(facts);
        Assert.Contains("未知", report.Result.Summary);
        Assert.DoesNotContain("min=0", new SessionAnalysisPromptBuilder().BuildUserPrompt(context));
        Assert.True(facts.Matches(report));
    }

    [Fact]
    public async Task WholeAndTwoWindows_Restart_ExportOnlySelectedReadings_RejectDeletedTarget()
    {
        var paths = new ApplicationDataPaths(_root.FullPath);
        var archive = new SessionArchive(paths);
        var db = archive.Database!;
        await OfflineCase.SeedAsync(db);
        var id = OfflineCase.Id;
        var series = db.ListMetrics(id).Single(s => s.Metric == "gpu.core.utilization");
        var first = new AnalysisRange(id, series, OfflineCase.Start, OfflineCase.Start.AddSeconds(30).AddTicks(1));
        var second = new AnalysisRange(id, series, OfflineCase.Start.AddSeconds(183),
            OfflineCase.Start.AddSeconds(243).AddTicks(1), OfflineCase.Start.AddSeconds(213));
        var all = db.OpenReport(new(id)).Facts;
        var full = db.AppendReport(await Analyze(all), null);
        var a = db.AppendReport(await Analyze(db.ReadSelection(first)), first);
        var b = db.AppendReport(await Analyze(db.ReadSelection(second)), second);
        var reopened = new SessionArchive(paths);
        var versions = reopened.Database!.Reports(id);
        Assert.Equal([b, a, full], versions);
        foreach (var version in versions)
        {
            var item = reopened.Database.OpenReport(new(id, version.Range, version.Revision));
            Assert.False(item.Rejected);
            Assert.Equal(version, item.Saved!.Info);
        }
        var store = new SessionAnalysisStore(paths.SessionsDirectory, reopened);
        Assert.Equal(full.Snapshot, reopened.Database.ReadReport(id)!.Info.Snapshot);
        var service = new SessionExportService(reopened, store, reopened);
        var request = new ReportRequest(id, first, a.Revision);
        var path = _root.Combine("test.zip");
        await service.ExportAsync(request, path, true, exact: true);
        using (var zip = ZipFile.OpenRead(path))
        {
            Assert.Null(zip.GetEntry("session.json"));
            Assert.Null(zip.GetEntry("incidents.json"));
            using var points = JsonDocument.Parse(zip.GetEntry("window.json")!.Open());
            Assert.Equal(31, points.RootElement.GetProperty("Frames").GetArrayLength());
            foreach (var entry in zip.Entries)
            {
                using var input = new StreamReader(entry.Open());
                var content = await input.ReadToEndAsync();
                Assert.DoesNotContain("4101，", content);
                Assert.DoesNotContain("incident:0001", content);
                Assert.DoesNotContain("gpu.core.temperature", content);
                Assert.DoesNotContain("cpu.total", content);
                Assert.DoesNotContain("session.json", content);
            }
        }
        var md = _root.Combine("second.md");
        await service.ExportAsync(new(id, second, b.Revision), md, false, exact: true);
        var report = await File.ReadAllTextAsync(md);
        Assert.Contains("incident:0001", report);
        Assert.Contains("Sample count：61", report);
        Assert.Contains("单指标选区", report);
        Assert.Contains("HWiNFO 55 帧", report);
        Assert.Contains("55/61 帧有效", report);
        Assert.DoesNotContain("CPU：未知", report);
        Assert.DoesNotContain("语音摘要", report);
        Assert.Contains(report.Split('\n'), line => line.StartsWith("| ") && line.Contains("stat:gpu:0:gpu.core.utilization"));
        Assert.Contains(report.Split('\n'), line => line.Contains("[event:0001]") && line.Contains("SampleGap"));
        Assert.DoesNotContain("gpu.core.temperature", report);
        Assert.DoesNotContain("Confidence", report);
        Assert.Throws<InvalidDataException>(() => reopened.Database.OpenReport(new(id, first, b.Revision)));
        Assert.True(reopened.Delete(id));
        await Assert.ThrowsAsync<SessionExportException>(() => service.ExportAsync(request, path, true, exact: true));
    }

    [Fact]
    public async Task ExportedIds_ComeOnlyFromTheSavedRequest_AndLocalOffsetDoesNotChangeUtc()
    {
        var paths = new ApplicationDataPaths(_root.FullPath);
        var archive = new SessionArchive(paths);
        var session = Example("trimmed");
        var db = archive.Database!;
        var original = Evidence(session.Id);
        var incident = original.Incidents[0] with { OccurredAtUtc = Start.AddSeconds(3).AddMilliseconds(125) };
        db.Write(session, incidents: original with { Incidents = [incident] });
        var input = db.OpenReport(new(session.Id)).Facts.Evidence();
        Assert.NotEmpty(input.Telemetry.Events);
        var trimmed = input with { Telemetry = input.Telemetry with { Events = [] } };
        var run = await new ObservationReport().AnalyzeAsync(trimmed, default);
        var envelope = new SessionAnalysisEnvelope(1, session.Id, Start, run.ModelName, 0, false, run.Result!,
            run.EvidenceContextJson!, run.ProviderId, run.ProviderName);
        var version = db.AppendReport(envelope, null);
        var service = new SessionExportService(archive, new SessionAnalysisStore(paths.SessionsDirectory, archive), archive);
        var path = _root.Combine("trimmed.md");
        await service.ExportAsync(new(session.Id, Revision: version.Revision), path, false, exact: true);
        var md = await File.ReadAllTextAsync(path);
        Assert.Contains("00:30:03.125 UTC", md);
        Assert.DoesNotContain("[event:0001]", md);
        Assert.Contains("未纳入本次输入", md);
        Assert.Contains("storage:ssd-A", md);
        Assert.Contains("storage:ssd-B", md);
    }

    [Fact]
    public void LeadingEmptyRounds_ArePreservedEvenBeforeTheSelectedDeviceFirstAppears()
    {
        var session = Example("late", 7);
        var frames = session.Samples.Select((sample, n) => sample with
        {
            Readings = n switch
            {
                0 or 1 => [],
                2 => [sample.Readings[0]],
                _ => sample.Readings
            }
        }).ToArray();
        _db.Write(Finish(session with { Samples = frames, Summary = null }));
        var metric = _db.ListMetrics("late").Single(m => m.DeviceKey.EndsWith("B"));
        var at = Start.ToUniversalTime();
        var range = new AnalysisRange("late", metric, at, at.AddSeconds(7).AddTicks(1));
        var full = Assert.Single(_db.Load("late")!.Summary!.TopEvents, e => e.Gap != null);
        var local = Assert.Single(_db.ReadSelection(range).Session.Summary!.TopEvents, e => e.Gap != null);
        Assert.Equal(GapKind.Capture, local.Gap!.Kind);
        Assert.Equal(2, local.Gap.MissingFrames);
        Assert.Equal(full.TimestampUtc, local.TimestampUtc);
        Assert.Equal(full.Gap!.ResumedUtc, local.Gap.ResumedUtc);
        var prefix = _db.ReadSelection(range with { UntilUtc = at.AddSeconds(2) });
        Assert.True(prefix.Session.Summary!.TopEvents.Single().Gap!.CutRight);
        var noFailure = _db.ReadSelection(range with { FromUtc = at.AddSeconds(3), UntilUtc = at.AddSeconds(4) });
        Assert.Empty(noFailure.Session.Summary!.TopEvents);
        Assert.Equal(1, noFailure.BeforeFirstObservation);
        Assert.Equal(3, _db.Range("late", metric, range.FromUtc, range.UntilUtc).BeforeFirstObservation);
        Assert.Equal(1, noFailure.Evidence().Telemetry.Metadata.Selection!.BeforeFirstObservation);
        Assert.Contains("尚未见过", new SessionAnalysisPromptBuilder().BuildUserPrompt(noFailure.Evidence()));
    }

    [Fact]
    public async Task NoFrames_MissingMetric_AndCancelledQueriesNeverFallbackToWhole()
    {
        await OfflineCase.SeedAsync(_db);
        var range = Slice(0, 2);
        Assert.Throws<InvalidDataException>(() => _db.ReadSelection(range with
            { FromUtc = range.FromUtc.AddTicks(1), UntilUtc = range.FromUtc.AddSeconds(1) }));
        Assert.Throws<InvalidDataException>(() => _db.ReadSelection(range with
            { Series = range.Series with { DeviceKey = "other" } }));
        Assert.Throws<OperationCanceledException>(() => _db.ReadSelection(range, new CancellationToken(true)));
    }

    [Theory]
    [InlineData(OfflineCase.Id, 0, 30, false, false)]
    [InlineData(OfflineCase.NoIncident, 183, 243, false, true)]
    [InlineData(OfflineCase.NoGap, 183, 243, true, false)]
    public async Task ReplayOutsideReference_CanNeverClaimThePresetCase(
        string id, int start, int end, bool hasIncident, bool hasGap)
    {
        await OfflineCase.SeedAsync(_db, id);
        var facts = _db.ReadSelection(Slice(start, end, id));
        var context = facts.Evidence();
        var run = await OfflineCase.Replay().AnalyzeAsync(context, default);
        Assert.Equal(ObservationReport.Provider, run.ProviderId);
        Assert.DoesNotContain("恢复事件与 GPU", run.Result!.Summary);
        Assert.Equal(hasIncident, run.Result.Findings.Any(f => f.Title.Contains("4101")));
        Assert.Equal(hasGap, run.Result.Findings.Any(f => f.Title == "采样缺口"));
        Assert.Equal(hasIncident ? 1 : 0, context.WindowsIncidents!.TotalIncidentCount);
        Assert.Equal(hasIncident ? 1 : 0, context.WindowsIncidents.Channels.Single().IncidentCount);
        if (start == 0)
        {
            Assert.True(context.Telemetry.Statistics.Single().Max < 35);
            Assert.Empty(context.Telemetry.Events);
            Assert.DoesNotContain("incident:0001", run.EvidenceContextJson);
        }
    }

    [Fact]
    public async Task SameNamedDevices_OnlySelectedSignal_SameIdOtherEventAndOuterPeakStayOut()
    {
        var sample = Example("pair", 8);
        var readings = sample.Samples.Select((f, n) => f with
        {
            Readings = f.Readings.Select(r => r with
            {
                Value = r.Device.DeviceKey.EndsWith("B") ? 80 : n > 4 ? 95 : 10 + n,
                Source = n >= 3 ? TelemetrySourceKind.Aida64 : TelemetrySourceKind.HwInfo
            }).ToArray()
        }).ToArray();
        var session = Finish(sample with { Samples = readings, Summary = null });
        var events = Evidence("pair");
        events = events with
        {
            WindowEndUtc = Start.AddSeconds(8),
            Incidents = [events.Incidents.Single(), events.Incidents.Single() with
                { OccurredAtUtc = Start.AddSeconds(5), EvidenceId = "incident:0002", Summary = "OUTSIDE" }]
        };
        _db.Write(session, incidents: events);
        var signal = _db.ListMetrics("pair").First(m => m.DeviceKey.EndsWith("A"));
        var range = new AnalysisRange("pair", signal, Start.ToUniversalTime().AddSeconds(1),
            Start.ToUniversalTime().AddSeconds(5));
        var facts = _db.ReadSelection(range);
        var telemetry = facts.Evidence().Telemetry;
        Assert.Equal(4, telemetry.Metadata.SampleCount);
        Assert.Equal(13, Assert.Single(telemetry.Statistics).Max);
        Assert.Equal(2, telemetry.Metadata.Selection!.Sources.Count);
        Assert.Contains(telemetry.Events, e => e.Type == "MetricSourceChanged");
        Assert.Equal("incident:0001", facts.Incidents!.Incidents.Single().EvidenceId);
        Assert.DoesNotContain("OUTSIDE", JsonSerializer.Serialize(facts));
        Assert.DoesNotContain("ssd-B", JsonSerializer.Serialize(facts));
        var report = await Analyze(facts);
        var fake = report.Result.Findings.First() with { EvidenceIds = ["incident:0002"] };
        Assert.Throws<InvalidDataException>(() => _db.AppendReport(
            report with { Result = report.Result with { Findings = [fake] } }, range));
    }
}
