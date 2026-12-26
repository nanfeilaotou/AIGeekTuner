using AIGeekTuner.Commands;
using AIGeekTuner.Models.Incidents;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Diagnostics;
using AIGeekTuner.Services.Navigation;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.ViewModels;

internal readonly record struct TrendValue(DateTimeOffset At, double Value, bool Break);

public sealed record OverviewMetric(string Title, string Value, string Source, double Level)
{
    internal DateTimeOffset At { get; init; }
    internal string? Identity { get; init; }
    internal IReadOnlyList<TrendValue> History { get; init; } = [];
    internal double Scale { get; init; }
    public string Tooltip => History.Count == 0 ? "尚无可用读数。" :
        $"最近一分钟显示过的 {History.Count} 个有效点。独立量程，缺测和来源切换处断开。";
}

public sealed record DashboardSnapshot(string Status, IReadOnlyList<OverviewMetric> Metrics)
{
    internal static DashboardSnapshot Create(TelemetrySnapshot snapshot, DashboardSnapshot? previous = null, int targetMs = 0)
    {
        var data = snapshot.CanonicalReadings;
        var usable = snapshot.Sources.Count(s => s.Status is TelemetrySourceStatus.Ready or TelemetrySourceStatus.Degraded);
        var note = data.Any(r => r.MetricKey == TelemetryMetricKey.CpuThrottling && r.Value > 0)
            ? "来源报告 CPU 降频" : data.Any(r => r.MetricKey == TelemetryMetricKey.MemoryUtilization && r.Value >= 90)
                ? "内存占用达到 90% 或以上" : $"{usable} / {snapshot.Sources.Count} 个来源可用";
        var status = snapshot.CapturedAtUtc == default ? "等待采集，若已暂停可在设置中开启自动刷新。" :
            $"{snapshot.CapturedAtUtc.ToLocalTime():HH:mm:ss} 更新   ·   {data.Count} 项指标   ·   {note}";

        var position = 0;
        OverviewMetric Metric(string title, TelemetryMetricKey key)
        {
            var matches = data.Where(r => r.MetricKey == key && double.IsFinite(r.Value)).ToArray();
            var reading = matches.MaxBy(r => r.Value);
            var old = previous?.Metrics.ElementAtOrDefault(position++);
            var at = snapshot.CapturedAtUtc;
            var points = old != null && at >= old.At
                ? old.History.Where(p => p.At < at && (at - p.At).TotalSeconds <= 60).TakeLast(59).ToList() : [];
            var identity = reading == null ? null : $"{reading.Device.DeviceKey}|{reading.Source}|{reading.SourceMetricId}";
            if (reading != null)
            {
                bool split = old == null || identity != old.Identity || targetMs < 1 ||
                    (at - old.At).TotalMilliseconds > targetMs * 2.5;
                points.Add(new(at, reading.Value, split));
            }
            return new(matches.Length > 1 ? title + " · 最高" : title,
                reading == null ? "—" : TelemetrySessionAnalyzer.FormatValue(reading.Value, reading.Unit),
                reading == null ? "无读数" : TelemetrySourceStatusViewModel.SourceDisplayName(reading.Source),
                reading?.Value ?? double.NaN)
            {
                At = at, Identity = identity, History = points, Scale = reading?.Unit == TelemetryUnit.Celsius ? 110 : 100
            };
        }

        return new(status, [
            Metric("CPU 使用率", TelemetryMetricKey.CpuTotalUtilization),
            Metric("GPU 使用率", TelemetryMetricKey.GpuCoreUtilization),
            Metric("内存使用率", TelemetryMetricKey.MemoryUtilization),
            Metric("GPU 温度", TelemetryMetricKey.GpuCoreTemperature)
        ]);
    }
}

public sealed class DashboardViewModel : ViewModelBase
{
    private readonly SessionArchive? _archive;
    private string _last = "正在读取…";
    private TimelineTarget? _target;
    private int _query;
    public string LastTitle { get; private set; } = "最近录制";
    public string LastDetail { get; private set; } = "";
    public string LastAction { get; private set; } = "打开录制库";
    public string ModelStatus { get; } = "可使用本地统计";
    public bool IsDemoLibrary => Services.Storage.ApplicationDataPaths.IsDemoLaunch;
    public DashboardViewModel(HardwareInfoViewModel hardware) =>
        Hardware = hardware ?? throw new ArgumentNullException(nameof(hardware));

