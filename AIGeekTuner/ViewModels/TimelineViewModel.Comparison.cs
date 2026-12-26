using System.IO;
using AIGeekTuner.Commands;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage.Timeline;

namespace AIGeekTuner.ViewModels;

internal sealed partial class TimelineViewModel
{
    private AnalysisRange? _baseline;
    private RecordingComparison? _comparison;
    private MatchedMetric? _chosenPair;
    private string _scenario = "";
    public string Scenario { get => _scenario; set => SetProperty(ref _scenario, value); }

    public RelayCommand Pin { get; }
    public RelayCommand ClearPin { get; }
    public RelayCommand EndComparison { get; }
    public AsyncRelayCommand Compare { get; }
    public AsyncRelayCommand ToggleAlignment { get; }
    public AsyncRelayCommand CompareExample { get; }
    public AsyncRelayCommand SaveScenario { get; }
    public bool CanPin => History is { Total: > 0 } && !Busy;
    public bool HasPin => _baseline != null;
    public string PinText => HasPin ? "更新 A" : "设为基准 A";
    public string Pinned => _baseline is { } a
        ? $"基准 A   {a.FromUtc.ToLocalTime():MM-dd}   {a.Bounds}   ·   {a.Series.Name} {SessionsViewModel.MetricLabel(a.Series.Metric)}"
        : "先在曲线选择指标和时间段，再设为基准 A。";

    public RecordingComparison? Comparison
    {
        get => _comparison;
        private set
        {
            var wasUpdating = _updating;
            _updating = true;
            _comparison = value;
            _chosenPair = value?.Metrics.Single(m => m.A == value.Left.Series && m.B == value.Right.Series);
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsComparing));
            OnPropertyChanged(nameof(NotComparing));
            OnPropertyChanged(nameof(AlignmentLabel));
            OnPropertyChanged(nameof(ComparedMetric));
            OnPropertyChanged(nameof(ChosenPair));
            _updating = wasUpdating;
        }
    }

    public MatchedMetric? ChosenPair
    {
        get => _chosenPair;
        set
        {
            if (_updating || value == null || value == _chosenPair || Comparison is not { } c ||
                !c.Metrics.Contains(value)) return;
            _chosenPair = value;
            _ = RunAsync((db, token) => ShowComparisonAsync(db, c.Left with { Series = value.A },
                c.Right with { Series = value.B }, c.ByEvent, token));
        }
    }

    public bool IsComparing => Comparison != null;
    public bool NotComparing => !IsComparing;
    public string AlignmentLabel => Comparison?.ByEvent == true ? "按起点对齐" : "按事件对齐";
    public string ComparedMetric => Comparison is { } c ? Name(c.A.History.Series, [c.A.History.Series]) : "";

    private AnalysisRange? Current => Selected != null && History != null
        ? Range ?? new(Selected.Entry.Id, History.Series, History.From, History.Until) : null;

    private void PinCurrent()
    {
        _baseline = Current;
        NotifyPin();
    }

    private void NotifyPin()
    {
        foreach (var name in new[] { nameof(HasPin), nameof(PinText), nameof(Pinned) }) OnPropertyChanged(name);
        Compare.NotifyCanExecuteChanged();
    }

    private async Task CompareDemoAsync(SessionDatabase db, CancellationToken token)
    {
        static async Task<AnalysisRange> Seed(SessionDatabase database, string id, CancellationToken stop)
        {
            await OfflineCase.SeedAsync(database, id, stop).ConfigureAwait(false);
            var entry = database.Page(onlyId: id).Single();
            var metric = database.ListMetrics(id).Single(m => m.Metric == TelemetryMetricKey.GpuCoreUtilization.Value);
            return new(id, metric, entry.Start, entry.End!.Value.AddTicks(1));
        }

        var examples = await Task.Run(async () => (await Seed(db, OfflineCase.NoGap, token),
            await Seed(db, OfflineCase.NoIncident, token)), token);
        token.ThrowIfCancellationRequested();
        await ShowComparisonAsync(db, examples.Item1, examples.Item2, false, token);
    }

    private async Task ShowComparisonAsync(SessionDatabase db, AnalysisRange? a, AnalysisRange? b,
        bool align, CancellationToken token)
    {
        if (a == null || b == null) return;
        try
        {
            var result = await Task.Run(() => RecordingComparison.Read(db, a, b, align, token), token);
            token.ThrowIfCancellationRequested();
            Comparison = result;
        }
        catch (Exception error) when (error is InvalidDataException or KeyNotFoundException || SessionArchive.IsStorageError(error))
        {
            if (token.IsCancellationRequested) return;
            Comparison = null;
            Message = error is InvalidDataException ? error.Message : "录制已移除或读取失败，请重新选择基准。";
        }
    }

    private async Task SaveScenarioAsync(SessionDatabase db, CancellationToken token)
    {
        if (Selected is not { } row) return;
        var label = Scenario.Trim();
        if (label.Length > 48 || label.Any(char.IsControl)) { Message = "场景标签限 48 字、单行。"; return; }
        await Task.Run(() => db.SetScenario(row.Entry.Id, label), token);
        token.ThrowIfCancellationRequested();
        _updating = true;
        _selection = new(row.Entry with { Scenario = label });
        Rows = Rows.Select(item => item == row ? _selection : item).ToArray();
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(Selected));
        OnPropertyChanged(nameof(NameOfSession));
        _updating = false;
        Scenario = label;
        Message = label.Length == 0 ? "已移除本机场景标签。" : "场景已保存，仅用于本机筛选和对比。";
    }
}
