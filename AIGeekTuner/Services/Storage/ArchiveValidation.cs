using System.Diagnostics.CodeAnalysis;
using AIGeekTuner.Models.Incidents;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.Services.Storage;

// System.Text.Json 能构造缺少必填项的记录。接近存储边界时检查下游实际依赖的形状。
internal static class ArchiveValidation
{
    public static bool Session([NotNullWhen(true)] TelemetryRecordingSession? session) =>
        session is { Samples: not null, Events: not null, InitialSources: not null, LatestSources: not null }
        && session.RequestedIntervalMs > 0 && Enum.IsDefined(session.Status)
        && session.Samples.All(s => s?.Readings != null && s.Readings.All(ValidReading))
        && session.Events.All(ValidEvent)
        && session.InitialSources.All(r => r != null) && session.LatestSources.All(r => r != null)
        && (session.Summary == null || Summary(session.Summary));

    private static bool ValidReading(TelemetryReading r) =>
        r?.Device is { DeviceKey.Length: > 0, DisplayName: not null } && r.MetricKey?.Value is { Length: > 0 }
        && r.SourceMetricId != null && double.IsFinite(r.Value) && Enum.IsDefined(r.Unit)
        && Enum.IsDefined(r.Source) && Enum.IsDefined(r.Device.Kind);

    private static bool ValidEvent(TelemetrySessionEvent e) =>
        e != null && Enum.IsDefined(e.Type) && (e.Gap == null ||
            e.Type == TelemetrySessionEventType.SampleGap && Enum.IsDefined(e.Gap.Kind) &&
            e.Gap.MissingFrames > 0 && e.Gap.Signals?.All(s => s is { Metric.Length: > 0 } &&
                Enum.IsDefined(s.Unit) && (s.PreviousSource == null || Enum.IsDefined(s.PreviousSource.Value)) &&
                (s.ResumedSource == null || Enum.IsDefined(s.ResumedSource.Value))) == true);

    public static bool Summary(TelemetrySessionSummary summary) =>
        summary.Statistics?.All(s => s is { MetricKey: not null, DeviceKey: not null, Unit: not null }) == true
        && summary.TopEvents?.All(ValidEvent) == true && summary.FinalSources?.All(s => s != null) == true;

    public static bool Incidents([NotNullWhen(true)] SessionIncidentEnvelope? envelope) =>
        envelope?.Channels?.All(c => c != null) == true &&
        envelope.Incidents?.All(i => i is { EvidenceId.Length: > 0, ProviderName: not null, Summary: not null }) == true;

    public static bool Analysis([NotNullWhen(true)] SessionAnalysisEnvelope? envelope)
    {
        var result = envelope?.Result;
        return result is { Summary: not null, SpokenSummary: not null, Confidence: >= 0 and <= 1 }
            && Enum.IsDefined(result.OverallAssessment)
            && result.Findings?.All(f => f is { Title: not null, Assessment: not null, Explanation: not null }
                 && f.EvidenceIds?.All(id => !string.IsNullOrWhiteSpace(id)) == true) == true
            && result.Recommendations?.All(r => r?.Text != null) == true
            && result.Uncertainties?.All(u => u != null) == true;
    }
}
