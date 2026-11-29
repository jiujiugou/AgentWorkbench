using AgentWorkbench.Observability;
using AgentWorkbench.Runtime.Context;
using AgentWorkbench.Runtime.ExecutionControl;
using AgentWorkbench.Runtime.Harness;
using AgentWorkbench.Runtime.Model;
using AgentWorkbench.Runtime.Session;
using AgentWorkbench.Runtime.Tools;
using AgentWorkbench.Shared;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Harness;

/// <summary>
/// AgentHarnessService 的门面语义：只锁<b>不需要真模型、也不需要 Host</b> 的公开行为——
/// 未配置模型、会话闸拒绝、会话号归一、能力位、以及「流式出口不抛异常」这条与一次性出口的差异。
///
/// 循环本体怎么转（回填 / 批次 / 迭代上限 / 取消 / 流式分片）已由 Runtime/循环驱动.cs 覆盖，
/// 这里不重复。
/// </summary>
public sealed class AgentHarnessServiceTests
{
    // ── 未配置模型：两条出口对同一个故障的处理方向相反 ──────────────────

    // 负控：删掉 PrepareRunAsync 里的 `?? throw new HarnessModelNotConfiguredException()` → 本条不抛（红）。
    [Fact]
    public async Task 未配置模型时同步出口把异常抛给调用方()
    {
        var harness = Build(new NoModelFactory(), new RecordingTraces());

        await Assert.ThrowsAsync<HarnessModelNotConfiguredException>(
            () => harness.RunAsync(new HarnessRunRequest("s1", "你好")));
    }

    // 负控：去掉 ClassifyFailure 里 HarnessModelNotConfiguredException 的分支
    //       （归类退化成 unhandled_error），或把准备阶段移出 try（不落轨迹）→ 本条红。
    [Fact]
    public async Task 未配置模型也要留一条可查询的model_unavailable轨迹()
    {
        var traces = new RecordingTraces();
        var harness = Build(new NoModelFactory(), traces);

        await Assert.ThrowsAsync<HarnessModelNotConfiguredException>(
            () => harness.RunAsync(new HarnessRunRequest("s1", "你好")));

        var trace = Assert.Single(traces.Saved);
        Assert.Equal(AgentRunStatus.Failed, trace.Status);
        Assert.Equal(AgentRunCode.ModelUnavailable, trace.ErrorCode);
        Assert.Empty(trace.Steps);
        // 一次都没跑起来：记录覆盖的就是全部动作，不该被标成「写了一半」。
        Assert.True(trace.Complete);
        Assert.False(string.IsNullOrWhiteSpace(trace.Error));
    }

    // 负控：让核心在失败分支重新抛（删掉 catch 里的 sink.Failed）→ 迭代器抛异常、收集不到事件，本条红。
    [Fact]
    public async Task 未配置模型时流式出口不抛异常_只收一个失败事件()
    {
        var traces = new RecordingTraces();
        var harness = Build(new NoModelFactory(), traces);

        var events = await Collect(harness.StreamAsync(new HarnessRunRequest("s1", "你好")));

        var failed = Assert.Single(events);
        Assert.Equal(HarnessStreamEventKind.Failed, failed.Kind);
        Assert.Equal(AgentRunStatus.Failed, failed.Status);
        Assert.False(string.IsNullOrWhiteSpace(failed.Error));
        Assert.Single(traces.Saved);   // 失败也落轨迹，且只落一条
    }

    // ── 会话闸拒绝：本次没有开始跑，也不算「一次失败的 run」 ─────────────

