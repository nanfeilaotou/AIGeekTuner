using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Diagnostics;

namespace AIGeekTuner.Services.SessionAnalysis;

/// <summary>反向映射只保留在桌面端。设备名、原生 ID、日志、事件正文和绝对时间不进入 HTTP。</summary>
internal sealed record EvidenceProjection(string Payload, IReadOnlyDictionary<string, string> Aliases)
{
    internal static EvidenceProjection From(DiagnosticEvidenceContext context)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var devices = new Dictionary<string, string>(StringComparer.Ordinal);
        string Alias(string prefix, int i, string id)
        {
            var key = prefix + (i + 1);
            aliases.Add(key, id);
            return key;
        }
        string Device(string device)
        {
            if (!devices.TryGetValue(device, out var id))
                devices.Add(device, id = $"d{devices.Count + 1}");
            return id;
        }
        static string Metric(string key) => TelemetryMetricCatalog.All.Any(k => k.Value == key)
            ? key : throw new ArgumentException("非标准指标。");

        var t = context.Telemetry;
        long Offset(DateTimeOffset at) => (long)(at - t.Metadata.StartedAtUtc).TotalMilliseconds;
        static string? Source(string value) =>
            Enum.TryParse<TelemetrySourceKind>(value, out var kind) && Enum.IsDefined(kind) ? kind.ToString() : null;
        if (t.Metadata.SessionId != context.Metadata.SessionId || t.Statistics.Count > 128 ||
            t.Events.Count > 20 || context.WindowsIncidents?.Incidents.Count > 20)
            throw new ArgumentException("会话证据范围无效。");

        var selected = t.Metadata.Selection;
        var anchorId = selected?.AnchorId == null ? null :
            context.WindowsIncidents?.Incidents.Select((item, index) => new { item, index })
                .Where(row => row.item.EvidenceId == selected.AnchorId && row.item.OccurredAtUtc == selected.AnchorUtc)
                .Select(row => $"i{row.index + 1}").SingleOrDefault()
            ?? throw new ArgumentException("选定的事件不在提交集合中。");
        static object Part(Telemetry.Recording.WindowStatistics s) => new
        {
            frames = s.Frames, valid = s.Valid, average = s.Average, peak = s.Peak, p95 = s.P95
        };
        var payload = JsonSerializer.Serialize(new
        {
            version = 1, demo = OfflineCase.IsDemo(t.Metadata.SessionId),
            frames = t.Metadata.SampleCount, interval_ms = t.Metadata.IntervalMs,
            selection = selected == null ? null : new
            {
                device = Device(selected.DeviceKey), metric = Metric(selected.MetricKey),
                unit = Enum.Parse<TelemetryUnit>(selected.Unit).ToString(),
                sources = selected.Sources.Select(s => s.ToString()),
                last_ms = Offset(selected.UntilUtc.AddTicks(-1)),
                anchor_ms = selected.AnchorUtc is { } anchor ? (long?)Offset(anchor) : null,
                anchor_id = anchorId,
                before_first = selected.BeforeFirstObservation,
                parts = selected.Parts is { } parts ? new
                {
                    before = Part(parts.Before), at = Part(parts.At), after = Part(parts.After)
                } : null,
                cut_start = selected.CutStart, cut_end = selected.CutEnd
            },
            query_status = context.WindowsIncidents?.QueryStatus.ToString() ?? "NotCaptured",
            statistics = t.Statistics.Select((s, i) => new
            {
                id = Alias("s", i, s.EvidenceId), device = Device(s.DeviceKey), metric = Metric(s.MetricKey),
                unit = Enum.Parse<TelemetryUnit>(s.Unit).ToString(), samples = s.Samples,
                coverage = s.CoveragePercent, minimum = s.Min, average = s.Avg, maximum = s.Max, p95 = s.P95
            }),
            changes = t.Events.Select((e, i) => new
            {
                id = Alias("e", i, e.EvidenceId),
                offset_ms = Offset(e.TimestampUtc),
                kind = Enum.Parse<Models.Sessions.TelemetrySessionEventType>(e.Type).ToString(),
                metric = string.IsNullOrEmpty(e.MetricKey) ? null : Metric(e.MetricKey),
                device = string.IsNullOrEmpty(e.DeviceKey) ? null : Device(e.DeviceKey),
                prev_source = e.Type == "MetricSourceChanged" ? Source(e.From) : null,
                source = Source(e.Source),
                gap = e.Gap == null ? null : new
                {
                    level = e.Gap.Kind.ToString(), frames = e.Gap.MissingFrames,
                    last_ms = Offset(e.Gap.LastMissingUtc),
                    resumed_ms = e.Gap.ResumedUtc is { } at ? (long?)Offset(at) : null,
                    cut_left = e.Gap.CutLeft, cut_right = e.Gap.CutRight,
                    signals = e.Gap.Signals.Select(s => new
                    {
                        metric = Metric(s.Metric), unit = s.Unit.ToString(),
                        before = s.PreviousSource?.ToString(), after = s.ResumedSource?.ToString()
                    })
                }
            }),
            incidents = (context.WindowsIncidents?.Incidents ?? []).Select((e, i) => new
            {
                id = Alias("i", i, e.EvidenceId), offset_ms = Offset(e.OccurredAtUtc),
                category = e.Category.ToString(), severity = e.Severity.ToString(), event_id = e.EventId
            })
        });
        if (Encoding.UTF8.GetByteCount(payload) > 64 * 1024 || aliases.Values.Distinct().Count() != aliases.Count)
            throw new ArgumentException("证据过长或编号不唯一。");
        return new(payload, aliases);
    }
}

