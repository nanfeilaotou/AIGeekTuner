using AIGeekTuner.Models.Incidents;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.AI.Providers.Runtime;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.Services.SessionAnalysis;

/// <summary>可重复的离线教学案例。只回放固定模型响应，仍经过生产解析、证据校验和本地安全复核。</summary>
internal static class OfflineCase
{
    public const string Id = "demo-display-4101-v1";
    internal static readonly DateTimeOffset Start = new(2026, 5, 18, 12, 40, 0, TimeSpan.Zero);
    public const string Label = "离线示例 · 合成数据";
    public static bool IsDemo(string? id) => string.Equals(Id, id, StringComparison.Ordinal);

    public static void Seed(SessionDatabase db)
    {
        if (db.Contains(Id))
        {
            if (db.Origin(Id) != "demo") throw new InvalidOperationException("示例 ID 与已有记录冲突。");
            return;
        }
        var start = Start;
        var recording = TelemetryRecordingSession.Start(1000, start) with { Id = Id };
        var gpu = TelemetryDeviceIdentity.GpuByIndex(0, "示例显卡");
        var cpu = TelemetryDeviceIdentity.Cpu("示例处理器");
        var memory = TelemetryDeviceIdentity.Memory("示例内存");
        var random = new Random(4101);
        for (var i = 0; i <= 360; i++)
        {
            var at = start.AddSeconds(i);
            var gap = i is >= 210 and < 216;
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
                new(metric, Math.Round(value, 1), unit, device, TelemetrySourceKind.HwInfo, metric.Value, Label, at);
            List<TelemetryReading> readings =
            [
                Reading(cpu, TelemetryMetricKey.CpuTotalUtilization, 32 + 7 * Math.Sin(i / 13d) + random.Next(-3, 4)),
                Reading(memory, TelemetryMetricKey.MemoryUtilization, 57 + i / 70d)
            ];
            if (!gap)
            {
                readings.Add(Reading(gpu, TelemetryMetricKey.GpuCoreUtilization, load + random.Next(-2, 3)));
                readings.Add(Reading(gpu, TelemetryMetricKey.GpuCoreTemperature, temperature, TelemetryUnit.Celsius));
            }
            recording.AddSample(new(i + 1, at, 4, readings));
        }
        recording.AddEvent(TelemetrySessionEvent.Simple(TelemetrySessionEventType.SampleGap,
            start.AddSeconds(210), "示例显卡连续 6 秒缺测，其他指标仍可用。"));
        recording.SetInitialSources([new(TelemetrySourceKind.HwInfo, TelemetrySourceStatus.Ready, Label, 4, start, 4)]);
        recording.SetLatestSources([new(TelemetrySourceKind.HwInfo, TelemetrySourceStatus.Ready, Label, 4, start.AddMinutes(6), 4)]);
        recording = recording with { CompletedAtUtc = start.AddMinutes(6), Status = RecordingStatus.Completed };
        var evidence = new SessionIncidentEnvelope(1, Id, start.AddMinutes(6), start, start.AddMinutes(6),
            TimeSpan.Zero, TimeSpan.Zero, IncidentQueryStatus.Success,
            [new("System", IncidentQueryStatus.Success, null, 1)],
            [new(start.AddSeconds(213), IncidentCategory.DisplayDriver, IncidentSeverity.Warning,
                "Display", 4101, "System", 1, "显示驱动程序停止响应后已恢复（合成事件）", null, "incident:0001")]);
        db.Write(recording with { Summary = TelemetrySessionAnalyzer.Analyze(recording) }, "demo", incidents: evidence);
    }

    public static ISessionAnalysisService Replay() =>
        new OllamaSessionAnalysisService(new Fixture(), new SessionAnalysisPromptBuilder(),
            modelNameProvider: () => "离线响应回放");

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
