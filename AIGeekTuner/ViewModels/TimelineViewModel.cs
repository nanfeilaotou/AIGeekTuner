using System.Globalization;
using AIGeekTuner.Commands;
using AIGeekTuner.Models.Incidents;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Diagnostics;
using AIGeekTuner.Services.Dialogs;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.ViewModels;

internal sealed record TimelineRow(HistoryEntry Entry)
{
    public string Title => Entry.Origin == "demo" ? "示例 · " + OfflineCase.Title(Entry.Id) : Entry.Start.ToLocalTime().ToString("MM-dd  HH:mm:ss");
    public string Metadata => $"{Entry.SampleCount:N0} 帧   ·   {Entry.IncidentCount} 条事件   {Entry.Scenario}";
    public string State => Entry.Status switch
    {
        RecordingStatus.Interrupted => "中断恢复",
        RecordingStatus.Failed => "录制失败",
        _ when Entry.Analyzed => "已分析",
        _ when Entry.Origin == "import" => "旧版导入",
        _ => "已录制"
    };
}

internal sealed record SeriesOption(MetricSeries Metric, string Title);

internal sealed record TimelineEvent(WindowsIncident Incident, bool Anchor = false)
{
    public string Time => Incident.OccurredAtUtc.ToLocalTime().ToString(
        Incident.OccurredAtUtc.Millisecond == 0 ? "HH:mm:ss" : "HH:mm:ss.fff");
    public string Identity => $"{Incident.EvidenceId}    ·    {Incident.OccurredAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss.fffffff}\n{Title}\n{Summary}";
    public string Title => $"{SessionIncidentRow.CategoryDisplayName(Incident.Category)}  ·  {Incident.ProviderName} {Incident.EventId}";
    public string Summary => Incident.Summary;
}

internal sealed partial class TimelineViewModel : ViewModelBase
{
    private const int PageSize = 20;
    private readonly SessionArchive _archive;
    private readonly IConfirmationDialogService _dialogs;
    private readonly Stack<HistoryCursor?> _previous = new();
    private HistoryCursor? _cursor;
    private CancellationTokenSource? _pending;
    private TimelineRow? _selection;
    private SeriesOption? _series;
    private int _pointIndex = -1;
    private bool _updating;
    private bool _busy;
    private string _message = "";
    private bool _hasNext;
    private DateTimeOffset? _focus;
    private string? _focusId;
    private (DateTimeOffset Start, DateTimeOffset Last)? _selectionSpan;

    public TimelineViewModel(SessionArchive archive, IConfirmationDialogService dialogs, Action<string> showDetail)
    {
        _archive = archive;
        _dialogs = dialogs;
        Pin = new(PinCurrent, () => CanPin);
        ClearPin = new(() => { _baseline = null; NotifyPin(); });
        EndComparison = new(() => { _pending?.Cancel(); Comparison = null; });
        SaveScenario = new(() => RunAsync(SaveScenarioAsync), () => !Busy && Selected != null);
        CompareExample = new(() => OpenExampleAsync(DemoLauncher.Compare));
        Compare = new(() => RunAsync((db, token) => ShowComparisonAsync(db, _baseline, Current, false, token)),
            () => CanPin && HasPin);
        ToggleAlignment = new(() => RunAsync((db, token) => ShowComparisonAsync(db,
            Comparison?.Left, Comparison?.Right, Comparison?.ByEvent != true, token)));
        Refresh = new(() => RefreshAsync(reset: true));
        ClearFilter = new(() =>
        {
            ClearDates();
            return RefreshAsync(true);
        });
        Previous = new(() => ChangePageAsync(false), () => _previous.Count > 0 && !Busy);
        Next = new(() => ChangePageAsync(true), () => _hasNext && !Busy);
        Demo = new(() => OpenExampleAsync(OfflineCase.Id));
        SwitchExample = new(OpenExampleAsync);
        FirstGap = new(() => { if (Summary.Gap is { } at) FocusAt(at); });
        FirstZero = new(() => { if (Summary.Zero is { } at) FocusAt(at); });
        Import = new(() => RunAsync(ImportAsync));
        Cleanup = new(() => RunAsync(CleanupAsync));
        ShowReport = new(() => { if (Selected != null) showDetail(Selected.Entry.Id); }, () => Selected != null && !Busy);
        AnalyzeRange = new(() =>
        {
            if (Range is { } range) ShowSelection?.Invoke(new(range.Id, range));
        }, () => Range != null && History?.Total > 0 && !Busy && ShowSelection != null);
        Whole = new(() => LoadRangeAsync(null));
        Zoom = new(() => LoadRangeAsync(Focused?.At ?? Selected?.Entry.Start));
        Peak = new(() => { if (History?.Peak is { } peak) FocusAt(peak.At); }, () => History?.Peak != null);
        Locate = new(item => LoadRangeAsync(item.Incident.OccurredAtUtc, item.Incident.EvidenceId));
    }

