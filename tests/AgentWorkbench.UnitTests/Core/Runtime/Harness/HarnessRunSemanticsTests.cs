using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AgentWorkbench.Observability;
using AgentWorkbench.Runtime.Context;
using AgentWorkbench.Runtime.ExecutionControl;
using AgentWorkbench.Runtime.Harness;
using AgentWorkbench.Runtime.Model;
using AgentWorkbench.Runtime.Session;
using AgentWorkbench.Runtime.Tools;
using AgentWorkbench.Shared;
using AgentWorkbench.TestKit;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Harness;

/// <summary>
/// AgentHarnessService 的「真装配 + 假模型」语义：收尾分类、步骤/迭代号、截断、
/// 事件订阅生命周期、失败归类、会话读写开关。
///
/// 这些行为都需要真的经过 <see cref="ToolExecutionPipeline"/> 与 <see cref="AgentRunGuard"/> 才能触发，
/// 但不需要真模型、也不需要 Host —— 模型换成脚本客户端，守卫/执行控制换成真实现（配置可控）。
/// 与 AgentHarnessServiceTests（准备阶段就结束）和 循环驱动.cs（循环本体）互补，不重复。
/// </summary>
public sealed class HarnessRunSemanticsTests
{
    // ── 收尾分类：环内停因优先于守卫的跑满判定 ────────────────────────

    // 负控：把 `run.Execution.Stop ?? run.Guard.InspectCompletion()` 改成左右交换（或去掉左边）
    //       → 本条的 code 会从 loop_detected 变成 iteration_limit，本条红。
    [Fact]
    public async Task 环内已停且守卫也会报跑满时_采用环内的停因()
    {
        // MaxIterations=2 且 MaxRepeatedToolCalls=2：第 2 轮同参数重复即环内终止（LoopDetected），
        // 同时最后一轮号=1 已到 2-1，守卫生成 InspectCompletion 会报 iteration_limit——两种停因同时成立。
        var model = new ScriptedChatClient().ToolCall("Echo");
        model.RepeatLast = true;
        var traces = new RecordingTraces();
        var fx = Build(
            model,
            tools: [Echo()],
            control: new AgentExecutionControlOptions { MaxIterations = 2, MaxRepeatedToolCalls = 2 },
            traces: traces);

        var result = await fx.Harness.RunAsync(new HarnessRunRequest("s-loop", "一直重复"));

        Assert.Equal(AgentRunStatus.LoopDetected, result.Status);
        Assert.Equal(AgentRunCode.LoopDetected, result.Code);
        // 环内终止时模型没有产出最终文本，答复应为空串而不是占位文案。
        Assert.True(string.IsNullOrEmpty(result.Text));
    }

    // 负控：把 PrepareRunAsync 里「chatClient is IModelUsageSource」的判断去掉（恒走进程级读数）
    //       → 守卫拿到的是 SkewedRuntime 的天量旧读数，基线差为 0，本条不会被预算拦下，红。
    [Fact]
    public async Task 并发风险下_预算读取本次run的用量而不是进程累计()
    {
        // 第一次模型响应就带上 20 token；预算只有 10，工具必须在执行前被拦下。
        var model = new ScriptedChatClient().ToolCall("Echo").Reply("不该到达");
        var traces = new RecordingTraces();
        var fx = Build(
            model,
            tools: [Echo()],
            control: new AgentExecutionControlOptions
            {
                MaxIterations = 6,
                MaxRepeatedToolCalls = 0,
                MaxTokensPerRun = 10,
            },
            traces: traces,
            runtime: new ScopedUsageRuntime(perCall: 20));

        var result = await fx.Harness.RunAsync(new HarnessRunRequest("s-scoped-budget", "预算"));

        Assert.Equal(AgentRunStatus.BudgetExceeded, result.Status);
        Assert.Equal(AgentRunCode.BudgetExceeded, result.Code);
        var blocked = Assert.Single(fx.Pipeline.Last!.Traces);
        Assert.Equal("Echo", blocked.Name);
        Assert.Null(blocked.Result);
        Assert.StartsWith(AgentRunCode.BudgetExceeded, blocked.Error);
    }

