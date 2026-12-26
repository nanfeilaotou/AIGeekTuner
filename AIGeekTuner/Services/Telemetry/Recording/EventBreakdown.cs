namespace AIGeekTuner.Services.Telemetry.Recording;

public readonly record struct WindowStatistics(int Frames, int Valid, double? Average, double? Peak, double? P95);

/// <summary>与锚点同刻的真实帧单列。没有同刻采样与有帧但缺值分别记录，禁止拿邻帧代替。</summary>
public sealed record EventBreakdown(WindowStatistics Before, WindowStatistics At, WindowStatistics After)
{
    public static EventBreakdown Measure(IEnumerable<(DateTimeOffset At, double? Value)> samples, DateTimeOffset anchor)
    {
        List<double>[] values = [[], [], []];
        var counts = new int[3];
        foreach (var sample in samples)
        {
            var part = sample.At < anchor ? 0 : sample.At == anchor ? 1 : 2;
            counts[part]++;
            if (sample.Value is { } n) values[part].Add(n);
        }
        WindowStatistics Group(int i)
        {
            var observed = values[i];
            if (observed.Count == 0) return new(counts[i], 0, null, null, null);
            observed.Sort();
            return new(counts[i], observed.Count, TelemetrySessionAnalyzer.AverageSorted(observed), observed[^1],
                TelemetrySessionAnalyzer.PercentileNearestRank(observed, .95));
        }
        return new(Group(0), Group(1), Group(2));
    }
}
