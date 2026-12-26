using System.Text.Json;
using System.Text.Json.Serialization;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;

namespace AIGeekTuner.Services.Telemetry.Recording
{
    /// <summary>
    /// 确定性会话分析器（§15）：不调用 AI，不做任何“硬件是否故障”的判断。
    /// SignificantChange 等事件只是变化检测阈值（§18/§19），不是安全阈值。
    /// 百分位算法统一采用最近秩 nearest-rank（升序取第 ⌈p·n⌉ 个）。
    /// </summary>
    public static class TelemetrySessionAnalyzer
    {
        public const int MaxTopEvents = 20;
        public const int EventWindowHalfSize = 3;

        private sealed record ChangeRule(double AbsoluteDelta, double RelativeDelta);

        // §19 变化检测规则表：唯一权威定义。
        private static readonly IReadOnlyList<(TelemetryUnit Unit, ChangeRule Rule)> ChangeRules =
        [
            (TelemetryUnit.Celsius, new ChangeRule(5, 0)),
            (TelemetryUnit.Percent, new ChangeRule(30, 0)),
            (TelemetryUnit.Megahertz, new ChangeRule(500, 0.20)),
            (TelemetryUnit.Watt, new ChangeRule(25, 0.25)),
        ];

        public static TelemetrySessionSummary Analyze(TelemetryRecordingSession session) => Analyze(session, null);

        internal static TelemetrySessionSummary Analyze(TelemetryRecordingSession session, CoverageBoundary? boundary)
        {
            ArgumentNullException.ThrowIfNull(session);

            var totalSamples = session.Samples.Count;
            var series = BuildSeries(session);
            var statistics = series.Values
                .Select(items => BuildStatistic(items, totalSamples))
                .OrderBy(statistic => statistic.DeviceKey)
                .ThenBy(statistic => statistic.MetricKey)
                .ToArray();

            var detected = new TopEvents();
            foreach (var entry in session.Events)
            {
                // 原始的逐轮空帧和切源保留在录制明细，摘要按实际帧重新聚合。
                if (entry.Type is TelemetrySessionEventType.SourceStateChanged
                    or TelemetrySessionEventType.SourceUnavailable)
                    detected.Add(entry, 80);
            }
            SamplingGaps.Scan(session, boundary, detected.Add);

            foreach (var items in series.Values)
            {
                DetectSignificantChanges(items, session.RequestedIntervalMs, detected);
                if (items.Device.Kind == TelemetryDeviceKind.Cpu
                    && items.MetricKey == TelemetryMetricKey.CpuThrottling)
                    DetectThrottle(items, detected);
            }

            var topEvents = detected.ToArray();
            var windows = BuildWindows(session, topEvents);
            var duration = (session.CompletedAtUtc ?? session.StartedAtUtc) - session.StartedAtUtc;

            return new TelemetrySessionSummary(
                Duration: duration,
                SampleCount: totalSamples,
                RequestedIntervalMs: session.RequestedIntervalMs,
                Statistics: statistics,
                TopEvents: topEvents,
                EventWindows: windows,
                FinalSources: session.LatestSources.Count > 0
                    ? session.LatestSources
                    : session.InitialSources);
        }

        // 最小堆的堆顶始终是入选事件中优先级最低的一个。并列时保留时间更早、
        // 先加入的事件。先比较再格式化，避免为几万次未入选波动分配字符串。
        private sealed class TopEvents
        {
            private readonly PriorityQueue<TelemetrySessionEvent, (double Weight, long Time, int Order)> _events =
                new(MaxTopEvents);
            private int _order;

            public bool CanEnter(double weight, DateTimeOffset at) =>
                !_events.TryPeek(out _, out var cutoff) || _events.Count < MaxTopEvents
                || weight > cutoff.Weight || (weight == cutoff.Weight && -at.UtcTicks > cutoff.Time);

            public void Add(TelemetrySessionEvent entry, double weight)
            {
                var priority = (weight, -entry.TimestampUtc.UtcTicks, -_order++);
                if (_events.Count == MaxTopEvents)
                    _events.EnqueueDequeue(entry, priority);
                else
                    _events.Enqueue(entry, priority);
            }

            public TelemetrySessionEvent[] ToArray() =>
                _events.UnorderedItems.OrderByDescending(e => e.Priority).Select(e => e.Element).ToArray();
        }