    // 负控：去掉 `??` 右边的守卫判定（只用环内 Stop）→ 本条 code 变 null、status 变 succeeded，本条红。
    // 负控：把 `stop?.Status ?? AgentRunStatus.Succeeded` 的左边去掉（恒为 succeeded）→ 本条 status 红。
    [Fact]
    public async Task 环内没停但守卫报跑满时_采用守卫的停因()
    {
        // MaxIterations=1：跑完一轮工具就被框架清空工具收口；环内没 Stop，只有守卫判「跑满」。
        var model = new ScriptedChatClient()
            .ToolCall("Echo")
            .Reply("被逼收口");
        var traces = new RecordingTraces();
        var fx = Build(
            model,
            tools: [Echo()],
            control: new AgentExecutionControlOptions { MaxIterations = 1, MaxRepeatedToolCalls = 0 },
            traces: traces);

        var result = await fx.Harness.RunAsync(new HarnessRunRequest("s-budget", "跑满"));

        Assert.Equal(AgentRunStatus.IterationLimit, result.Status);
        Assert.Equal(AgentRunCode.IterationLimit, result.Code);
    }

    // ── 迭代号与步骤数 ────────────────────────────────────────────────

    // 负控：把 `steps.Count == 0 ? 0 : steps.Max(...) + 1` 的 Max 换成 Min、+1 换成 -1、
    //       或条件恒真/恒假 → 本条红。三步（工具 0、工具 1、助手 2）时必须是 3。
    [Fact]
    public async Task 三步连续迭代时_迭代数取最大迭代号加一()
    {
        var model = new ScriptedChatClient()
            .ToolCall("Echo")
            .ToolCall("Echo")
            .Reply("收口");
        var traces = new RecordingTraces();
        var fx = Build(
            model,
            tools: [Echo()],
            control: new AgentExecutionControlOptions { MaxIterations = 6, MaxRepeatedToolCalls = 0 },
            traces: traces);

        var result = await fx.Harness.RunAsync(new HarnessRunRequest("s-three", "两步工具"));

        Assert.Equal(3, result.Steps.Count);
        Assert.Equal(2, result.Steps[^1].Iteration);
        Assert.Equal(3, result.Iterations);
        Assert.True(Assert.Single(traces.Saved).Complete);   // 正常返回的 run，动作序列完整
    }

    // 负控：把 `steps.Count == 0 ? 0 : ...` 的条件改成恒假 → 空步骤上 Max 抛异常，本条红。
    // 负控：把 RunBlockingBody 的 `response.Text ?? string.Empty` 改成占位文案 → 会多出一条助手步，本条红。
    [Fact]
    public async Task 没有步骤时_迭代数为零且不落助手步()
    {
        var traces = new RecordingTraces();
        var fx = Build(new EmptyReplyClient(), traces: traces);

        var result = await fx.Harness.RunAsync(new HarnessRunRequest("s-empty", "空答复"));

        Assert.Empty(result.Steps);
        Assert.Equal(0, result.Iterations);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(string.Empty, result.Text);
    }

    // 负控：把 assistant 步的 `DefaultIfEmpty(-1).Max() + 1` 的 -1 换成 +1（或 +1 换成 -1）→ 本条红。
    [Fact]
    public async Task 没有工具步时_助手步是第零步()
    {
        var fx = Build(new ScriptedChatClient().Reply("直接答完"));

        var result = await fx.Harness.RunAsync(new HarnessRunRequest("s-one", "不用工具"));

        var assistant = Assert.Single(result.Steps);
        Assert.Equal("assistant", assistant.Kind);
        Assert.Equal(0, assistant.Iteration);
        Assert.Equal(1, result.Iterations);
    }

    // ── 最终答复截断 ───────────────────────────────────────────────────

