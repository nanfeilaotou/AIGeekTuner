using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using AIGeekTuner.Services.Diagnostics;
using AIGeekTuner.Services.Storage;
using AIGeekTuner.Services.AI;

namespace AIGeekTuner.Tests.Services.Diagnostics;

public class PrivacyBoundaryTests
{
    [Fact]
    public void WrappedException_DoesNotRecordPrivateMessagesOrPaths()
    {
        const string marker = "private-placeholder-d5f7";
        var operation = $"test/privacy/{Guid.NewGuid():N}";
        ExceptionLogWriter.Write(new InvalidOperationException("wrapper", new IOException(marker)), operation);
        // 同一轮的其他错误用例可能正在追加。读取时允许它们继续写，仍须找到本次唯一的一行。
        static IEnumerable<string> ReadShared(string path)
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(file, Encoding.UTF8);
            while (reader.ReadLine() is { } line) yield return line;
        }
        var entries = Directory.GetFiles(ApplicationDataPaths.Default.LogsDirectory, "exceptions-*.log")
            .SelectMany(ReadShared).ToArray();
        var entry = Assert.Single(entries, line => line.Contains(operation));
        Assert.Contains("type=System.IO.IOException", entry);
        Assert.DoesNotContain("wrapper", entry);
        Assert.DoesNotContain(entries, line => line.Contains(marker));
    }

    [Theory]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ModelPost_DoesNotFollowRedirect(int status)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        using var destination = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        destination.Start();
        using var client = ProviderHttpClient.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        using var body = new StringContent("synthetic");
        var request = client.PostAsync($"http://{server.LocalEndpoint}/chat", body, ct);
        using var connection = await server.AcceptTcpClientAsync(ct);
        var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
        Assert.Equal(9, await reader.ReadBlockAsync(new char[9], ct));
        var reply = $"HTTP/1.1 {status} Redirect\r\nLocation: http://{destination.LocalEndpoint}/other\r\nContent-Length: 0\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), ct);
        using var response = await request;
        Assert.Equal(status, (int)response.StatusCode);
        Assert.False(destination.Pending());
        Assert.InRange(client.MaxResponseContentBufferSize, 1, 8 * 1024 * 1024);
    }
}
