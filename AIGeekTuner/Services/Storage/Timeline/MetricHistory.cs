using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.Services.Storage.Timeline;

internal sealed record MetricSeries(TelemetryDeviceKind Kind, string DeviceKey, string Name, string Metric,
    TelemetryUnit Unit);

internal readonly record struct HistoryPoint(int Sequence, DateTimeOffset At, double? Value,
    TelemetrySourceKind? Source, bool BreakBefore = false);

internal readonly record struct WindowStatistics(int Frames, int Valid, double? Average, double? Peak, double? P95);

internal sealed record MetricHistory(
    MetricSeries Series, DateTimeOffset From, DateTimeOffset Until, int Total, int Valid,
    double? Minimum, double? Average, double? P95, HistoryPoint? Peak,
    IReadOnlyList<TelemetrySourceKind> Sources, IReadOnlyList<HistoryPoint> Points,
    IReadOnlyList<HistoryPoint> Frames)
{
    public double? MissingPercent => Total == 0 ? null : (Total - Valid) * 100d / Total;

    // 先按全部原始点统计，再为绘制抽稀。SQL NULL 表示有采样帧而该项缺失，不能补成 0。
    internal static MetricHistory Build(MetricSeries series, DateTimeOffset from, DateTimeOffset until,
        List<HistoryPoint> rows, int limit)
    {
        var valid = rows.Where(r => r.Value.HasValue).ToArray();
        var values = valid.Select(p => p.Value!.Value).ToArray();
        Array.Sort(values);
        var sources = valid.Select(r => r.Source!.Value).Distinct().ToArray();
        return new(series, from, until, rows.Count, values.Length,
            values.Length == 0 ? null : values[0],
            values.Length == 0 ? null : values.Average(),
            values.Length == 0 ? null : TelemetrySessionAnalyzer.PercentileNearestRank(values, 0.95),
            values.Length == 0 ? null : valid.MaxBy(r => r.Value),
            sources, Reduce(rows, limit), rows);
    }

    // 事件当帧不属于任何一侧。用实际读数求均值，分母同时显示，避免少数有效点造成误读。
    public (WindowStatistics Before, WindowStatistics After) Around(DateTimeOffset at)
    {
        WindowStatistics Measure(bool before)
        {
            var total = 0;
            var values = new List<double>();
            foreach (var sample in Frames)
            {
                if (before ? sample.At >= at : sample.At <= at) continue;
                total++;
                if (sample.Value is not { } value) continue;
                values.Add(value);
            }
            if (values.Count == 0) return new(total, 0, null, null, null);
            values.Sort();
            return new(total, values.Count, values.Average(), values[^1],
                TelemetrySessionAnalyzer.PercentileNearestRank(values, .95));
        }
        return (Measure(true), Measure(false));
    }

    // SQL 已按 (at_utc, seq) 排序。绘图可以丢点，指针和键盘不能跳过真实帧。
    public int NearestFrame(DateTimeOffset time)
    {
        if (Frames.Count == 0) return -1;
        int lo = 0, hi = Frames.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (Frames[mid].At < time) lo = mid + 1;
            else hi = mid;
        }
        if (lo == 0) return 0;
        if (lo == Frames.Count) return lo - 1;
        return time - Frames[lo - 1].At <= Frames[lo].At - time ? lo - 1 : lo;
    }

    // 保留首尾，各桶保留低点、高点和一个缺测点。跳过的缺口仍会让折线断开。
    internal static IReadOnlyList<HistoryPoint> Reduce(IReadOnlyList<HistoryPoint> rows, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 5);
        if (rows.Count <= limit) return rows;

        var selected = new SortedSet<int> { 0, rows.Count - 1 };
        var buckets = (limit - 2) / 3;
        for (var b = 0; b < buckets; b++)
        {
            var start = 1 + (int)((long)b * (rows.Count - 2) / buckets);
            var end = 1 + (int)((long)(b + 1) * (rows.Count - 2) / buckets);
            int min = -1, max = -1, missing = -1;
            for (var i = start; i < end; i++)
            {
                if (rows[i].Value is not { } value)
                {
                    if (missing < 0) missing = i;
                    continue;
                }
                if (min < 0 || value < rows[min].Value) min = i;
                if (max < 0 || value > rows[max].Value) max = i;
            }
            if (min >= 0) selected.Add(min);
            if (max >= 0) selected.Add(max);
            if (missing >= 0) selected.Add(missing);
        }

        var result = new List<HistoryPoint>(selected.Count);
        var previous = -1;
        foreach (var index in selected)
        {
            var point = rows[index];
            var split = point.BreakBefore;
            for (var i = previous + 1; i < index && !split; i++)
                split = rows[i].BreakBefore || rows[i].Value is null;
            result.Add(point with { BreakBefore = split });
            previous = index;
        }
        return result;
    }
}