    // 负控：把 `assistantText.Length > MaxAssistantChars` 改成 >= → 正好等于上界也置截断标志，本条红。
    // 负控：把 Truncate 的 `value is null ? null : ...` 改成恒 null → 结果变 null，本条红。
    [Fact]
    public async Task 答复长度正好等于上界时不截断且标志为假()
    {
        var text = new string('a', 400);
        var fx = Build(new ScriptedChatClient().Reply(text));

        var result = await fx.Harness.RunAsync(new HarnessRunRequest("s-fit", "正好上界"));

        var assistant = Assert.Single(result.Steps);
        Assert.Equal(400, assistant.Result!.Length);
        Assert.False(assistant.Truncated);
    }

    // 负控：把 `assistantText.Length > MaxAssistantChars` 改成 <（永不截断）→ 结果仍是 401 字，本条红。
    // 负控：把 Truncate 的 `value.Length <= MaxAssistantChars ? value : ...` 改成恒取原值 → 结果超长，本条红。
    [Fact]
    public async Task 答复超过上界一字时截断到上界且标志为真()
    {
        var text = new string('b', 401);
        var fx = Build(new ScriptedChatClient().Reply(text));

        var result = await fx.Harness.RunAsync(new HarnessRunRequest("s-over", "超一字"));

        var assistant = Assert.Single(result.Steps);
        Assert.Equal(400, assistant.Result!.Length);
        Assert.True(assistant.Truncated);
    }

    // ── 工具完成事件的订阅生命周期 ────────────────────────────────────

    // 负控：把 `ToolCompleted += onToolCompleted` 改成 -=（订阅失败）→ 流式里收不到工具完成事件，本条红。
    [Fact]
    public async Task 流式一次工具调用产出一条工具完成事件()
    {
        var model = new ScriptedChatClient().ToolCall("Echo").Reply("完成");
        var fx = Build(model, tools: [Echo()]);

        var events = new List<HarnessStreamEvent>();
        await foreach (var evt in fx.Harness.StreamAsync(new HarnessRunRequest("s-tool", "流式工具")))
            events.Add(evt);

        Assert.Single(events, e => e.Kind == HarnessStreamEventKind.ToolCompleted);
    }

    // 负控：把退订的 `-=` 改成 +=（重复订阅），或把 `onToolCompleted is not null` 反过来（不退订）
    //       → run 结束后 ToolCompleted 上仍有订阅者，本条红。
    [Fact]
    public async Task run结束后工具完成事件被退订()
    {
        var fx = Build(new ScriptedChatClient().Reply("答"));

        await fx.Harness.RunAsync(new HarnessRunRequest("s-unsub", "退订"));

        Assert.NotNull(fx.Pipeline.Last);
        Assert.Equal(0, ToolHandlerCount(fx.Pipeline.Last!));
    }

    // ── 会话记忆开关与写回 ─────────────────────────────────────────────

    // 负控：把 `if (_memoryOptions.Value.SessionEnabled)` 取反，或把会话选择的
    //       `SessionEnabled ? GetOrCreate : CreateSession` 条件改为恒真 → 关记忆时仍读写存储，本条红。
    [Fact]
    public async Task 会话记忆关闭时不读写会话存储()
    {
        var sessions = new RecordingSessionStore();
        var fx = Build(
            new ScriptedChatClient().Reply("答"), sessionEnabled: false, sessions: sessions);

        await fx.Harness.RunAsync(new HarnessRunRequest("s-nomem", "无记忆"));

        Assert.Equal(0, sessions.Gets);
        Assert.Equal(0, sessions.Saves);
    }

    // 负控：把 finally 里 `await SaveSessionQuietlyAsync(...)` 整句删掉 → 写回次数为 0，本条红。
    // 负控：把 `session.StateBag.SetValue(AgentSessionKeys.SessionId, ...)` 删掉 → 会话里查不到会话号，本条红。
    [Fact]
    public async Task 会话记忆开启时把会话号写进状态袋并写回一次()
    {
        var sessions = new RecordingSessionStore();
        var fx = Build(
            new ScriptedChatClient().Reply("答"), sessionEnabled: true, sessions: sessions);

        await fx.Harness.RunAsync(new HarnessRunRequest("s-with-mem", "有记忆"));

        Assert.Equal(1, sessions.Gets);
        Assert.Equal(1, sessions.Saves);
        Assert.Equal(
            "s-with-mem",
            sessions.LastSaved!.StateBag.GetValue<string>(AgentSessionKeys.SessionId, null!));
    }

