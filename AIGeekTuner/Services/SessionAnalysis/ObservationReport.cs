using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIGeekTuner.Models.Incidents;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.Services.SessionAnalysis;

/// <summary>没有模型也能保存可核查的发现。只读本次证据，不推测原因，不调用外部服务。</summary>
internal sealed class ObservationReport : ISessionAnalysisService
{
    internal const string Provider = "local-observations";
    internal const string Label = "本地统计";
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    public Task<SessionAnalysisRun> AnalyzeAsync(DiagnosticEvidenceContext context, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        var data = context.Telemetry;
        var frames = data.Metadata.SampleCount;
        var incidents = context.WindowsIncidents;
        List<SessionFinding> findings = [];
        var selected = data.Metadata.Selection;
        var stats = data.Statistics;
        var unknown = new List<string>();
        var visibleEvents = incidents?.Incidents
            .OrderBy(i => selected?.AnchorUtc is { } at ? (i.OccurredAtUtc - at).Duration() : TimeSpan.Zero)
            .Take(3).ToArray() ?? [];
        foreach (var e in visibleEvents)
        {
            findings.Add(new($"{e.ProviderName} {e.EventId}", SessionFindingCategory.Stability, "系统记录",
                $"{e.OccurredAtUtc.ToLocalTime():HH:mm:ss.fff}   {e.Summary}", [e.EvidenceId]));
        }
        foreach (var e in data.Events.Take(3))
        {
            var title = e.Type switch
            {
                "SampleGap" => "采样缺口",
                "SamplingDelay" => "采样停顿",
                "MetricSourceChanged" => "来源切换",
                _ => "采集变化"
            };
            var note = e.Detail;
            if (e.Gap is { } gap)
            {
                var end = gap.ResumedUtc is { } recovery
                    ? $"于 {recovery.ToLocalTime():HH:mm:ss.fff} 恢复。"
                    : gap.CutRight ? "缺口延续到选区之外。" : "范围内未见恢复。";
                var start = gap.CutLeft ? "选区开始时已缺测" : $"从 {e.TimestampUtc.ToLocalTime():HH:mm:ss.fff} 开始";
                note = $"{start}，至 {gap.LastMissingUtc.ToLocalTime():HH:mm:ss.fff} 共缺少 {gap.MissingFrames} 帧。{end}";
            }
            findings.Add(new(title, SessionFindingCategory.DataQuality, "采集记录", note, [e.EvidenceId]));
        }
        foreach (var s in stats.OrderBy(s => s.Samples).Take(3))
        {
            var unit = Enum.TryParse<TelemetryUnit>(s.Unit, out var u) ? u : TelemetryUnit.None;
            string F(double value) => TelemetrySessionAnalyzer.FormatValue(value, unit);
            var label = TelemetryMetricCatalog.ShortLabel(s.MetricKey);
            var series = selected == null ? $"{s.DeviceKey} · {label}" : label;
            findings.Add(new($"{s.Samples} / {frames} 帧有效", SessionFindingCategory.DataQuality, "范围统计",
                $"{series}   平均 {F(s.Avg)}，峰值 {F(s.Max)}，P95 {F(s.P95)}。", [s.EvidenceId]));
        }
        var headline = selected != null
            ? stats.Count == 0 ? $"{frames} 个采样时刻都没有该指标的读数。均值、峰值和 P95 未知。"
                : $"当前选区共 {frames} 帧，{stats[0].Samples} 帧有效，{frames - stats[0].Samples} 帧缺测。"
            : $"整段共 {frames} 帧，记录到 {stats.Count} 项指标。";
        if (incidents == null || incidents.QueryStatus != IncidentQueryStatus.Success ||
            incidents.Channels.Any(c => c.MayBeTruncated))
            unknown.Add("事件未采集或查询不完整，缺少记录不能排除故障。");
        if (incidents != null) headline += $"关联窗口有 {incidents.TotalIncidentCount} 条系统事件。";
        bool incomplete = stats.Count == 0 || stats.Any(s => s.Samples < frames);
        if (selected is { BeforeFirstObservation: > 0 })
            unknown.Add($"起始 {selected.BeforeFirstObservation} 帧中该指标尚未出现，无法判断此时是否应有数据。");
        if (incomplete) unknown.Add("缺测期间的实际数值无法还原。");
        unknown.Add(visibleEvents.Length > 0 ? "事件与读数在时间上接近，仍不能确定故障原因。" :
            "仅凭这段采样无法判断范围外是否发生异常。");
        var result = new SessionAnalysisResult(headline, SessionOverallAssessment.InsufficientData, 0, findings,
            [new(incomplete ? "复测时同时记录其他指标，核对数据源可用性和采样间隔。" :
                "在相同负载和来源下复测，核对事件是否重复出现。")], unknown, headline);
        return Task.FromResult(new SessionAnalysisRun(true, result, null, [], 0, watch.Elapsed, Label, false,
            JsonSerializer.Serialize(context, Json), Provider, Label));
    }
}