        private static Dictionary<(TelemetryDeviceKind, string, string, TelemetryUnit), SeriesItems> BuildSeries(
            TelemetryRecordingSession session)
        {
            var series = new Dictionary<(TelemetryDeviceKind, string, string, TelemetryUnit), SeriesItems>();
            foreach (var sample in session.Samples)
            {
                foreach (var reading in sample.Readings)
                {
                    var key = (reading.Device.Kind, reading.Device.DeviceKey, reading.MetricKey.Value, reading.Unit);
                    if (!series.TryGetValue(key, out var items))
                    {
                        items = new SeriesItems(reading.Device, reading.MetricKey, reading.Unit);
                        series[key] = items;
                    }

                    items.Points.Add((sample.Sequence, sample.CapturedAtUtc, reading.Value, reading.Source));
                }
            }

            return series;
        }

        internal static MetricSeriesStatistic BuildStatistic(SeriesItems items, int totalSamples)
        {
            var values = items.Points.Select(point => point.Value).ToArray();
            Array.Sort(values);
            var average = values.Length > 0 ? AverageSorted(values) : 0;

            return new MetricSeriesStatistic(
                items.Device.DeviceKey,
                items.Device.DisplayName,
                items.MetricKey.Value,
                items.Unit.ToString(),
                values.Length,
                CoveragePercent(values.Length, totalSamples),
                values.Length > 0 ? values[0] : 0,
                values.Length > 0 ? values[^1] : 0,
                average,
                values.Length > 0 ? PercentileNearestRank(values, 0.50) : 0,
                values.Length > 0 ? PercentileNearestRank(values, 0.95) : 0,
                values.Length > 0 ? PercentileNearestRank(values, 0.99) : 0,
                items.Points.Count > 0 ? items.Points[0].AtUtc : default,
                items.Points.Count > 0 ? items.Points[^1].AtUtc : default);
        }

        /// <summary>Coverage = 出现该指标的采样数 / 会话总采样数（§17）。</summary>
        public static double CoveragePercent(int presentSamples, int totalSamples) =>
            totalSamples <= 0 ? 0 : Math.Min(100d, presentSamples * 100d / totalSamples);

        // 输入为非空、有序的原始值。重复相加会让恒定的 44.455 舍入后比其最小值还小。
        internal static double AverageSorted(IReadOnlyList<double> values) => values[0] == values[^1]
            ? values[0] : Math.Clamp(values.Average(), values[0], values[^1]);

        public static double PercentileNearestRank(IReadOnlyList<double> orderedAscending, double percentile)
        {
            if (orderedAscending.Count == 0)
            {
                throw new ArgumentException("Empty sequence.", nameof(orderedAscending));
            }

            var rank = (int)Math.Ceiling(percentile * orderedAscending.Count);
            if (rank < 1) rank = 1;
            if (rank > orderedAscending.Count) rank = orderedAscending.Count;
            return orderedAscending[rank - 1];
        }

        private static void DetectSignificantChanges(
            SeriesItems items,
            int intervalMs,
            TopEvents detected)
        {
            var rule = ChangeRules.FirstOrDefault(candidate => candidate.Unit == items.Unit).Rule;
            if (rule is null || items.Points.Count < 2)
            {
                return;
            }

            for (var i = 1; i < items.Points.Count; i++)
            {
                var previous = items.Points[i - 1];
                var current = items.Points[i];
                // 跳变只比较相邻的同源有效采样。长时间断档或切源不能解释成瞬时跳变。
                if (current.Sequence != previous.Sequence + 1 || current.Source != previous.Source
                    || current.AtUtc <= previous.AtUtc
                    || (current.AtUtc - previous.AtUtc).TotalMilliseconds > intervalMs * 2.5)
                {
                    continue;
                }

                var delta = Math.Abs(current.Value - previous.Value);
                var threshold = Math.Max(
                    rule.AbsoluteDelta,
                    Math.Abs(previous.Value) * rule.RelativeDelta);
                if (delta >= threshold)
                {
                    var weight = Math.Min(50, delta / threshold * 25);
                    if (!detected.CanEnter(weight, current.AtUtc)) continue;
                    detected.Add(new TelemetrySessionEvent(
                            TelemetrySessionEventType.SignificantChange,
                            current.AtUtc,
                            current.Source.ToString(),
                            items.MetricKey.Value,
                            items.Device.DeviceKey,
                            FormatValue(previous.Value, items.Unit),
                            FormatValue(current.Value, items.Unit),
                            $"变化检测触发（阈值 {threshold:0.#} {items.Unit}）——非故障判定"),
                        weight);
                }
            }
        }

