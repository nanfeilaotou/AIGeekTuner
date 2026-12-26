using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Diagnostics;
using System.Collections.Immutable;
using System.Diagnostics;

namespace AIGeekTuner.Services.Telemetry.Recording
{
    public interface ITelemetryRecordingService
    {
        bool IsRecording { get; }

        /// <summary>
        /// 活动会话的实时引用，仅供持久化/分析边界使用；UI 不得枚举其中的 Samples。
        /// </summary>
        TelemetryRecordingSession? CurrentSession { get; }

        /// <summary>只含展示指标的不可变增量快照；UI 刷新成本与指标数相关。</summary>
        TelemetryRecordingSnapshot? LiveSnapshot => null;

        TelemetrySample? LatestSample { get; }

        string? LastError { get; }

        /// <summary>最近一次 finalize 的保存路径（store 未配置或失败时为 null）。</summary>
        string? LastSavedPath { get; }

        /// <summary>每个新采样追加后触发（后台线程）——供实时视图共享采样（§22）。</summary>
        event Action<TelemetrySample>? SampleCaptured;

        /// <summary>开始录制；已有活动会话或间隔非法时返回 false（§35）。</summary>
        bool Start(int intervalMs);

        /// <summary>停止并 finalize（分析 + 原子保存）。未在录制时返回当前/最后会话。</summary>
        Task<TelemetryRecordingSession?> StopAsync();

        /// <summary>应用退出时的 best-effort 收尾；不阻塞超过 timeout。</summary>
        Task FinalizeIfRecordingAsync(TimeSpan timeout);
    }

    /// <summary>
    /// 手动录制服务（composition root 单实例，生命周期独立于页面，§33）。
    ///
    /// 数据原则（§1/§2）：只记录 Hub 已选择的 canonical 读数——目标是趋势、统计、
    /// 异常时间点与来源切换，而不是复制 HWiNFO/AIDA 的完整数据库。
    ///
    /// 调度规则（§4）：PeriodicTimer 串行循环，“采样完成→等待下一拍”，
    /// 读取慢于间隔也不会产生并发 telemetry read。每个 sample 记录真实 CapturedAtUtc（§5）。
    /// </summary>
    public sealed class TelemetryRecordingService : ITelemetryRecordingService
    {
        /// <summary>6 小时 × 1 秒 = 21600：达到上限自动正常收尾，绝不 OOM（§14）。</summary>
        public const int MaxSamples = 21_600;

        private readonly object _gate = new();
        private readonly ITelemetryHub _hub;
        private readonly ITelemetrySessionStore? _store;
        private readonly int _maxSamples;
        private readonly TimeProvider _time;

        private TelemetryRecordingSession? _session;
        private CancellationTokenSource? _loopCts;
        private Task<TelemetryRecordingSession?>? _loopTask;

        // 事件检测状态（跨采样）
        private readonly Dictionary<TelemetrySourceKind, TelemetrySourceStatus> _lastSourceStatus = new();
        private readonly Dictionary<(TelemetryDeviceKind, string, string), TelemetrySourceKind> _lastMetricSource = new();
        private int _sequence;
        private TelemetrySample? _latestSample;
        private readonly Dictionary<(TelemetryDeviceKind Kind, string Device, string Metric, TelemetryUnit Unit),
            LiveMetricAccumulator> _liveMetrics = new();
        private TelemetryRecordingSnapshot? _liveSnapshot;

        public TelemetryRecordingService(
            ITelemetryHub hub,
            ITelemetrySessionStore? store = null,
            int? maxSamplesOverride = null,
            TimeProvider? time = null)
        {
            _hub = hub ?? throw new ArgumentNullException(nameof(hub));
            _store = store;
            _maxSamples = maxSamplesOverride ?? MaxSamples;
            _time = time ?? TimeProvider.System;
        }

        /// <summary>最近一次 finalize 的保存路径；保存失败或未配置 store 时为 null。</summary>
        public string? LastSavedPath { get; private set; }
        public event Action<TelemetrySample>? SampleCaptured;

        public bool IsRecording
        {
            get
            {
                lock (_gate)
                {
                    return _session is not null && _session.Status == RecordingStatus.Recording;
                }
            }
        }

        public TelemetryRecordingSession? CurrentSession
        {
            get
            {
                lock (_gate)
                {
                    return _session;
                }
            }
        }

        public TelemetrySample? LatestSample
        {
            get
            {
                lock (_gate)
                {
                    return _latestSample;
                }
            }
        }

        public TelemetryRecordingSnapshot? LiveSnapshot
        {
            get
            {
                lock (_gate)
                {
                    return _liveSnapshot;
                }
            }
        }

