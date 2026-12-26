using System.Net;
using System.Net.Http;
using System.Text.Json;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Telemetry.Recording;
using static AIGeekTuner.Tests.Services.Storage.Timeline.SessionDatabaseTests;

namespace AIGeekTuner.Tests.Services.SessionAnalysis;

public sealed class QueueAnalysisTests
{
    private const string Id = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static DiagnosticEvidenceContext Context()
    {
        var original = Evidence();
        var changed = original with
        {
            Incidents = [original.Incidents[0] with
            {
                Summary = "private-summary", ProviderName = "private-provider", Details = "private-details"
            }]
        };
        return DiagnosticEvidenceContextBuilder.Build(TelemetrySessionAnalyzer.BuildAnalysisContext(Example()), changed);
    }

    [Fact]
    public void Projection_UsesOnlyAliasesMetricsAndRelativeTimes()
    {
        var projection = EvidenceProjection.From(Context());
        Assert.DoesNotContain("private", projection.Payload);
        Assert.DoesNotContain("ssd-A", projection.Payload);
        Assert.DoesNotContain("incident:", projection.Payload);
        Assert.DoesNotContain("2026-", projection.Payload);
        Assert.Equal("incident:0001", projection.Aliases["i1"]);
        Assert.Contains("stat:storage:ssd-A:storage.temperature", projection.Aliases.Values);
        using var json = JsonDocument.Parse(projection.Payload);
        Assert.Equal(3000, json.RootElement.GetProperty("incidents")[0].GetProperty("offset_ms").GetInt32());
    }

    [Theory]
    [InlineData("i1", true)]
    [InlineData("i2", false)]
    [InlineData("incident:0001", false)]
    public async Task UsesOnlySubmissionAliasesAndRestoresLocalReferences(string alias, bool valid)
    {
        var handler = new Handler(request => request.Method == HttpMethod.Post
            ? new { id = Id, state = "succeeded" }
            : new
            {
                id = Id, model = "fixture", repair_used = false,
                result = new
                {
                    summary = "示例", overallAssessment = "Attention", confidence = 0.6,
                    findings = new[] { new { title = "观察", category = "Stability", assessment = "复核",
                        explanation = "时间接近", evidenceIds = new[] { alias } } },
                    recommendations = Array.Empty<string>(), uncertainties = Array.Empty<string>(),
                    spokenSummary = "请核对时间。"
                }
            });
        using var client = new QueueAnalysisService(18000, "test-only", handler);
        var run = await client.AnalyzeAsync(Context(), default);
        Assert.Equal(valid, run.Success);
        if (valid) Assert.Equal("incident:0001", Assert.Single(Assert.Single(run.Result!.Findings).EvidenceIds));
        Assert.Equal(2, handler.Paths.Count);
    }

    [Fact]
    public async Task Cancel_WaitsForRemoteCleanupWithSeparateTimeout()
    {
        var handler = new Handler(_ => new { id = Id, state = "queued" });
        using var client = new QueueAnalysisService(18000, "test-only", handler);
        using var cancel = new CancellationTokenSource();
        var pending = client.AnalyzeAsync(Context(), cancel.Token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.EndsWith("/cancel", handler.Paths[^1]);
    }

    [Fact]
    public async Task MismatchedJob_DoesNotReadForeignResults()
    {
        var handler = new Handler(request => new
        {
            id = request.Method == HttpMethod.Get ? "another" : Id,
            state = request.Method == HttpMethod.Get ? "succeeded" : "running"
        });
        using var client = new QueueAnalysisService(18000, "test-only", handler);
        Assert.False((await client.AnalyzeAsync(Context(), default)).Success);
        Assert.DoesNotContain(handler.Paths, path => path.Contains("result") || path.Contains("another"));
    }

    [Fact]
    public async Task Offline_NoSilentFallbackOrRetry()
    {
        var handler = new Handler(_ => throw new HttpRequestException("secret-response"));
        using var client = new QueueAnalysisService(18000, "test-only", handler);
        var run = await client.AnalyzeAsync(Context(), default);
        Assert.False(run.Success);
        Assert.DoesNotContain("secret-response", run.ErrorMessage);
        Assert.Single(handler.Paths);
    }

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => send(request, token);
    }

