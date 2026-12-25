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