        private static void DetectThrottle(
            SeriesItems items,
            TopEvents detected)
        {
            var wasThrottling = false;
            foreach (var point in items.Points)
            {
                var isThrottling = point.Value > 0;
                if (isThrottling && !wasThrottling && detected.CanEnter(100, point.AtUtc))
                {
                    detected.Add(new TelemetrySessionEvent(
                            TelemetrySessionEventType.ThrottleObserved,
                            point.AtUtc,
                            point.Source.ToString(),
                            items.MetricKey.Value,
                            items.Device.DeviceKey,
                            string.Empty,
                            FormatValue(point.Value, TelemetryUnit.Percent),
                            "来源直接报告 CPU throttling > 0（上升沿去重）——非故障判定"),
                        100);
                }

                wasThrottling = isThrottling;
            }
        }

        private static IReadOnlyList<TelemetryEventWindow> BuildWindows(
            TelemetryRecordingSession session,
            IReadOnlyList<TelemetrySessionEvent> topEvents)
        {
            var windows = new List<TelemetryEventWindow>();
            foreach (var @event in topEvents)
            {
                var center = FindSampleIndex(session, @event.TimestampUtc);
                if (center < 0)
                {
                    continue;
                }

                var from = Math.Max(0, center - EventWindowHalfSize);
                var to = Math.Min(session.Samples.Count - 1, center + EventWindowHalfSize);
                var readings = new List<TelemetryReading>();
                for (var i = from; i <= to; i++)
                {
                    foreach (var reading in session.Samples[i].Readings)
                    {
                        var sameDevice = !string.IsNullOrEmpty(@event.DeviceKey)
                            && string.Equals(reading.Device.DeviceKey, @event.DeviceKey, StringComparison.Ordinal);
                        var globalCore = reading.Device.Kind
                            is TelemetryDeviceKind.Cpu or TelemetryDeviceKind.Gpu;
                        if (string.IsNullOrEmpty(@event.DeviceKey) || sameDevice || globalCore)
                        {
                            readings.Add(reading);
                        }
                    }
                }

                windows.Add(new TelemetryEventWindow(@event, readings));
            }

            return windows;
        }

        private static int FindSampleIndex(TelemetryRecordingSession session, DateTimeOffset timestamp)
        {
            for (var i = 0; i < session.Samples.Count; i++)
            {
                if (Math.Abs((session.Samples[i].CapturedAtUtc - timestamp).TotalMilliseconds) <= 5)
                {
                    return i;
                }
            }

            var last = -1;
            for (var i = 0; i < session.Samples.Count; i++)
            {
                if (session.Samples[i].CapturedAtUtc <= timestamp)
                {
                    last = i;
                }
                else
                {
                    break;
                }
            }

            return last;
        }

        /// <summary>统计构建的公开入口（UI/测试使用；Hub/Recorder 内部亦走此路径）。</summary>
        public static MetricSeriesStatistic BuildSeriesStatistic(
            TelemetryDeviceIdentity device,
            TelemetryMetricKey metricKey,
            TelemetryUnit unit,
            IReadOnlyList<(int Sequence, DateTimeOffset AtUtc, double Value, TelemetrySourceKind Source)> points,
            int totalSamples)
        {
            var items = new SeriesItems(device, metricKey, unit);
            items.Points.AddRange(points);
            return BuildStatistic(items, totalSamples);
        }

        public static string FormatValue(double value, TelemetryUnit unit) =>
            unit switch
            {
                TelemetryUnit.Celsius => $"{value:0.#} °C",
                TelemetryUnit.Watt => $"{value:0.#} W",
                TelemetryUnit.Megahertz => $"{value:0} MHz",
                TelemetryUnit.Percent => $"{value:0.#} %",
                TelemetryUnit.Volt => $"{value:0.###} V",
                TelemetryUnit.Byte => $"{value / 1073741824d:0.##} GiB",
                _ => $"{value:0.###}"
            };

