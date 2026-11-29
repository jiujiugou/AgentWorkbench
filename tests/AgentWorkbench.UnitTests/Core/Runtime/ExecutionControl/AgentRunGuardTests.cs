using AgentWorkbench.Runtime.ExecutionControl;
using AgentWorkbench.Shared;
using AgentWorkbench.TestKit;
using Moq;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.ExecutionControl;

/// <summary>
/// 执行控制的判定：跑满 ≠ 答完、重复调用在发出前停、预算按 run 起点计。
/// 对应 F1.1 / F1.3 / F1.4；全部纯逻辑，不装配 Harness、不碰模型。
/// </summary>
public sealed class AgentRunGuardTests
{
    [Fact]
    public void 跑满迭代_必须记_iteration_limit()
    {
        // MaxIterations = 2 → 最后一个允许的工具轮次是 1。
        var guard = new AgentRunGuard(new AgentExecutionControlOptions { MaxIterations = 2 });
        guard.InspectToolCall(new ToolCallObservation(1, "search_knowledge", "{}"));

        var stop = guard.InspectCompletion();

        Assert.NotNull(stop);
        Assert.Equal(AgentRunStatus.IterationLimit, stop.Status);
        Assert.Equal(AgentRunCode.IterationLimit, stop.Code);
        // 负控 [F1.1]：把 InspectCompletion 的 `< MaxIterations - 1` 改成 `<=` → 本条必须红。
    }

    [Fact]
    public void 未跑满就收口_不得判为截断()
    {
        // 对照组：没有它，上面那条即便「永远返回 stop」也照样绿。
        var guard = new AgentRunGuard(new AgentExecutionControlOptions { MaxIterations = 6 });
        guard.InspectToolCall(new ToolCallObservation(0, "search_knowledge", "{}"));

        Assert.Null(guard.InspectCompletion());
        // 负控 [F1.1]：把 InspectCompletion 恒返回 stop → 本条必须红。
    }

    [Fact]
    public void 一次工具都没调用_谈不上一轮跑满()
    {
        var guard = new AgentRunGuard(new AgentExecutionControlOptions { MaxIterations = 1 });

        Assert.Null(guard.InspectCompletion());
        // 负控 [F1.1]：删掉 `_lastIteration < 0` 的提前返回 → 本条必须红。
    }

    [Fact]
    public void 连续同参第三次_在发出前就停()
    {
        var guard = new AgentRunGuard(new AgentExecutionControlOptions { MaxRepeatedToolCalls = 3 });

        Assert.Null(guard.InspectToolCall(new ToolCallObservation(0, "t", """{"q":1}""")));
        Assert.Null(guard.InspectToolCall(new ToolCallObservation(1, "t", """{"q":1}""")));
        var stop = guard.InspectToolCall(new ToolCallObservation(2, "t", """{"q":1}"""));

        Assert.NotNull(stop);
        Assert.Equal(AgentRunStatus.LoopDetected, stop.Status);
        // 第三次即返回 stop → 环会 Terminate 且不执行，实际执行次数 = 2 = 上限 − 1。
        // 负控 [F1.3]：去掉 DetectLoop 的指纹比较 → 本条必须红。
    }

    [Fact]
    public void 中间夹了别的调用_重复计数重来()
    {
        var guard = new AgentRunGuard(new AgentExecutionControlOptions { MaxRepeatedToolCalls = 3 });

        guard.InspectToolCall(new ToolCallObservation(0, "a", "{}"));
        guard.InspectToolCall(new ToolCallObservation(1, "a", "{}"));

        Assert.Null(guard.InspectToolCall(new ToolCallObservation(2, "b", "{}")));
        // 负控 [F1.3]：把指纹改成只记工具名、不记参数 → 本条仍应绿；
        // 改成「不重置 _repeats」→ 本条必须红。
    }

    [Fact]
    public void 重复检测关闭时不判循环()
    {
        var guard = new AgentRunGuard(new AgentExecutionControlOptions { MaxRepeatedToolCalls = 0 });

        for (var i = 0; i < 5; i++)
            Assert.Null(guard.InspectToolCall(new ToolCallObservation(i, "t", "{}")));
        // 负控 [F1.3]：去掉 `<= 0` 的关闭判断 → 本条必须红。
    }

    // 负控：把 DetectLoop 的指纹从「工具名 + 参数」改成只记工具名 → 本条必须红。
    [Fact]
    public void 同一工具换了参数_不算同一次重复调用()
    {
        // 第三条与现有用例同形，区别只在参数不同：参数不同意味着模型在推进任务，不是卡住。
        var guard = new AgentRunGuard(new AgentExecutionControlOptions { MaxRepeatedToolCalls = 3 });

        Assert.Null(guard.InspectToolCall(new ToolCallObservation(0, "t", """{"q":1}""")));
        Assert.Null(guard.InspectToolCall(new ToolCallObservation(1, "t", """{"q":2}""")));
        Assert.Null(guard.InspectToolCall(new ToolCallObservation(2, "t", """{"q":3}""")));
    }

