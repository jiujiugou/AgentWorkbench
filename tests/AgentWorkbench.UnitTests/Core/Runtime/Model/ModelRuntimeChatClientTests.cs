using System.ClientModel;
using System.Net.Sockets;
using AgentWorkbench.Runtime.Model;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Model;

/// <summary>
/// ModelRuntimeChatClient（internal）：超时 / 重试 / 并发闸门 / 用量统计的一次调用语义。
/// 该类不可直接构造，全部经 <see cref="ModelRuntimeService.Wrap"/> 拿到装饰后的客户端来观察 ——
/// 这同时保证了测的是「装配后真正被调用的那层」。
/// </summary>
public sealed class ModelRuntimeChatClientTests
{
    // 负控：删掉成功分支里的 _meter.RecordUsage(response.Usage) → 本条红。
    [Fact]
    public async Task 成功调用把请求数与输入输出token计入用量()
    {
        var (client, meter) = Wrap(new FakeClient(_ => Task.FromResult(Ok(10, 4))));

        var response = await client.GetResponseAsync([User("hi")]);

        Assert.Equal("ok", response.Text);
        Assert.Equal(new ModelUsageSnapshot(1, 10, 4), meter.Snapshot());
    }

    // 负控：把 catch 里的 `attempt < _options.MaxRetries` 改成 false（不重试）→ 本条红。
    [Fact]
    public async Task 瞬时错误重试一次后成功()
    {
        var calls = 0;
        var (client, meter) = Wrap(new FakeClient(_ => Interlocked.Increment(ref calls) == 1
            ? Task.FromException<ChatResponse>(new HttpRequestException("connection reset"))
            : Task.FromResult(Ok(5, 2))));

        var response = await client.GetResponseAsync([User("hi")]);

        Assert.Equal("ok", response.Text);
        Assert.Equal(2, calls);
        // 每次实际发出的尝试各计一次请求；用量只来自成功的那次。
        Assert.Equal(new ModelUsageSnapshot(2, 5, 2), meter.Snapshot());
    }

