using AIGeekTuner.Models.Incidents;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.AI.Providers.Runtime;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.Services.SessionAnalysis;

/// <summary>可重复的离线教学案例。只回放固定模型响应，仍经过生产解析、证据校验和本地安全复核。</summary>
internal static class OfflineCase
{
    public const string Id = "demo-display-4101-v2";
    public const string Legacy = "demo-display-4101-v1";
    public const string NoGap = "demo-display-full-v2";
    public const string NoIncident = "demo-sensor-only-v2";
    internal static readonly DateTimeOffset Start = new(2026, 5, 18, 12, 40, 0, TimeSpan.Zero);
    public const string Label = "离线示例 · 合成数据";
    public static bool IsDemo(string? id) => id is Id or Legacy or NoGap or NoIncident;
    public static string Title(string id) => id switch
    {
        NoGap => "驱动恢复 · 读数完整",
        NoIncident => "采样中断 · 无系统事件",
        Legacy => "驱动恢复 · 旧版示例",
        _ => "显示驱动恢复"
    };

    // 唯一注入的是来源、时钟和 Windows 事件。采样与归一化沿用真实录制器。
    public static async Task SeedAsync(SessionDatabase db, string id = Id, CancellationToken token = default)
    {
        if (id is not (Id or NoGap or NoIncident)) throw new ArgumentOutOfRangeException(nameof(id));
        if (db.Contains(id))
        {
            if (db.Origin(id) != "demo") throw new InvalidOperationException("示例 ID 与已有记录冲突。");
            return;
        }
        var start = Start.AddMinutes(id switch { NoGap => 10, NoIncident => 20, _ => 0 });
        var recording = TelemetryRecordingSession.Start(1000, start) with { Id = id };
        var provider = new ReplayProvider(start, id);
        var recorder = new TelemetryRecordingService(new TelemetryHub([provider]), time: provider);
        for (var i = 0; i <= 360; i++)
        {
            token.ThrowIfCancellationRequested();
            provider.Second = i;
            recording.AddSample(await recorder.CaptureOnceAsync(recording, token).ConfigureAwait(false));
        }
        recording = recording with { CompletedAtUtc = start.AddMinutes(6), Status = RecordingStatus.Completed };
        WindowsIncident[] incidents = id == NoIncident ? [] :
            [new(start.AddSeconds(213), IncidentCategory.DisplayDriver, IncidentSeverity.Warning,
                "Display", 4101, "System", 1, "显示驱动程序停止响应后已恢复（合成事件）", null, "incident:0001")];
        var evidence = new SessionIncidentEnvelope(1, id, start.AddMinutes(6), start, start.AddMinutes(6),
            TimeSpan.Zero, TimeSpan.Zero, IncidentQueryStatus.Success,
            [new("System", IncidentQueryStatus.Success, null, incidents.Length)], incidents);
        if (db.Write(recording with { Summary = TelemetrySessionAnalyzer.Analyze(recording) }, "demo", token, evidence))
            db.SetScenario(id, "同一负载曲线");
    }

    private sealed class ReplayProvider(DateTimeOffset start, string id) : TimeProvider, ITelemetryProvider
    {
        private readonly TelemetryDeviceIdentity gpu = TelemetryDeviceIdentity.GpuByIndex(0, "示例显卡");
        private readonly TelemetryDeviceIdentity cpu = TelemetryDeviceIdentity.Cpu("示例处理器");
        private readonly TelemetryDeviceIdentity memory = TelemetryDeviceIdentity.Memory("示例内存");
        private readonly Random random = new(4101);
        public int Second { get; set; }
        public override DateTimeOffset GetUtcNow() => start.AddSeconds(Second);
        public TelemetrySourceKind SourceKind => id == NoIncident ? TelemetrySourceKind.Aida64 : TelemetrySourceKind.HwInfo;

