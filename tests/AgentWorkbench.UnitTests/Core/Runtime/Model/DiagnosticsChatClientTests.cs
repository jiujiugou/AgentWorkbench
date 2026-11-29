using System.ClientModel;
using System.ClientModel.Primitives;
using AgentWorkbench.Runtime.Model;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Model;

/// <summary>
/// DiagnosticsChatClient：只观察、不改语义。
/// 响应对象与异常实例必须原样穿过这一层，否则上层的重试判定和消费方的错误分支都会看错东西。
/// </summary>
public sealed class DiagnosticsChatClientTests
{
    // 负控：把 GetResponseAsync 改成 new ChatResponse(...) 再返回 → 本条红。
    [Fact]
    public async Task 非流式成功时返回同一个响应对象()
    {
        var expected = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
        var client = new DiagnosticsChatClient(
            new FakeClient(_ => Task.FromResult(expected)), NullLogger.Instance);

        var actual = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Same(expected, actual);
    }

    // 负控：把 catch 里的裸 throw 换成 throw new InvalidOperationException(ex) → 本条红。
    [Fact]
    public async Task 非流式失败时异常实例原样抛出()
    {
        var failure = new HttpRequestException("connection reset");
        var client = new DiagnosticsChatClient(
            new FakeClient(_ => Task.FromException<ChatResponse>(failure)), NullLogger.Instance);

        var thrown = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));

        Assert.Same(failure, thrown);
    }

    // 负控：把流式的逐帧 yield 改成先缓冲成一条再发 → 本条红（帧数与文本都变了）。
    [Fact]
    public async Task 流式增量按原顺序逐帧透传()
    {
        var client = new DiagnosticsChatClient(
            new FakeClient(
                _ => throw new InvalidOperationException("流式用例不该走非流式路径。"),
                _ => Yield(new ChatResponseUpdate(ChatRole.Assistant, "第一片"),
                           new ChatResponseUpdate(ChatRole.Assistant, "第二片"))),
            NullLogger.Instance);

        var texts = new List<string>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            texts.Add(update.Text);

        Assert.Equal(["第一片", "第二片"], texts);
    }

    // 负控：把流式 catch 里的 throw 删掉（记完日志吞掉异常）→ 本条红。
    [Fact]
    public async Task 流式中途失败时已发出的增量仍可见且异常原样抛出()
    {
        var failure = new IOException("stream aborted");
        var client = new DiagnosticsChatClient(
            new FakeClient(
                _ => throw new InvalidOperationException("流式用例不该走非流式路径。"),
                _ => YieldThenFail(new ChatResponseUpdate(ChatRole.Assistant, "第一片"), failure)),
            NullLogger.Instance);

        var texts = new List<string>();
        var thrown = await Assert.ThrowsAsync<IOException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
                texts.Add(update.Text);
        });

        Assert.Same(failure, thrown);
        Assert.Equal(["第一片"], texts);
    }

    // 负控：删掉非流式 catch 里的 Log 调用 → 没有任何错误日志，本条红。
    // 负控：把日志模板改成空串、或把 `Tools?.Count ?? 0` 的左值删掉 → 断言的状态码/工具数缺失，本条红。
    [Fact]
    public async Task 服务端拒绝时记录状态码与响应正文()
    {
        var logger = new RecordingLogger();
        var failure = new ClientResultException(new StubPipelineResponse(429, "rate limited"));
        var client = new DiagnosticsChatClient(
            new FakeClient(_ => Task.FromException<ChatResponse>(failure)), logger);
        var options = OptionsWithOneTool();

        var thrown = await Assert.ThrowsAsync<ClientResultException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options));

        Assert.Same(failure, thrown);
        var record = Assert.Single(logger.Records);
        Assert.Equal(LogLevel.Error, record.Level);
        Assert.Contains("Status=429", record.Message, StringComparison.Ordinal);
        Assert.Contains("Model=gpt-test", record.Message, StringComparison.Ordinal);
        Assert.Contains("Tools=1", record.Message, StringComparison.Ordinal);
        Assert.Contains("Body=rate limited", record.Message, StringComparison.Ordinal);
    }

    // 负控：把空正文判定改成恒取正文 / 恒取占位串 → 本条红（日志里出现 "Body=" 而不是 "Body=(empty)"）。
    [Fact]
    public async Task 服务端拒绝且正文为空时记录占位串()
    {
        var logger = new RecordingLogger();
        var failure = new ClientResultException(new StubPipelineResponse(400, string.Empty));
        var client = new DiagnosticsChatClient(
            new FakeClient(_ => Task.FromException<ChatResponse>(failure)), logger);

        await Assert.ThrowsAsync<ClientResultException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));

        var record = Assert.Single(logger.Records);
        Assert.Contains("Body=(empty)", record.Message, StringComparison.Ordinal);
    }

    // 负控：把空正文判定改成「非 null 即取正文」→ 没有原始响应时日志丢占位串，本条红。
    [Fact]
    public async Task 无原始响应时正文记为占位串()
    {
        var logger = new RecordingLogger();
        var failure = new ClientResultException("no raw response", null, null);
        var client = new DiagnosticsChatClient(
            new FakeClient(_ => Task.FromException<ChatResponse>(failure)), logger);

        await Assert.ThrowsAsync<ClientResultException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));

        var record = Assert.Single(logger.Records);
        Assert.Contains("Body=(empty)", record.Message, StringComparison.Ordinal);
    }

    // 负控：删掉非 HTTP 异常分支的 Log 调用 → 没有日志，本条红。
    // 负控：把 `Tools?.Count ?? 0` 的左值删掉 → 日志里没有 "Tools=1"，本条红。
    [Fact]
    public async Task 非HTTP失败时记录异常与工具数()
    {
        var logger = new RecordingLogger();
        var failure = new HttpRequestException("connection reset");
        var client = new DiagnosticsChatClient(
            new FakeClient(_ => Task.FromException<ChatResponse>(failure)), logger);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], OptionsWithOneTool()));

        var record = Assert.Single(logger.Records);
        Assert.Equal(LogLevel.Error, record.Level);
        Assert.Same(failure, record.Exception);
        Assert.Contains("模型请求失败", record.Message, StringComparison.Ordinal);
        Assert.Contains("Model=gpt-test", record.Message, StringComparison.Ordinal);
        Assert.Contains("Tools=1", record.Message, StringComparison.Ordinal);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Yield(params ChatResponseUpdate[] updates)
    {
        foreach (var update in updates)
        {
            await Task.Yield();
            yield return update;
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> YieldThenFail(
        ChatResponseUpdate first, Exception failure)
    {
        await Task.Yield();
        yield return first;
        throw failure;
    }

    /// <summary>带模型名与一个工具的请求选项：让日志里的 Model / Tools 有可区分于默认值的实际内容。</summary>
    private static ChatOptions OptionsWithOneTool() => new()
    {
        ModelId = "gpt-test",
        Tools = [AIFunctionFactory.Create((Func<string>)(() => "ok"), "noop", null, null)],
    };

    /// <summary>只记录日志内容的 ILogger：用来观察「记了什么」，不依赖具体日志框架。</summary>
    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Records { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Records.Add((logLevel, formatter(state, exception), exception));
    }

    /// <summary>
    /// 能携带任意状态码与正文的响应假件：<see cref="ClientResultException"/> 的公开构造需要
    /// <see cref="PipelineResponse"/>，SDK 未提供可直接实例化的实现，这里给出满足抽象成员的最小实现。
    /// </summary>
    private sealed class StubPipelineResponse(int status, string body) : PipelineResponse
    {
        public override int Status => status;

        public override string ReasonPhrase => string.Empty;

        protected override PipelineResponseHeaders HeadersCore => null!;

        public override Stream? ContentStream { get; set; }

        public override BinaryData Content => BinaryData.FromString(body);

        public override BinaryData BufferContent(CancellationToken cancellationToken) => Content;

        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken)
            => new(Content);

        public override void Dispose()
        {
        }
    }

    private sealed class FakeClient(
        Func<CancellationToken, Task<ChatResponse>> respond,
        Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>? stream = null) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => respond(cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => (stream ?? throw new InvalidOperationException("本用例不该走流式路径。"))(cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
