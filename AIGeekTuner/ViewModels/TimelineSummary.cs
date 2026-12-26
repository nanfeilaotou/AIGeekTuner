using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.ViewModels;

/// <summary>一次读取发布一组值，悬停与逐帧操作不重新计算分布。</summary>
internal sealed record TimelineSummary(string Headline, string Notes, DateTimeOffset? Gap, DateTimeOffset? Zero,
    IReadOnlyList<ComparisonLine> Breakdown)
{
    public bool HasGap => Gap.HasValue;
    public bool HasZero => Zero.HasValue;
    public bool HasBreakdown => Breakdown.Count > 0;
    public bool ShowNotes => !HasBreakdown;
    public static TimelineSummary Empty { get; } = new("暂无数据", "选择有采样的录制和指标。", null, null, []);

    public static TimelineSummary Describe(MetricHistory h, DateTimeOffset? incident)
    {
        string Value(double? number) => number.HasValue
            ? TelemetrySessionAnalyzer.FormatValue(number.Value, h.Series.Unit) : "未知";
        DateTimeOffset? gap = null, zero = null, lastGap = null;
        int runs = 0, missing = 0;
        bool inGap = false;
        foreach (var point in h.Frames)
        {
            if (point.Value == null)
            {
                if (!inGap) runs++;
                inGap = true;
                gap ??= point.At;
                lastGap = point.At;
                missing++;
            }
            else
            {
                inGap = false;
                if (point.Value == 0) zero ??= point.At;
            }
        }

        if (incident is { } at)
        {
            var (before, after) = h.Around(at);
            ComparisonLine Side(string label, WindowStatistics s) =>
                new(label, $"{s.Valid}/{s.Frames}", Value(s.Average), Value(s.Peak), Value(s.P95));
            var exact = h.Frames.Where(p => p.At == at).ToArray();
            string sample = exact.Length switch
            {
                0 => "无同刻采样",
                1 => exact[0].Value.HasValue ? Value(exact[0].Value) :
                    h.NearestFrame(at) < h.BeforeFirstObservation ? "尚无记录" : "缺测",
                _ => $"{exact.Length} 帧同刻"
            };
            return new("事件前后", $"当帧  {sample}", gap, zero,
                [Side("事前", before), Side("事后", after)]);
        }

        var headline = h.Total == 0 ? "没有采样时刻" : gap != null
            ? $"{runs} 段缺测   ·   共 {missing} 帧" : "所有采样帧均有读数";
        string notes = h.Total == 0 ? "没有原始数据，无法推断当时读数。" :
            gap == null ? "读数完整仅表示每帧有值。仍须核对来源变化与采样间隔。" :
            $"首个缺测点 {gap.Value.ToLocalTime():HH:mm:ss.fff}，最后缺测点 {lastGap!.Value.ToLocalTime():HH:mm:ss.fff}。" +
            "缺测不计为零，也无法据此判断硬件是否损坏。";
        if (h.BeforeFirstObservation > 0)
            notes = $"开头 {h.BeforeFirstObservation} 帧未见过此指标。保留在覆盖率分母中，不能认定为传感器中断。";
        return new(headline, notes, gap, zero, []);
    }
}

internal sealed record ComparisonLine(string Which, string Coverage, string Mean, string Peak, string P95);