    [Fact]
    public void token预算_按本run起点快照计算()
    {
        var usage = new Mock<IAgentUsageSource>();
        usage.SetupSequence(u => u.GetUsage())
            .Returns(new AgentUsage(0, 0, 0))      // 构造时取一次基线
            .Returns(new AgentUsage(1, 60, 60));   // 判定时读数：本 run 已用 120

        var guard = new AgentRunGuard(
            new AgentExecutionControlOptions { MaxTokensPerRun = 100 }, usage.Object);

        var stop = guard.InspectToolCall(new ToolCallObservation(0, "t", "{}"));

        Assert.NotNull(stop);
        Assert.Equal(AgentRunStatus.BudgetExceeded, stop.Status);
        // 负控 [F1.4]：把「读数 − 基线」改成直接读累计值 → 本条必须红。
    }

    [Fact]
    public void token预算为0_不判()
    {
        var usage = new Mock<IAgentUsageSource>();
        usage.SetupSequence(u => u.GetUsage())
            .Returns(new AgentUsage(0, 0, 0))
            .Returns(new AgentUsage(1, 9999, 9999));

        var guard = new AgentRunGuard(new AgentExecutionControlOptions { MaxTokensPerRun = 0 }, usage.Object);

        Assert.Null(guard.InspectToolCall(new ToolCallObservation(0, "t", "{}")));
        // 负控 [F1.4]：去掉 `<= 0` 的关闭判断 → 本条必须红。
    }

    // 负控：把 DetectBudgetOverage 的 `used <= MaxTokensPerRun` 改成 `<` → 本条必须红。
    [Fact]
    public void token用量刚好等于上限_不算超支()
    {
        // RisingUsage 每次读涨 100：构造时基线 100，判定时读数 200 —— 本 run 正好用掉 100。
        var guard = new AgentRunGuard(
            new AgentExecutionControlOptions { MaxTokensPerRun = 100 }, new RisingUsage(100));

        Assert.Null(guard.InspectToolCall(new ToolCallObservation(0, "t", "{}")));
    }

    // 负控：把 `DetectLoop(call) ?? DetectBudgetOverage()` 的左右交换（预算先判）
    //       → 本条必须红（同时命中时停因码从循环变成预算）。
    [Fact]
    public void 循环与预算同时命中_停因码按源码优先级取循环()
    {
        // RisingUsage 每次读涨 100：构造基线 100；第 1 次判定读数 200（本 run 用 100，未超 150）；
        // 第 2 次判定读数 300（本 run 用 200，已超 150）—— 此刻也正好第 2 次同参重复。
        var guard = new AgentRunGuard(
            new AgentExecutionControlOptions { MaxRepeatedToolCalls = 2, MaxTokensPerRun = 150 },
            new RisingUsage(100));

        Assert.Null(guard.InspectToolCall(new ToolCallObservation(0, "t", "{}")));
        var stop = guard.InspectToolCall(new ToolCallObservation(1, "t", "{}"));

        Assert.NotNull(stop);
        Assert.Equal(AgentRunStatus.LoopDetected, stop.Status);
        Assert.Equal(AgentRunCode.LoopDetected, stop.Code);
        Assert.Equal("repeated_tool_calls", stop.Detail!.Kind);
    }

    // 负控：把 `_lastIteration < 0 || _options.MaxIterations <= 0` 的 `||` 改成 `&&`，
    //       或把 `MaxIterations <= 0` 改成 `< 0` → 本条必须红（0 会被误读成「一次都不许」）。
    [Fact]
    public void 迭代上限0表示不设限_为1时第二步就停()
    {
        // 0 = 关闭迭代上限：任意步数都不产生「跑满」停因。
        var unlimited = new AgentRunGuard(new AgentExecutionControlOptions { MaxIterations = 0 });
        for (var i = 0; i < 5; i++)
            unlimited.InspectToolCall(new ToolCallObservation(i, "t", "{}"));
        Assert.Null(unlimited.InspectCompletion());

        // 1 = 只允许轮次 0：第 1 轮仍在调工具，就是被框架截断。
        var single = new AgentRunGuard(new AgentExecutionControlOptions { MaxIterations = 1 });
        single.InspectToolCall(new ToolCallObservation(1, "t", "{}"));
        var stop = single.InspectCompletion();
        Assert.NotNull(stop);
        Assert.Equal(AgentRunCode.IterationLimit, stop.Code);
    }

    // ══════ 以下五条需要真工具环：守卫必须真的被管线调用、执行体真的没被调 ══════
    // 纯判定证明「算得对」，这几条证明「接上了」。少了它们，守卫可以写得全对却没生效。