    // 负控：把 `attempt < _options.MaxRetries` 改成 `attempt <= _options.MaxRetries` → 多试一次，本条红。
    [Fact]
    public async Task 重试次数用尽后抛出最后一次异常()
    {
        var calls = 0;
        var (client, meter) = Wrap(new FakeClient(_ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromException<ChatResponse>(new HttpRequestException("still down"));
        }), new ModelRuntimeOptions { MaxRetries = 2, RetryBaseDelayMilliseconds = 1 });

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetResponseAsync([User("hi")]));

        Assert.Equal(3, calls);
        Assert.Equal(new ModelUsageSnapshot(3, 0, 0), meter.Snapshot());
    }

    // 负控：把 IsTransient 的默认分支改成 true（什么异常都重试）→ 本条红。
    [Fact]
    public async Task 非瞬时错误一次都不重试()
    {
        var calls = 0;
        var failure = new InvalidOperationException("bad request shape");
        var (client, _) = Wrap(new FakeClient(_ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromException<ChatResponse>(failure);
        }), new ModelRuntimeOptions { MaxRetries = 3, RetryBaseDelayMilliseconds = 1 });

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetResponseAsync([User("hi")]));

        Assert.Same(failure, thrown);
        Assert.Equal(1, calls);
    }

    // 负控：把 `IsTransient` 里的 `IOException => true` 改成 false → 读中断不再重试，本条红。
    [Fact]
    public async Task IO传输中断会重试()
    {
        var calls = 0;
        var (client, _) = Wrap(new FakeClient(_ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromException<ChatResponse>(new IOException("broken pipe"));
        }), new ModelRuntimeOptions { MaxRetries = 1, RetryBaseDelayMilliseconds = 1 });

        await Assert.ThrowsAsync<IOException>(() => client.GetResponseAsync([User("hi")]));

        Assert.Equal(2, calls);
    }

    // 负控：把 `IsTransient` 里的 `SocketException => true` 改成 false → DNS/连接被拒不再重试，本条红。
    [Fact]
    public async Task 套接字错误会重试()
    {
        var calls = 0;
        var (client, _) = Wrap(new FakeClient(_ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromException<ChatResponse>(new SocketException((int)SocketError.ConnectionRefused));
        }), new ModelRuntimeOptions { MaxRetries = 1, RetryBaseDelayMilliseconds = 1 });

        await Assert.ThrowsAsync<SocketException>(() => client.GetResponseAsync([User("hi")]));

        Assert.Equal(2, calls);
    }

    // 负控：把 `408 or 429 or >= 500` 改成 `408 and 429`、把 `>= 500` 改成 `> 500` 或 `< 500`、整条改成 false → 下列状态码不再重试，本条红。
    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    public async Task 限流与5xx状态码会重试(int status)
    {
        var calls = 0;
        var (client, meter) = Wrap(new FakeClient(_ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromException<ChatResponse>(new StatusClientResultException(status));
        }), new ModelRuntimeOptions { MaxRetries = 1, RetryBaseDelayMilliseconds = 1 });

        await Assert.ThrowsAnyAsync<ClientResultException>(() => client.GetResponseAsync([User("hi")]));

        // 首次失败 + 重试一次：每次都实际发出请求，各计一次。
        Assert.Equal(2, calls);
        Assert.Equal(new ModelUsageSnapshot(2, 0, 0), meter.Snapshot());
    }

    // 负控：把 `>= 500` 改成 `< 500`（4xx 全变瞬时错误）→ 下列状态码会重试，本条红。
    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(418)]
    public async Task 客户端错误状态码不重试(int status)
    {
        var calls = 0;
        var (client, _) = Wrap(new FakeClient(_ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromException<ChatResponse>(new StatusClientResultException(status));
        }), new ModelRuntimeOptions { MaxRetries = 3, RetryBaseDelayMilliseconds = 1 });

        await Assert.ThrowsAnyAsync<ClientResultException>(() => client.GetResponseAsync([User("hi")]));

        Assert.Equal(1, calls);
    }

    // 负控：把「外部未取消却收到取消」的 catch 分支删掉 → 抛出 OperationCanceledException，本条红。
    [Fact]
    public async Task 单次请求超时转成TimeoutException()
    {
        var calls = 0;
        var (client, _) = Wrap(new FakeClient(async ct =>
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return Ok(0, 0);
        }), new ModelRuntimeOptions { RequestTimeoutSeconds = 1, MaxRetries = 0 });

        var thrown = await Assert.ThrowsAsync<TimeoutException>(() => client.GetResponseAsync([User("hi")]));

        Assert.Contains("1", thrown.Message, StringComparison.Ordinal);
        // 超时不属于瞬时错误，不重试。
        Assert.Equal(1, calls);
    }

    // 负控：删掉 _gate 的 WaitAsync / Release → 第二条在第一条释放前就进入，本条红。
    [Fact]
    public async Task 并发上限为1时后到的请求排队等待()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync = new object();
        var active = 0;
        var maxActive = 0;

        var fake = new FakeClient(async _ =>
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
            return Ok(0, 0);
        });

        var (client, _) = Wrap(fake, new ModelRuntimeOptions
        {
            MaxConcurrentRequests = 1,
            MaxRetries = 0,
        });

        var first = client.GetResponseAsync([User("a")]);
        await entered.Task;
        var second = client.GetResponseAsync([User("b")]);
        await Task.Delay(100);

        Assert.Equal(1, fake.Calls);
        Assert.Equal(1, maxActive);

        release.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(2, fake.Calls);
        Assert.Equal(1, maxActive);
    }

    // 负控：把流式里 `!yielded && ...` 的 `!yielded` 去掉 → 会多一次尝试，本条红。
    [Fact]
    public async Task 流式在吐出首个增量之前的失败可以重试()
    {
        var attempts = 0;
        var (client, meter) = Wrap(new FakeClient(
            _ => throw new InvalidOperationException("流式用例不该走非流式路径。"),
            _ => Interlocked.Increment(ref attempts) == 1
                ? FailingStream(new HttpRequestException("connection reset"))
                : Yield(Update("第一片"), Update("第二片"))));

        var texts = new List<string>();
        await foreach (var update in client.GetStreamingResponseAsync([User("hi")]))
            texts.Add(update.Text);

        Assert.Equal(["第一片", "第二片"], texts);
        Assert.Equal(2, attempts);
        Assert.Equal(2, meter.Snapshot().Requests);
    }

    // 负控：删掉 `!yielded` 守卫 → 已吐出的增量会被重复一遍，本条红。
    [Fact]
    public async Task 流式已吐出增量后的失败不再重试()
    {
        var failure = new IOException("stream aborted");
        var (client, meter) = Wrap(new FakeClient(
            _ => throw new InvalidOperationException("流式用例不该走非流式路径。"),
            _ => YieldThenFail(Update("第一片"), failure)));

        var texts = new List<string>();
        var thrown = await Assert.ThrowsAsync<IOException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([User("hi")]))
                texts.Add(update.Text);
        });

        Assert.Same(failure, thrown);
        Assert.Equal(["第一片"], texts);
        Assert.Equal(1, meter.Snapshot().Requests);
    }

    // 负控：把 `usage.Add(usageContent.Details)` 改成每帧覆盖 usage → 只剩最后一帧，本条红。
    [Fact]
    public async Task 流式用量跨帧累加()
    {
        var (client, meter) = Wrap(new FakeClient(
            _ => throw new InvalidOperationException("流式用例不该走非流式路径。"),
            _ => Yield(
                Usage(3, null),
                Update("正文"),
                Usage(null, 4))));

        await foreach (var _ in client.GetStreamingResponseAsync([User("hi")]))
        {
        }

        Assert.Equal(new ModelUsageSnapshot(1, 3, 4), meter.Snapshot());
    }

    // 负控：删掉 GetResponseAsync 开头的物化（直接透传 messages）→ 第二次尝试拿到空序列，本条红。
    [Fact]
    public async Task 重试时复用同一批消息_不会因一次性枚举而拿到空序列()
    {
        var calls = 0;
        var fake = new FakeClient(_ => Interlocked.Increment(ref calls) == 1
            ? Task.FromException<ChatResponse>(new HttpRequestException("connection reset"))
            : Task.FromResult(Ok(0, 0)));
        var (client, _) = Wrap(fake, new ModelRuntimeOptions { MaxRetries = 1, RetryBaseDelayMilliseconds = 1 });

        await client.GetResponseAsync(new OneShotMessages(User("hi")));

        Assert.Equal(2, fake.Requests.Count);
        Assert.Equal("hi", Assert.Single(fake.Requests[1]).Text);
    }

    /// <summary>
    /// 带指定 HTTP 状态码的 <see cref="ClientResultException"/> 假件：
    /// SDK 公开构造函数必须拿到 PipelineResponse，而 Status 的 setter 是 protected —— 在派生类里赋值依赖最少。
    /// </summary>
    private sealed class StatusClientResultException : ClientResultException
    {
        public StatusClientResultException(int status)
            : base($"status {status}", null, null)
            => Status = status;
    }

    private static (IChatClient Client, ModelUsageMeter Meter) Wrap(
        IChatClient inner, ModelRuntimeOptions? options = null)
    {
        var meter = new ModelUsageMeter();
        var runtime = new ModelRuntimeService(
            Options.Create(options ?? new ModelRuntimeOptions
            {
                MaxRetries = 2,
                RetryBaseDelayMilliseconds = 1,
            }),
            meter,
            NullLoggerFactory.Instance,
            NullLogger<ModelRuntimeService>.Instance);
        return (runtime.Wrap(inner), meter);
    }

    private static ChatMessage User(string text) => new(ChatRole.User, text);

    private static ChatResponse Ok(long input, long output)
        => new(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            Usage = new UsageDetails { InputTokenCount = input, OutputTokenCount = output },
        };

    private static ChatResponseUpdate Update(string text) => new(ChatRole.Assistant, text);

    private static ChatResponseUpdate Usage(long? input, long? output)
        => new(ChatRole.Assistant, [new UsageContent(new UsageDetails
        {
            InputTokenCount = input,
            OutputTokenCount = output,
        })]);

    private static async IAsyncEnumerable<ChatResponseUpdate> Yield(params ChatResponseUpdate[] updates)
    {
        foreach (var update in updates)
        {
            await Task.Yield();
            yield return update;
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> FailingStream(Exception failure)
    {
        await Task.Yield();
        if (failure is null)
            yield break;
        throw failure;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> YieldThenFail(
        ChatResponseUpdate first, Exception failure)
    {
        await Task.Yield();
        yield return first;
        throw failure;
    }

    /// <summary>只可枚举一次的消息序列：模拟调用方传入惰性 / 一次性序列的情形。</summary>
    private sealed class OneShotMessages(ChatMessage message) : IEnumerable<ChatMessage>
    {
        private readonly IEnumerator<ChatMessage> _enumerator =
            new List<ChatMessage> { message }.GetEnumerator();

        public IEnumerator<ChatMessage> GetEnumerator() => _enumerator;

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _enumerator;
    }

    private sealed class FakeClient(
        Func<CancellationToken, Task<ChatResponse>> respond,
        Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>? stream = null) : IChatClient
    {
        public int Calls { get; private set; }

        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            Requests.Add(messages.ToList());
            return respond(cancellationToken);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            Requests.Add(messages.ToList());
            return (stream ?? throw new InvalidOperationException("本用例不该走流式路径。"))(cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
