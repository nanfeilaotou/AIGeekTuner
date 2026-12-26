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

    public async Task<SessionAnalysisRun> AnalyzeAsync(DiagnosticEvidenceContext context, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stop.CancelAfter(_deadline);
        var ct = stop.Token;
        string? job = null;
        var terminal = false;
        var model = "本机队列";
        SessionAnalysisRun Failure(string message) =>
            new(false, null, message, [], job == null ? 0 : 1, sw.Elapsed, model, false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var projection = EvidenceProjection.From(context);
            using var request = new HttpRequestMessage(HttpMethod.Post, _client.BaseAddress)
            {
                Content = new StringContent(projection.Payload, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            using var accepted = await _client.SendAsync(request, ct).ConfigureAwait(false);
            accepted.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var status = body.RootElement;
            var id = status.GetProperty("id").GetString();
            if (!Guid.TryParseExact(id, "N", out _)) return Failure("本机服务返回了无效任务编号。");
            job = id;
            var path = $"/v1/diagnoses/{job}";
            var state = status.GetProperty("state").GetString();
            var delay = 80;
            while (state is "queued" or "running")
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
                delay = Math.Min(delay * 2, 800);
                using var current = await GetAsync(path, ct).ConfigureAwait(false);
                if (current.RootElement.GetProperty("id").GetString() != job)
                    return Failure("任务状态与提交编号不一致。");
                state = current.RootElement.GetProperty("state").GetString();
            }
            terminal = state is "succeeded" or "failed" or "cancelled" or "timed_out";
            if (state != "succeeded")
                return Failure(state switch
                {
                    "cancelled" => "本机任务已取消。",
                    "timed_out" => "本机模型推理超时。",
                    _ => "本机任务失败，请检查 Ollama 模型和响应格式。"
                });

            using var result = await GetAsync(path + "/result", ct).ConfigureAwait(false);
            var root = result.RootElement;
            if (root.GetProperty("id").GetString() != job) return Failure("任务结果与提交编号不一致。");
            var repaired = root.GetProperty("repair_used").GetBoolean();
            var label = root.GetProperty("model").GetString();
            if (label is not { Length: > 0 and <= 96 } || label.Any(char.IsControl))
                return Failure("服务模型标识无效。");
            model = "本机服务 · " + label;
            // 不信任服务侧的校验结果。先验证本次别名集合，再恢复本地引用，最后由 VM 执行 SafetyGuard。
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Failure("本机服务等待超时，已请求取消。"); }
        catch (HttpRequestException error)
        {
            return Failure(error.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "本机服务认证失败，请重新启动配套脚本。",
                HttpStatusCode.TooManyRequests => "本机队列已满，请稍后重试。",
                HttpStatusCode.Conflict => "服务模式不匹配，示例需要回放服务，普通录制需要 Ollama 模式。",
                _ => "本机服务不可用。可关闭队列选项，手动选择原有分析路径。"
            });
        }
        catch (Exception error) when (error is ArgumentException or JsonException or KeyNotFoundException
                                       or InvalidOperationException or SessionAnalysisParseException)
        {
            ExceptionLogWriter.Write(error, "Queue/response rejected");
            return Failure("本机服务数据格式或证据引用不符合约定。");
        }
        finally
        {
            if (job != null && !terminal)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    using var _ = await _client.PostAsync($"/v1/diagnoses/{job}/cancel", null, cleanup.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception error) { ExceptionLogWriter.Write(error, "Queue/cancel"); }
            }
        }
    }

    private async Task<JsonDocument> GetAsync(string path, CancellationToken ct)
    {
        using var response = await _client.GetAsync(path, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    public void Dispose() => _client.Dispose();
}