    // 负控：把 SessionBusyResult 的 RunId 从 0 改成任一非零值（如自增）→ 本条红。
    // 负控：把 SessionBusyResult 的答复文本从空串改成占位文案 → 末条红（没开始跑就没有答复）。
    // 被拒的语义（Code=session_busy / 流式单事件 / 不落轨迹）已由 ApplicationTests S03-01~03 覆盖，
    // 这里只补它们没钉的一条：RunId=0 是「这次不算一次 run」的唯一表达。
    [Fact]
    public async Task 会话被占用时回runId零并且没有可回放的轨迹()
    {
        var traces = new RecordingTraces();
        var harness = Build(new NoModelFactory(), traces, gate: new BusyGate());

        var result = await harness.RunAsync(new HarnessRunRequest("busy", "你好"));

        Assert.Equal(0L, result.RunId);
        Assert.Empty(result.Steps);
        Assert.Equal(string.Empty, result.Text);
        Assert.Empty(traces.Saved);
    }

    // ── 会话号归一 ─────────────────────────────────────────────────────

    // 负控：ResolveSessionId 在空值时原样返回（不生成 GUID）→ 会话号为空/两次相同，本条红。
    [Fact]
    public async Task 未带会话号时每次生成不同的会话号并贯到闸与轨迹()
    {
        var traces = new RecordingTraces();
        var gate = new OpenGate();
        var harness = Build(new NoModelFactory(), traces, gate: gate);

        await Assert.ThrowsAsync<HarnessModelNotConfiguredException>(
            () => harness.RunAsync(new HarnessRunRequest(null, "第一次")));
        await Assert.ThrowsAsync<HarnessModelNotConfiguredException>(
            () => harness.RunAsync(new HarnessRunRequest("   ", "第二次")));

        Assert.False(string.IsNullOrWhiteSpace(gate.Acquired[0]));
        Assert.NotEqual(gate.Acquired[0], gate.Acquired[1]);           // 无状态调用各 run 隔离
        // 抢闸用的号与落进轨迹的号必须是同一个，否则互斥保护不到真正在跑的那条会话。
        Assert.Equal(gate.Acquired[0], traces.Saved[0].SessionId);
        Assert.Equal(gate.Acquired[1], traces.Saved[1].SessionId);
    }

    // 负控：ResolveSessionId 改成「总是生成新号」（覆盖传入值）→ 本条红。
    [Fact]
    public async Task 显式传入的会话号原样使用()
    {
        var traces = new RecordingTraces();
        var harness = Build(new NoModelFactory(), traces);

        await Assert.ThrowsAsync<HarnessModelNotConfiguredException>(
            () => harness.RunAsync(new HarnessRunRequest("keep-me", "你好")));

        Assert.Equal("keep-me", Assert.Single(traces.Saved).SessionId);
    }

    // ── 能力位 ─────────────────────────────────────────────────────────

    // 负控：GetCapabilitiesAsync 把 Llm 写死 true（不读 ResolveAsync 的结果）→ 前半条红。
    // 负控：把 ExecutionControl 那位写死 false → 末条红（有模型没模型都该报「执行控制就绪」）。
    [Fact]
    public async Task 能力位的模型位跟随端点能否解析()
    {
        var withoutModel = Build(new NoModelFactory(), new RecordingTraces());
        var withModel = Build(new FixedFactory(), new RecordingTraces());

        Assert.False((await withoutModel.GetCapabilitiesAsync()).Llm);
        Assert.True((await withModel.GetCapabilitiesAsync()).Llm);
        Assert.True((await withoutModel.GetCapabilitiesAsync()).ExecutionControl);
    }

    // 负控：把 Memory 写死 true、或 Tools 返回空表而不是目录里的名字 → 本条红。
    [Fact]
    public async Task 能力位的记忆上下文与工具取自各自配置源()
    {
        var harness = Build(
            new NoModelFactory(), new RecordingTraces(),
            sessionEnabled: true,
            tools: new FixedCatalog("search", "calculator"),
            context: new StubContext(enabled: false));

        var caps = await harness.GetCapabilitiesAsync();

        Assert.True(caps.Memory);
        Assert.False(caps.Context);
        Assert.Equal(["search", "calculator"], caps.Tools);
    }