    private static Task<HttpResponseMessage> Reply(object data, int code = 200) =>
        Task.FromResult(new HttpResponseMessage((HttpStatusCode)code)
        {
            Content = new StringContent(JsonSerializer.Serialize(data))
        });

    [Fact]
    public async Task OnlyOneTransportRecovery_ReusesExactBodyAndKey_ButNewClickIsIndependent()
    {
        List<(string Key, string Body, bool Retry)> received = [];
        var http = new Transport(async (r, ct) =>
        {
            Assert.Equal("/v1/diagnoses", r.RequestUri!.AbsolutePath);
            received.Add((r.Headers.GetValues("Idempotency-Key").Single(),
                await r.Content!.ReadAsStringAsync(ct), r.Headers.Contains("X-Retry-Only")));
            if (received.Count % 2 == 1) throw new HttpRequestException(HttpRequestError.ResponseEnded, "lost 202");
            return await Reply(new { id = Id, state = "failed", error = "invalid_model_output" }, 202);
        });
        using var client = new QueueAnalysisService(18000, "test-only", http);
        var context = Context();
        foreach (var _ in Enumerable.Range(0, 2))
        {
            var result = await client.AnalyzeAsync(context, default);
            Assert.False(result.Success);
            Assert.Equal(2, result.RequestCount);
            Assert.Contains("引用无效", result.ErrorMessage);
        }
        Assert.Equal(4, received.Count);
        Assert.Equal([false, true, false, true], received.Select(s => s.Retry));
        Assert.Equal(received[0].Key, received[1].Key);
        Assert.Equal(received[2].Key, received[3].Key);
        Assert.NotEqual(received[0].Key, received[2].Key);
        Assert.Single(received.Select(s => s.Body).Distinct());
    }

    [Theory]
    [InlineData(409, "mode_mismatch", "模式不匹配")]
    [InlineData(409, "idempotency_conflict", "不同的证据")]
    [InlineData(409, "result_unavailable", "状态")]
    [InlineData(401, "unauthorized", "认证失败")]
    [InlineData(429, "queue_full", "队列已满")]
    [InlineData(422, "invalid_request", "格式")]
    public async Task RejectsOnceWithoutRetriesOrEcho(int code, string error, string expected)
    {
        var calls = 0;
        var http = new Transport((r, _) =>
        {
            calls++;
            return Reply(new { error, private_name = "hidden" }, code);
        });
        using var client = new QueueAnalysisService(18000, "test-only", http);
        var result = await client.AnalyzeAsync(Context(), default);
        Assert.Contains(expected, result.ErrorMessage);
        Assert.DoesNotContain("hidden", result.ErrorMessage);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(200, "succeeded", "取消未生效")]
    [InlineData(200, "cancelled", "仍可能在执行")]
    [InlineData(200, "queued", "尚未确认")]
    [InlineData(404, "", "过期")]
    [InlineData(500, "", "未得到确认")]
    public async Task CancelResponse_CanRaceCompletionOrCleanup(int code, string state, string expected)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = 0;
        var http = new Transport((request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/cancel"))
            {
                Assert.False(ct.IsCancellationRequested);
                Assert.Equal("/v1/diagnoses/" + Id + "/cancel", request.RequestUri.AbsolutePath);
                return Reply(new { id = Id, state, error = "private-message" }, code);
            }
            if (request.Method == HttpMethod.Post) posts++;
            started.TrySetResult();
            return Reply(new { id = Id, state = "running" });
        });
        using var client = new QueueAnalysisService(18000, "test-only", http);
        using var cancel = new CancellationTokenSource();
        var pending = client.AnalyzeAsync(Context(), cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await cancel.CancelAsync();
        var result = await Assert.ThrowsAsync<QueueCancelledException>(() => pending);
        Assert.Contains(expected, result.Message);
        Assert.DoesNotContain("private-message", result.Message);
        Assert.Equal(1, posts);
    }

