using System.IO;
using System.Text.Json;
using AIGeekTuner.Models.Incidents;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.SessionAnalysis;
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
    public async Task LocalWindow_IsRecomputedFromItsOwnRawReadingsAndCorrelatedEvents()
    {
        await OfflineCase.SeedAsync(_db);
        var range = Slice(183, 243, anchor: 213);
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
        Assert.DoesNotContain("temperature", direct);
        Assert.DoesNotContain("cpu.", direct);
        var http = EvidenceProjection.From(evidence);
        Assert.DoesNotContain("gpu:0", http.Payload);
        Assert.DoesNotContain("2026-", http.Payload);
        Assert.DoesNotContain("temperature", http.Payload);
        Assert.Contains("\"last_ms\":60000", http.Payload);
        Assert.Contains("\"anchor_ms\":30000", http.Payload);
        var report = await Analyze(facts);
        Assert.True(facts.Matches(report));
        var revision = _db.AppendReport(report, range);
        var reopened = new SessionDatabase(_root.FullPath);
        var saved = reopened.ReadReport(OfflineCase.Id, revision.Revision)!;
        Assert.Equal(range, saved.Info.Range);
        Assert.True(facts.Matches(saved.Analysis));
        Assert.Null(reopened.LoadAnalysis(OfflineCase.Id));
        Assert.Throws<InvalidDataException>(() => _db.AppendReport(report, Slice(0, 60)));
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