        internal sealed class SeriesItems
        {
            public SeriesItems(
                TelemetryDeviceIdentity device,
                TelemetryMetricKey metricKey,
                TelemetryUnit unit)
            {
                Device = device;
                MetricKey = metricKey;
                Unit = unit;
            }

            public TelemetryDeviceIdentity Device { get; }

            public TelemetryMetricKey MetricKey { get; }

            public TelemetryUnit Unit { get; }

            public List<(int Sequence, DateTimeOffset AtUtc, double Value, TelemetrySourceKind Source)>
                Points { get; } = [];
        }

        // ---- 未来 AI 层唯一输入：压缩后的结构化上下文（§24），不含全部 samples。----

        public sealed record TelemetryAnalysisContext(
            AnalysisMetadata Metadata,
            IReadOnlyList<AnalysisSource> Sources,
            IReadOnlyList<AnalysisStatistic> Statistics,
            IReadOnlyList<AnalysisEvent> Events);

        public sealed record AnalysisMetadata(
            string SessionId,
            DateTimeOffset StartedAtUtc,
            TimeSpan Duration,
            int SampleCount,
            int IntervalMs,
            SelectedSignal? Selection = null);

        public sealed record SelectedSignal(string DeviceKey, string MetricKey, string Unit,
            IReadOnlyList<TelemetrySourceKind> Sources, DateTimeOffset UntilUtc, DateTimeOffset? AnchorUtc,
            bool CutStart, bool CutEnd, EventBreakdown? Parts = null, string? AnchorId = null,
            int BeforeFirstObservation = 0);

        public sealed record AnalysisSource(string Source, string Status, int RawReadings);

        public sealed record AnalysisStatistic(
            string EvidenceId,
            string DeviceKey,
            string MetricKey,
            string Unit,
            int Samples,
            double CoveragePercent,
            double Min,
            double Avg,
            double Max,
            double P95);

        public sealed record AnalysisEvent(
            string EvidenceId,
            string Type,
            DateTimeOffset TimestampUtc,
            string Source,
            string MetricKey,
            string From,
            string To,
            string Detail,
            string? DeviceKey = null,
            SamplingGap? Gap = null);

        private static readonly JsonSerializerOptions ContextOptions = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        public static TelemetryAnalysisContext BuildAnalysisContext(TelemetryRecordingSession session)
        {
            // 事件窗口体积较大且面向 UI/后续深挖；AI 压缩上下文只含 TopEvents 本身。
            var summary = session.Summary ?? Analyze(session);
            // 旧数据可能在录制过程中改变了单位。只对冲突的编号增加单位，保留其余历史引用。
            var ambiguous = summary.Statistics.GroupBy(s => (s.DeviceKey, s.MetricKey))
                .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            return new TelemetryAnalysisContext(
                new AnalysisMetadata(
                    session.Id,
                    session.StartedAtUtc,
                    summary.Duration,
                    summary.SampleCount,
                    summary.RequestedIntervalMs),
                summary.FinalSources.Select(source => new AnalysisSource(
                    source.Source.ToString(),
                    source.Status.ToString(),
                    source.RawReadingCount)).ToArray(),
                summary.Statistics.Select(statistic => new AnalysisStatistic(
                    ambiguous.Contains((statistic.DeviceKey, statistic.MetricKey))
                        ? $"stat:{statistic.DeviceKey}:{statistic.Unit}:{statistic.MetricKey}"
                        : $"stat:{statistic.DeviceKey}:{statistic.MetricKey}",
                    statistic.DeviceKey,
                    statistic.MetricKey,
                    statistic.Unit,
                    statistic.SampleCount,
                    Math.Round(statistic.CoveragePercent, 1),
                    Math.Round(statistic.Minimum, 2),
                    Math.Round(statistic.Average, 2),
                    Math.Round(statistic.Maximum, 2),
                    Math.Round(statistic.P95, 2))).ToArray(),
                summary.TopEvents.Select((@event, index) => new AnalysisEvent(
                    $"event:{index + 1:D4}",
                    @event.Type.ToString(),
                    @event.TimestampUtc,
                    @event.Source ?? string.Empty,
                    @event.MetricKey ?? string.Empty,
                    @event.From,
                    @event.To,
                    @event.Detail, @event.DeviceKey, @event.Gap)).ToArray());
        }

        public static string SerializeAnalysisContext(TelemetryAnalysisContext context) =>
            JsonSerializer.Serialize(context, ContextOptions);
    }
}
