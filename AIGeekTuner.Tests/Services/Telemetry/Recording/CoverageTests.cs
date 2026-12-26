using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;
using AIGeekTuner.Tests.TestSupport;

namespace AIGeekTuner.Tests.Services.Telemetry.Recording;

public sealed class CoverageTests
{
    [Fact]
    public async Task ReanalyzingOnlyCapturedFrames_FindsOneGpuGapWithoutHandwrittenEvents()
    {
        using var root = new TempDirectory();
        var db = new SessionDatabase(root.FullPath);
        await OfflineCase.SeedAsync(db);
        var recording = db.Load(OfflineCase.Id)! with { Events = [], Summary = null };
        Assert.Equal(361, recording.Samples.Count);
        Assert.All(recording.Samples, f => Assert.Contains(f.Readings, r => r.Device.Kind == TelemetryDeviceKind.Cpu));
        var summary = TelemetrySessionAnalyzer.Analyze(recording);
        var gap = Assert.Single(summary.TopEvents, e => e.Type == TelemetrySessionEventType.SampleGap);
        Assert.Equal("gpu:0", gap.DeviceKey);
        Assert.Equal(OfflineCase.Start.AddSeconds(210), gap.TimestampUtc);
    }
    [Theory]
    [InlineData(OfflineCase.Id, 355, 1, 1)]
    [InlineData(OfflineCase.NoGap, 361, 0, 1)]
    [InlineData(OfflineCase.NoIncident, 355, 1, 0)]
    public async Task Replay_ObservationsDoNotDependOnWindowsEvents(string id, int valid, int gaps, int incidents)
    {
        using var root = new TempDirectory();
        var db = new SessionDatabase(root.FullPath);
        await OfflineCase.SeedAsync(db, id);
        var session = db.Load(id)!;
        Assert.Empty(session.Events);
        var sample = session.Summary!;
        var usage = Assert.Single(sample.Statistics, s => s.MetricKey == TelemetryMetricKey.GpuCoreUtilization.Value);
        Assert.Equal(valid, usage.SampleCount);
        Assert.Equal(0, usage.Minimum);
        Assert.Equal(gaps, sample.TopEvents.Count(e => e.Type == TelemetrySessionEventType.SampleGap));
        Assert.Equal(incidents, db.LoadIncidents(id)!.Incidents.Count);
        if (gaps == 0)
        {
            Assert.Equal(0, session.Samples[213].Readings.Single(x =>
                x.MetricKey == TelemetryMetricKey.GpuCoreUtilization).Value);
            return;
        }
        var gap = Assert.Single(sample.TopEvents, e => e.Gap != null).Gap!;
        Assert.Equal(GapKind.Device, gap.Kind);
        Assert.Equal(6, gap.MissingFrames);
        Assert.Equal(session.StartedAtUtc.AddSeconds(215), gap.LastMissingUtc);
        Assert.Equal(session.StartedAtUtc.AddSeconds(216), gap.ResumedUtc);
        Assert.Equal(2, gap.Signals.Count);
        var context = DiagnosticEvidenceContextBuilder.Build(TelemetrySessionAnalyzer.BuildAnalysisContext(session),
            db.LoadIncidents(id));
        var body = EvidenceProjection.From(context);
        Assert.DoesNotContain("gpu:0", body.Payload);
        Assert.DoesNotContain("2026-", body.Payload);
        Assert.Contains("\"resumed_ms\":216000", body.Payload);
        Assert.Contains("\"last_ms\":215000", body.Payload);
        Assert.Contains("\"level\":\"Device\"", body.Payload);
        Assert.Contains("gpu.core.utilization", new SessionAnalysisPromptBuilder().BuildUserPrompt(context));
    }

    private static readonly DateTimeOffset Start = OfflineCase.Start;
    private static TelemetryReading Read(int gpu, bool temperature = false, double value = 42,
        TelemetrySourceKind source = TelemetrySourceKind.HwInfo) =>
        new(temperature ? TelemetryMetricKey.GpuCoreTemperature : TelemetryMetricKey.GpuCoreUtilization, value,
            temperature ? TelemetryUnit.Celsius : TelemetryUnit.Percent, TelemetryDeviceIdentity.GpuByIndex(gpu, "同名"),
            source, "example", null, Start);