    // 负控：把 SaveSessionQuietlyAsync 的 catch 去掉 → 写回失败会冒泡成 run 失败，本条红。
    [Fact]
    public async Task 会话写回失败不影响run成功()
    {
        var sessions = new RecordingSessionStore(throwOnSave: true);
        var traces = new RecordingTraces();
        var fx = Build(
            new ScriptedChatClient().Reply("答"),
            sessionEnabled: true, sessions: sessions, traces: traces);

        var result = await fx.Harness.RunAsync(new HarnessRunRequest("s-save-fail", "写回失败"));

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Single(traces.Saved);
        Assert.Equal(1, sessions.Saves);   // 确实尝试写回，失败被吞掉
    }

    // ── 取消 / 超时路径 ────────────────────────────────────────────────

    // 负控：把取消路径的 `run?.Execution.Traces ?? []` 去掉左边 → 轨迹里没有已跑完的工具步，本条红。
    // 负控：把轨迹里的错误文案改成空串 → 本条红。
    // 负控：把 PersistRunAsync 的迭代数条件恒真/改成 -1/Min → 迭代数不是 2，本条红。
    [Fact]
    public async Task 取消时保留已跑完的工具步并声明记录不完整()
    {
        var model = new ScriptedChatClient()
            .ToolCall("Echo")
            .ToolCall("Echo")
            .Delay(TimeSpan.FromSeconds(5), "不该到达");
        var traces = new RecordingTraces();
        var fx = Build(
            model,
            tools: [Echo()],
            control: new AgentExecutionControlOptions { MaxIterations = 6, MaxRepeatedToolCalls = 0 },
            traces: traces);

        using var cts = new CancellationTokenSource();
        // 两轮工具在内存里瞬间跑完，第三轮才是 5 秒延迟；留足 1 秒，避免慢机器上取消早于两轮完成。
        cts.CancelAfter(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fx.Harness.RunAsync(new HarnessRunRequest("s-cancel", "慢请求"), cts.Token));

        var trace = Assert.Single(traces.Saved);
        Assert.Equal(AgentRunStatus.Cancelled, trace.Status);
        Assert.False(trace.Complete);
        Assert.False(string.IsNullOrEmpty(trace.Error));
        Assert.Equal(2, trace.Steps.Count);
        Assert.Equal(2, trace.Iterations);
    }

    // 负控：把 `run?.Execution.Traces ?? []` 的 `?? []` 去掉（准备期失败时把 null 传下去）
    //       → 落轨迹时 NRE 被吞、库里没有记录，本条红。
    [Fact]
    public async Task 准备阶段就被取消时仍落一条无步骤的取消轨迹()
    {
        var traces = new RecordingTraces();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var fx = Build(new ScriptedChatClient(), factory: new CancellingFactory(), traces: traces);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fx.Harness.RunAsync(new HarnessRunRequest("s-prep-cancel", "已取消"), cts.Token));

