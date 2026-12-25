using System.Net.Http;

namespace AIGeekTuner.Services.AI;

internal static class ProviderHttpClient
{
    // 307/308 可原样转交请求体，它可能含有用户粘贴的日志、诊断证据或参考音频路径。
    // 让用户直接配置最终地址。不同 Provider 之间不共享 Cookie。
    internal static HttpClient Create(int maxResponseBytes = 8 * 1024 * 1024) =>
        new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            MaxResponseContentBufferSize = maxResponseBytes
        };
}
