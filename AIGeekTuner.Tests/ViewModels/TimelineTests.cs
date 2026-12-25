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
}
