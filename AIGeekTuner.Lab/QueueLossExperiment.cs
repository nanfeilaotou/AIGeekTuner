using System.Net;
using System.Net.Http;
using System.Text.Json;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage.Timeline;

namespace AIGeekTuner.Lab;

/// <summary>真实 127.0.0.1 端口。只在测试传输层收到首个 202 后丢弃响应。</summary>
internal static class QueueLossExperiment
{
    public static async Task<object> Run(string root)
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("AIGEEKTUNER_SERVICE_PORT"), out var port)
            || Environment.GetEnvironmentVariable("AIGEEKTUNER_SERVICE_TOKEN") is not { Length: >= 32 } token)
            throw new InvalidOperationException("请用 Start-LocalAnalysis.ps1 -ProbeLoss 启动。");
        var db = new SessionDatabase(root);
        await OfflineCase.SeedAsync(db);
        var facts = db.OpenReport(new(OfflineCase.Id)).Facts;
        var context = facts.Evidence();
        var interceptor = new LoseFirstResponse();
        using var queue = new QueueAnalysisService(port, token, interceptor);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var first = await queue.AnalyzeAsync(context, limit.Token);
        // 仅在旧版首次调用失败时模拟一次用户主动重提。正常客户端没有这个兜底行为。
        var final = first.Success ? first : await queue.AnalyzeAsync(context, limit.Token);
        if (!final.Success || interceptor.Accepted.Count != 2 || interceptor.Payloads.Distinct().Count() != 1)
            throw new InvalidOperationException("未能验证固定证据和两次接单响应。");
        return new
        {
            transport = "loopback HTTP, client discards first accepted response",
            inference = "offline fixture",
            userActions = first.Success ? 1 : 2,
            accepted = interceptor.Accepted.Count,
            uniqueJobs = interceptor.Accepted.Distinct().Count(),
            uniqueKeys = interceptor.Keys.Distinct().Count(),
            uniqueBodies = interceptor.Payloads.Distinct().Count(),
            firstCallRecovered = first.Success, final.Success
        };
    }

    private sealed class LoseFirstResponse() : DelegatingHandler(new HttpClientHandler
        { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
    {
        public List<string> Accepted { get; } = [];
        public List<string> Keys { get; } = [];
        public List<string> Payloads { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (request.Method == HttpMethod.Post && response.StatusCode == HttpStatusCode.Accepted &&
                request.RequestUri?.AbsolutePath == "/v1/diagnoses")
            {
                using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                Accepted.Add(data.RootElement.GetProperty("id").GetString()!);
                Keys.Add(request.Headers.GetValues("Idempotency-Key").Single());
                Payloads.Add(await request.Content!.ReadAsStringAsync(token));
                if (Accepted.Count == 1)
                {
                    response.Dispose();
                    throw new HttpRequestException(HttpRequestError.ResponseEnded, "Injected loss after acceptance.");
                }
            }
            return response;
        }
    }
}
