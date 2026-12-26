using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;

namespace AIGeekTuner.Services.Telemetry.Recording;

internal enum AdjacentFrame { EndOrPresent, OtherReadings, Empty }

/// <summary>单指标切片仅补充存在性，不用其他指标的数值，也不把过滤后的空列表误判为整轮失败。</summary>
internal sealed record CoverageBoundary(TelemetryDeviceIdentity Device, string Metric, TelemetryUnit Unit,
    bool SeenBefore, AdjacentFrame Before, AdjacentFrame After, IReadOnlyList<GapKind> Absences);

/// <summary>以真实帧的下标计数。每个指标从首次出现开始追踪，恢复或录制结束时结算。</summary>
internal static class SamplingGaps
{
    private readonly record struct Signal(TelemetryDeviceKind Kind, string Device, string Metric, TelemetryUnit Unit);
    private readonly record struct Run(string Device, TelemetryDeviceKind Kind, int First);

    public static void Scan(TelemetryRecordingSession session, CoverageBoundary? boundary,
        Action<TelemetrySessionEvent, double> emit)
    {
        var frames = session.Samples;
        if (frames.Count == 0) return;
        var previous = new Dictionary<Signal, (int Index, TelemetrySourceKind? Source)>();
        // 同一台设备同一帧恢复的指标按缺失起点合并，不为每个传感器发一条告警。
        var closed = new Dictionary<Run, List<AbsentSignal>>();
        if (boundary is { SeenBefore: true })
            previous[new(boundary.Device.Kind, boundary.Device.DeviceKey, boundary.Metric, boundary.Unit)] = (-1, null);

        void Close(Signal signal, int end, TelemetrySourceKind? source)
        {
            if (!previous.TryGetValue(signal, out var last)) return;
            if (last.Index + 1 < end)
            {
                var key = new Run(signal.Device, signal.Kind, last.Index + 1);
                if (!closed.TryGetValue(key, out var list)) closed.Add(key, list = []);
                list.Add(new(signal.Metric, signal.Unit, last.Source, source));
            }
            if (last.Source.HasValue && source.HasValue && last.Source != source)
            {
                emit(new(TelemetrySessionEventType.MetricSourceChanged, frames[end].CapturedAtUtc,
                    source.ToString(), signal.Metric, signal.Device, last.Source.ToString()!, source.ToString()!,
                    "指标来源切换，跨来源不计算跳变。"), 55);
            }
        }

        GapKind Classify(int index, Run run)
        {
            if (boundary != null) return boundary.Absences[index];
            var row = frames[index];
            if (row.Readings.Count == 0) return GapKind.Capture;
            foreach (var reading in row.Readings)
                if (reading.Device.Kind == run.Kind && reading.Device.DeviceKey == run.Device)
                    return GapKind.Metric;
            return GapKind.Device;
        }

        void Flush(int end)
        {
            foreach (var (run, signals) in closed)
            {
                var kind = GapKind.Capture;
                for (var i = run.First; i < end; i++)
                {
                    var here = Classify(i, run);
                    // 整段均无设备读数时才报告设备缺测。
                    if (here != GapKind.Capture) kind = here;
                    if (kind == GapKind.Metric) break;
                }
                if (kind == GapKind.Capture) continue; // 整轮缺测由帧级检测统一结算。
                Gap(run.First, end, kind, run.Device, signals);
            }
            closed.Clear();
        }

        void Gap(int first, int end, GapKind kind, string? device, IReadOnlyList<AbsentSignal> signals)
        {
            var start = frames[first].CapturedAtUtc;
            var last = frames[end - 1].CapturedAtUtc;
            DateTimeOffset? resumed = end < frames.Count ? frames[end].CapturedAtUtc : null;
            bool Continues(AdjacentFrame? neighbor) => kind == GapKind.Capture
                ? neighbor == AdjacentFrame.Empty : neighbor is AdjacentFrame.Empty or AdjacentFrame.OtherReadings;
            var gap = new SamplingGap(kind, last, resumed, end - first, signals,
                first == 0 && Continues(boundary?.Before), resumed == null && Continues(boundary?.After));
            var subject = kind switch
            {
                GapKind.Capture => "整轮无读数",
                GapKind.Device => "设备缺测",
                _ => "指标缺测"
            };
            var status = resumed is { } next
                ? $"在 {next.ToUniversalTime():HH:mm:ss.fff} UTC 恢复，间隔 {(next - start).TotalSeconds:0.###} 秒"
                : gap.CutRight ? "缺口延续到范围外" : "范围内未见恢复";
            var detail = $"{subject} {gap.MissingFrames} 帧，末帧 {last.ToUniversalTime():HH:mm:ss.fff} UTC，{status}" +
                         (gap.CutLeft ? "，起点已截断" : "") + "。";
            if (signals.Count != 0)
                detail += string.Join("、", signals.Select(s =>
                    $"{s.Metric} [{s.PreviousSource?.ToString() ?? "未知"} → {s.ResumedSource?.ToString() ?? "未知"}]"));
            emit(new(TelemetrySessionEventType.SampleGap, start,
                signals.FirstOrDefault()?.PreviousSource?.ToString(), signals.Count == 1 ? signals[0].Metric : null,
                device, "", "", detail, gap), 80 + Math.Min(15, gap.MissingFrames * .1));
        }

        int? emptyFrom = null;
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            var elapsed = i == 0 ? TimeSpan.Zero : frame.CapturedAtUtc - frames[i - 1].CapturedAtUtc;
            if (elapsed.TotalMilliseconds > session.RequestedIntervalMs * 2.5)
            {
                emit(new(TelemetrySessionEventType.SamplingDelay, frame.CapturedAtUtc, null, null, null,
                    frames[i - 1].CapturedAtUtc.ToString("O"), frame.CapturedAtUtc.ToString("O"),
                    $"两帧间隔 {elapsed.TotalSeconds:0.###} 秒，期间没有采样时刻。"), 70);
            }
            if (frame.Readings.Count == 0 && (boundary == null || boundary.Absences[i] == GapKind.Capture))
            {
                emptyFrom ??= i;
                continue;
            }
            if (emptyFrom is { } first) { Gap(first, i, GapKind.Capture, null, []); emptyFrom = null; }
            foreach (var reading in frame.Readings)
            {
                var signal = new Signal(reading.Device.Kind, reading.Device.DeviceKey, reading.MetricKey.Value, reading.Unit);
                Close(signal, i, reading.Source);
                previous[signal] = (i, reading.Source);
            }
            if (closed.Count != 0) Flush(i);
        }
        if (emptyFrom.HasValue) Gap(emptyFrom.Value, frames.Count, GapKind.Capture, null, []);
        foreach (var signal in previous.Keys) Close(signal, frames.Count, null);
        Flush(frames.Count);
    }
}