    [Theory]
    [InlineData(true, "确认取消")]
    [InlineData(false, "无法确认是否接单")]
    public async Task CancelBeforeId_UsesOnlyNonCreatingEndpoint(bool known, string expected)
    {
        var submit = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var http = new Transport(async (r, ct) =>
        {
            var key = r.Headers.GetValues("Idempotency-Key").Single();
            if (++calls == 1)
            {
                submit.SetResult(key);
                await Task.Delay(Timeout.Infinite, ct);
            }
            Assert.Equal("/v1/submissions/cancel", r.RequestUri!.AbsolutePath);
            Assert.Equal(await submit.Task, key);
            Assert.Null(r.Content);
            return await Reply(new { id = Id, state = "cancelled", error = "cancelled_queued" }, known ? 200 : 404);
        });
        using var client = new QueueAnalysisService(18000, "test-only", http);
        using var stop = new CancellationTokenSource();
        var pending = client.AnalyzeAsync(Context(), stop.Token);
        await submit.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await stop.CancelAsync();
        var cancelled = await Assert.ThrowsAsync<QueueCancelledException>(() => pending);
        Assert.Contains(expected, cancelled.Message);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task RejectedRecovery_DoesNotAssumeTheFirstSubmissionFailedOrCancelAForeignKey()
    {
        var calls = 0;
        var http = new Transport((request, _) =>
        {
            Assert.Equal("/v1/diagnoses", request.RequestUri!.AbsolutePath);
            if (++calls == 1) throw new HttpRequestException(HttpRequestError.ResponseEnded);
            Assert.True(request.Headers.Contains("X-Retry-Only"));
            return Reply(new { error = "idempotency_conflict" }, 409);
        });
        using var client = new QueueAnalysisService(18000, "test-only", http);
        var result = await client.AnalyzeAsync(Context(), default);
        Assert.Equal(2, calls);
        Assert.Contains("不同的证据", result.ErrorMessage);
        Assert.Contains("无法确认首次是否接单", result.ErrorMessage);
        Assert.DoesNotContain("确认取消", result.ErrorMessage);
    }

    [Fact]
    public async Task LostThenExpired_RecoveryCannotCreateASecondJob()
    {
        var received = 0;
        var http = new Transport((r, _) =>
        {
            if (++received == 1) throw new HttpRequestException(HttpRequestError.ResponseEnded);
            Assert.Equal("1", r.Headers.GetValues("X-Retry-Only").Single());
            return Reply(new { error = "submission_unknown" }, 404);
        });
        using var client = new QueueAnalysisService(18000, "test-only", http);
        var result = await client.AnalyzeAsync(Context(), default);
        Assert.Contains("无法确认是否接单", result.ErrorMessage);
        Assert.Equal(2, received);
    }

    [Fact]
    public async Task TotalDeadline_WhenNoIdKnown_DoesNotPretendCancellationIsConfirmed()
    {
        var http = new Transport(async (r, ct) =>
        {
            if (r.RequestUri!.AbsolutePath == "/v1/diagnoses") await Task.Delay(Timeout.Infinite, ct);
            return await Reply(new { error = "submission_unknown" }, 404);
        });
        using var client = new QueueAnalysisService(18000, "test-only", http, TimeSpan.FromMilliseconds(100));
        var result = await client.AnalyzeAsync(Context(), default);
        Assert.Contains("等待超时", result.ErrorMessage);
        Assert.Contains("无法确认是否接单", result.ErrorMessage);
    }

    [Theory]
    [InlineData("queue_timeout", "排队超时")]
    [InlineData("inference_timeout", "推理超时")]
    public async Task ServerDeadline_DescribesActualStage(string error, string expected)
    {
        var http = new Transport((r, _) => Reply(new { id = Id, state = "timed_out", error }));
        using var client = new QueueAnalysisService(18000, "test-only", http);
        Assert.Contains(expected, (await client.AnalyzeAsync(Context(), default)).ErrorMessage);
    }

    private sealed class Handler(Func<HttpRequestMessage, object> reply) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("127.0.0.1", request.RequestUri!.Host);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Paths.Add(request.RequestUri.AbsolutePath);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(reply(request)))
            };
            Started.TrySetResult();
            return Task.FromResult(response);
        }
    }
}
