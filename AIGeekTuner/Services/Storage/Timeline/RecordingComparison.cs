using System.IO;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.Services.Storage.Timeline;

internal sealed record MatchedMetric(MetricSeries A, MetricSeries B)
{
    public string Title => TelemetryMetricCatalog.ShortLabel(A.Metric) + "   ·   " +
        (A.Unit switch
        {
            TelemetryUnit.Percent => "%", TelemetryUnit.Celsius => "°C", TelemetryUnit.Byte => "GiB",
            TelemetryUnit.Megahertz => "MHz", TelemetryUnit.Watt => "W", TelemetryUnit.Volt => "V", _ => A.Metric
        });
}

/// <summary>以选区起点或同类事件为零点，裁成共同区间。两侧各按自己的实际帧统计。</summary>
internal sealed record ComparisonSide(HistoryEntry Entry, MetricHistory History, double? Median, int Switches,
    int LongIntervals)
{
    public string Label => (Entry.Origin == "demo" ? "合成示例  ·  " : "") +
        (Entry.Scenario.Length == 0 ? "未填场景" : Entry.Scenario);
    public string Device => History.Series.Name + "  ·  " + History.Series.DeviceKey;
    public string Bounds => $"{History.From.ToLocalTime():yyyy-MM-dd}   {AnalysisRange.Format(History.From, History.Until)}";
    public string Source => (History.Sources.Count == 0 ? "未知来源" :
        string.Join(" / ", History.Sources.Select(TelemetrySourceNames.Display))) +
        $"   ·   目标 {Entry.IntervalMs / 1000d:0.##} s" + (Switches == 0 ? "" : $"   ·   切源 {Switches} 次");
    public string MeanValue => Format(History.Average);
    public string PeakValue => Format(History.Peak?.Value);
    public string MedianValue => Format(Median);
    public string P95Value => Format(History.P95);
    public string Coverage => $"{History.Valid}/{History.Total}";
    public string Missing => History.MissingPercent is { } n ? $"{n:0.#}%" : "未知";
    private string Format(double? n) => n.HasValue ? TelemetrySessionAnalyzer.FormatValue(n.Value, History.Series.Unit) : "未知";

    internal static ComparisonSide Create(HistoryEntry entry, MetricHistory history)
    {
        var values = history.Frames.Where(p => p.Value.HasValue).Select(p => p.Value!.Value).Order().ToArray();
        double? median = values.Length == 0 ? null : TelemetrySessionAnalyzer.PercentileNearestRank(values, .5);
        TelemetrySourceKind? provider = null;
        DateTimeOffset? previous = null;
        int switches = 0, late = 0;
        foreach (var point in history.Frames)
        {
            if (previous.HasValue && (point.At - previous.Value).TotalMilliseconds > entry.IntervalMs * 2.5) late++;
            previous = point.At;
            if (!point.Source.HasValue) continue;
            if (provider != null && provider != point.Source) switches++;
            provider = point.Source;
        }
        return new(entry, history, median, switches, late);
    }
}