        public string? LastError { get; private set; }

        public bool Start(int intervalMs)
        {
            if (intervalMs is < 200 or > 5000)
            {
                return false;
            }

            lock (_gate)
            {
                if (IsRecording || _loopTask is { IsCompleted: false })
                {
                    return false; // 单活动会话（§35）
                }

                _sequence = 0;
                _lastSourceStatus.Clear();
                _lastMetricSource.Clear();
                _latestSample = null;
                _liveMetrics.Clear();
                LastError = null;
                var session = TelemetryRecordingSession.Start(intervalMs, _time.GetUtcNow());
                var loopCts = new CancellationTokenSource();
                _session = session;
                _loopCts = loopCts;
                _liveSnapshot = TelemetryRecordingSnapshot.Empty(
                    session.Id,
                    session.StartedAtUtc,
                    session.RequestedIntervalMs);
                LastSavedPath = null;
                _loopTask = Task.Run(() => RunAsync(session, loopCts));
                return true;
            }
        }

        // 只有采样循环可以分析、保存和发布结束状态。所有 Stop 调用等待同一个任务，
        // 包括达到上限后尚在写入磁盘的时间段。锁内不等待 I/O 或调用用户代码。
        public Task<TelemetryRecordingSession?> StopAsync()
        {
            lock (_gate)
            {
                if (_loopCts is { IsCancellationRequested: false } source)
                    _ = RequestStopAsync(source);

                return _loopTask ?? Task.FromResult(_session);
            }
        }

        private static async Task RequestStopAsync(CancellationTokenSource source)
        {
            try { await source.CancelAsync().ConfigureAwait(false); }
            catch (Exception error) { ExceptionLogWriter.Write(error, "Telemetry/recorder cancel"); }
        }

        public async Task FinalizeIfRecordingAsync(TimeSpan timeout)
        {
            try { await StopAsync().WaitAsync(timeout).ConfigureAwait(false); }
            catch (TimeoutException error)
            {
                ExceptionLogWriter.Write(error, "Telemetry/recorder shutdown timeout");
            }
        }

