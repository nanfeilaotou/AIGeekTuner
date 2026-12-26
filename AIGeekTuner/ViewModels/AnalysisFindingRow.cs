using System.Text.Json;
using System.Text.Json.Serialization;
using AIGeekTuner.Commands;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.ViewModels;

public sealed class AnalysisFindingRow(
    string title, string category, string assessment, string explanation)
{
    public string Title { get; } = title;
    public string Category { get; } = category;
    public string Assessment { get; } = assessment;
    public string Explanation { get; } = explanation;
    public IReadOnlyList<EvidenceLink> Evidence { get; init; } = [];
}

public sealed record EvidenceLink(string Label, string Description, RelayCommand Open);

internal sealed record TimelineTarget(string Id, DateTimeOffset? At = null, string? Device = null, string? Metric = null,
    AnalysisRange? Range = null, bool FromReport = false, ReportInfo? Version = null,
    TelemetryUnit? Unit = null, bool Statistic = false, string? IncidentId = null);

internal static class EvidenceLinks
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    // 仅用这次报告封存的证据。不同会话可共享同一个 incident:0001，绝不能跨会话匹配。
    public static IReadOnlyDictionary<string, EvidenceLink> Read(
        string json, string sessionId, Action<TimelineTarget>? navigate, AnalysisRange? range = null,
        ReportInfo? version = null)
    {
        var links = new Dictionary<string, EvidenceLink>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json)) return links;
        void Add(string id, string label, string detail, TimelineTarget target)
        {
            if (string.IsNullOrWhiteSpace(id) || links.ContainsKey(id)) throw new JsonException("引用标识无效。");
            var resolved = target with { Range = range, FromReport = true, Version = version };
            links[id] = new(label, $"{detail}\n{id}",
                new RelayCommand(() => navigate?.Invoke(resolved), () => navigate != null));
        }

        try
        {
            var context = JsonSerializer.Deserialize<DiagnosticEvidenceContext>(json, Options);
            if (context?.Metadata?.SessionId != sessionId || context.Telemetry?.Metadata?.SessionId != sessionId)
                return links;
            var selected = context.Telemetry.Metadata.Selection;
            if (range == null && selected != null || range != null && (range.Id != sessionId ||
                range.FromUtc != context.Telemetry.Metadata.StartedAtUtc || range.UntilUtc != selected?.UntilUtc ||
                range.Series.DeviceKey != selected.DeviceKey || range.Series.Metric != selected.MetricKey ||
                range.Series.Unit.ToString() != selected.Unit)) return links;
            foreach (var stat in context.Telemetry.Statistics ?? [])
            {
                if (stat == null) throw new JsonException();
                var unit = Enum.TryParse<TelemetryUnit>(stat.Unit, out var u) ? u : TelemetryUnit.None;
                string Format(double v) => TelemetrySessionAnalyzer.FormatValue(v, unit);
                Add(stat.EvidenceId, $"{SessionsViewModel.MetricLabel(stat.MetricKey)} · P95 {Format(stat.P95)}",
                    $"{stat.DeviceKey}   {stat.Samples} 帧，覆盖 {stat.CoveragePercent:0.#}%\n最低 {Format(stat.Min)}，平均 {Format(stat.Avg)}，最高 {Format(stat.Max)}\n返回整个统计范围，P95 不对应唯一时刻。",
                    new(sessionId, Device: stat.DeviceKey, Metric: stat.MetricKey, Unit: unit, Statistic: true));
            }
            foreach (var change in context.Telemetry.Events ?? [])
            {
                if (change == null) throw new JsonException();
                var label = change.Type switch
                {
                    "SampleGap" => "采样缺口",
                    "SamplingDelay" => "帧间停顿",
                    "ThrottleObserved" => "降频标记",
                    "SignificantChange" => SessionsViewModel.MetricLabel(change.MetricKey) + "变化",
                    _ => "来源变化"
                };
                var signals = change.Gap?.Signals;
                if (change.Gap != null && (signals == null || signals.Any(s => s == null))) throw new JsonException();
                var signal = signals?.FirstOrDefault(s => s.Metric == TelemetryMetricKey.GpuCoreUtilization.Value)
                    ?? signals?.FirstOrDefault();
                var description = change.Gap == null ? change.Detail : EventRow.DescribeGap(change.TimestampUtc, change.Gap);
                Add(change.EvidenceId, $"{label} · {EventRow.LocalTime(change.TimestampUtc)}", description,
                    new(sessionId, change.TimestampUtc, change.DeviceKey, signal?.Metric ?? change.MetricKey,
                        Unit: signal?.Unit));
            }
            foreach (var item in context.WindowsIncidents?.Incidents ?? [])
            {
                if (item == null) throw new JsonException();
                Add(item.EvidenceId, $"{item.ProviderName} {item.EventId} · {EventRow.LocalTime(item.OccurredAtUtc)}",
                    item.Summary, new(sessionId, item.OccurredAtUtc, IncidentId: item.EvidenceId));
            }
        }
        catch (JsonException) { links.Clear(); }
        return links;
    }
}
