using System.IO;
using AIGeekTuner.Commands;
using AIGeekTuner.Services.Diagnostics;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.ViewModels;

public sealed record ReportOption(string Title, long? Revision)
{
    internal AnalysisRange? Range { get; init; }
}

public sealed partial class SessionsViewModel
{
    private bool _opening;
    private bool _unsaved;
    private bool _bindingOptions;
    private bool _voiceAllowed = true;
    private ReportOption? _report;
    private CancellationTokenSource? _openReport;
    private ReportFacts? _facts;
    private IReadOnlyList<ReportInfo> _versions = [];
    private ReportInfo? DisplayedVersion => _versions.FirstOrDefault(o => o.Revision == _report?.Revision);

    public AsyncRelayCommand SaveObservations { get; }
    public RelayCommand LocateReport { get; }
    public bool HasRange => _facts?.Range != null;
    public bool CanUseVoice => _settingsService.Current.Voice.Enabled && !IsOfflineExample && _voiceAllowed;
    public bool OpeningReport => _opening;
    public bool HasOptions => ReportOptions.Count > 1;
    public bool ShowObservationAction => !IsOfflineExample || UseQueue;
    internal Func<string>? CurrentProvider { get; set; }
    public string SubmissionHint => IsOfflineExample
        ? UseQueue ? "仅提交合成证据给本机回放服务。" : HasRange || CurrentDetailSessionId is OfflineCase.NoGap or OfflineCase.NoIncident
            ? "按当前数据生成，不调用模型。每次保存为独立版本。" : "使用固定响应验证引用，不调用模型。"
        : UseQueue ? "仅提交匿名统计、变化和事件类别给本机队列。"
        : $"统计留在本机。选择 AI 分析会发送本范围证据至 {CurrentProvider?.Invoke() ?? "当前模型服务"}。";
    private string _progress = "正在核对";
    public string ProgressText => $"{_progress}  ·  {ScopeText}";
    private void ProgressChanged(string stage)
    {
        _progress = stage;
        OnPropertyChanged(nameof(ProgressText));
    }
    public string StatsNote => _facts is { BeforeFirstObservation: > 0 } initial
        ? $"开头 {initial.BeforeFirstObservation} 帧未见过该指标。缺少读数不代表传感器中断，统计仅包含有效值。"
        : Statistics.Count == 0
        ? "没有有效读数。均值、峰值和分位数均未知。"
        : "覆盖率按全部采样帧计算。P95 取有效读数的最近秩，缺测不补零。";
    public string ChangeHeading => Events.Count == 0 ? "未检测到关键变化" : "关键变化";
    public string FindingHeading { get; private set; } = "观测与证据";
    public bool HasReportStatus => ReportStatus.Length != 0;
    public string ReportStatus { get; private set; } = "";
    public string ScopeText { get; private set; } = "";
    public string CoverageText { get; private set; } = "";
    public string ReportSource { get; private set; } = "";
    public IReadOnlyList<ReportOption> ReportOptions { get; private set; } = [];
    internal ReportRequest? CurrentReport => !_unsaved && CurrentDetailSessionId is { } id
        ? new(id, _facts?.Range, _report?.Revision) : null;

    public ReportOption? SelectedReport
    {
        get => _report;
        set
        {
            if (_bindingOptions || value == null || (!_opening && value == _report) || !ReportOptions.Contains(value)
                || CurrentDetailSessionId is not { } id) return;
            _ = OpenReportAsync(new(id, value.Range, value.Revision));
        }
    }

    private void SetLoading(bool loading)
    {
        _opening = loading;
        OnPropertyChanged(nameof(OpeningReport));
        AnalyzeCommand.NotifyCanExecuteChanged();
        SaveObservations.NotifyCanExecuteChanged();
        NotifyExportState();
        PlaySpokenSummaryCommand.NotifyCanExecuteChanged();
        LocateReport.NotifyCanExecuteChanged();
    }

    private void NotifyExportState()
    {
        ExportSessionReportCommand.NotifyCanExecuteChanged();
        ExportEvidencePackageCommand.NotifyCanExecuteChanged();
    }

    private void SetReportStatus(string message)
    {
        ReportStatus = message;
        OnPropertyChanged(nameof(ReportStatus));
        OnPropertyChanged(nameof(HasReportStatus));
    }

    public Task OpenArchivedAsync(string id) => OpenReportAsync(new(id));