        public Task<TelemetryProviderResult> ReadSnapshotAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var at = GetUtcNow();
            var i = Second;
            var gap = id != NoGap && i is >= 210 and < 216;
            var load = i switch
            {
                < 50 => 24 + 6 * Math.Sin(i / 9d),
                < 85 => 24 + (i - 50) * 1.7,
                < 204 => 83 + 7 * Math.Sin(i / 8d),
                < 210 => 98,
                < 245 => 5,
                < 290 => 8 + (i - 245) * 1.4,
                _ => 70 + 5 * Math.Sin(i / 9d)
            };
            var temperature = i switch
            {
                < 50 => 48,
                < 160 => 48 + (i - 50) * 0.27,
                < 216 => 78 + 1.5 * Math.Sin(i / 6d),
                < 255 => 78 - (i - 216) * 0.65,
                _ => 53 + (i - 255) * 0.18
            };
            TelemetryReading Reading(TelemetryDeviceIdentity device, TelemetryMetricKey metric, double value,
                TelemetryUnit unit = TelemetryUnit.Percent) =>
                new(metric, Math.Round(value, 1), unit, device, SourceKind, metric.Value, Label, at);
            List<TelemetryReading> readings =
            [
                Reading(cpu, TelemetryMetricKey.CpuTotalUtilization, 32 + 7 * Math.Sin(i / 13d) + random.Next(-3, 4)),
                Reading(memory, TelemetryMetricKey.MemoryUtilization, 57 + i / 70d)
            ];
            if (!gap)
            {
                var value = load + random.Next(-2, 3);
                if (id == NoIncident) value *= .85;
                if (i == 244 || id == NoGap && i == 213) value = 0;
                readings.Add(Reading(gpu, TelemetryMetricKey.GpuCoreUtilization, value));
                readings.Add(Reading(gpu, TelemetryMetricKey.GpuCoreTemperature, temperature, TelemetryUnit.Celsius));
            }
            return Task.FromResult(new TelemetryProviderResult(TelemetrySourceStatus.Ready, Label, [], readings, at));
        }
    }

    public static ISessionAnalysisService Replay() => new VerifiedReplay();

    private sealed class VerifiedReplay : ISessionAnalysisService
    {
        public Task<SessionAnalysisRun> AnalyzeAsync(DiagnosticEvidenceContext context, CancellationToken token)
        {
            // 固定文本只适用于主案例整段。其他选区和反例改为对实际快照做确定性统计。
            var t = context.Telemetry;
            var gap = t.Events.FirstOrDefault();
            var reference = context.Metadata.SessionId is Id or Legacy
                && t.Metadata is { Selection: null, SampleCount: 361 } && t.Metadata.StartedAtUtc == Start
                && gap is { Type: "SampleGap", EvidenceId: "event:0001" } && gap.TimestampUtc == Start.AddSeconds(210)
                && (context.Metadata.SessionId == Legacy || gap.Gap is { MissingFrames: 6, Signals.Count: 2 })
                && t.Statistics.Count(s => s.DeviceKey == "gpu:0" && s.Samples == 355
                    && s.MetricKey is "gpu.core.utilization" or "gpu.core.temperature") == 2
                && context.WindowsIncidents?.Incidents is [{ EventId: 4101, EvidenceId: "incident:0001" } item]
                && item.OccurredAtUtc == Start.AddSeconds(213) && item.Category == IncidentCategory.DisplayDriver;
            ISessionAnalysisService service = reference
                ? new OllamaSessionAnalysisService(new Fixture(), new SessionAnalysisPromptBuilder(),
                    modelNameProvider: () => "离线响应回放")
                : new ObservationReport();
            return service.AnalyzeAsync(context, token);
        }
    }

    private sealed class Fixture : IOllamaChatClient
    {
        public Task<string> ChatAsync(AiRuntimeSnapshot? runtime, string systemPrompt, string userPrompt,
            string? formatJsonSchema, bool? think, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult("""
                {
                  "summary":"离线示例中，显示驱动恢复事件与 GPU 遥测缺口重叠。建议优先核对驱动记录。",
                  "overallAssessment":"Attention",
                  "confidence":0.68,
                  "findings":[
                    {"title":"驱动恢复事件","category":"Stability","assessment":"需关注",
                     "explanation":"系统记录了一次 Display 4101，时间位于显卡读数中断期间。",
                     "evidenceIds":["incident:0001","event:0001"]},
                    {"title":"显卡读数不完整","category":"DataQuality","assessment":"有缺测",
                     "explanation":"显卡使用率与温度各缺失 6 个采样点。缺口期间的真实温度未知。",
                     "evidenceIds":["stat:gpu:0:gpu.core.utilization","stat:gpu:0:gpu.core.temperature"]}
                  ],
                  "recommendations":["核对事件前后的驱动版本和正在运行的应用。","复现时重点观察显卡与其他指标是否同时缺失。"],
                  "uncertainties":["时间重合只能说明相关，不能据此判定显卡过热或硬件损坏。"],
                  "spokenSummary":"这是离线示例。显示驱动恢复时显卡读数缺失，建议核对驱动记录。"
                }
                """);
        }
    }
}