internal sealed class QueueAnalysisService : ISessionAnalysisService, IDisposable
{
    private readonly HttpClient _client;
    private readonly TimeSpan _deadline;
    private static readonly JsonSerializerOptions ContextOptions = new() { Converters = { new JsonStringEnumConverter() } };

    internal QueueAnalysisService(int port, string token, HttpMessageHandler? handler = null, TimeSpan? deadline = null)
    {
        _client = new HttpClient(handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false
        })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/v1/diagnoses"),
            MaxResponseContentBufferSize = 256 * 1024,
            Timeout = Timeout.InfiniteTimeSpan
        };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        _deadline = deadline ?? TimeSpan.FromSeconds(120);
    }

    internal static QueueAnalysisService? FromLaunch()
    {
        var token = Environment.GetEnvironmentVariable("AIGEEKTUNER_SERVICE_TOKEN");
        var configured = Environment.GetEnvironmentVariable("AIGEEKTUNER_SERVICE_PORT");
        if (token is not { Length: >= 32 and <= 128 } ||
            token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
            !int.TryParse(configured, out var port) || port is < 1024 or > 65535) return null;
        return new(port, token);
    }

    public Task<SessionAnalysisRun> AnalyzeAsync(DiagnosticEvidenceContext context, CancellationToken cancellationToken) =>
        AnalyzeAsync(context, cancellationToken, null);

    internal async Task<SessionAnalysisRun> AnalyzeAsync(DiagnosticEvidenceContext context, CancellationToken cancellationToken,
        IProgress<string>? progress)
    {
        var sw = Stopwatch.StartNew();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stop.CancelAfter(_deadline);
        var ct = stop.Token;
        // 每次显式分析都有独立的键。仅同一次分析、同一份序列化输入可以找回接单结果。
        var key = Guid.NewGuid().ToString("N");
        int attempts = 0;
        string? job = null, state = null;
        bool terminal = false;
        var model = "本机队列";
        SessionAnalysisRun Failure(string message) => new(false, null, message, [], attempts, sw.Elapsed, model, false);

        async Task<string> CleanupAsync()
        {
            if (terminal) return state == "succeeded" ? "任务已完成，未采用结果。" : "任务已结束。";
            if (attempts == 0) return "尚未提交。";
            return await CancelAsync(job, key).ConfigureAwait(false);
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var projection = EvidenceProjection.From(context);
            Status accepted;
            try
            {
                progress?.Report("正在提交");
                attempts++;
                accepted = await SubmitAsync(projection.Payload, key, false, ct).ConfigureAwait(false);
            }
            catch (Exception error) when (!ct.IsCancellationRequested && CanRecover(error))
            {
                progress?.Report("响应中断，正在找回原任务");
                await Task.Delay(100, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                attempts++;
                accepted = await SubmitAsync(projection.Payload, key, true, ct).ConfigureAwait(false);
            }

            job = accepted.Id;
            var path = $"/v1/diagnoses/{job}";
            var status = accepted;
            var delay = 80;
            while (status.State is "queued" or "running")
            {
                if (state != status.State) progress?.Report(status.State == "queued" ? "等待执行（最多 20 秒）" : "服务正在处理");
                state = status.State;
                await Task.Delay(delay, ct).ConfigureAwait(false);
                delay = Math.Min(delay * 2, 800);
                using var current = await GetAsync(path, ct).ConfigureAwait(false);
                status = ParseStatus(current.RootElement);
                if (status.Id != job) throw new JsonException("任务编号不一致。");
            }

            state = status.State;
            terminal = state is "succeeded" or "failed" or "cancelled" or "timed_out";
            if (!terminal) throw new JsonException("未知任务状态。");
            if (state != "succeeded") return Failure(Describe(status));

            progress?.Report("正在取回并校验证据");
            using var result = await GetAsync(path + "/result", ct).ConfigureAwait(false);
            var root = result.RootElement;
            if (root.GetProperty("id").GetString() != job) return Failure("任务结果与提交编号不一致。");
            var repaired = root.GetProperty("repair_used").GetBoolean();
            var label = root.GetProperty("model").GetString();
            if (label is not { Length: > 0 and <= 96 } || label.Any(char.IsControl))
                return Failure("服务模型标识无效。");
            model = "本机服务 · " + label;
            var parsed = new SessionAnalysisJsonParser().Parse(
                root.GetProperty("result").GetRawText(), projection.Aliases.Keys.ToArray());
            var findings = parsed.Findings.Select(f => f with
            {
                EvidenceIds = f.EvidenceIds.Select(alias => projection.Aliases[alias]).ToArray()
            }).ToArray();
            ct.ThrowIfCancellationRequested();
            return new(true, parsed with { Findings = findings }, null, [], repaired ? 2 : 1, sw.Elapsed, model,
                repaired, JsonSerializer.Serialize(context, ContextOptions), "local-queue", "本机分析队列");
        }
        catch (OperationCanceledException)
        {
            var outcome = await CleanupAsync().ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
                throw new QueueCancelledException(outcome, cancellationToken);
            return Failure((stop.IsCancellationRequested ? "本机服务总等待超时。" : "等待接单响应超时。") + outcome);
        }
        catch (ServiceError error)
        {
            var message = error.Status switch
            {
                HttpStatusCode.Unauthorized => "本机服务认证失败，请重新启动配套脚本。",
                HttpStatusCode.TooManyRequests => "本机队列已满，请稍后重试。",
                HttpStatusCode.Conflict when error.Code == "idempotency_conflict" => "本次请求键已绑定不同的证据内容。",
                HttpStatusCode.Conflict when error.Code == "mode_mismatch" => "服务模式不匹配，示例需要回放服务，普通录制需要 Ollama 模式。",
                HttpStatusCode.Conflict => "任务当前状态与操作冲突。",
                HttpStatusCode.NotFound when job == null => "无法确认是否接单。原任务未找到、已清理或服务已重启，未重新创建。",
                HttpStatusCode.NotFound => "任务已过期、被清理或服务已重启。",
                HttpStatusCode.UnprocessableEntity => "服务拒绝了本次证据格式。",
                _ => "本机服务未能处理请求。"
            };
            if (job != null && !terminal && error.Status != HttpStatusCode.NotFound)
                message += await CleanupAsync().ConfigureAwait(false);
            else if (job == null && attempts > 1 && error.Status != HttpStatusCode.NotFound)
                message += "无法确认首次是否接单，找回请求没有新建任务。";
            return Failure(message);
        }
        catch (HttpRequestException)
        {
            if (job == null && attempts <= 1) return Failure("本机服务连接中断，无法确认是否接单。未自动切换模型。");
            return Failure("本机服务连接中断。" + await CleanupAsync().ConfigureAwait(false));
        }
        catch (Exception error) when (error is ArgumentException or JsonException or KeyNotFoundException
                                       or InvalidOperationException or SessionAnalysisParseException)
        {
            ExceptionLogWriter.Write(error, "Queue/response rejected");
            var info = attempts == 0 ? "" : await CleanupAsync().ConfigureAwait(false);
            return Failure("本机服务数据格式或证据引用不符合约定。" + info);
        }
    }

    private sealed record Status(string Id, string State, string? Error);

    private sealed class ServiceError(HttpStatusCode status, string? code) : Exception
    {
        public HttpStatusCode Status { get; } = status;
        public string? Code { get; } = code;
    }

    private static bool CanRecover(Exception error) => error is OperationCanceledException
        or HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded or HttpRequestError.ConnectionError };

    private async Task<Status> SubmitAsync(string payload, string key, bool retryOnly, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        using var request = new HttpRequestMessage(HttpMethod.Post, _client.BaseAddress)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Idempotency-Key", key);
        if (retryOnly) request.Headers.Add("X-Retry-Only", "1");
        using var response = await _client.SendAsync(request, deadline.Token).ConfigureAwait(false);
        using var body = await ReadAsync(response, deadline.Token).ConfigureAwait(false);
        return ParseStatus(body.RootElement);
    }

    private static Status ParseStatus(JsonElement json)
    {
        var id = json.GetProperty("id").GetString();
        if (!Guid.TryParseExact(id, "N", out _)) throw new JsonException("无效任务编号。");
        return new(id, json.GetProperty("state").GetString() ?? "",
            json.TryGetProperty("error", out var error) ? error.GetString() : null);
    }

    private static string Describe(Status status) => status.State switch
    {
        "cancelled" when status.Error == "cancelled_queued" => "队列已确认取消，任务未开始执行。",
        "cancelled" => "队列已确认取消，底层模型仍可能在执行。",
        "timed_out" when status.Error == "queue_timeout" => "排队超时，未启动推理。",
        "timed_out" => "模型推理超时，底层计算可能仍在执行。",
        "succeeded" => "任务已完成，取消未生效，结果未采用。",
        "failed" when status.Error == "invalid_model_output" => "模型响应格式或引用无效。",
        "failed" when status.Error == "ollama_unavailable" => "本机模型不可用。",
        "failed" => "本机任务执行失败。",
        _ => "已请求取消，服务尚未确认。"
    };

    private async Task<string> CancelAsync(string? id, string key)
    {
        // 不能用已取消的用户令牌做清理。两个入口都不会创建任务，独立预算最多两秒。
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var path = id == null ? "/v1/submissions/cancel" : $"/v1/diagnoses/{id}/cancel";
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (id == null) request.Headers.Add("Idempotency-Key", key);
        try
        {
            using var response = await _client.SendAsync(request, cleanup.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return id == null ? "无法确认是否接单或取消，未找到该请求。" : "任务已过期、被清理或服务已重启，无法确认取消。";
            using var body = await ReadAsync(response, cleanup.Token).ConfigureAwait(false);
            var status = ParseStatus(body.RootElement);
            if (id != null && id != status.Id) throw new JsonException("取消响应编号不一致。");
            return Describe(status);
        }
        catch (Exception error)
        {
            ExceptionLogWriter.Write(error, "Queue/cancel");
            return id == null ? "无法确认是否接单，取消请求也未得到确认。" : "已请求取消，但未得到确认。";
        }
    }

    private async Task<JsonDocument> GetAsync(string path, CancellationToken ct)
    {
        using var response = await _client.GetAsync(path, ct).ConfigureAwait(false);
        return await ReadAsync(response, ct).ConfigureAwait(false);
    }

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return JsonDocument.Parse(text);
        string? code = null;
        try
        {
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String) code = error.GetString();
        }
        catch (JsonException) { }
        throw new ServiceError(response.StatusCode, code);
    }

    public void Dispose() => _client.Dispose();
}

internal sealed class QueueCancelledException(string outcome, CancellationToken token)
    : OperationCanceledException(outcome, token);