    // 负控：把 DetectLoop 的达标判断去掉 → 本条红。
    [Fact]
    public async Task 重复调用到上限时强制收口且带归类码()
    {
        var tool = CountingTool.NoArg("t", () => "ok");
        var model = new ScriptedChatClient().ToolCall("t");
        model.RepeatLast = true;

        var result = await ToolTestHarness.DriveAsync(
            model, tool.Tool, guard: 守卫测具.Create(maxIterations: 6, maxRepeated: 3), maxIterations: 6);

        Assert.Null(result.Thrown);
        Assert.NotNull(result.Run.Stop);
        Assert.Equal(AgentRunStatus.LoopDetected, result.Run.Stop!.Status);
        Assert.Equal(AgentRunCode.LoopDetected, result.Run.Stop.Code);
        Assert.Equal("repeated_tool_calls", result.Run.Stop.Detail!.Kind);
        Assert.Equal(3, result.Run.Stop.Detail.Observed);
        Assert.Equal(3, result.Run.Stop.Detail.Limit);
        Assert.Equal("t", result.Run.Stop.Detail.Subject);
        Assert.Equal(2, tool.Executions);
        Assert.Equal(3, result.Run.Traces.Count);
        Assert.Contains(AgentRunCode.LoopDetected, result.Run.Traces[^1].Error);
    }

    // 负控：把 InspectCompletion 的停因改成 Succeeded/ok → 本条红。
    [Fact]
    public async Task 迭代预算跑满时收尾带iteration_limit()
    {
        var tool = CountingTool.NoArg("t", () => "ok");
        var model = new ScriptedChatClient().ToolCall("t").Reply("被逼收口的答复");
        var guard = 守卫测具.Create(maxIterations: 1, maxRepeated: 0);

        var result = await ToolTestHarness.DriveAsync(
            model, tool.Tool, guard: guard, maxIterations: 1);

        Assert.Equal("被逼收口的答复", result.Text);
        Assert.Equal(1, tool.Executions);
        Assert.Null(result.Run.Stop);
        var stop = guard.InspectCompletion();
        Assert.NotNull(stop);
        Assert.Equal(AgentRunStatus.IterationLimit, stop!.Status);
        Assert.Equal(AgentRunCode.IterationLimit, stop.Code);
        Assert.Equal("iteration_budget", stop.Detail!.Kind);
        Assert.Equal(stop.Detail.Limit, stop.Detail.Observed);
    }

    // 负控：把 DetectBudgetOverage 的达标判断去掉 → 本条红。
    [Fact]
    public async Task 预算耗尽时强制收口且带归类码()
    {
        var tool = CountingTool.NoArg("t", () => "ok");
        var model = new ScriptedChatClient().ToolCall("t").Reply("答复");

        var result = await ToolTestHarness.DriveAsync(
            model, tool.Tool, guard: 守卫测具.Create(maxTokens: 50, usage: new RisingUsage(60)), maxIterations: 6);

        Assert.NotNull(result.Run.Stop);
        Assert.Equal(AgentRunStatus.BudgetExceeded, result.Run.Stop!.Status);
        Assert.Equal(AgentRunCode.BudgetExceeded, result.Run.Stop.Code);
        Assert.Equal("token_budget", result.Run.Stop.Detail!.Kind);
        Assert.Equal(0, tool.Executions);
        Assert.Contains(AgentRunCode.BudgetExceeded, result.Run.Traces[^1].Error);
    }

    // 负控：让 InspectCompletion 不看轮次恒返回停因 → 本条红。
    [Fact]
    public async Task 正常路径不产生停因()
    {
        var guard = 守卫测具.Create();
        var tool = CountingTool.NoArg("t", () => "工具结果");
        var model = new ScriptedChatClient().ToolCall("t").Reply("最终答复");

        var result = await ToolTestHarness.DriveAsync(model, tool.Tool, guard: guard, maxIterations: 6);

        Assert.Equal("最终答复", result.Text);
        Assert.Null(result.Run.Stop);
        Assert.Null(guard.InspectCompletion());
        Assert.Equal("工具结果", Assert.Single(result.Run.Traces).Result);
    }

    // 负控：把 DetectLoop 的 else 分支从「重置为 1」改成「继续累加」→ 本条红。
    [Fact]
    public async Task 夹了别的调用时重复计数重来()
    {
        var a = CountingTool.NoArg("t", () => "A");
        var b = CountingTool.NoArg("other", () => "B");
        var model = new ScriptedChatClient()
            .ToolCall("t").ToolCall("other").ToolCall("t").ToolCall("t")
            .Reply("完成");

        var result = await ToolTestHarness.DriveManyAsync(
            model, [a.Tool, b.Tool], guard: 守卫测具.Create(maxIterations: 6, maxRepeated: 3), maxIterations: 6);

        Assert.Equal("完成", result.Text);
        Assert.Null(result.Run.Stop);
        Assert.Equal(3, a.Executions);
        Assert.Equal(1, b.Executions);
    }
}