    // ── 装配辅助：假模型 + 假依赖，不碰网络也不碰 Host ────────────────────

    private static AgentHarnessService Build(
        IChatClientFactory factory,
        IExecutionTraceWriter traces,
        ISessionRunGate? gate = null,
        bool sessionEnabled = false,
        IToolCatalog? tools = null,
        IRequestContextComposer? context = null)
        => new(
            factory,
            new Mock<IModelRuntime>().Object,
            tools ?? new FixedCatalog(),
            new Mock<IToolExecutionPipeline>().Object,
            context ?? new StubContext(enabled: false),
            new Mock<ISessionStore>().Object,
            gate ?? new OpenGate(),
            Options.Create(new MemoryOptions { SessionEnabled = sessionEnabled }),
            new AsyncLocalMemoryScopeAccessor(),
            new Mock<IAgentExecutionControl>().Object,
            traces,
            NullLoggerFactory.Instance,
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<AgentHarnessService>.Instance);

    private static async Task<List<HarnessStreamEvent>> Collect(
        IAsyncEnumerable<HarnessStreamEvent> events)
    {
        var collected = new List<HarnessStreamEvent>();
        await foreach (var evt in events)
            collected.Add(evt);
        return collected;
    }

    private sealed class RecordingTraces : IExecutionTraceWriter
    {
        public List<ExecutionTrace> Saved { get; } = [];

        public Task<long> SaveAsync(ExecutionTrace trace, CancellationToken cancellationToken = default)
        {
            Saved.Add(trace);
            return Task.FromResult((long)Saved.Count);
        }
    }

    private sealed class NoModelFactory : IChatClientFactory
    {
        public Task<ChatEndpoint?> ResolveAsync(string? modelOverride, CancellationToken cancellationToken)
            => Task.FromResult<ChatEndpoint?>(null);

        public IChatClient GetClient(ChatEndpoint endpoint)
            => throw new InvalidOperationException("未配置模型时不该取 client");
    }

    /// <summary>只服务能力位判据：端点能解析，但本类用例都不会真的去取 client。</summary>
    private sealed class FixedFactory : IChatClientFactory
    {
        public Task<ChatEndpoint?> ResolveAsync(string? modelOverride, CancellationToken cancellationToken)
            => Task.FromResult<ChatEndpoint?>(new ChatEndpoint(null, "http://localhost", "k", "test-model"));

        public IChatClient GetClient(ChatEndpoint endpoint)
            => throw new InvalidOperationException("能力位判据不该取 client");
    }

    private sealed class OpenGate : ISessionRunGate
    {
        public List<string> Acquired { get; } = [];

        public ValueTask<IAsyncDisposable?> TryAcquireAsync(
            string sessionId, CancellationToken cancellationToken = default)
        {
            Acquired.Add(sessionId);
            return ValueTask.FromResult<IAsyncDisposable?>(new Handle());
        }

        private sealed class Handle : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class BusyGate : ISessionRunGate
    {
        public ValueTask<IAsyncDisposable?> TryAcquireAsync(
            string sessionId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IAsyncDisposable?>(null);
    }

    private sealed class FixedCatalog(params string[] names) : IToolCatalog
    {
        public IReadOnlyList<AITool> GetTools() => [];

        public IReadOnlyList<string> GetToolNames() => names;
    }

    /// <summary>只提供配置快照；本类用例都在装配之前就结束，Compose / provider 不该被调用。</summary>
    private sealed class StubContext(bool enabled) : IRequestContextComposer
    {
        public ContextOptions Options { get; } = new() { Enabled = enabled };

        public ContextPlan Compose(ContextRequest request)
            => throw new InvalidOperationException("这条用例不该进入请求装配");

        public ChatHistoryProvider CreateChatHistoryProvider()
            => throw new InvalidOperationException("这条用例不该建历史 provider");
    }
}