    public AsyncRelayCommand Refresh { get; }
    public AsyncRelayCommand ClearFilter { get; }
    public AsyncRelayCommand Previous { get; }
    public AsyncRelayCommand Next { get; }
    public AsyncRelayCommand Demo { get; }
    public AsyncRelayCommand<string> SwitchExample { get; }
    public RelayCommand FirstGap { get; }
    public RelayCommand FirstZero { get; }
    public AsyncRelayCommand Import { get; }
    public AsyncRelayCommand Cleanup { get; }
    public AsyncRelayCommand Whole { get; }
    public AsyncRelayCommand Zoom { get; }
    public AsyncRelayCommand<TimelineEvent> Locate { get; }
    public RelayCommand Peak { get; }
    public RelayCommand ShowReport { get; }
    internal Action<ReportRequest>? ShowSelection { get; set; }
    internal Action? ReturnToReport { get; set; }
    public RelayCommand AnalyzeRange { get; }

    public string FromDate { get; set; } = "";
    public string UntilDate { get; set; } = "";
    public string Search { get; set; } = "";
    public DateTime? FromDay
    {
        get => TryDate(FromDate, out var date) ? date?.Date : null;
        set => FromDate = value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
    }
    public DateTime? UntilDay
    {
        get => TryDate(UntilDate, out var date) ? date?.Date : null;
        set => UntilDate = value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
    }

    private void ClearDates()
    {
        FromDate = UntilDate = Search = "";
        OnPropertyChanged(nameof(Search));
        OnPropertyChanged(nameof(FromDay));
        OnPropertyChanged(nameof(UntilDay));
    }

    public string Message { get => _message; private set { if (SetProperty(ref _message, value)) OnPropertyChanged(nameof(HasMessage)); } }
    public bool HasMessage => Message.Length != 0;
    public string Capacity { get; private set; } = "";
    public bool Busy
    {
        get => _busy;
        private set
        {
            SetProperty(ref _busy, value);
            OnPropertyChanged(nameof(Empty));
            Previous.NotifyCanExecuteChanged();
            Next.NotifyCanExecuteChanged();
            ShowReport.NotifyCanExecuteChanged();
            AnalyzeRange.NotifyCanExecuteChanged();
            Pin.NotifyCanExecuteChanged();
            Compare.NotifyCanExecuteChanged();
            SaveScenario.NotifyCanExecuteChanged();
        }
    }

