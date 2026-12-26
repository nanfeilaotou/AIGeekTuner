using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIGeekTuner.Services.AI.Providers;
using AIGeekTuner.Services.AI.Providers.Configuration;
using AIGeekTuner.Services.AI.Providers.Credentials;
using AIGeekTuner.Services.AI.Providers.Runtime;
using AIGeekTuner.Services.AI.Providers.Transport;
using AIGeekTuner.Services.Safety;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage.Timeline;

namespace AIGeekTuner.Lab;

/// <summary>必须显式授权。只读取已启用的官方 Flash 配置，最多五组全合成证据，每组最多一次修复。</summary>
internal static class ModelExperiment
{
    private record Input(string Name, string Id, int Start, int Last, int? Anchor);

    public static async Task<object> Run(string scratch, bool all)
    {
        var runtime = await ConfiguredFlash();
        if (runtime == null)
        {
            Environment.ExitCode = 2;
            return new { status = "skipped", reason = "enabled official DeepSeek Flash profile and key required" };
        }
        Input[] cases =
        [
            new("incident-with-gap", OfflineCase.Id, 183, 243, 213),
            new("window-before-incident", OfflineCase.Id, 0, 30, null),
            new("incident-with-zero", OfflineCase.NoGap, 183, 243, 213),
            new("gap-without-incident", OfflineCase.NoIncident, 183, 243, null),
            new("all-missing", OfflineCase.Id, 211, 214, 213)
        ];

        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var db = new SessionDatabase(scratch);
        var counter = new Meter();
        using var http = new HttpClient(counter) { MaxResponseContentBufferSize = 512 * 1024 };
        var transport = new OpenAiCompatibleChatTransport(http);
        var spy = new MeasuredTransport(transport);
        var client = new OllamaChatClient(http, () => throw new InvalidOperationException(), spy);
        var service = new OllamaSessionAnalysisService(client, new SessionAnalysisPromptBuilder(),
            runtimeProvider: () => Task.FromResult<AiRuntimeSnapshot?>(runtime));
        List<object> observations = [];
        foreach (var test in cases.Take(all ? cases.Length : 2))
        {
            await OfflineCase.SeedAsync(db, test.Id, budget.Token);
            var origin = db.Page(onlyId: test.Id).Single().Start;
            var series = db.ListMetrics(test.Id).Single(s => s.Metric == "gpu.core.utilization");
            var facts = db.ReadSelection(new(test.Id, series, origin.AddSeconds(test.Start),
                origin.AddSeconds(test.Last).AddTicks(1), test.Anchor.HasValue ? origin.AddSeconds(test.Anchor.Value) : null));
            // 不向模型提示测试名称、示例 ID 或期望结论。
            var context = facts.Evidence();
            context = context with
            {
                Metadata = context.Metadata with { SessionId = "synthetic" },
                Telemetry = context.Telemetry with { Metadata = context.Telemetry.Metadata with { SessionId = "synthetic" } }
            };
            var ids = context.Telemetry.Statistics.Select(s => s.EvidenceId)
                .Concat(context.Telemetry.Events.Select(e => e.EvidenceId))
                .Concat(context.WindowsIncidents!.Incidents.Select(i => i.EvidenceId)).ToArray();
            spy.Begin(ids);
            var result = await service.AnalyzeAsync(context, budget.Token);
            var safety = result.Result == null ? null : await new SafetyGuardService()
                .ValidateSessionAsync(result.Result, budget.Token);
            observations.Add(new
            {
                input = test.Name, frames = context.Telemetry.Metadata.SampleCount,
                valid = context.Telemetry.Statistics.SingleOrDefault()?.Samples ?? 0,
                events = context.WindowsIncidents.TotalIncidentCount,
                first = spy.Outcomes.FirstOrDefault(), attempts = spy.Outcomes.ToArray(),
                accepted = result.Success, repaired = result.RepairUsed && result.Success,
                findings = result.Result?.Findings.Count, safetyFiltered = safety?.WasTransformed,
                mentions4101 = result.Result == null ? (bool?)null : JsonSerializer.Serialize(result.Result).Contains("4101"),
                elapsedMs = Math.Round(result.Duration.TotalMilliseconds, 1)
            });
            Console.Error.WriteLine($"{test.Name} · {string.Join(" / ", spy.Outcomes)} · {counter.Calls} requests");
            if (spy.TransportFailed) break;
        }
        return new
        {
            mode = "live API, synthetic observations only", model = runtime.ModelId,
            outputMode = runtime.StructuredOutputMode.ToString(), requests = counter.Calls, tokens = counter.Tokens,
            observations
        };
    }