        var trace = Assert.Single(traces.Saved);
        Assert.Equal(AgentRunStatus.Cancelled, trace.Status);
        Assert.Empty(trace.Steps);
    }

    // 负控：把 TimeoutException 分支里的 PersistQuietlyAsync 删掉 → 没有轨迹，本条红。
    // 负控：把该分支的 `complete: false` 改成 true → 轨迹被标成完整，本条红。
    // 负控：把 `sink.Failed` 删掉 → 流式收不到失败事件，本条红。
    [Fact]
    public async Task 单次请求超时_流式产出一条失败事件且轨迹不完整()
    {
        var traces = new RecordingTraces();
        var model = new ScriptedChatClient().Fail(new TimeoutException("请求超时"));
        var fx = Build(model, traces: traces);

        var events = new List<HarnessStreamEvent>();
        await foreach (var evt in fx.Harness.StreamAsync(new HarnessRunRequest("s-model-timeout", "超时")))
            events.Add(evt);

        var failed = Assert.Single(events);
        Assert.Equal(HarnessStreamEventKind.Failed, failed.Kind);
        Assert.Equal(AgentRunStatus.Timeout, failed.Status);
        Assert.False(string.IsNullOrEmpty(failed.Error));

        var trace = Assert.Single(traces.Saved);
        Assert.Equal(AgentRunCode.ModelTimeout, trace.ErrorCode);
        Assert.False(trace.Complete);
    }

    // 负控：把 AgentRunTimeoutException 分支里的 `sink.Failed` 删掉 → 流式收不到失败事件，本条红。
    [Fact]
    public async Task 整轮墙钟超时_流式产出一条失败事件并记run_timeout()
    {
        var traces = new RecordingTraces();
        var fx = Build(
            new ScriptedChatClient().Reply("不该到达"),
            control: new AgentExecutionControlOptions { MaxIterations = 6 },
            runTimeout: true,
            traces: traces);

        var events = new List<HarnessStreamEvent>();
        await foreach (var evt in fx.Harness.StreamAsync(new HarnessRunRequest("s-run-timeout", "整轮超时")))
            events.Add(evt);

        var failed = Assert.Single(events);
        Assert.Equal(HarnessStreamEventKind.Failed, failed.Kind);
        Assert.Equal(AgentRunStatus.Timeout, failed.Status);
        Assert.Equal(AgentRunCode.RunTimeout, Assert.Single(traces.Saved).ErrorCode);
    }

    // 负控：去掉流式 finally 里的 `await producer;` → 消费方提前 break 后立即返回，轨迹还没落库，本条红。
    [Fact]
    public async Task 消费方提前break时_流式出口等生产者收尾再返回()
    {
        var traces = new RecordingTraces();
        var fx = Build(new ChunkThenDelayClient(), traces: traces);

        await foreach (var evt in fx.Harness.StreamAsync(new HarnessRunRequest("s-break", "提前退出")))
        {
            if (evt.Kind == HarnessStreamEventKind.TextDelta)
                break;
        }

        // 生产者负责落轨迹：消费者先走也必须等它写完，否则调用方拿不到这次 run 的记录。
        Assert.Single(traces.Saved);
    }

    // ── 失败归类 ──────────────────────────────────────────────────────

    // 负控：把 `execution?.ToolFailures ?? []` 去掉左边（恒空）→ 归类退化成 unhandled_error，本条红。
    // 负控：Flatten 不展开 AggregateException 内层 → 也退化成 unhandled_error，本条红。
    // 负控：去掉通用 catch 里 `run?.Execution.Traces ?? []` 的左边 → 轨迹没有工具步，本条红。
    [Fact]
    public async Task 工具连续失败越限时_冒泡异常归类为tool_error()
    {
        var model = new ScriptedChatClient().ToolCall("boom");
        model.RepeatLast = true;
        var traces = new RecordingTraces();
        var fx = Build(
            model,
            tools: [ThrowingTool()],
            control: new AgentExecutionControlOptions { MaxIterations = 6, MaxRepeatedToolCalls = 0 },
            traces: traces);

        await Assert.ThrowsAnyAsync<Exception>(
            () => fx.Harness.RunAsync(new HarnessRunRequest("s-tool-error", "工具一直炸")));

        var trace = Assert.Single(traces.Saved);
        Assert.Equal(AgentRunStatus.Failed, trace.Status);
        Assert.Equal(AgentRunCode.ToolError, trace.ErrorCode);
        Assert.NotEmpty(trace.Steps);
    }

    // 负控：把 `ReferenceEquals(...) || (类型相同 && 消息相同)` 的 || 改成 &&，或把类型判断改成 !=
    //       → 同类同消息但不同实例的工具失败认不出来，归类退化成 unhandled_error，本条红。
    [Fact]
    public async Task 同类同消息但不同实例的失败仍归类为tool_error()
    {
        var model = new ScriptedChatClient()
            .ToolCall("boom")
            .Fail(new InvalidOperationException("工具失败X"));
        var traces = new RecordingTraces();
        var fx = Build(model, tools: [ThrowingTool()], traces: traces);

        await Assert.ThrowsAnyAsync<Exception>(
            () => fx.Harness.RunAsync(new HarnessRunRequest("s-dup-type", "模型层同错")));

        Assert.Equal(AgentRunCode.ToolError, Assert.Single(traces.Saved).ErrorCode);
    }

    // 负控：把 `类型相同 && 消息相同` 的 && 改成 || → 只是因为消息相同就误判成工具异常，本条红。
    [Fact]
    public async Task 消息相同但类型不同的失败不归类为tool_error()
    {
        var model = new ScriptedChatClient()
            .ToolCall("boom")
            .Fail(new ArgumentException("工具失败X"));
        var traces = new RecordingTraces();
        var fx = Build(model, tools: [ThrowingTool()], traces: traces);

        await Assert.ThrowsAnyAsync<Exception>(
            () => fx.Harness.RunAsync(new HarnessRunRequest("s-other-type", "模型层异类错")));

        Assert.Equal(AgentRunCode.Unhandled, Assert.Single(traces.Saved).ErrorCode);
    }

    // 负控：Flatten 里不把 InnerException 压栈（去掉 else-if 分支）→ 包装层里的工具失败认不出来，本条红。
    [Fact]
    public async Task 包装异常的内层工具失败仍归类为tool_error()
    {
        var model = new ScriptedChatClient()
            .ToolCall("boom")
            .Fail(new InvalidOperationException(
                "外层包装", new InvalidOperationException("工具失败X")));
        var traces = new RecordingTraces();
        var fx = Build(model, tools: [ThrowingTool()], traces: traces);

        await Assert.ThrowsAnyAsync<Exception>(
            () => fx.Harness.RunAsync(new HarnessRunRequest("s-wrapped", "包装异常")));

        Assert.Equal(AgentRunCode.ToolError, Assert.Single(traces.Saved).ErrorCode);
    }

    // 负控：把 PersistQuietlyAsync 的 catch 去掉 → 落库异常会替代原始异常冒出去（异常类型变化），本条红。
    [Fact]
    public async Task 落库自身报错时仍抛原始异常()
    {
        var fx = Build(
            new ScriptedChatClient().Fail(new InvalidOperationException("模型的错")),
            traces: new ThrowingTraces());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fx.Harness.RunAsync(new HarnessRunRequest("s-persist-fail", "落库炸了")));

        Assert.Equal("模型的错", ex.Message);
    }

    // ── 流式用量累加 ──────────────────────────────────────────────────

    // 负控：把 Accumulate 的条件恒真/恒假、`incoming is null` 取反、`+` 改成 `-` → 轨迹里的用量不对，本条红。
    [Fact]
    public async Task 流式多片用量被累加进轨迹()
    {
        var traces = new RecordingTraces();
        var fx = Build(new UsageStreamClient(), traces: traces);

        await foreach (var _ in fx.Harness.StreamAsync(new HarnessRunRequest("s-usage", "带用量")))
        {
        }

        var trace = Assert.Single(traces.Saved);
        Assert.Equal(13L, trace.InputTokens);
        Assert.Equal(7L, trace.OutputTokens);
    }

    // ── 装配辅助 ──────────────────────────────────────────────────────

    private sealed record Fixture(AgentHarnessService Harness, CapturingPipeline Pipeline);

    private static Fixture Build(
        IChatClient model,
        IReadOnlyList<AITool>? tools = null,
        bool sessionEnabled = false,
        AgentExecutionControlOptions? control = null,
        bool runTimeout = false,
        IExecutionTraceWriter? traces = null,
        RecordingSessionStore? sessions = null,
        ISessionRunGate? gate = null,
        IChatClientFactory? factory = null,
        IModelRuntime? runtime = null)
    {
        var memory = new MemoryOptions { SessionEnabled = sessionEnabled };
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();

        var contextServices = new ServiceCollection();
        contextServices.AddLogging();
        contextServices.AddNitroContext(new ConfigurationBuilder().Build());
        var context = contextServices.BuildServiceProvider().GetRequiredService<IRequestContextComposer>();

        var pipeline = new CapturingPipeline(new ToolExecutionPipeline(
            Options.Create(new ToolExecutionOptions()),
            new AllowAll(),
            NullLoggerFactory.Instance,
            services));

        var store = sessions ?? new RecordingSessionStore();
        var controlOptions = control ?? new AgentExecutionControlOptions
        {
            MaxIterations = 6,
            TimeoutSeconds = 5,
            MaxRepeatedToolCalls = 0
        };

        var harness = new AgentHarnessService(
            factory ?? new FixedFactory(model),
            runtime ?? new PassthroughRuntime(),
            new FixedCatalog(tools ?? []),
            pipeline,
            context,
            store,
            gate ?? new OpenGate(),
            Options.Create(memory),
            new AsyncLocalMemoryScopeAccessor(),
            new RunControl(controlOptions, runTimeout),
            traces ?? new RecordingTraces(),
            NullLoggerFactory.Instance,
            services,
            NullLogger<AgentHarnessService>.Instance);

        return new Fixture(harness, pipeline);
    }

    private static AITool Echo()
        => AIFunctionFactory.Create(() => "ok", "Echo", "测试用回声工具");

    private static AITool ThrowingTool()
        => AIFunctionFactory.Create(
            (Func<string>)(() => throw new InvalidOperationException("工具失败X")),
            "boom", "总是抛异常的工具");

    /// <summary>事件是字段式 event，后备字段与事件同名；用反射数订阅者，验证 run 结束后没有残留。</summary>
    private static int ToolHandlerCount(ToolExecutionRun run)
    {
        var field = typeof(ToolExecutionRun).GetField(
            "ToolCompleted", BindingFlags.Instance | BindingFlags.NonPublic);
        return (field?.GetValue(run) as Delegate)?.GetInvocationList().Length ?? 0;
    }

    // ── 假件（全部写在测试文件内） ────────────────────────────────────

    private sealed class RecordingTraces : IExecutionTraceWriter
    {
        public List<ExecutionTrace> Saved { get; } = [];

        public Task<long> SaveAsync(ExecutionTrace trace, CancellationToken cancellationToken = default)
        {
            Saved.Add(trace);
            return Task.FromResult((long)Saved.Count);
        }
    }

    private sealed class ThrowingTraces : IExecutionTraceWriter
    {
        public Task<long> SaveAsync(ExecutionTrace trace, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("轨迹写库失败");
    }

    private sealed class RecordingSessionStore(bool throwOnSave = false) : ISessionStore
    {
        public int Gets { get; private set; }
        public int Saves { get; private set; }
        public AgentSession? LastSaved { get; private set; }

        public async Task<AgentSession> GetOrCreateAsync(
            string sessionId, ISessionFactory factory, CancellationToken cancellationToken = default)
        {
            Gets++;
            return await factory.CreateAsync(cancellationToken);
        }

        public Task SaveAsync(
            string sessionId, ISessionFactory factory, AgentSession session,
            CancellationToken cancellationToken = default)
        {
            Saves++;
            LastSaved = session;
            return throwOnSave
                ? Task.FromException(new InvalidOperationException("会话写库失败"))
                : Task.CompletedTask;
        }
    }

    /// <summary>捕获管线产出的 ToolExecutionRun，供「订阅是否残留」断言。</summary>
    private sealed class CapturingPipeline(ToolExecutionPipeline inner) : IToolExecutionPipeline
    {
        public ToolExecutionRun? Last { get; private set; }

        public ToolExecutionRun Create(IChatClient innerClient, ToolExecutionLimits limits)
            => Last = inner.Create(innerClient, limits);
    }

    private sealed class FixedFactory(IChatClient client) : IChatClientFactory
    {
        public Task<ChatEndpoint?> ResolveAsync(string? modelOverride, CancellationToken cancellationToken)
            => Task.FromResult<ChatEndpoint?>(new ChatEndpoint(null, "http://localhost", "k", "test-model"));

        public IChatClient GetClient(ChatEndpoint endpoint) => client;
    }

    /// <summary>准备阶段就被取消的工厂：取端点前先看令牌。</summary>
    private sealed class CancellingFactory : IChatClientFactory
    {
        public Task<ChatEndpoint?> ResolveAsync(string? modelOverride, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<ChatEndpoint?>(new ChatEndpoint(null, "http://localhost", "k", "test-model"));
        }

        public IChatClient GetClient(ChatEndpoint endpoint)
            => throw new InvalidOperationException("取消路径不该取 client");
    }

    private sealed class PassthroughRuntime : IModelRuntime
    {
        public IChatClient Wrap(IChatClient innerClient) => innerClient;

        public ModelUsageSnapshot GetUsage() => new(0, 0, 0);
    }

    /// <summary>
    /// 有「本次 run 专用用量」的运行时：进程级读数故意报天量，若 Harness 退回进程累计，
    /// 守卫的基线差永远是 0，预算就不会触发——这条装配判据因此能把两条口径分开。
    /// </summary>
    private sealed class ScopedUsageRuntime(long perCall) : IModelRuntime
    {
        public IChatClient Wrap(IChatClient innerClient) => new ScopedUsageClient(innerClient, perCall);

        public ModelUsageSnapshot GetUsage() => new(999, 999_000, 999_000);
    }

    private sealed class ScopedUsageClient(IChatClient inner, long perCall) : IChatClient, IModelUsageSource
    {
        private long _tokens;

        public ModelUsageSnapshot GetUsage() => new(0, _tokens, 0);

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var response = await inner.GetResponseAsync(messages, options, cancellationToken);
            _tokens += perCall;
            return response;
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var update in inner.GetStreamingResponseAsync(messages, options, cancellationToken))
                yield return update;
            _tokens += perCall;
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => inner.GetService(serviceType, serviceKey);

        public void Dispose() => inner.Dispose();
    }

    private sealed class FixedCatalog(IReadOnlyList<AITool> tools) : IToolCatalog
    {
        public IReadOnlyList<AITool> GetTools() => tools;

        public IReadOnlyList<string> GetToolNames() => tools.Select(t => t.Name).ToList();
    }

    private sealed class AllowAll : IToolApprovalPolicy
    {
        public ToolApprovalMode Decision(string toolName) => ToolApprovalMode.Auto;
    }

    /// <summary>执行控制：真守卫（配置受控），执行体不加墙钟，例外情况下直接抛 run 超时。</summary>
    private sealed class RunControl(AgentExecutionControlOptions options, bool runTimeout) : IAgentExecutionControl
    {
        public int MaxIterations => options.MaxIterations;

        public int TimeoutSeconds => options.TimeoutSeconds;

        public IAgentRunGuard CreateGuard(IAgentUsageSource? usage = null) => new AgentRunGuard(options, usage);

        public Task<T> ExecuteAsync<T>(
            Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken = default)
            => runTimeout
                ? Task.FromException<T>(new AgentRunTimeoutException(1))
                : action(cancellationToken);
    }

    private sealed class OpenGate : ISessionRunGate
    {
        public ValueTask<IAsyncDisposable?> TryAcquireAsync(
            string sessionId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IAsyncDisposable?>(new Handle());

        private sealed class Handle : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>返回一条没有文本、没有工具调用的答复：走「零步骤」分支。</summary>
    private sealed class EmptyReplyClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, new List<AIContent>())));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    /// <summary>先产一片文本，再等一会儿产第二片——让消费方有机会在第一片后提前 break。</summary>
    private sealed class ChunkThenDelayClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "不该走同步出口")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("第一片")]);
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("第二片")]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    /// <summary>两片各带用量：验 Accumulate 的逐片累加。</summary>
    private sealed class UsageStreamClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "同步出口")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return new ChatResponseUpdate(ChatRole.Assistant,
            [
                new TextContent("第一"),
                new UsageContent(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 })
            ]);
            yield return new ChatResponseUpdate(ChatRole.Assistant,
            [
                new TextContent("第二"),
                new UsageContent(new UsageDetails { InputTokenCount = 3, OutputTokenCount = 2 })
            ]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