internal sealed record RecordingComparison(AnalysisRange Left, AnalysisRange Right, ComparisonSide A, ComparisonSide B,
    bool AnchorAvailable, bool ByEvent, TimeSpan RelativeStart, bool Cropped, IReadOnlyList<string> Limitations,
    IReadOnlyList<MatchedMetric> Metrics)
{
    // 两边都可命中。只合并相对时刻，不插值，也不让慢速 A 跳过高速 B 中间的读数。
    private readonly long[] _ticks = A.History.Frames.Select(p => (p.At - A.History.From).Ticks)
        .Union(B.History.Frames.Select(p => (p.At - B.History.From).Ticks)).Order().ToArray();

    internal int CursorCount => _ticks.Length;

    internal int NearestCursor(TimeSpan offset)
    {
        if (_ticks.Length == 0) return -1;
        var index = Array.BinarySearch(_ticks, offset.Ticks);
        if (index >= 0) return index;
        var next = ~index;
        if (next == 0 || next == _ticks.Length) return Math.Min(next, _ticks.Length - 1);
        return offset.Ticks - _ticks[next - 1] <= _ticks[next] - offset.Ticks ? next - 1 : next;
    }

    internal (TimeSpan Offset, int Left, int Right) CursorAt(int index)
    {
        var offset = TimeSpan.FromTicks(_ticks[index]);
        int Find(ComparisonSide side)
        {
            var history = side.History;
            var target = history.From + offset;
            var found = history.NearestFrame(target);
            // 最近一帧也可能在长时间停顿的另一端。超过本侧半个采样周期时不借用该读数。
            return found >= 0 && Math.Abs((history.Frames[found].At - target).TotalMilliseconds) <=
                side.Entry.IntervalMs / 2d ? found : -1;
        }
        return (offset, Find(A), Find(B));
    }

    public bool HasCautions => Limitations.Count != 0;
    public string Warning => HasCautions ? string.Join("  ·  ", Limitations) : "未发现已记录条件的差异";
    public string Interpretation => HasCautions ? "采集条件需核对" : "仅比较本次观测";
    public string Explanation => (ByEvent ? "以同类系统事件为 0 秒" : "以各自选区起点为 0 秒") +
        (Cropped ? "，已裁至两侧共有时段。" : "。") + "按原始帧统计，缺测不填零。";
    public string Difference
    {
        get
        {
            if (A.History.Average is not { } a || B.History.Average is not { } b) return "未知";
            var difference = b - a;
            return A.History.Series.Unit == TelemetryUnit.Percent
                ? $"{difference:+0.##;-0.##;0} 个百分点"
                : (difference > 0 ? "+" : "") + TelemetrySessionAnalyzer.FormatValue(difference, A.History.Series.Unit);
        }
    }

    public static RecordingComparison Read(SessionDatabase db, AnalysisRange a, AnalysisRange b,
        bool byEvent = false, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (a.Id == b.Id && a.FromUtc == b.FromUtc && a.UntilUtc == b.UntilUtc && a.Series == b.Series)
            throw new InvalidDataException("请从录制库另选一份录制，或拖选另一段作为 B。");
        if (a.Series.Kind != b.Series.Kind || a.Series.Metric != b.Series.Metric || a.Series.Unit != b.Series.Unit)
            throw new InvalidDataException("设备类型、指标和单位必须一致。请在 B 选择与基准相同的指标。");

        (HistoryEntry Entry, MetricSeries[] Signals) Check(AnalysisRange input)
        {
            var entry = db.Page(onlyId: input.Id).SingleOrDefault();
            var signals = db.ListMetrics(input.Id).Where(s =>
                s.Kind == input.Series.Kind && s.DeviceKey == input.Series.DeviceKey).ToArray();
            if (entry == null || !input.Matches(entry) || !signals.Contains(input.Series))
                throw new InvalidDataException("一侧录制或指标已不可用。请重新指定基准。");
            return (entry, signals);
        }

        var (first, leftSignals) = Check(a);
        var (second, rightSignals) = Check(b);
        var matches = leftSignals.Join(rightSignals, s => (s.Metric, s.Unit), s => (s.Metric, s.Unit),
            (x, y) => new MatchedMetric(x, y)).ToArray();
        if ((first.Origin == "demo") != (second.Origin == "demo"))
            throw new InvalidDataException("合成示例与实际录制分开比较。");

        bool MatchedEvents()
        {
            if (!a.AnchorUtc.HasValue || !b.AnchorUtc.HasValue) return false;
            var left = db.LoadIncidents(a.Id)?.Incidents.Where(e => e.OccurredAtUtc == a.AnchorUtc &&
                (a.AnchorId == null || e.EvidenceId == a.AnchorId)).ToArray();
            var right = db.LoadIncidents(b.Id)?.Incidents.Where(e => e.OccurredAtUtc == b.AnchorUtc &&
                (b.AnchorId == null || e.EvidenceId == b.AnchorId)).ToArray();
            return left is [var x] && right is [var y] && x.EventId == y.EventId &&
                x.ProviderName == y.ProviderName && x.Channel == y.Channel && x.Category == y.Category;
        }

        var canAlign = MatchedEvents();
        if (byEvent && !canAlign) throw new InvalidDataException("请在两次录制中分别定位同一类型的系统事件。");
        var originA = byEvent ? a.AnchorUtc!.Value : a.FromUtc;
        var originB = byEvent ? b.AnchorUtc!.Value : b.FromUtc;
        var start = TimeSpan.FromTicks(Math.Max((a.FromUtc - originA).Ticks, (b.FromUtc - originB).Ticks));
        var until = TimeSpan.FromTicks(Math.Min((a.UntilUtc - originA).Ticks, (b.UntilUtc - originB).Ticks));
        if (start >= until) throw new InvalidDataException("两段没有共同时间范围。");
        var cropped = a.UntilUtc - a.FromUtc != until - start || b.UntilUtc - b.FromUtc != until - start;
        var baseline = ComparisonSide.Create(first, db.Range(a.Id, a.Series, originA + start, originA + until, cancellation: token));
        var current = ComparisonSide.Create(second, db.Range(b.Id, b.Series, originB + start, originB + until, cancellation: token));
        token.ThrowIfCancellationRequested();
        List<string> cautions = [];
        if (first.Scenario.Length == 0 || second.Scenario.Length == 0) cautions.Add("负载场景未确认");
        else if (first.Scenario != second.Scenario) cautions.Add("场景标签不同");
        if (a.Series.DeviceKey != b.Series.DeviceKey || a.Series.Name != b.Series.Name) cautions.Add("设备标识不同");
        if (first.IntervalMs != second.IntervalMs) cautions.Add("目标间隔不同");
        if (first.Status != RecordingStatus.Completed || second.Status != RecordingStatus.Completed) cautions.Add("存在未完整录制");
        if (baseline.LongIntervals + current.LongIntervals != 0) cautions.Add("出现采样停顿");
        if (baseline.History.Valid == 0 || current.History.Valid == 0) cautions.Add("存在无有效数据的一侧");
        else if (!baseline.History.Sources.SequenceEqual(current.History.Sources)) cautions.Add("采集来源不同");
        if (baseline.Switches + current.Switches != 0) cautions.Add("存在来源切换");
        if (baseline.History.Valid < baseline.History.Total || current.History.Valid < current.History.Total)
            cautions.Add("存在缺测");
        if (baseline.History.Total != current.History.Total) cautions.Add("采样帧数不同");
        if (baseline.History.Valid < 2 || current.History.Valid < 2) cautions.Add("不足以比较分布");
        return new(a, b, baseline, current, canAlign, byEvent, start, cropped, cautions, matches);
    }
}