    private static async Task<AiRuntimeSnapshot?> ConfiguredFlash()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AI-GeekTuner", "Settings");
        try
        {
            var json = await File.ReadAllTextAsync(Path.Combine(root, "ai-providers.json"));
            var config = JsonSerializer.Deserialize<AiProviderConfiguration>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter() }
            });
            var profile = config?.Profiles.SingleOrDefault(p => p.Id == config.ActiveProviderId && p.Enabled);
            if (profile is not { Kind: AiProviderKind.OpenAiCompatible, DefaultModelId: "deepseek-v4-flash" or "deepseek-flash" }
                || profile.BaseUrl.TrimEnd('/') is not ("https://api.deepseek.com" or "https://api.deepseek.com/v1"))
                return null;
            var store = new WindowsDpapiCredentialStore(Path.Combine(root, "credentials.json")) { PreserveInvalidFile = true };
            var bound = await store.LoadOriginAsync(profile.Id);
            if (bound != null && !AiProviderOrigin.Equals(profile.BaseUrl, bound)) return null;
            var secret = await store.LoadAsync(profile.Id);
            return string.IsNullOrWhiteSpace(secret) ? null :
                new("experiment", "Flash", profile.Kind, profile.BaseUrl, profile.DefaultModelId,
                    profile.StructuredOutputMode, secret, 55);
        }
        catch (Exception) { return null; }
    }

    private sealed class Meter() : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        public int Calls { get; private set; }
        public int Tokens { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.AbsoluteUri is not ("https://api.deepseek.com/chat/completions"
                or "https://api.deepseek.com/v1/chat/completions") || Calls >= 10) throw new InvalidOperationException();
            Calls++;
            var result = await base.SendAsync(request, ct);
            if (result.IsSuccessStatusCode)
            {
                await result.Content.LoadIntoBufferAsync(512 * 1024).WaitAsync(ct);
                using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync(ct));
                if (json.RootElement.TryGetProperty("usage", out var usage) &&
                    usage.TryGetProperty("total_tokens", out var count) && count.TryGetInt32(out int n)) Tokens += n;
            }
            return result;
        }
    }

    // 只记录失败类别。未通过的引用、模型原文、内部推理和凭据均不输出。
    private sealed class MeasuredTransport(IAiChatTransport next) : IAiChatTransport
    {
        private string[] _ids = [];
        public List<string> Outcomes { get; } = [];
        public bool TransportFailed { get; private set; }
        public void Begin(string[] ids)
        {
            _ids = ids;
            Outcomes.Clear();
        }
        public async Task<AiChatResponse> SendAsync(AiChatRequest request, CancellationToken cancellationToken = default)
        {
            try
            {
                var reply = await next.SendAsync(request, cancellationToken);
                try
                {
                    _ = new SessionAnalysisJsonParser().Parse(reply.Content, _ids);
                    Outcomes.Add("valid");
                }
                catch (SessionAnalysisParseException error)
                {
                    Outcomes.Add(error.Errors.Any(s => s.Contains("JSON 解析")) ? "json" :
                        error.Errors.All(s => s.Contains("未知证据 ID")) ? "reference" : "structure");
                }
                return reply;
            }
            catch (Exception error)
            {
                TransportFailed = true;
                Outcomes.Add(error is AiRuntimeException failure ? failure.Error.ToString() : "transport");
                throw;
            }
        }
    }
}
