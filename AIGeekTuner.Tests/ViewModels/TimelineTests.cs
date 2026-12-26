using AIGeekTuner.Services.Dialogs;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;
using AIGeekTuner.Tests.TestSupport;
using AIGeekTuner.ViewModels;
using static AIGeekTuner.Tests.Services.Storage.Timeline.SessionDatabaseTests;

namespace AIGeekTuner.Tests.ViewModels;

public sealed class TimelineTests : IDisposable
{
    private sealed class NoDelete : IConfirmationDialogService
    {
        public bool Confirm(string title, string message) => false;
    }

    private readonly TempDirectory _temp = new();
    private readonly SessionArchive _archive;
    private readonly TimelineViewModel _vm;
    private string? _opened;

    public TimelineTests()
    {
        _archive = new SessionArchive(new ApplicationDataPaths(_temp.FullPath));
        _vm = new TimelineViewModel(_archive, new NoDelete(), id => _opened = id);
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task EvidenceLinks_ResolveOnlySameSnapshot_AndFindExactOlderSession()
    {
        _archive.Save(Example("earlier"));
        for (var i = 0; i < 25; i++) _archive.Save(Example($"new-{i:00}"));
        var context = DiagnosticEvidenceContextBuilder.Build(
            TelemetrySessionAnalyzer.BuildAnalysisContext(Example("earlier")), Evidence("earlier"));
        var json = System.Text.Json.JsonSerializer.Serialize(context);
        Assert.Empty(EvidenceLinks.Read(json, "new-01", null));
        Assert.Empty(EvidenceLinks.Read("{}", "earlier", null));
        Assert.Empty(EvidenceLinks.Read("{", "earlier", null));
        TimelineTarget? target = null;
        var links = EvidenceLinks.Read(json, "earlier", t => target = t);
        var link = links["stat:storage:ssd-B:storage.temperature"];
        Assert.Contains("55", link.Description);
        link.Open.Execute(null);
        await _vm.OpenTargetAsync(target!);
        Assert.Equal("earlier", _vm.Selected!.Entry.Id);
        Assert.Equal("storage:ssd-B", _vm.SelectedMetric!.Metric.DeviceKey);
        Assert.Equal(55, _vm.Focused!.Value.Value);
        await _vm.OpenTargetAsync(new("gone"));
        Assert.True(_vm.Empty);
        Assert.Null(_vm.Selected);
        Assert.True(_vm.HasMessage);
    }

    [Fact]
    public async Task Fixture_UsesRealParsingAndMatchesActualEvidence()
    {
        await _vm.Demo.ExecuteAsync();
        Assert.True(_vm.IsDemo);
        Assert.Equal(355, _vm.History!.Valid);
        Assert.Equal(361, _vm.History.Total);
        Assert.Null(_vm.Focused!.Value.Value);
        await _vm.Locate.ExecuteAsync(Assert.Single(_vm.Events));
        Assert.Equal(61, _vm.History.Total);
        Assert.Equal(55, _vm.History.Valid);
        Assert.True(_vm.VisibleEvents.Single().Anchor);
        Assert.Equal(_vm.Events.Single().Incident.EvidenceId, _vm.Range?.AnchorId);
        var comparison = _vm.History.Around(_vm.Events.Single().Incident.OccurredAtUtc);
        Assert.Equal(30, comparison.Before.Frames);
        Assert.Equal(30, comparison.After.Frames);
        Assert.Equal(27, comparison.Before.Valid);
        Assert.Equal(28, comparison.After.Valid);
        Assert.Contains("27/30", _vm.EventComparison);
        Assert.Contains("28/30", _vm.EventComparison);
        Assert.True(comparison.Before.Average > comparison.After.Average);
        _vm.Peak.Execute(null);
        Assert.Equal(_vm.History.Peak!.Value.Value, _vm.Focused!.Value.Value);
        _vm.ShowReport.Execute(null);
        Assert.Equal(OfflineCase.Id, _opened);
        var session = _archive.LoadSummary(_opened!)!;
        var context = DiagnosticEvidenceContextBuilder.Build(
            TelemetrySessionAnalyzer.BuildAnalysisContext(session), _archive.Database!.LoadIncidents(_opened!));
        var analysis = await OfflineCase.Replay().AnalyzeAsync(context, default);
        Assert.True(analysis.Success);
        Assert.Equal(1, analysis.RequestCount);
        Assert.Equal(2, analysis.Result!.Findings.Count);
        Assert.Contains("incident:0001", analysis.Result.Findings.First().EvidenceIds);
        await _vm.Demo.ExecuteAsync();
        Assert.Single(_vm.Rows);
        await _vm.Cleanup.ExecuteAsync();
        Assert.True(_archive.Exists(_opened!));
    }

    [Fact]
    public async Task Cursor_UsesEveryRecordedFrameEvenWhenDrawingIsReduced()
    {
        _archive.Save(Example("long", 10000));
        await _vm.RefreshAsync();
        Assert.InRange(_vm.History!.Points.Count, 1, 480);
        _vm.FocusAt(Start.AddSeconds(3456));
        Assert.Equal(3456, _vm.Focused!.Value.Sequence);
        _vm.FocusPoint(_vm.PointIndex + 1);
        Assert.Equal(3457, _vm.Focused!.Value.Sequence);
        _vm.FocusAt(Start.AddSeconds(3457.5));
        Assert.Equal(3457, _vm.Focused!.Value.Sequence);
    }

    [Fact]
    public async Task Selection_RespectsReversedDragAndRetainsMissingFrames()
    {
        await _vm.Demo.ExecuteAsync();
        var start = OfflineCase.Start;
        await _vm.SelectSpanAsync(start.AddSeconds(215), start.AddSeconds(210));
        Assert.Equal(6, _vm.History!.Total);
        Assert.Equal(100, _vm.History.MissingPercent);
        Assert.Null(_vm.History.Average);
        Assert.Null(_vm.History.Peak);
        var parts = _vm.History.Around(start.AddSeconds(213));
        Assert.Null(parts.Before.Average);
        Assert.Null(parts.After.Average);
        await _vm.Whole.ExecuteAsync();
        Assert.Equal(361, _vm.History.Total);
    }

    [Fact]
    public async Task Timeline_HasBoundedPagesAndBackNavigation()
    {
        for (var i = 0; i < 23; i++) _archive.Save(Example($"case{i:00}"));
        await _vm.RefreshAsync();
        Assert.Equal(20, _vm.Rows.Count);
        Assert.True(_vm.Next.CanExecute(null));
        await _vm.Next.ExecuteAsync();
        Assert.Equal(3, _vm.Rows.Count);
        Assert.False(_vm.Next.CanExecute(null));
        Assert.Equal("case02", _vm.Selected!.Entry.Id);
        await _vm.Previous.ExecuteAsync();
        Assert.Equal("case22", _vm.Selected!.Entry.Id);
        _vm.FromDate = "not a day";
        await _vm.Refresh.ExecuteAsync();
        Assert.True(_vm.HasMessage);
        _vm.FromDate = "2026-02-01";
        await _vm.Refresh.ExecuteAsync();
        Assert.True(_vm.Empty);
        Assert.Null(_vm.Focused);
        Assert.False(_vm.ShowReport.CanExecute(null));
        await _vm.ClearFilter.ExecuteAsync();
        Assert.False(_vm.Empty);
        Assert.False(_vm.HasMessage);
    }

    [Fact]
    public async Task Range_ReadsRawSideDistributions_AndRestoresExactSpan()
    {
        await _vm.Demo.ExecuteAsync();
        await _vm.Locate.ExecuteAsync(_vm.Events.Single());
        var range = _vm.Range!;
        var (before, after) = _vm.History!.Around(range.AnchorUtc!.Value);
        Assert.Equal(98d, before.Peak);
        Assert.Equal(7d, after.Peak);
        Assert.Equal(98d, before.P95);
        Assert.Equal(7d, after.P95);
        Assert.Contains("缺测", _vm.Summary.Notes);
        await _vm.SelectSpanAsync(OfflineCase.Start, OfflineCase.Start.AddSeconds(20));
        Assert.Empty(_vm.Summary.Breakdown);
        Assert.Empty(_vm.VisibleEvents);
        Assert.Single(_vm.Events);
        await _vm.OpenTargetAsync(new(OfflineCase.Id, OfflineCase.Start.AddSeconds(210), Range: range));
        Assert.Equal(range, _vm.Range);
        Assert.Equal(OfflineCase.Start.AddSeconds(210), _vm.Focused!.Value.At);
        Assert.Equal(55, _vm.History!.Valid);
        await _vm.SelectSpanAsync(OfflineCase.Start.AddSeconds(-5), OfflineCase.Start.AddSeconds(3));
        Assert.True(_vm.Range!.CutStart);
        Assert.False(_vm.Range.CutEnd);
        Assert.Equal(4, _vm.History.Total);
    }

    [Fact]
    public async Task SelectingAThenBThenA_AndDeletedTarget_CannotLeaveMixedState()
    {
        await _vm.Demo.ExecuteAsync();
        var a = _vm.SelectedMetric!;
        var b = _vm.Metrics.First(m => m != a);
        var inconsistent = false;
        _vm.PropertyChanged += (_, _) =>
            inconsistent |= _vm.History != null && _vm.SelectedMetric?.Metric != _vm.History.Series;
        _vm.SelectedMetric = b;
        _vm.SelectedMetric = a;
        _vm.SelectedMetric = b;
        _vm.SelectedMetric = a;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        while (_vm.Busy) await Task.Delay(5, deadline.Token);
        Assert.Equal(a.Metric, _vm.History!.Series);
        Assert.False(inconsistent);
        _archive.Database!.DeleteFinished([OfflineCase.Id]);
        await _vm.OpenTargetAsync(new(OfflineCase.Id));
        Assert.True(_vm.HasMessage);
        Assert.Null(_vm.History);
        Assert.Null(_vm.SelectedMetric);
    }

    [Fact]
    public async Task SwitchingRecordings_ClearsPreviousSignalsAndIncidentsBeforePublishingTheNewId()
    {
        _archive.Save(Example("other"));
        await _vm.Demo.ExecuteAsync();
        await _vm.Locate.ExecuteAsync(Assert.Single(_vm.Events));
        await _vm.OpenLibraryAsync();
        var priorMetric = _vm.Metrics.Single(m => m.Metric.Metric == "gpu.core.temperature");
        bool mixed = false;
        _vm.PropertyChanged += (_, _) =>
        {
            if (_vm.Selected?.Entry.Id != "other") return;
            mixed |= _vm.Events.Count != 0 || _vm.VisibleEvents.Count != 0 || _vm.Range != null ||
                     _vm.Metrics.Contains(priorMetric) || _vm.SelectedMetric == priorMetric;
        };
        _vm.Selected = _vm.Rows.Single(r => r.Entry.Id == "other");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (_vm.Busy) await Task.Delay(5, limit.Token);
        var matching = _vm.History;
        _vm.SelectedMetric = priorMetric; // 旧 ComboBox 绑定迟到。
        while (_vm.Busy) await Task.Delay(5, limit.Token);
        Assert.False(mixed);
        Assert.NotNull(matching);
        Assert.Same(matching, _vm.History);
        Assert.Equal("storage.temperature", _vm.History!.Series.Metric);
    }

    [Fact]
    public async Task FirstAppearance_IsNotReportedAsASensorDropoutAtTheCursorOrIncident()
    {
        var sample = Example("appears");
        var frames = sample.Samples.Select((s, i) => i > 0 ? s :
            s with { Readings = [s.Readings[1]] }).ToArray();
        var incidents = Evidence(sample.Id);
        _archive.Database!.Write(Finish(sample with { Samples = frames }), incidents: incidents with
        {
            Incidents = [incidents.Incidents[0] with { OccurredAtUtc = frames[0].CapturedAtUtc }]
        });
        await _vm.RefreshAsync();
        _vm.FocusPoint(0);
        Assert.Contains("尚无记录", _vm.PointText);
        await _vm.Locate.ExecuteAsync(_vm.Events.Single());
        Assert.Contains("尚无记录", _vm.Summary.Notes);
    }

    [Fact]
    public async Task Search_RespectsActualEventAndDeviceNames()
    {
        await _vm.Demo.ExecuteAsync();
        await _vm.SwitchExample.ExecuteAsync(OfflineCase.NoIncident);
        await _vm.SwitchExample.ExecuteAsync(OfflineCase.NoGap);
        Assert.False(_vm.Summary.HasGap);
        _vm.FirstZero.Execute(null);
        Assert.Equal(0, _vm.Focused!.Value.Value);
        _vm.Search = "Display 4101";
        await _vm.Refresh.ExecuteAsync();
        Assert.Equal(2, _vm.Rows.Count);
        _vm.Search = "示例显卡";
        await _vm.Refresh.ExecuteAsync();
        Assert.Equal(3, _vm.Rows.Count);
    }

    [Fact]
    public async Task DeletedRevision_NeverResolvesAgainstAnIdenticallyNamedReplacement()
    {
        await _vm.Demo.ExecuteAsync();
        var db = _archive.Database!;
        var facts = db.OpenReport(new(OfflineCase.Id)).Facts;
        var envelope = await Services.Storage.Timeline.SelectionTests.Analyze(facts);
        var version = db.AppendReport(envelope, null);
        TimelineTarget? target = null;
        var links = EvidenceLinks.Read(envelope.ContextJson, OfflineCase.Id, t => target = t, version: version);
        links["incident:0001"].Open.Execute(null);
        Assert.Equal(version, target!.Version);
        await _vm.OpenTargetAsync(target);
        Assert.Equal(61, _vm.History!.Total);
        Assert.True(_archive.Delete(OfflineCase.Id));
        await OfflineCase.SeedAsync(db);
        await _vm.OpenTargetAsync(target);
        Assert.Null(_vm.History);
        Assert.Null(_vm.Selected);
        Assert.Contains("删除", _vm.Message);
    }

    [Fact]
    public async Task GroupedDeviceGap_NavigatesToTheMissingGpu_NotTheFirstGpu()
    {
        var db = _archive.Database!;
        await OfflineCase.SeedAsync(db);
        var example = db.Load(OfflineCase.Id)!;
        var frames = example.Samples.Select(s =>
        {
            var measurements = s.Readings.Select(r => r.Device.DeviceKey == "gpu:0" ?
                r with { Device = r.Device with { DeviceKey = "gpu:1" } } : r).ToList();
            measurements.Add(example.Samples[0].Readings.Single(r => r.MetricKey.Value == "gpu.core.utilization"));
            return s with { Readings = measurements };
        }).ToArray();
        var session = example with { Samples = frames, Id = "twins", Summary = null };
        db.Write(session with { Summary = TelemetrySessionAnalyzer.Analyze(session) });
        var result = await Services.Storage.Timeline.SelectionTests.Analyze(db.OpenReport(new(session.Id)).Facts);
        var version = db.AppendReport(result, null);
        TimelineTarget? target = null;
        EvidenceLinks.Read(result.ContextJson, "twins", t => target = t, version: version)["event:0001"].Open.Execute(null);
        await _vm.OpenTargetAsync(target!);
        Assert.Equal("gpu:1", _vm.History!.Series.DeviceKey);
        Assert.Equal("gpu.core.utilization", _vm.History.Series.Metric);
        Assert.Null(_vm.Focused!.Value.Value);
    }

    [Fact]
    public async Task OutOfBoundsTarget_CannotLabelAnotherSignalsCurve()
    {
        await _vm.Demo.ExecuteAsync();
        var temperature = _vm.Metrics.Single(m => m.Metric.Metric == "gpu.core.temperature");
        await _vm.OpenTargetAsync(new(OfflineCase.Id, OfflineCase.Start.AddHours(1),
            temperature.Metric.DeviceKey, temperature.Metric.Metric));
        Assert.True(_vm.HasMessage);
        Assert.True(_vm.History == null || _vm.SelectedMetric?.Metric == _vm.History.Series);
    }
}
