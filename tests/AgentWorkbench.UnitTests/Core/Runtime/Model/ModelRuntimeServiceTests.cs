using AgentWorkbench.Runtime.Model;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Threading.Tasks;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Model;

/// <summary>
/// ModelRuntimeService 是装配门面：Wrap 的幂等性（不叠两层超时/重试）与 GetUsage 的读数来源。
/// 真正的一次调用语义在 ModelRuntimeChatClient，见 ModelRuntimeChatClientTests。
/// </summary>
public sealed class ModelRuntimeServiceTests
{
    // 负控：删掉 Wrap 里的 `if (innerClient is ModelRuntimeChatClient) return innerClient;` → 本条红。
    [Fact]
    public void 已包装过的客户端再次包装时原样返回()
    {
        var runtime = Create(new ModelUsageMeter());
        var wrapped = runtime.Wrap(Ok());

        Assert.Same(wrapped, runtime.Wrap(wrapped));
    }

    // 负控：把 Wrap 改成缓存/复用同一个装饰实例 → 本条红（闸门会被跨调用共享）。
    [Fact]
    public void 同一个原始客户端每次包装都新建装饰实例()
    {
        var runtime = Create(new ModelUsageMeter());
        var inner = Ok();

        var first = runtime.Wrap(inner);
        var second = runtime.Wrap(inner);

        Assert.NotSame(inner, first);
        Assert.NotSame(first, second);
    }

    // 负控：把 GetUsage 改成返回本类自己维护的计数（不读注入的 meter）→ 本条红。
    [Fact]
    public void 用量读数来自注入的共享累计器()
    {
        var meter = new ModelUsageMeter();
        meter.RecordRequest();
        meter.RecordUsage(new UsageDetails { InputTokenCount = 3, OutputTokenCount = 5 });

        var runtime = Create(meter);

        Assert.Equal(new ModelUsageSnapshot(1, 3, 5), runtime.GetUsage());
    }

    // 负控：把 Wrap 传给装饰客户端的 meter 换成 new ModelUsageMeter() → 本条红。
    [Fact]
    public async Task 两次包装产生的调用汇总到同一份用量()
    {
        var meter = new ModelUsageMeter();
        var runtime = Create(meter);

        await runtime.Wrap(Ok()).GetResponseAsync([new ChatMessage(ChatRole.User, "a")]);
        await runtime.Wrap(Ok()).GetResponseAsync([new ChatMessage(ChatRole.User, "b")]);

        Assert.Equal(2, runtime.GetUsage().Requests);
    }

    // 负控：把每个装饰实例改为共用一个 ModelUsageMeter（而不是各自 new 一个）→ 本条红。
    [Fact]
    public async Task 每次包装的本次用量彼此独立_进程总量仍汇总()
    {
        var runtime = Create(new ModelUsageMeter());
        var first = runtime.Wrap(Ok());
        var second = runtime.Wrap(Ok());

        await first.GetResponseAsync([new ChatMessage(ChatRole.User, "a")]);

        Assert.Equal(1, ((IModelUsageSource)first).GetUsage().Requests);
        Assert.Equal(0, ((IModelUsageSource)second).GetUsage().Requests);
        Assert.Equal(1, runtime.GetUsage().Requests);

        await second.GetResponseAsync([new ChatMessage(ChatRole.User, "b")]);

        Assert.Equal(1, ((IModelUsageSource)first).GetUsage().Requests);
        Assert.Equal(1, ((IModelUsageSource)second).GetUsage().Requests);
        Assert.Equal(2, runtime.GetUsage().Requests);
    }

    // 负控：把闸门改回每个装饰实例各建一个 → 第二个包装的请求不会等第一个释放，本条红。
    [Fact]
    public async Task 不同包装的请求仍共用同一个并发闸门()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var maxActive = 0;
        var sync = new object();

        var inner = new BlockingClient(async _ =>
        {
            lock (sync)
            {
                active++;
                maxActive = Math.Max(maxActive, active);
            }

            entered.TrySetResult();
            await release.Task;
            lock (sync)
                active--;
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            {
                Usage = new UsageDetails { InputTokenCount = 1, OutputTokenCount = 1 },
            };
        });

        var runtime = Create(new ModelUsageMeter(), maxConcurrentRequests: 1);
        var first = runtime.Wrap(inner);
        var second = runtime.Wrap(inner);

        var firstCall = first.GetResponseAsync([new ChatMessage(ChatRole.User, "a")]);
        await entered.Task;
        var secondCall = second.GetResponseAsync([new ChatMessage(ChatRole.User, "b")]);
        await Task.Delay(100);

        Assert.Equal(1, maxActive);

        release.SetResult();
        await Task.WhenAll(firstCall, secondCall);

        Assert.Equal(1, maxActive);
    }

    private static ModelRuntimeService Create(ModelUsageMeter meter, int maxConcurrentRequests = 0)
        => new(
            Options.Create(new ModelRuntimeOptions
            {
                MaxRetries = 0,
                RetryBaseDelayMilliseconds = 1,
                MaxConcurrentRequests = maxConcurrentRequests,
            }),
            meter,
            NullLoggerFactory.Instance,
            NullLogger<ModelRuntimeService>.Instance);

    private static IChatClient Ok()
        => new FixedClient(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            Usage = new UsageDetails { InputTokenCount = 1, OutputTokenCount = 1 },
        });

    private sealed class FixedClient(ChatResponse response) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(response);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("本用例不该走流式路径。");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class BlockingClient(
        Func<CancellationToken, Task<ChatResponse>> handler) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => handler(cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("本用例不该走流式路径。");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