    public IReadOnlyList<TimelineRow> Rows { get; private set; } = [];
    public IReadOnlyList<SeriesOption> Metrics { get; private set; } = [];
    public IReadOnlyList<TimelineEvent> Events { get; private set; } = [];
    public IReadOnlyList<TimelineEvent> VisibleEvents { get; private set; } = [];
    public string EventCount => (HasRange ? "选区" : "本次录制") + $"  {VisibleEvents.Count} 条";
    public string EventNote => HasRange && VisibleEvents.Count < Events.Count
        ? $"已隐藏选区外 {Events.Count - VisibleEvents.Count} 条。{EventStatus}" : EventStatus;
    public string EventStatus { get; private set; } = "";
    public string EventComparison { get; private set; } = "";
    public TimelineSummary Summary { get; private set; } = TimelineSummary.Empty;
    public AnalysisRange? Range { get; private set; }
    public bool HasRange => Range != null;
    public string RangeLabel => HasRange ? "选区" : "全程";
    public string Valid => History is { } h ? $"{h.Valid:N0} / {h.Total:N0}" : "—";
    public string Sources => History is { Sources.Count: > 0 } h ?
        string.Join(" / ", h.Sources.Select(TelemetrySourceStatusViewModel.SourceDisplayName)) : "无读数来源";
    public string NameOfSession => Selected == null ? "历史回溯" : IsDemo ? OfflineCase.Title(Selected.Entry.Id) :
        Selected.Entry.Scenario.Length > 0 ? Selected.Entry.Scenario : "录制调查";
    public string WindowHint => Range?.Clipped is { Length: > 0 } text ? text + " · 含首尾" : "含首尾采样";
    public string CursorLabel { get; private set; } = "固定点";
    private void SetCursorLabel(string label)
    {
        if (CursorLabel == label) return;
        CursorLabel = label;
        OnPropertyChanged(nameof(CursorLabel));
    }
    public bool HasComparison => EventComparison.Length > 0;
    public string PageText => $"第 {_previous.Count + 1} 页";
    public bool Empty => !Busy && Rows.Count == 0;
    public bool SelectedVisible => Selected != null;
    public bool HasMetrics => Metrics.Count > 0;
    public bool NoMetrics => !HasMetrics;
    public bool IsDemo => Selected?.Entry.Origin == "demo";
    public string Heading => Selected is not { Entry: var entry } ? "" :
        $"{entry.Start.ToLocalTime():yyyy-MM-dd   HH:mm:ss} – {entry.End?.ToLocalTime():HH:mm:ss}";
    public string Caption => Selected is null ? "" :
        $"{Selected.Entry.SampleCount:N0} 帧   ·   {Selected.Entry.IntervalMs / 1000d:0.##} s 间隔   ·   {(IsDemo ? "离线" : Selected.State)}";

    public TimelineRow? Selected
    {
        get => _selection;
        set
        {
            if (_updating || value == null || value == _selection || !Rows.Contains(value)) return;
            var keep = BeginSelection(value);
            _ = RunAsync((db, token) => ReadSelectionAsync(db, value, keep, token));
        }
    }

    public SeriesOption? SelectedMetric
    {
        get => _series;
        set
        {
            if (_updating || value == null || value == _series || !Metrics.Contains(value)) return;
            Publish(null);
            SetProperty(ref _series, value);
            _ = _selectionSpan is { } span ? SelectSpanAsync(span.Start, span.Last) : LoadRangeAsync(_focus, _focusId);
        }
    }