    private static TelemetrySessionSummary Scan(params TelemetryReading[][] frames)
    {
        var session = TelemetryRecordingSession.Start(1000, Start);
        for (var i = 0; i < frames.Length; i++)
            session.AddSample(new(i + 1, Start.AddSeconds(i), 1, frames[i]));
        return TelemetrySessionAnalyzer.Analyze(session);
    }

    [Fact]
    public void NewSignal_NoExpectationBeforeFirstObservation_MissingTailHasNoRecovery()
    {
        var result = Scan([Read(0)], [Read(0), Read(0, true)], [Read(0, value: 0)], [Read(0)]);
        var row = Assert.Single(result.TopEvents, e => e.Gap != null);
        Assert.Equal(Start.AddSeconds(2), row.TimestampUtc);
        Assert.Equal(GapKind.Metric, row.Gap!.Kind);
        Assert.Equal(2, row.Gap.MissingFrames);
        Assert.Null(row.Gap.ResumedUtc);
        Assert.Equal(TelemetryMetricKey.GpuCoreTemperature.Value, row.MetricKey);
        Assert.Equal(2, result.Statistics.Count);
    }

    [Fact]
    public void MultiGpu_RecoveryOnDifferentProvider_IsNotAValueJump()
    {
        var result = Scan([Read(0), Read(1)], [Read(1)], [Read(1)],
            [Read(0, value: 99, source: TelemetrySourceKind.Aida64), Read(1)]);
        var gap = Assert.Single(result.TopEvents, e => e.Gap != null);
        Assert.Equal("gpu:0", gap.DeviceKey);
        var signal = Assert.Single(gap.Gap!.Signals);
        Assert.Equal(TelemetrySourceKind.HwInfo, signal.PreviousSource);
        Assert.Equal(TelemetrySourceKind.Aida64, signal.ResumedSource);
        Assert.Contains(result.TopEvents, e => e.Type == TelemetrySessionEventType.MetricSourceChanged);
        Assert.DoesNotContain(result.TopEvents, e => e.Type == TelemetrySessionEventType.SignificantChange);
    }

    [Fact]
    public void LostRounds_AreAggregatedOnce_PerOutage()
    {
        var readings = new[] { Read(0), Read(1) };
        var result = Scan(readings, [], [], [], readings, [], readings);
        Assert.Equal([3, 1], result.TopEvents.Select(r => r.Gap!.MissingFrames));
        Assert.All(result.TopEvents, r => Assert.Equal(GapKind.Capture, r.Gap!.Kind));
    }

    [Fact]
    public void LongInterval_IncludesNoInventedMissingFramesOrChange()
    {
        var session = TelemetryRecordingSession.Start(1000, Start);
        session.AddSample(new(1, Start, 0, [Read(0)]));
        session.AddSample(new(2, Start.AddSeconds(20), 0, [Read(0, value: 0)]));
        var summary = TelemetrySessionAnalyzer.Analyze(session);
        Assert.Equal(2, summary.SampleCount);
        Assert.Equal(TelemetrySessionEventType.SamplingDelay, Assert.Single(summary.TopEvents).Type);
        Assert.Equal(100, Assert.Single(summary.Statistics).CoveragePercent);
    }

    [Fact]
    public void AContinuousGpuGap_DoesNotExhaustEventBudget()
    {
        var session = TelemetryRecordingSession.Start(5000, Start);
        for (var i = 0; i <= 1000; i++)
            session.AddSample(new(i + 1, Start.AddSeconds(5 * i), 0,
                i is 0 or 1000 ? [Read(0), Read(0, true), Read(1)] : [Read(1)]));
        var gap = Assert.Single(TelemetrySessionAnalyzer.Analyze(session).TopEvents).Gap!;
        Assert.Equal(999, gap.MissingFrames);
        Assert.Equal(Start.AddSeconds(5000), gap.ResumedUtc);
    }
}