        private async Task<TelemetryRecordingSession?> RunAsync(
            TelemetryRecordingSession session, CancellationTokenSource loopCts)
        {
            var ct = loopCts.Token;
            var status = RecordingStatus.Completed;
            var journal = _store as IRecordingJournal;
            using var lease = OpenJournal(journal, session.Id);
            var checkpoints = lease == null ? null : new CheckpointBuffer(journal!);
            Task<string?>? writing = null;
            try
            {
                var interval = TimeSpan.FromMilliseconds(session.RequestedIntervalMs);
                using var timer = new PeriodicTimer(interval);
                while (!ct.IsCancellationRequested)
                {
                    var round = Stopwatch.GetTimestamp();
                    TelemetrySample sample;
                    try
                    {
                        sample = await CaptureOnceAsync(session, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch (Exception error)
                    {
                        // 保留空采样，既能计入缺失率，也不会因连续异常绕过会话上限。
                        ExceptionLogWriter.Write(error, "Telemetry/recorder capture");
                        var at = _time.GetUtcNow();
                        session.AddEvent(TelemetrySessionEvent.Simple(
                            TelemetrySessionEventType.SampleGap, at, "本轮采集失败"));
                        sample = new TelemetrySample(++_sequence, at, 0, []);
                    }

                    lock (_gate)
                    {
                        session.AddSample(sample);
                        _latestSample = sample;
                        UpdateLiveSnapshotLocked(session, sample);
                    }

                    NotifySubscribers(sample);
                    if (writing is { IsCompleted: true })
                    {
                        LastError = await writing.ConfigureAwait(false);
                        writing = null;
                    }
                    // 最多一批在写。数据库繁忙时继续采样，空闲后下一次提交会覆盖未写入的后缀。
                    writing ??= checkpoints?.TryStart(session);
                    if (session.Samples.Count >= _maxSamples) break;
                    // 慢读取或首帧交接耗时超过周期，先消费积压的一拍。避免刚发布就立即补采，
                    // 两个相邻点几乎同时产生，使后续统计高估这个时刻的权重。
                    if (Stopwatch.GetElapsedTime(round) >= interval && !await timer.WaitForNextTickAsync(ct))
                        break;
                    if (!await timer.WaitForNextTickAsync(ct)) break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception error)
            {
                status = RecordingStatus.Failed;
                ExceptionLogWriter.Write(error, "Telemetry/recorder loop");
                LastError = "录制意外中断，已尝试保留现有采样。";
            }

            // 先记录实际结束时刻。终写入不能越过仍在提交的检查点，租约一直保留至最终保存后。
            var finalized = session with { Status = status, CompletedAtUtc = _time.GetUtcNow() };
            if (writing != null) await writing.ConfigureAwait(false);
            try
            {
                finalized = finalized with { Summary = TelemetrySessionAnalyzer.Analyze(finalized) };
            }
            catch (Exception error)
            {
                ExceptionLogWriter.Write(error, "Telemetry/recorder analysis");
                finalized = finalized with { Status = RecordingStatus.Failed };
                LastError = "统计计算失败，已尝试保留原始采样。";
            }

            try
            {
                LastSavedPath = _store?.Save(finalized);
                if (finalized.Status == RecordingStatus.Completed)
                    LastError = journal?.Warning;
            }
            catch (Exception error)
            {
                LastError = "录制保存失败，请检查可用空间和数据目录权限。";
                ExceptionLogWriter.Write(error, "Telemetry/session save");
            }

            lock (_gate)
            {
                _session = finalized;
                _loopCts = null;
                _loopTask = null;
                if (_liveSnapshot is not null)
                    _liveSnapshot = _liveSnapshot with { Status = finalized.Status };
            }
            loopCts.Dispose();
            return finalized;
        }

        // 只有采样线程追加。每批仅复制新增的引用和少量来源状态，历史节点在不可变快照之间共享。
        private sealed class CheckpointBuffer(IRecordingJournal journal)
        {
            private readonly ImmutableList<TelemetrySample>.Builder _samples = ImmutableList.CreateBuilder<TelemetrySample>();
            private readonly ImmutableList<TelemetrySessionEvent>.Builder _events = ImmutableList.CreateBuilder<TelemetrySessionEvent>();
            private long _last = Stopwatch.GetTimestamp();

            public Task<string?>? TryStart(TelemetryRecordingSession current)
            {
                if (_samples.Count != 0 && _samples.Count / 8 == current.Samples.Count / 8 &&
                    Stopwatch.GetElapsedTime(_last) < TimeSpan.FromSeconds(5)) return null;
                while (_samples.Count < current.Samples.Count) _samples.Add(current.Samples[_samples.Count]);
                while (_events.Count < current.Events.Count) _events.Add(current.Events[_events.Count]);
                var snapshot = current with
                {
                    Samples = _samples.ToImmutable(), Events = _events.ToImmutable(),
                    InitialSources = current.InitialSources.ToImmutableArray(),
                    LatestSources = current.LatestSources.ToImmutableArray()
                };
                _last = Stopwatch.GetTimestamp();
                return Task.Run(() => Write(snapshot));
            }

            private string? Write(TelemetryRecordingSession snapshot)
            {
                try { journal.Checkpoint(snapshot); return null; }
                catch (Exception error)
                {
                    ExceptionLogWriter.Write(error, "Telemetry/checkpoint");
                    return "本批检查点失败，仍在采集，下次写入时重试。";
                }
            }
        }

        private IDisposable? OpenJournal(IRecordingJournal? journal, string id)
        {
            try
            {
                var lease = journal?.Acquire(id);
                LastError = journal?.Warning;
                return lease;
            }
            catch (Exception error)
            {
                ExceptionLogWriter.Write(error, "Telemetry/lease");
                LastError = "无法启动检查点，当前录制仅在停止时保存。";
                return null;
            }
        }

        private void NotifySubscribers(TelemetrySample sample)
        {
            var subscribers = SampleCaptured;
            if (subscribers is null) return;
            foreach (Action<TelemetrySample> subscriber in subscribers.GetInvocationList())
            {
                try { subscriber(sample); }
                catch (Exception error) { ExceptionLogWriter.Write(error, "Telemetry/recorder listener"); }
            }
        }

        // ---- 内部：单次捕获（internal 供确定性测试直接驱动，§42） ----

        public async Task<TelemetrySample> CaptureOnceAsync(
            TelemetryRecordingSession session,
            CancellationToken cancellationToken)
        {
            var startedAt = Stopwatch.GetTimestamp();
            var snapshot = _sequence == 0
                ? await _hub.ReadInitialFrameAsync(cancellationToken).ConfigureAwait(false)
                : await _hub.ReadAsync(cancellationToken).ConfigureAwait(false);
            var completedAt = _time.GetUtcNow();

            var sequence = Interlocked.Increment(ref _sequence);
            var sample = new TelemetrySample(
                sequence,
                completedAt,
                (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds,
                snapshot.CanonicalReadings);

            RecordSourceEvents(session, snapshot.Sources, completedAt);
            RecordMetricSourceEvents(session, snapshot.CanonicalReadings, completedAt);
            session.SetLatestSources(snapshot.Sources);

            if (snapshot.CanonicalReadings.Count == 0)
            {
                session.AddEvent(TelemetrySessionEvent.Simple(
                    TelemetrySessionEventType.SampleGap,
                    completedAt,
                    "no canonical data this round"));
            }
            else
            {
                session.SetInitialSources(snapshot.Sources);
            }

            return sample;
        }

        private void UpdateLiveSnapshotLocked(
            TelemetryRecordingSession session,
            TelemetrySample sample)
        {
            foreach (var reading in sample.Readings)
            {
                var key = (reading.Device.Kind, reading.Device.DeviceKey, reading.MetricKey.Value, reading.Unit);
                if (!_liveMetrics.TryGetValue(key, out var accumulator))
                {
                    var label = TelemetryLiveMetricLabel.For(reading);
                    if (_liveMetrics.Values.Any(m => m.Label == label))
                        label += $" · {reading.Device.DeviceKey}";
                    accumulator = new LiveMetricAccumulator(label, reading.Unit);
                    _liveMetrics.Add(key, accumulator);
                }

                accumulator.Add(reading.Value, sample.CapturedAtUtc);
            }

            _liveSnapshot = new TelemetryRecordingSnapshot(
                session.Id,
                session.StartedAtUtc,
                session.RequestedIntervalMs,
                session.Status,
                session.Samples.Count,
                sample.CapturedAtUtc,
                sample.Readings.ToImmutableArray(),
                _liveMetrics.Values.Select(m => m.ToSnapshot()).ToImmutableArray(),
                GetSnapshotSources(session));
        }

        private static ImmutableArray<TelemetrySourceReport> GetSnapshotSources(
            TelemetryRecordingSession session) =>
            (session.LatestSources.Count > 0
                ? session.LatestSources
                : session.InitialSources)
            .ToImmutableArray();

        private sealed class LiveMetricAccumulator
        {
            private double _sum;

            public string Label { get; }

            public LiveMetricAccumulator(string label, TelemetryUnit unit)
            {
                Label = label;
                Unit = unit;
                Minimum = double.PositiveInfinity;
                Maximum = double.NegativeInfinity;
            }

            public TelemetryUnit Unit { get; }
            public double Current { get; private set; }
            public double Minimum { get; private set; }
            public double Maximum { get; private set; }
            public int Count { get; private set; }
            public DateTimeOffset LastAtUtc { get; private set; }

            public void Add(double value, DateTimeOffset atUtc)
            {
                Current = value;
                Minimum = Math.Min(Minimum, value);
                Maximum = Math.Max(Maximum, value);
                _sum += value;
                Count++;
                LastAtUtc = atUtc;
            }

            public TelemetryLiveMetricSnapshot ToSnapshot() =>
                new(Label, Unit, Current, Minimum, Maximum, _sum / Count, Count, LastAtUtc);
        }

        private void RecordSourceEvents(
            TelemetryRecordingSession session,
            IReadOnlyList<TelemetrySourceReport> reports,
            DateTimeOffset at)
        {
            foreach (var report in reports)
            {
                if (!_lastSourceStatus.TryGetValue(report.Source, out var previous))
                {
                    _lastSourceStatus[report.Source] = report.Status;
                    continue;
                }

                if (previous != report.Status)
                {
                    var type = report.Status == TelemetrySourceStatus.Unavailable
                        ? TelemetrySessionEventType.SourceUnavailable
                        : TelemetrySessionEventType.SourceStateChanged;
                    session.AddEvent(new TelemetrySessionEvent(
                        type,
                        at,
                        report.Source.ToString(),
                        null,
                        null,
                        previous.ToString(),
                        report.Status.ToString(),
                        report.Message));
                    _lastSourceStatus[report.Source] = report.Status;
                }
            }
        }

        private void RecordMetricSourceEvents(
            TelemetryRecordingSession session,
            IReadOnlyList<TelemetryReading> readings,
            DateTimeOffset at)
        {
            foreach (var reading in readings)
            {
                var key = (reading.Device.Kind, reading.Device.DeviceKey, reading.MetricKey.Value);
                if (!_lastMetricSource.TryGetValue(key, out var previous))
                {
                    _lastMetricSource[key] = reading.Source;
                    continue;
                }

                if (previous != reading.Source)
                {
                    session.AddEvent(new TelemetrySessionEvent(
                        TelemetrySessionEventType.MetricSourceChanged,
                        at,
                        reading.Source.ToString(),
                        reading.MetricKey.Value,
                        reading.Device.DeviceKey,
                        previous.ToString(),
                        reading.Source.ToString(),
                        reading.Device.DisplayName + " · " + reading.MetricKey.Value));
                    _lastMetricSource[key] = reading.Source;
                }
            }
        }
    }
}