    internal async Task OpenReportAsync(ReportRequest request)
    {
        var version = Interlocked.Increment(ref _sessionOperationVersion);
        _openReport?.Cancel();
        using var ticket = new CancellationTokenSource();
        _openReport = ticket;
        CancelAnalysis();
        CancelVoiceOperation();
        SetLoading(true);
        try
        {
            var detail = await Task.Run(() =>
            {
                if (_store is SessionArchive archive && archive.UseDatabase(request.Id))
                {
                    var page = archive.Database!.OpenReport(request, token: ticket.Token);
                    return (page.Facts.Session, Page: (ReportPage?)page);
                }
                if (request.Range != null || request.Revision != null)
                    throw new InvalidDataException("选区和指定版本只能从历史库打开。");
                return (Session: _store.LoadSummary(request.Id) ?? throw new InvalidDataException(), Page: null);
            }, ticket.Token);
            if (ticket.IsCancellationRequested || version != Interlocked.Read(ref _sessionOperationVersion)) return;
            HasError = false;
            ErrorText = "";
            ShowDetail(detail.Session, detail.Page);
        }
        catch (OperationCanceledException) when (ticket.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (ticket.IsCancellationRequested || version != Interlocked.Read(ref _sessionOperationVersion)) return;
            ExceptionLogWriter.Write(error, "Timeline/open report");
            HasError = true;
            ErrorText = "无法打开该报告，可能已删除或数据不完整。请重新选择录制。";
            SetCurrentDetailSession(null);
            ResetAnalysisState();
            PageMode = SessionPageMode.History;
            LoadRecent();
        }
        finally
        {
            if (_openReport == ticket)
            {
                _openReport = null;
                SetLoading(false);
                OnPropertyChanged(nameof(SelectedReport));
            }
        }
    }

    private enum ReportStorage { History, File, Temporary }

    private void SetReportOptions(ReportFacts facts, IReadOnlyList<ReportInfo> versions, ReportInfo? current,
        ReportStorage storage = ReportStorage.History)
    {
        _facts = facts;
        _unsaved = storage == ReportStorage.Temporary;
        NotifyExportState();
        _versions = versions;
        var range = facts.Range;
        var session = facts.Session;
        _voiceAllowed = !_unsaved && range == null && versions.FirstOrDefault(v => v.Range == null)?.Revision == current?.Revision;
        var stats = session.Summary?.Statistics;
        var target = range?.Series.Kind switch
        {
            Models.Telemetry.TelemetryDeviceKind.Gpu => "GPU ",
            Models.Telemetry.TelemetryDeviceKind.Cpu => "CPU ",
            _ => ""
        };
        ScopeText = range == null
            ? $"整段录制  ·  {stats?.Count ?? 0} 项指标"
            : $"{target}{MetricLabel(range.Series.Metric)}   {range.Bounds}   ·   含首尾";
        var observed = range == null ? "" : string.Join(" / ", session.Samples.SelectMany(s => s.Readings)
            .Select(r => r.Source).Distinct().Select(TelemetrySourceStatusViewModel.SourceDisplayName));
        CoverageText = range == null
            ? $"{session.Summary?.SampleCount ?? session.Samples.Count} 帧   ·   已关联 {facts.Incidents?.Incidents.Count ?? 0} 条事件"
            : $"{range.Series.Name}  ·  {range.Series.DeviceKey}   ·   {stats?.SingleOrDefault()?.SampleCount ?? 0}/{session.Samples.Count} 帧有效" +
              $"   ·   {(observed == "" ? "未知来源" : observed)}" +
              (range.Clipped.Length > 0 ? $"   ·   {range.Clipped}" : "");
        ReportSource = storage switch
        {
            ReportStorage.Temporary => "临时结果 · 未保存",
            ReportStorage.File => "已保存到本地文件",
            _ when current == null => versions.Any(v => v.Range == range) ? "未加载已保存版本" : "尚未生成报告",
            _ => $"版本 {current.Revision}    ·    {current.Analyzed.ToLocalTime():MM-dd HH:mm:ss}" +
                 (current.Snapshot == null ? "    ·    旧版报告" : $"    ·    快照 {current.Snapshot[..8]}")
        };

        var options = versions.Select(v => new ReportOption(
            $"#{v.Revision}   " + (v.Range is { } r ? $"{MetricLabel(r.Series.Metric)}  {r.Bounds}  ·  {r.Series.DeviceKey}" : "整段录制") +
            $"   ·   {v.Analyzed.ToLocalTime():MM-dd HH:mm:ss}", v.Revision) { Range = v.Range }).ToList();
        if (!options.Any(o => o.Range == null) && (!_unsaved || range != null))
            options.Insert(0, new(storage == ReportStorage.File ? "整段录制 · 已保存" : "整段录制 · 未分析", null));
        if (_unsaved) options.Insert(0, new(ReportSource, null) { Range = range });
        else if (range != null && current == null)
            options.Insert(0, new("当前选区 · 未分析", null) { Range = range });
        _bindingOptions = true;
        ReportOptions = options;
        _report = options.FirstOrDefault(o => o.Revision == current?.Revision && o.Range == range);
        foreach (var property in new[] { nameof(ReportOptions), nameof(SelectedReport), nameof(HasOptions),
                     nameof(HasRange), nameof(ReportSource), nameof(ScopeText), nameof(CoverageText),
                     nameof(AnalyzeButtonLabel), nameof(CanUseVoice), nameof(VoiceStateText), nameof(StatsNote),
                     nameof(ChangeHeading), nameof(PageHint), nameof(ShowObservationAction), nameof(SubmissionHint),
                     nameof(ProgressText) })
            OnPropertyChanged(property);
        _bindingOptions = false;
        LocateReport.NotifyCanExecuteChanged();
        SaveObservations.NotifyCanExecuteChanged();
    }

    private void ReturnToRange()
    {
        if (CurrentReport is not { } report) return;
        ShowEvidence?.Invoke(new TimelineTarget(report.Id, report.Range?.AnchorUtc, Range: report.Range,
            FromReport: true, Version: DisplayedVersion));
    }
}
