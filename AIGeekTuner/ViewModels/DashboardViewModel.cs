using AIGeekTuner.Commands;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Diagnostics;
using AIGeekTuner.Services.Navigation;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.ViewModels;

public sealed record OverviewMetric(string Title, string Value, string Source, double Level);

public sealed record DashboardSnapshot(string Status, IReadOnlyList<OverviewMetric> Metrics)
{
    internal static DashboardSnapshot Create(TelemetrySnapshot snapshot)
    {
        var data = snapshot.CanonicalReadings;
        var usable = snapshot.Sources.Count(s => s.Status is TelemetrySourceStatus.Ready or TelemetrySourceStatus.Degraded);
        var note = data.Any(r => r.MetricKey == TelemetryMetricKey.CpuThrottling && r.Value > 0)
            ? "来源报告 CPU 降频" : data.Any(r => r.MetricKey == TelemetryMetricKey.MemoryUtilization && r.Value >= 90)
                ? "内存占用达到 90% 或以上" : $"{usable} / {snapshot.Sources.Count} 个来源可用";
        var status = snapshot.CapturedAtUtc == default ? "等待采集，若已暂停可在设置中开启自动刷新。" :
            $"{snapshot.CapturedAtUtc.ToLocalTime():HH:mm:ss} 更新   ·   {data.Count} 项指标   ·   {note}";

        OverviewMetric Metric(string title, TelemetryMetricKey key)
        {
            var matches = data.Where(r => r.MetricKey == key).ToArray();
            var reading = matches.MaxBy(r => r.Value);
            if (reading == null) return new(title, "—", "无读数", double.NaN);
            return new(matches.Length > 1 ? title + " · 最高" : title,
                TelemetrySessionAnalyzer.FormatValue(reading.Value, reading.Unit),
                TelemetrySourceStatusViewModel.SourceDisplayName(reading.Source), reading.Value);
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
    private string? _id;
    public DashboardViewModel(HardwareInfoViewModel hardware) =>
        Hardware = hardware ?? throw new ArgumentNullException(nameof(hardware));

    internal DashboardViewModel(HardwareInfoViewModel hardware, SessionArchive archive, SessionsViewModel sessions,
        INavigationService navigation) : this(hardware)
    {
        _archive = archive;
        RecordLabel = sessions.IsRecording ? "返回录制" : "新建录制";
        Record = new(() =>
        {
            sessions.OpenRecordViewCommand.Execute(null);
            navigation.NavigateTo(AppPage.Sessions);
        });
        Replay = new(() => navigation.NavigateTo(AppPage.Timeline, true));
        OpenLast = new(() => navigation.NavigateTo(AppPage.Timeline,
            _id == null ? null : new TimelineTarget(_id)));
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
        try
        {
            var (recent, result) = await Task.Run(() =>
            {
                var db = _archive.Database;
                var entry = db?.Page(limit: 1).FirstOrDefault();
                var assessment = entry?.Analyzed == true ? db!.LoadAnalysis(entry.Id)?.Result?.OverallAssessment : null;
                return (entry, assessment);
            });
            _id = recent?.Id;
            if (recent == null) { Last = _archive.Warning ?? "还没有录制。可先打开离线示例。"; return; }
            var analysis = result switch
            {
                SessionOverallAssessment.Normal => "AI 未见明显异常",
                SessionOverallAssessment.Attention => "AI 建议关注",
                SessionOverallAssessment.PotentialIssue => "AI 提示潜在问题",
                SessionOverallAssessment.InsufficientData => "证据不足",
                _ => "未分析"
            };
            var prefix = recent.Origin == "demo" ? "合成示例" : recent.Status == RecordingStatus.Interrupted ? "中断恢复" : "最近录制";
            Last = $"{prefix}   {recent.Start.ToLocalTime():MM-dd HH:mm}   ·   {recent.SampleCount:N0} 帧   ·   {recent.IncidentCount} 条事件   ·   {analysis}";
        }
        catch (Exception error)
        {
            ExceptionLogWriter.Write(error, "Dashboard/recent");
            Last = "暂时无法读取历史库。";
        }
    }
}
