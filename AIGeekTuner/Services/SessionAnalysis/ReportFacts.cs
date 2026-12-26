using System.Text.Json;
using System.Text.Json.Serialization;
using AIGeekTuner.Models.Incidents;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.Services.SessionAnalysis;

internal sealed record ReportFacts(TelemetryRecordingSession Session, SessionIncidentEnvelope? Incidents,
    AnalysisRange? Range = null, int BeforeFirstObservation = 0)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() }, PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public DiagnosticEvidenceContext Evidence()
    {
        var telemetry = TelemetrySessionAnalyzer.BuildAnalysisContext(Session);
        if (Range is { } range)
        {
            var signal = range.Series;
            var sources = Session.Samples.SelectMany(f => f.Readings).Select(r => r.Source).Distinct().ToArray();
            var parts = range.AnchorUtc is { } at ? EventBreakdown.Measure(
                Session.Samples.Select(f => (f.CapturedAtUtc, f.Readings.SingleOrDefault()?.Value)), at) : null;
            var selection = new TelemetrySessionAnalyzer.SelectedSignal(signal.DeviceKey, signal.Metric,
                signal.Unit.ToString(), sources, range.UntilUtc, range.AnchorUtc, range.CutStart, range.CutEnd,
                parts, range.AnchorId, BeforeFirstObservation);
            telemetry = telemetry with { Metadata = telemetry.Metadata with { Selection = selection } };
        }
        return DiagnosticEvidenceContextBuilder.Build(telemetry, Incidents);
    }

    internal static DiagnosticEvidenceContext? ReadContext(string? context)
    {
        if (string.IsNullOrWhiteSpace(context) || context.Trim() == "{}") return null;
        try { return JsonSerializer.Deserialize<DiagnosticEvidenceContext>(context, Json); }
        catch (JsonException) { return null; }
    }

    // 容许模型请求按预算裁掉末尾的事件。统计、设备、时间和证据内容必须与实际录制一致。
    public bool Matches(SessionAnalysisEnvelope envelope, bool legacy = false)
    {
        if (envelope.SessionId != Session.Id) return false;
        var actual = ReadContext(envelope.ContextJson);
        if (actual?.Metadata?.SessionId != Session.Id || actual.Telemetry?.Metadata?.SessionId != Session.Id ||
            actual.Telemetry.Events == null || actual.Telemetry.Statistics == null || actual.Telemetry.Sources == null)
            return false;
        var expected = Evidence();
        var incidents = expected.WindowsIncidents;
        if (incidents != null && actual.WindowsIncidents is { Incidents: { } sent })
        {
            incidents = incidents with
            {
                Incidents = incidents.Incidents.Take(sent.Count).ToArray(), IncludedIncidentCount = sent.Count,
                OmittedIncidentCount = incidents.TotalIncidentCount - sent.Count
            };
        }
        var changes = expected.Telemetry.Events.Take(actual.Telemetry.Events.Count).ToArray();
        if (legacy && Range == null)
        {
            // 2.1 的 AnalysisEvent 没有 DeviceKey。仍按原顺序、时刻、内容和编号核对。
            for (var i = 0; i < changes.Length; i++)
                if (actual.Telemetry.Events[i]?.DeviceKey == null) changes[i] = changes[i] with { DeviceKey = null };
        }
        var projected = expected with
        {
            Metadata = expected.Metadata with { GeneratedAtUtc = actual.Metadata.GeneratedAtUtc },
            Telemetry = expected.Telemetry with { Events = changes },
            WindowsIncidents = incidents
        };
        if (JsonSerializer.Serialize(actual, Json) != JsonSerializer.Serialize(projected, Json)) return false;
        var ids = actual.Telemetry.Events.Select(e => e.EvidenceId)
            .Concat(actual.Telemetry.Statistics.Select(s => s.EvidenceId))
            .Concat(actual.WindowsIncidents?.Incidents.Select(i => i.EvidenceId) ?? []).ToArray();
        var allowed = ids.ToHashSet(StringComparer.Ordinal);
        return ids.Length == allowed.Count && envelope.Result.Findings.All(f =>
            f.EvidenceIds.Count != 0 && f.EvidenceIds.All(allowed.Contains));
    }
}