    public MetricHistory? History { get; private set; }
    public int PointIndex => _pointIndex;
    public HistoryPoint? Focused => History != null && _pointIndex >= 0 && _pointIndex < History.Frames.Count
        ? History.Frames[_pointIndex] : null;
    private string Format(double? value) => value is { } v && History != null
        ? TelemetrySessionAnalyzer.FormatValue(v, History.Series.Unit) : "—";
    public string Average => Format(History?.Average);
    public string Maximum => Format(History?.Peak?.Value);
    public string P95 => Format(History?.P95);
    public string Missing => History?.MissingPercent is { } percent ? $"{percent:0.#}%" : "—";
    public string SourceText => History == null ? "" :
        $"{History.Valid:N0} / {History.Total:N0} 帧有效   ·   " +
        Sources +
        (History.Points.Count < History.Total ? $"   ·   图中 {History.Points.Count} 点" : "");
    public string PointText => Focused is not { } point ? "暂无读数" :
        $"{point.At.ToLocalTime():HH:mm:ss.fff}   ·   {(point.Value.HasValue ? Format(point.Value) :
            _pointIndex < History!.BeforeFirstObservation ? "尚无记录" : "缺测")}   " +
        (point.Source.HasValue ? TelemetrySourceStatusViewModel.SourceDisplayName(point.Source.Value) : "");
    public string WindowText => History == null ? "" : AnalysisRange.Format(History.From, History.Until);

    public void FocusPoint(int index)
    {
        SetCursorLabel("固定点");
        _pointIndex = History is { Frames.Count: > 0 } h ? Math.Clamp(index, 0, h.Frames.Count - 1) : -1;
        OnPropertyChanged(nameof(PointIndex));
        OnPropertyChanged(nameof(PointText));
    }

    public void FocusAt(DateTimeOffset time) => FocusPoint(History?.NearestFrame(time) ?? -1);

    public Task SelectSpanAsync(DateTimeOffset a, DateTimeOffset b) =>
        RunAsync((db, token) => ReadRangeAsync(db, null, token, a < b ? (a, b) : (b, a)));

    private void Publish(MetricHistory? history, DateTimeOffset? cursor = null, AnalysisRange? range = null)
    {
        Range = range;
        History = history;
        Peak.NotifyCanExecuteChanged();
        VisibleEvents = range == null ? Events : Events.Where(e => range.Contains(e.Incident.OccurredAtUtc))
            .Select(e => e with { Anchor = range.AnchorId == e.Incident.EvidenceId })
            .OrderByDescending(e => e.Anchor).ToArray();
        OnPropertyChanged(nameof(VisibleEvents));
        OnPropertyChanged(nameof(EventCount));
        OnPropertyChanged(nameof(EventNote));
        AnalyzeRange.NotifyCanExecuteChanged();
        var incident = history != null && range?.AnchorUtc is { } at && Events.Any(e => e.Incident.OccurredAtUtc == at)
            ? (DateTimeOffset?)at : null;
        Summary = history == null ? TimelineSummary.Empty : TimelineSummary.Describe(history, incident);
        EventComparison = string.Join("   ", Summary.Breakdown.Select(line =>
            $"{line.Which}均值 {line.Mean}（{line.Coverage}）"));
        foreach (var property in new[] { nameof(Summary), nameof(Valid), nameof(Range), nameof(RangeLabel),
                     nameof(HasRange), nameof(WindowHint), nameof(Sources) })
            OnPropertyChanged(property);
        OnPropertyChanged(nameof(EventComparison));
        OnPropertyChanged(nameof(HasComparison));
        foreach (var name in new[] { nameof(History), nameof(Average), nameof(Maximum), nameof(P95),
                     nameof(Missing), nameof(SourceText), nameof(WindowText) })
            OnPropertyChanged(name);
        FocusAt(cursor ?? history?.Peak?.At ?? history?.From ?? DateTimeOffset.UnixEpoch);
        if (cursor != null && Focused is { } actual && cursor != actual.At) SetCursorLabel("最近采样");
    }

    public void Deactivate()
    {
        _pending?.Cancel();
        Comparison = null;
    }

    // 快速切换指标时，旧请求即使迟到也不能覆盖新曲线。
    private async Task RunAsync(Func<SessionDatabase, CancellationToken, Task> action)
    {
        _pending?.Cancel();
        using var request = new CancellationTokenSource();
        _pending = request;
        Busy = true;
        Message = "";
        try
        {
            var db = await Task.Run(() => _archive.Database, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (db == null) { Message = _archive.Warning ?? "历史库暂时不可用。"; return; }
            await action(db, request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            ExceptionLogWriter.Write(error, "Timeline/query");
            if (!request.IsCancellationRequested) Message = "读取或写入历史库失败，请检查空间、权限后重试。";
        }
        finally
        {
            if (_pending == request)
            {
                _pending = null;
                Busy = false;
            }
        }
    }

    public Task OpenTargetAsync(TimelineTarget target) => RunAsync(async (db, token) =>
    {
        if (target.Version is { } version)
        {
            bool current;
            try
            {
                current = await Task.Run(() => db.OpenReport(
                    new(target.Id, target.Range, version.Revision), token: token).Saved?.Info == version, token);
            }
            catch (System.IO.InvalidDataException) { current = false; }
            token.ThrowIfCancellationRequested();
            if (!current)
            {
                Rows = [];
                BeginSelection(null);
                OnPropertyChanged(nameof(Rows));
                Message = "原始报告已删除或证据发生变化，无法定位。";
                return;
            }
        }
        ClearDates();
        await ReadPageAsync(db, token, true, target.Id, target);
        token.ThrowIfCancellationRequested();
        if (History != null && target.Statistic)
        {
            FocusPoint(0);
            SetCursorLabel("统计范围起点");
        }
        if (Selected?.Entry.Id != target.Id)
            Message = "该会话不在历史库中。旧版会话需要先导入。";
    });

    public Task RefreshAsync(bool reset = false, string? prefer = null) => RunAsync(
        (db, token) => ReadPageAsync(db, token, reset, prefer));

    private bool _focusedEntry;
    // 直接回跳只查询过目标录制。打开抽屉时补出最近列表，不改变现有指标和已确认范围。
    public Task OpenLibraryAsync() => !_focusedEntry || Busy ? Task.CompletedTask : RunAsync(async (db, token) =>
    {
        var page = await Task.Run(() => db.Page(limit: PageSize + 1), token);
        token.ThrowIfCancellationRequested();
        _updating = true;
        _hasNext = page.Count > PageSize;
        Rows = page.Take(PageSize).Select(e => e.Id == Selected?.Entry.Id ? Selected : new TimelineRow(e)).ToArray();
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(Selected));
        _updating = false;
        _focusedEntry = false;
    });

    private async Task ReadPageAsync(SessionDatabase db, CancellationToken token, bool reset = false, string? prefer = null, TimelineTarget? target = null)
    {
        if (!TryDate(FromDate, out var from) || !TryDate(UntilDate, out var last)
            || last?.Year == 9999 || from > last)
        {
            Message = "日期请用 yyyy-MM-dd，结束日不能早于开始日。";
            return;
        }
        if (reset) { _previous.Clear(); _cursor = null; }
        DateTimeOffset? until = last == null ? null : new DateTimeOffset(last.Value.Date.AddDays(1));
        var cursor = _cursor;
        var term = Search;
        var result = await Task.Run(() => (Items: db.Page(from, until, cursor, PageSize + 1, prefer, term),
            Usage: db.Usage()), token);
        token.ThrowIfCancellationRequested();
        _hasNext = result.Items.Count > PageSize;
        _focusedEntry = prefer != null;
        var selectedId = prefer ?? Selected?.Entry.Id;
        _updating = true;
        Rows = result.Items.Take(PageSize).Select(e => new TimelineRow(e)).ToArray();
        var chosen = Rows.FirstOrDefault(r => r.Entry.Id == selectedId) ?? Rows.FirstOrDefault();
        var keep = BeginSelection(chosen);
        Capacity = $"历史库  {result.Usage.UsedBytes / 1048576d:0.0} / {result.Usage.CapacityBytes / 1048576} MiB";
        OnPropertyChanged(nameof(Capacity));
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(PageText));
        OnPropertyChanged(nameof(Selected));
        _updating = false;
        if (chosen != null) await ReadSelectionAsync(db, chosen, keep, token, target);
    }

    private static bool TryDate(string? text, out DateTimeOffset? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) || date.Year < 2) return false;
        value = new DateTimeOffset(date);
        return true;
    }

    private Task ChangePageAsync(bool next)
    {
        if (next && Rows.Count > 0 && _hasNext)
        {
            _previous.Push(_cursor);
            _cursor = Rows[^1].Entry.Cursor;
        }
        else if (!next && _previous.Count > 0) _cursor = _previous.Pop();
        else return Task.CompletedTask;
        return RefreshAsync();
    }

    // 发布新录制编号前先同步清空上一份录制。即使数据库尚未打开，也不接受旧指标控件的迟到回写。
    private MetricSeries? BeginSelection(TimelineRow? row)
    {
        var keep = row?.Entry.Id == _selection?.Entry.Id ? _series?.Metric : null;
        var wasUpdating = _updating;
        _updating = true;
        _selection = row;
        _focus = null;
        _focusId = null;
        _selectionSpan = null;
        _series = null;
        Metrics = [];
        Events = [];
        EventStatus = "";
        Publish(null);
        Scenario = row?.Entry.Scenario ?? "";
        if (!wasUpdating) OnPropertyChanged(nameof(Selected));
        RaiseSelection();
        _updating = wasUpdating;
        return keep;
    }

    private async Task ReadSelectionAsync(SessionDatabase db, TimelineRow row, MetricSeries? keep,
        CancellationToken token, TimelineTarget? target = null)
    {
        var id = row.Entry.Id;
        var data = await Task.Run(() => (Metrics: db.ListMetrics(id), Evidence: db.LoadIncidents(id)), token);
        token.ThrowIfCancellationRequested();
        _updating = true;
        Metrics = data.Metrics.Select(m => new SeriesOption(m, Name(m, data.Metrics))).ToArray();
        _series = Metrics.FirstOrDefault(m => m.Metric == keep)
            ?? Metrics.FirstOrDefault(m => m.Metric.Metric == TelemetryMetricKey.GpuCoreUtilization.Value)
            ?? Metrics.FirstOrDefault();
        if (target?.Range is { } chosen)
            _series = Metrics.SingleOrDefault(m => m.Metric == chosen.Series);
        else if (target?.Metric is { Length: > 0 } metric)
        {
            var matches = Metrics.Where(m => m.Metric.Metric == metric && (target.Unit == null || m.Metric.Unit == target.Unit) &&
                (target.Device == null || m.Metric.DeviceKey == target.Device)).ToArray();
            _series = matches.Length == 1 ? matches[0] : null;
        }
        Events = data.Evidence?.Incidents.Select(i => new TimelineEvent(i)).ToArray() ?? [];
        EventStatus = data.Evidence switch
        {
            null => "本次录制没有采集系统事件。",
            { QueryStatus: not IncidentQueryStatus.Success } or { MayBeTruncated: true } => "事件查询不完整，未记录的事件无法排除。",
            _ when Events.Count == 0 => "查询窗口内没有匹配事件。",
            _ => "时间相近仅表示相关，不能单独证明故障原因。"
        };
        VisibleEvents = Events;
        RaiseSelection();
        _updating = false;
        if (target != null && _series == null)
        {
            Message = "引用无法唯一匹配当前设备和指标。请手动选择。";
            return;
        }
        if (target?.Range is { } original)
        {
            if (!original.Matches(row.Entry) || target.At is { } t && !original.Contains(t))
            {
                Message = "报告选区已失效，无法定位原始证据。";
                return;
            }
            await ReadRangeAsync(db, original.AnchorUtc, token,
                (original.FromUtc, original.UntilUtc.AddTicks(-1)), original, target.At ?? original.FromUtc);
        }
        else
        {
            await ReadRangeAsync(db, target?.At, token, incidentId: target?.IncidentId);
            if (target is { At: null, Metric.Length: > 0 }) FocusPoint(0);
        }
    }

    private static string Name(MetricSeries m, IReadOnlyList<MetricSeries> all)
    {
        var device = m.Kind switch
        {
            TelemetryDeviceKind.Cpu => "CPU",
            TelemetryDeviceKind.Gpu => "GPU",
            TelemetryDeviceKind.Memory => "内存",
            _ => m.Name
        };
        if (all.Any(n => n != m && n.Kind == m.Kind && n.Metric == m.Metric))
            device += " · " + m.DeviceKey;
        var unit = all.Any(n => n.Kind == m.Kind && n.DeviceKey == m.DeviceKey && n.Metric == m.Metric && n.Unit != m.Unit)
            ? $" ({m.Unit})" : "";
        return device + "  " + SessionsViewModel.MetricLabel(m.Metric) + unit;
    }

    private void RaiseSelection()
    {
        foreach (var name in new[] { nameof(Heading), nameof(Caption), nameof(NameOfSession), nameof(SelectedVisible), nameof(IsDemo),
                     nameof(Metrics), nameof(SelectedMetric), nameof(Events), nameof(EventStatus), nameof(VisibleEvents),
                     nameof(EventCount), nameof(EventNote),
                     nameof(HasMetrics), nameof(NoMetrics) }) OnPropertyChanged(name);
    }

    private Task LoadRangeAsync(DateTimeOffset? center, string? incidentId = null) =>
        RunAsync((db, token) => ReadRangeAsync(db, center, token, incidentId: incidentId));

    private async Task ReadRangeAsync(SessionDatabase db, DateTimeOffset? center, CancellationToken token,
        (DateTimeOffset Start, DateTimeOffset Last)? span = null, AnalysisRange? restored = null,
        DateTimeOffset? pin = null, string? incidentId = null)
    {
        if (Selected?.Entry is not { } entry || SelectedMetric is not { } option) return;
        var start = entry.Start;
        var end = (entry.End ?? start).AddTicks(1);
        bool left = false, right = false;
        if (span == null && center is { } point)
        {
            if (point < start || point >= end)
            {
                Message = "该事件在录制区间之外，没有对应采样。";
                return;
            }
            span = (point.AddSeconds(-30), point.AddSeconds(30));
        }
        AnalysisRange? selected = null;
        if (span is { } range)
        {
            left = range.Start < start;
            right = range.Last >= end;
            if (!left) start = range.Start;
            if (!right) end = range.Last.AddTicks(1);
            if (start >= end) { Message = "所选时间不在本次录制范围内。"; return; }
            selected = restored ?? new AnalysisRange(entry.Id, option.Metric,
                start.ToUniversalTime(), end.ToUniversalTime(), center?.ToUniversalTime(), left, right, incidentId);
        }
        var history = await Task.Run(() => db.Range(entry.Id, option.Metric, start, end, cancellation: token), token);
        token.ThrowIfCancellationRequested();
        _focus = center;
        _focusId = selected?.AnchorId;
        _selectionSpan = center.HasValue ? null : span;
        var incident = Events.FirstOrDefault(e => e.Incident.OccurredAtUtc >= start && e.Incident.OccurredAtUtc < end);
        Publish(history, pin ?? center ?? incident?.Incident.OccurredAtUtc, selected);
    }

    private Task OpenExampleAsync(string id)
    {
        if (!DemoLauncher.NeedsIsolatedWindow)
            return id == DemoLauncher.Compare ? RunAsync(CompareDemoAsync) :
                RunAsync((db, token) => ShowDemoAsync(db, id, token));
        try { DemoLauncher.Start(id); }
        catch (Exception error)
        {
            ExceptionLogWriter.Write(error, "Timeline/demo");
            Message = "无法打开隔离示例。请用 --demo 启动应用。";
        }
        return Task.CompletedTask;
    }

    private async Task ShowDemoAsync(SessionDatabase db, string id, CancellationToken token)
    {
        await Task.Run(() => OfflineCase.SeedAsync(db, id, token), token);
        token.ThrowIfCancellationRequested();
        ClearDates();
        await ReadPageAsync(db, token, true, id);
    }

    private async Task ImportAsync(SessionDatabase db, CancellationToken token)
    {
        var result = await Task.Run(() => _archive.ImportLegacy(token), token);
        token.ThrowIfCancellationRequested();
        await ReadPageAsync(db, token, true);
        Message = $"已导入 {result.Imported} 份遥测与事件，跳过 {result.Skipped} 份，失败 {result.Failed} 份。旧文件保留，AI 报告需重新生成。";
    }

    private async Task CleanupAsync(SessionDatabase db, CancellationToken token)
    {
        var ids = await Task.Run(() => db.Expired(DateTimeOffset.UtcNow.AddDays(-30)), token);
        token.ThrowIfCancellationRequested();
        if (ids.Count == 0) { Message = "没有超过 30 天的已结束会话。"; return; }
        if (!_dialogs.Confirm("清理历史库", $"删除 30 天以前结束的 {ids.Count} 份库内录制、关联报告和语音缓存？旧版源文件会保留。操作无法撤销。")) return;
        var deleted = await Task.Run(() => _archive.DeleteIndexed(ids), token);
        token.ThrowIfCancellationRequested();
        await ReadPageAsync(db, token, true);
        Message = $"已清理 {deleted} 份录制，释放的数据库页将用于后续写入。";
    }
}