    internal DashboardViewModel(HardwareInfoViewModel hardware, SessionArchive archive, SessionsViewModel sessions,
        INavigationService navigation, string? activeProvider = null) : this(hardware)
    {
        _archive = archive;
        RecordLabel = sessions.IsRecording ? "返回录制" : "新建录制";
        Record = new(() =>
        {
            sessions.OpenRecordViewCommand.Execute(null);
            navigation.NavigateTo(AppPage.Sessions);
        });
        Replay = new(() =>
        {
            if (DemoLauncher.NeedsIsolatedWindow) DemoLauncher.Start(OfflineCase.Id);
            else navigation.NavigateTo(AppPage.Timeline, true);
        });
        OpenLast = new(() => navigation.NavigateTo(AppPage.Timeline, _target));
        ModelStatus = string.IsNullOrWhiteSpace(activeProvider) || activeProvider == "尚未配置" ? "未选择模型 · 可直接使用本地统计" :
            "已配置 " + activeProvider + "   ·   连接未探测";
    }

    public HardwareInfoViewModel Hardware { get; }
    public string Last { get => _last; private set => SetProperty(ref _last, value); }
    public string RecordLabel { get; } = "新建录制";
    public RelayCommand? Record { get; }
    public RelayCommand? Replay { get; }
    public RelayCommand? OpenLast { get; }

    internal async Task LoadRecentAsync()
    {
        if (_archive == null) return;
        var query = ++_query;
        try
        {
            var db = await Task.Run(() => _archive.Database);
            var card = db == null ? null : await Task.Run(() => RecentObservation.Read(db, IsDemoLibrary));
            if (query != _query) return;
            _target = card?.Target;
            LastTitle = card?.Title ?? "还没有已保存的录制";
            Last = card?.Details ?? _archive.Warning ?? "下次复现故障前，先录下硬件指标。";
            LastDetail = card?.Quality ?? "没有当时的记录，不能从当前温度倒推过去。";
            LastAction = card == null ? "打开录制库" : card.Target.At == null ? "检查曲线" : "定位异常时刻";
        }
        catch (Exception error)
        {
            if (query != _query) return;
            ExceptionLogWriter.Write(error, "Dashboard/recent");
            _target = null;
            Last = "请检查本地历史库后重试。";
            LastTitle = "录制暂时无法读取";
            LastDetail = "";
            LastAction = "重试查看";
        }
        OnPropertyChanged(nameof(LastTitle));
        OnPropertyChanged(nameof(LastDetail));
        OnPropertyChanged(nameof(LastAction));
    }
}

internal sealed record RecentObservation(string Title, string Details, string Quality, TimelineTarget Target)
{
    public static RecentObservation? Read(SessionDatabase db, bool includeDemo)
    {
        var recent = db.Page(limit: 1, excludeExamples: !includeDemo).FirstOrDefault();
        if (recent == null) return null;
        var summary = db.Load(recent.Id, summaryOnly: true)?.Summary;
        var incidents = db.LoadIncidents(recent.Id);
        var incident = incidents?.Incidents.Where(i => i.OccurredAtUtc >= recent.Start && i.OccurredAtUtc <= recent.End)
            .OrderBy(i => i.Severity switch
            {
                IncidentSeverity.Critical => 0, IncidentSeverity.Error => 1, IncidentSeverity.Warning => 2, _ => 3
            }).FirstOrDefault();
        var gap = summary?.TopEvents.FirstOrDefault(e => e.Type == TelemetrySessionEventType.SampleGap);
        var issue = incident is not null ? $"{incident.ProviderName} {incident.EventId}" :
            gap != null ? "出现采样缺口" : "查看采样记录";
        var title = recent.Origin == "demo" ? "合成示例  /  " + OfflineCase.Title(recent.Id)
            : (recent.Scenario.Length == 0 ? "最近录制" : recent.Scenario) + "  /  " + issue;
        var details = $"{recent.Start.ToLocalTime():MM-dd  HH:mm}    ·    {recent.SampleCount:N0} 帧    ·    {recent.IncidentCount} 条关联事件";
        var evidence = incidents switch
        {
            null => "未采集系统事件",
            { QueryStatus: IncidentQueryStatus.PermissionDenied } => "事件日志读取权限不足",
            { QueryStatus: not IncidentQueryStatus.Success } or { MayBeTruncated: true } => "事件查询不完整",
            _ => "事件查询已完成"
        };
        var coverage = gap?.Gap is { } missing ? $"一段连续缺测 {missing.MissingFrames} 帧" :
            gap != null ? "存在采集缺口" : $"{summary?.Statistics.Count ?? 0} 项指标";
        var quality = (recent.Status == RecordingStatus.Interrupted ? "中断恢复   ·   " : "") + $"{coverage}   ·   {evidence}";
        var point = incident?.OccurredAtUtc ?? gap?.TimestampUtc;
        var signal = gap?.MetricKey ?? gap?.Gap?.Signals.FirstOrDefault()?.Metric;
        return new(title, details, quality, incident != null ? new(recent.Id, point) :
            new(recent.Id, point, gap?.DeviceKey, signal));
    }
}
