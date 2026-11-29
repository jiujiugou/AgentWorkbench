using System.Net;
using System.Net.Sockets;
using System.Text;
using AgentWorkbench.Runtime.Model;
using AgentWorkbench.Shared.Options;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Model;

/// <summary>
/// ChatClientFactory 的客户端缓存：key = BaseUrl|ApiKey|Model。
/// 三者的任何一项变化都必须换客户端 —— 地址、凭据、模型名都在构造时固化进客户端实例。
/// （端点解析的回退链已在 Runtime/模型运行时端口.cs 覆盖，这里只测缓存与构造。）
/// </summary>
public sealed class ChatClientFactoryTests
{
    // 负控：把 GetClient 改成每次 new 一个客户端（不走缓存）→ 本条红。
    [Fact]
    public void 同一地址密钥与模型_复用同一个客户端实例()
    {
        var factory = Create();
        var endpoint = new ChatEndpoint(null, UniqueUrl(), "key-1", "model-1");

        var first = factory.GetClient(endpoint);
        var second = factory.GetClient(endpoint);

        Assert.Same(first, second);
    }

    // 负控：把缓存 key 里的 Model 段去掉 → 本条红。
    [Fact]
    public void 同一地址换模型名_得到新的客户端实例()
    {
        var factory = Create();
        var url = UniqueUrl();

        var first = factory.GetClient(new ChatEndpoint(null, url, "key-1", "model-1"));
        var second = factory.GetClient(new ChatEndpoint(null, url, "key-1", "model-2"));

        Assert.NotSame(first, second);
    }

    // 负控：把缓存 key 里的 ApiKey 段去掉 → 本条红（换密钥后仍用旧凭据发请求）。
    [Fact]
    public void 同一地址换密钥_得到新的客户端实例()
    {
        var factory = Create();
        var url = UniqueUrl();

        var first = factory.GetClient(new ChatEndpoint(null, url, "key-1", "model-1"));
        var second = factory.GetClient(new ChatEndpoint(null, url, "key-2", "model-1"));

        Assert.NotSame(first, second);
    }

    // 负控：删掉「空密钥用占位串补齐」的分支 → ApiKeyCredential 拒绝空串，本条红。
    [Fact]
    public void 不校验密钥的端点_空密钥也能建出客户端()
    {
        var factory = Create();

        var client = factory.GetClient(new ChatEndpoint(null, UniqueUrl(), string.Empty, "model-1"));

        Assert.NotNull(client);
    }

    // 负控：把 `IsNullOrWhiteSpace(ApiKey) ? "not-required" : ApiKey` 改成恒取占位串 → 发出的凭据变成 "not-required"，本条红。
    [Fact]
    public async Task 非空密钥被原样用作请求凭据()
    {
        var authorization = await CaptureAuthorizationAsync("sk-live-42");

        Assert.Equal("Bearer sk-live-42", authorization);
    }

    // 负控：把空白判定退化成只判 null → 全空白密钥会被当作真实凭据发出，本条红。
    [Fact]
    public async Task 全空白密钥用占位串作为请求凭据()
    {
        var authorization = await CaptureAuthorizationAsync("   ");

        Assert.Equal("Bearer not-required", authorization);
    }

    /// <summary>
    /// 让工厂创建真实客户端并发出一次请求，从本地回环服务端读回 Authorization 头。
    /// 只有真正走到发请求这一步才能区分「原密钥」与「占位串」——缓存 key 里始终是原值，看不出凭据被替换。
    /// </summary>
    private static async Task<string?> CaptureAuthorizationAsync(string apiKey)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var client = Create().GetClient(
                new ChatEndpoint(null, $"http://127.0.0.1:{port}/v1", apiKey, "model-1"));

            var capture = Task.Run(async () =>
            {
                using var acceptTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var tcp = await listener.AcceptTcpClientAsync(acceptTimeout.Token);
                await using var stream = tcp.GetStream();
                using var reader = new StreamReader(
                    stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);

                string? authorization = null;
                string? line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(acceptTimeout.Token)))
                {
                    var separator = line.IndexOf(':');
                    if (separator > 0 &&
                        line[..separator].Trim().Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                    {
                        authorization = line[(separator + 1)..].Trim();
                    }
                }

                // 回一个 400 即可：本用例只关心请求带了什么凭据，响应语义由别处覆盖。
                var body = Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"captured\"}}");
                var head = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 400 Bad Request\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(head);
                await stream.WriteAsync(body);
                await stream.FlushAsync();
                return authorization;
            });

            using var callTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: callTimeout.Token);
            }
            catch
            {
                // 服务端故意返回 400，客户端抛错属预期；凭据已经在捕获任务里记录。
            }

            return await capture.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            listener.Stop();
        }
    }

    private static ChatClientFactory Create()
        => new(new NeverQueriedSource(),
            Options.Create(new ProviderOptions()),
            NullLogger<ChatClientFactory>.Instance);

    // 每个用例用独立地址：客户端缓存是静态字段，跨用例共用同一进程。
    private static string UniqueUrl() => $"https://model-cache-{Guid.NewGuid():N}.example/v1";

    // GetClient 不该走端点来源；真被调用说明职责串了，直接炸出来。
    private sealed class NeverQueriedSource : IModelEndpointSource
    {
        public Task<ActiveModelProvider?> GetActiveAsync(CancellationToken cancellationToken)
            => throw new InvalidOperationException("GetClient 不应访问端点来源。");
    }
}
