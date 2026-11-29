using System.Text.Json;
using AgentWorkbench.Runtime.ExecutionControl;
using AgentWorkbench.Runtime.Tools;
using AgentWorkbench.Shared;
using AgentWorkbench.TestKit;
using Microsoft.Extensions.AI;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Tools;

// 按被测类组织：一个类一个文件。方法按行为分组，与文档小节的对应关系写在
// docs/kb/contracts/tools.toml 的 evidence.cases 里，不在文件头重复一遍。
// 两条共同纪律：每条先给不触发的绿对照，防止断言恒真；每个注释写明改哪里会红。

/// <summary>
/// ToolExecutionPipeline：工具调用进入实现之前的全部控制——开账、守卫、校验、审批、
/// 执行、收口、否决、回填、异常旁路，以及每条路径的轨迹收口。
/// </summary>
public sealed class ToolExecutionPipelineTests
{
    // ══════ 开账 ══════

    // 负控：把 BeginCall 里的 Arguments 去掉 → 本条红。
    [Fact]
    public async Task 前置拒绝后仍能还原模型请求的参数()
    {
        var tool = CountingTool.OneArg("calc", input => "不该执行");
        var model = new ScriptedChatClient()
            .ToolCall("calc", new Dictionary<string, object?> { ["input"] = "PO-1" })
            .Reply("换路");

        var result = await PipelineDriver.DriveAsync(
            model, tool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Deny));

        Assert.Equal(0, tool.Executions);
        var trace = Assert.Single(result.Run.Traces);
        Assert.Equal("calc", trace.Name);
        using var args = JsonDocument.Parse(trace.Arguments!);
        Assert.Equal("PO-1", args.RootElement.GetProperty("input").GetString());
        Assert.Equal(ToolApprovalCodes.PolicyDenied, trace.Error);
    }

    // ══════ 参数校验 ══════

    // 负控：在 InvokeAsync 之前去掉按结构校验 → 执行体被调用、Error 为空，本条红。
    [Fact]
    public async Task 畸形参数在调用前被挡下并回填可归因拒绝码()
    {
        var okTool = CountingTool.OneArg("calc", input => "结果:" + input);
        var okInner = new ScriptedChatClient()
            .ToolCall("calc", new Dictionary<string, object?> { ["input"] = "1+2" })
            .Reply("完成");
        var ok = await PipelineDriver.DriveAsync(
            okInner, okTool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Auto));
        Assert.Equal(1, okTool.Executions);
        Assert.Null(ok.Run.Traces[0].Error);

        var badTool = CountingTool.OneArg("calc", _ => "不该被执行");
        var badInner = new ScriptedChatClient()
            .ToolCall("calc", new Dictionary<string, object?> { ["input"] = 12345 })
            .Reply("换路");
        var bad = await PipelineDriver.DriveAsync(
            badInner, badTool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Auto));

        Assert.NotEmpty(bad.Run.Traces);
        Assert.Equal(ToolValidationCodes.ArgumentValidationFailed, bad.Run.Traces[0].Error);
        Assert.Equal(0, badTool.Executions);
    }

    // ══════ 工具级审批 ══════

    [Fact]
    public async Task 请求审批但没有审批者时拒绝且不执行工具()
    {
        var tool = CountingTool.NoArg("allowed_tool", () => "不该被执行");
        var model = new ScriptedChatClient().ToolCall("allowed_tool").Reply("换路");

        var result = await PipelineDriver.DriveAsync(
            model, tool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Ask));

        Assert.Equal(0, tool.Executions);
        Assert.Single(result.Run.Traces);
        Assert.Equal(ToolApprovalCodes.Unavailable, result.Run.Traces[0].Error);
        Assert.NotNull(result.Run.Traces[0].Result);
    }

    [Fact]
    public async Task 策略直接拒绝时不执行工具()
    {
        var tool = CountingTool.NoArg("allowed_tool", () => "不该被执行");
        var model = new ScriptedChatClient().ToolCall("allowed_tool").Reply("换路");

        var result = await PipelineDriver.DriveAsync(
            model, tool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Deny));

        Assert.Equal(0, tool.Executions);
        Assert.Single(result.Run.Traces);
        Assert.Equal(ToolApprovalCodes.PolicyDenied, result.Run.Traces[0].Error);
    }

    [Fact]
    public async Task 自动放行时不打扰审批者()
    {
        var approver = new StubApprover(approved: true);
        var tool = CountingTool.NoArg("allowed_tool", () => "已执行");
        var model = new ScriptedChatClient().ToolCall("allowed_tool").Reply("完成");

        await PipelineDriver.DriveAsync(
            model, tool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Auto), approver: approver);

        Assert.Equal(1, tool.Executions);
        Assert.Equal(0, approver.Calls);
    }

    // 负控：把 InspectApprovalAsync 里 `approved ? null : UserDenied` 改成恒返回 null → 本条红。
    [Fact]
    public async Task 人工批准后只执行一次()
    {
        var approver = new StubApprover(approved: true);
        var tool = CountingTool.NoArg("allowed_tool", () => "已执行");
        var model = new ScriptedChatClient().ToolCall("allowed_tool").Reply("完成");

        var result = await PipelineDriver.DriveAsync(
            model, tool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Ask), approver: approver);

        Assert.Equal(1, approver.Calls);
        Assert.Equal(1, tool.Executions);
        Assert.Null(Assert.Single(result.Run.Traces).Error);
    }

    // 负控：把 `approved ? null : UserDenied` 改成 `approved ? null : Unavailable` → 本条红。
    [Fact]
    public async Task 人工拒绝时不执行且归类为用户拒绝()
    {
        var approver = new StubApprover(approved: false);
        var tool = CountingTool.NoArg("allowed_tool", () => "不该被执行");
        var model = new ScriptedChatClient().ToolCall("allowed_tool").Reply("换路");

        var result = await PipelineDriver.DriveAsync(
            model, tool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Ask), approver: approver);

        Assert.Equal(1, approver.Calls);
        Assert.Equal(0, tool.Executions);
        Assert.Equal(ToolApprovalCodes.UserDenied, result.Run.Traces[0].Error);
    }

    // 负控：去掉 InspectApprovalAsync 里的 `.WaitAsync(timeout, token)` → 本条会挂住不返回（超时失败）。
    [Fact]
    public async Task 审批超时按不可用拒绝且不执行()
    {
        // 永不完成的审批：没有 timer、不占线程，被 WaitAsync 放弃后自然作废。
        var never = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var approver = new StubApprover((_, _) => never.Task);
        var tool = CountingTool.NoArg("allowed_tool", () => "不该被执行");
        var model = new ScriptedChatClient().ToolCall("allowed_tool").Reply("换路");

        var result = await PipelineDriver.DriveAsync(
            model, tool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Ask),
            approver: approver, approvalTimeoutSeconds: 1);

        Assert.Equal(1, approver.Calls);
        Assert.Equal(0, tool.Executions);
        Assert.Equal(ToolApprovalCodes.Unavailable, result.Run.Traces[0].Error);
    }

    // 负控：把 `catch (Exception)` 分支改成 `rethrow` 或 `return null` → 本条红。
    [Fact]
    public async Task 审批通道故障按不可用拒绝且不执行()
    {
        var approver = new StubApprover((_, _) =>
            throw new InvalidOperationException("审批通道断开"));
        var tool = CountingTool.NoArg("allowed_tool", () => "不该被执行");
        var model = new ScriptedChatClient().ToolCall("allowed_tool").Reply("换路");

        var result = await PipelineDriver.DriveAsync(
            model, tool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Ask), approver: approver);

        Assert.Equal(0, tool.Executions);
        Assert.Equal(ToolApprovalCodes.Unavailable, result.Run.Traces[0].Error);
    }

    // 负控：把 `catch (OperationCanceledException) when (token.IsCancellationRequested) throw;`
    // 删掉（或被上面的 catch (Exception) 吞成 Unavailable）→ 本条红。
    [Fact]
    public async Task 调用方取消原样抛不被记成审批拒绝()
    {
        using var cts = new CancellationTokenSource();
        var approver = new StubApprover(async (_, ct) =>
        {
            await cts.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
            return true;
        });
        var tool = CountingTool.NoArg("allowed_tool", () => "不该被执行");
        var model = new ScriptedChatClient().ToolCall("allowed_tool").Reply("换路");

        var pipeline = PipelineDriver.NewPipeline(new FixedApprovalPolicy(ToolApprovalMode.Ask));
        var run = pipeline.Create(model, new ToolExecutionLimits(4, Approver: approver));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            run.Client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "开始")],
                new ChatOptions { Tools = [tool.Tool] },
                cts.Token));

        Assert.Equal(0, tool.Executions);
        Assert.DoesNotContain(run.Traces, t => t.Error == ToolApprovalCodes.Unavailable);
    }

    // ══════ 工具执行 ══════

    // 负控：FunctionInvoker 里不调 context.Function.InvokeAsync → 本条红。
    [Fact]
    public async Task 模型给工具调用时把它执行掉()
    {
        var tool = CountingTool.NoArg("allowed_tool", () => "工具结果");
        var model = new ScriptedChatClient().ToolCall("allowed_tool").Reply("好了");

        var result = await ToolTestHarness.DriveAsync(model, tool.Tool);

        Assert.Equal(1, tool.Executions);
        Assert.Single(result.Run.Traces);
        Assert.Empty(result.Run.UnknownCalls);
        Assert.Equal("allowed_tool", result.Run.Traces[0].Name);
    }

    // 负控：把模型返回的文本丢掉（只取轨迹里的最后一条）→ 本条红。
    [Fact]
    public async Task 模型只给文本时原样交给下一格()
    {
        var tool = CountingTool.NoArg("allowed_tool", () => "工具结果");
        var model = new ScriptedChatClient().Reply("  纯文本答复  ");

        var result = await ToolTestHarness.DriveAsync(model, tool.Tool);

        Assert.Empty(result.Run.Traces);
        Assert.Equal("  纯文本答复  ", result.Text);
    }

    // ══════ 成功收口 ══════

    // 负控：BeginCall 丢掉 Arguments，或 CompleteCall 不写 Result / Truncated → 本条红。
    [Fact]
    public async Task 工具调用的参数与结果原样进轨迹()
    {
        var tool = CountingTool.OneArg("allowed_tool", input => $"已查到 {input}");
        var model = new ScriptedChatClient()
            .ToolCall("allowed_tool", new Dictionary<string, object?> { ["input"] = "PO-1" })
            .Reply("好了");

        var result = await ToolTestHarness.DriveAsync(model, tool.Tool);

        Assert.Equal(1, tool.Executions);
        var trace = Assert.Single(result.Run.Traces);
        Assert.Equal("allowed_tool", trace.Name);
        using var args = JsonDocument.Parse(trace.Arguments!);
        Assert.Equal("PO-1", args.RootElement.GetProperty("input").GetString());
        Assert.Equal("已查到 PO-1", trace.Result);
        Assert.Null(trace.Error);
        Assert.False(trace.Truncated);
    }

    // 负控：把 Truncate(text) 改回 result → 本条红。
    [Fact]
    public async Task 结果进模型前有内容上界()
    {
        const int bound = 120;
        var payload = new string('A', 600);
        var tool = CountingTool.NoArg("search", () => payload);
        var inner = new ScriptedChatClient().ToolCall("search").Reply("完成");

        var result = await PipelineDriver.DriveAsync(
            inner, tool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Auto), maxResultChars: bound);

        Assert.Equal(2, inner.CallCount);
        Assert.Equal(1, tool.Executions);
        Assert.Equal(bound, result.Run.Traces[0].Result!.Length);
        var seen = ToolTestHarness.ResultPayload(inner.Requests[1]);
        Assert.True(seen.Contains(payload[..bound], StringComparison.Ordinal));
        Assert.False(seen.Contains(payload[..(bound + 1)], StringComparison.Ordinal));
    }

    // 负控：CompleteCall 里 ToolCompleted 改传 completed（截断版）→ 本条红。
    [Fact]
    public async Task 完成事件携带完整结果而轨迹存截断版()
    {
        const int bound = 20;
        var payload = new string('X', 200);
        var tool = CountingTool.NoArg("allowed_tool", () => payload);
        var model = new ScriptedChatClient().ToolCall("allowed_tool").Reply("完成");

        var pipeline = PipelineDriver.NewPipeline(
            new FixedApprovalPolicy(ToolApprovalMode.Auto), maxResultChars: bound);
        var run = pipeline.Create(model, new ToolExecutionLimits(MaxIterations: 4));
        ToolCallTrace? completed = null;
        run.ToolCompleted += trace => completed = trace;
        await run.Client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "开始")],
            new ChatOptions { Tools = [tool.Tool] });

        Assert.NotNull(completed);
        Assert.Equal(payload, completed!.Result);
        Assert.Equal(bound, run.Traces[0].Result!.Length);
        Assert.True(run.Traces[0].Truncated);
    }

    // ══════ 结果回填 ══════

    // 负控：FunctionInvoker 不把结果 return 给 MEA（改为 return null）→ 本条红。
    [Fact]
    public async Task 工具结果回填给模型()
    {
        var tool = CountingTool.NoArg("allowed_tool", () => "工具结果");
        var model = new ScriptedChatClient().ToolCall("allowed_tool").Reply("好了");

        var result = await ToolTestHarness.DriveAsync(model, tool.Tool);

        Assert.Equal(1, tool.Executions);
        Assert.Equal(2, model.CallCount);
        var results = model.Requests[1]
            .SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>()
            .ToList();
        Assert.Single(results);
        Assert.Equal("call_1", results[0].CallId);
        Assert.Contains("工具结果", results[0].Result?.ToString());
    }

    // ══════ 异常旁路 ══════

    // 负控：把装配里的 FunctionInvokingChatClient 拿掉 → 异常冒出，Thrown 非空，本条红。
    // 工具异常不能被轨迹 Error 冒充证据：轨迹即使异常冒泡也会有 Error。
    [Fact]
    public async Task 工具异常仍被转成结果消息回填且不炸整轮()
    {
        var okTool = CountingTool.NoArg("ok", () => "正常结果");
        var okInner = new ScriptedChatClient().ToolCall("ok").Reply("完成");
        var ok = await PipelineDriver.DriveAsync(
            okInner, okTool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Auto));
        Assert.Null(ok.Thrown);
        Assert.Equal(2, okInner.CallCount);
        Assert.True(okInner.LastRequest.SelectMany(m => m.Contents).Any(c => c is FunctionResultContent));

        var boom = CountingTool.NoArg("boom", () => throw new InvalidOperationException("工具内部炸了"));
        var inner = new ScriptedChatClient().ToolCall("boom").Reply("收到失败，换路");
        var result = await PipelineDriver.DriveAsync(
            inner, boom.Tool, new FixedApprovalPolicy(ToolApprovalMode.Auto));

        Assert.Equal(1, boom.Executions);
        Assert.Single(result.Run.ToolFailures);
        Assert.NotEmpty(result.Run.Traces);
        Assert.Null(result.Run.Traces[0].Result);
        Assert.Contains("工具内部炸了", result.Run.Traces[0].Error ?? string.Empty);
        Assert.Null(result.Thrown);
        Assert.Equal(2, inner.CallCount);
        Assert.True(inner.LastRequest.SelectMany(m => m.Contents).Any(c => c is FunctionResultContent));

        // 防恒真：模型层自己失败时 Thrown 必须非空。
        var modelFail = new ScriptedChatClient()
            .ToolCall("ok").Fail(new InvalidOperationException("模型层失败"));
        var failed = await PipelineDriver.DriveAsync(
            modelFail, okTool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Auto));
        Assert.NotNull(failed.Thrown);
    }

    // ══════ 结果否决 ══════

    // 负控：把 ToolExecutionPipeline 里的 context.Terminate = true 删掉 → inner.CallCount 变 2，第一条红。
    // 负控：把 run.StopAt(veto) 删掉 → Run.Stop 为 null，第一条红。
    [Fact]
    public async Task 否决后停环且结果保留仍是证据()
    {
        var tool = CountingTool.NoArg("search", () => "命中三条但都不足以支撑结论");
        var inner = new ScriptedChatClient().ToolCall("search").Reply("我查过了");
        var veto = new AlwaysVeto("insufficient_evidence");

        var result = await PipelineDriver.DriveAsync(
            inner, tool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Auto), veto: veto);

        Assert.Equal(1, tool.Executions);
        // 被否决的那次命中本身就是证据：先落轨迹，再判否决。
        var trace = Assert.Single(result.Run.Traces);
        Assert.NotNull(trace.Result);
        Assert.Contains("不足以支撑", trace.Result);
        // 停因单独记录，不能从返回值或异常里推断出来。
        Assert.NotNull(result.Run.Stop);
        Assert.Equal("insufficient_evidence", result.Run.Stop!.Code);
        // Terminate 生效：本轮不再回问模型。
        Assert.Equal(1, inner.CallCount);
    }

    // 绿对照：同一装配下不否决，环照常继续——证明上面「停住」不是驱动的必然结果。
    [Fact]
    public async Task 不否决时环继续且没有停因()
    {
        var tool = CountingTool.NoArg("search", () => "命中三条，证据充分");
        var inner = new ScriptedChatClient().ToolCall("search").Reply("我查过了");

        var result = await PipelineDriver.DriveAsync(
            inner, tool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Auto));

        Assert.Equal(1, tool.Executions);
        Assert.Null(result.Run.Stop);
        Assert.Equal(2, inner.CallCount);
    }

    // 负控：把 ToolExecutionPipeline 里 limits.Veto?.Inspect(..., text) 改成传 Truncate(text) → 本条红。
    [Fact]
    public async Task 否决读到的是未截断全文而轨迹仍是截断版()
    {
        const int bound = 120;
        var payload = new string('A', 600);
        var tool = CountingTool.NoArg("search", () => payload);
        var inner = new ScriptedChatClient().ToolCall("search").Reply("完成");
        var veto = new AlwaysVeto("insufficient_evidence");

        var result = await PipelineDriver.DriveAsync(
            inner, tool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Auto),
            veto: veto, maxResultChars: bound);

        // 判断不能建立在可能已经丢了内容的文本上。
        Assert.Equal(600, veto.LastSeen?.Length);
        Assert.Equal(bound, Assert.Single(result.Run.Traces).Result!.Length);
    }

    private sealed class AlwaysVeto(string code) : IToolResultVeto
    {
        public string? LastSeen { get; private set; }

        public AgentRunStop? Inspect(string toolName, string? result)
        {
            LastSeen = result;
            return new AgentRunStop("Limited", code, "证据不足，停止本轮");
        }
    }

    // ══════ 轨迹收口 ══════

    // 负控：删掉任一支里的 run.CompleteCall(...) → 该分支轨迹的 Result 与 Error 双空，对应 InlineData 变红。
    [Theory]
    [InlineData("守卫拒绝", 0)]
    [InlineData("参数校验拒绝", 0)]
    [InlineData("审批拒绝", 0)]
    [InlineData("工具异常", 1)]
    [InlineData("执行成功", 1)]
    public async Task 五条路径都留下一条已收口的轨迹(string path, int expectedExecutions)
    {
        var (inner, tool, approval, guard) = Build(path);

        var result = await PipelineDriver.DriveAsync(
            inner, tool.Tool, approval, guard: guard);

        Assert.Equal(expectedExecutions, tool.Executions);
        var trace = Assert.Single(result.Run.Traces);
        Assert.True(trace.Result is not null || trace.Error is not null,
            $"{path} 没有收口：结果与错误都为空，账本会留下无法解释的未完成记录");
    }

    private static (ScriptedChatClient Inner, CountingTool Tool, IToolApprovalPolicy Approval, IAgentRunGuard? Guard)
        Build(string path)
    {
        var auto = new FixedApprovalPolicy(ToolApprovalMode.Auto);
        return path switch
        {
            "守卫拒绝" => (
                new ScriptedChatClient().ToolCall("calc").Reply("完成"),
                CountingTool.NoArg("calc", () => "不会被执行"),
                auto,
                new StopGuard()),
            "参数校验拒绝" => (
                new ScriptedChatClient()
                    .ToolCall("calc", new Dictionary<string, object?> { ["input"] = 12345 })
                    .Reply("换路"),
                CountingTool.OneArg("calc", input => "不该被执行"),
                auto,
                null),
            "审批拒绝" => (
                new ScriptedChatClient().ToolCall("calc").Reply("换路"),
                CountingTool.NoArg("calc", () => "不该被执行"),
                new FixedApprovalPolicy(ToolApprovalMode.Deny),
                null),
            "工具异常" => (
                new ScriptedChatClient().ToolCall("calc").Reply("收到失败"),
                CountingTool.NoArg("calc", () => throw new InvalidOperationException("工具内部炸了")),
                auto,
                null),
            "执行成功" => (
                new ScriptedChatClient().ToolCall("calc").Reply("完成"),
                CountingTool.NoArg("calc", () => "正常结果"),
                auto,
                null),
            _ => throw new ArgumentOutOfRangeException(nameof(path), path, "未知路径")
        };
    }

    private sealed class StopGuard : IAgentRunGuard
    {
        public AgentRunStop? InspectToolCall(ToolCallObservation call)
            => new("Limited", "guard_stop", "测试守卫要求提前终止");

        public AgentRunStop? InspectCompletion() => null;
    }

    // ══════ ToolExecutionLimits 与框架选项 ══════

    // 负控：把 AllowConcurrentInvocation 或 TerminateOnUnknownCalls 的默认改成 true → 本条红。
    [Fact]
    public void 限额默认不允许并发调用且不吞未知工具()
    {
        var limits = new ToolExecutionLimits(6);

        Assert.False(limits.AllowConcurrentInvocation);
        Assert.False(limits.TerminateOnUnknownCalls);
        Assert.Equal(3, limits.MaxConsecutiveErrorsPerRequest);
        Assert.Null(limits.Approver);
        Assert.Null(limits.Guard);
        Assert.Null(limits.Veto);
    }

    // 负控：Create 里不把 limits 的选项赋给 FunctionInvokingChatClient → 四个断言之一变红。
    // 这里验的是「本格把显式值传了下去」；这些值该是多少由 ② 的循环驱动装配守，两者不重复。
    [Fact]
    public void 显式传入的选项真的落到框架的调用环上()
    {
        var limits = new ToolExecutionLimits(
            MaxIterations: 7,
            MaxConsecutiveErrorsPerRequest: 5,
            AllowConcurrentInvocation: true,
            TerminateOnUnknownCalls: true);
        var run = PipelineDriver.NewPipeline(new FixedApprovalPolicy(ToolApprovalMode.Auto))
            .Create(new ScriptedChatClient(), limits);

        var invoking = Assert.IsType<FunctionInvokingChatClient>(run.Client);
        Assert.Equal((int?)7, invoking.MaximumIterationsPerRequest);
        Assert.Equal((int?)5, invoking.MaximumConsecutiveErrorsPerRequest);
        Assert.True(invoking.AllowConcurrentInvocation);
        Assert.True(invoking.TerminateOnUnknownCalls);
    }

    // ══════ 参数类型校验（按声明形状） ══════
    //
    // 直接驱动管道装配出来的 FunctionInvoker：参数值原样（CLR 对象或 JsonElement）
    // 进入 ValidateArguments，不经过模型序列化的中间转换，才能分别命中
    // MatchesDeclaredType 的两条分支。返回的是「会被回填给模型」的那段文本。

    private static async Task<(object? Result, ToolExecutionRun Run, SchemaTool Tool)> InvokeSchemaAsync(
        string schemaJson, IDictionary<string, object?> arguments, string toolName = "probe")
    {
        var tool = new SchemaTool(toolName, schemaJson);
        var pipeline = PipelineDriver.NewPipeline(new FixedApprovalPolicy(ToolApprovalMode.Auto));
        var run = pipeline.Create(new ScriptedChatClient(), new ToolExecutionLimits(MaxIterations: 4));
        var invoker = Assert.IsType<FunctionInvokingChatClient>(run.Client).FunctionInvoker!;

        var args = new AIFunctionArguments();
        foreach (var pair in arguments)
            args[pair.Key] = pair.Value;

        var context = new FunctionInvocationContext
        {
            Function = tool,
            Arguments = args,
            Iteration = 1
        };
        var result = await invoker(context, CancellationToken.None);
        return (result, run, tool);
    }

    private static string SchemaFor(string name, string typeJson, string? requiredJson = null)
        => "{\"type\":\"object\",\"properties\":{\"" + name + "\":{\"type\":" + typeJson + "}}" +
           (requiredJson is null ? string.Empty : ",\"required\":" + requiredJson) + "}";

    private static JsonElement JsonValue(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed class SchemaTool : AIFunction
    {
        private readonly JsonElement _schema;

        public SchemaTool(string name, string schemaJson)
        {
            Name = name;
            using var document = JsonDocument.Parse(schemaJson);
            _schema = document.RootElement.Clone();
        }

        public override string Name { get; }

        public override JsonElement JsonSchema => _schema;

        public int Executions { get; private set; }

        protected override ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            Executions++;
            return ValueTask.FromResult<object?>("已执行");
        }
    }

    // 负控：把 MatchesDeclaredType 里任一条 `element.ValueKind == ...` 改成 `!=` → 匹配值被判不符，本条红。
    [Theory]
    [InlineData("string", "\"abc\"")]
    [InlineData("integer", "42")]
    [InlineData("number", "3.5")]
    [InlineData("boolean", "true")]
    [InlineData("array", "[1,2]")]
    [InlineData("object", "{\"k\":1}")]
    [InlineData("null", "null")]
    public async Task JsonElement值符合声明类型时放行(string type, string valueJson)
    {
        var (_, run, tool) = await InvokeSchemaAsync(
            SchemaFor("x", "\"" + type + "\""),
            new Dictionary<string, object?> { ["x"] = JsonValue(valueJson) });

        Assert.Equal(1, tool.Executions);
        Assert.Null(run.Traces.Single().Error);
    }

    // 负控：把 integer 的 `Number && TryGetInt64` 改成 `||`，或任一条 `==` 改成 `!=` → 不符值被判相符，本条红。
    [Theory]
    [InlineData("string", "42")]
    [InlineData("integer", "1.5")]
    [InlineData("integer", "\"42\"")]
    [InlineData("number", "\"3.5\"")]
    [InlineData("boolean", "1")]
    [InlineData("array", "\"not-array\"")]
    [InlineData("object", "[1]")]
    [InlineData("null", "1")]
    public async Task JsonElement值不符合声明类型时拒绝(string type, string valueJson)
    {
        var (_, run, tool) = await InvokeSchemaAsync(
            SchemaFor("x", "\"" + type + "\""),
            new Dictionary<string, object?> { ["x"] = JsonValue(valueJson) });

        Assert.Equal(0, tool.Executions);
        Assert.Equal(ToolValidationCodes.ArgumentValidationFailed, run.Traces.Single().Error);
    }

    // 负控：删掉「无 type」分支的 continue → typeDecl.GetString() 在 Undefined 上抛，本条红。
    [Fact]
    public async Task 属性未声明类型时交给框架放行()
    {
        var (_, run, tool) = await InvokeSchemaAsync(
            "{\"type\":\"object\",\"properties\":{\"x\":{}}}",
            new Dictionary<string, object?> { ["x"] = JsonValue("42") });

        Assert.Equal(1, tool.Executions);
        Assert.Null(run.Traces.Single().Error);
    }

    // 负控：把「无 type 或 type 非字符串就跳过」的 `||` 改成 `&&` → 联合类型上 GetString 抛，本条红。
    [Fact]
    public async Task 联合类型不擅自判定交给框架()
    {
        var (_, run, tool) = await InvokeSchemaAsync(
            SchemaFor("x", "[\"string\",\"null\"]"),
            new Dictionary<string, object?> { ["x"] = JsonValue("42") });

        Assert.Equal(1, tool.Executions);
        Assert.Null(run.Traces.Single().Error);
    }

    // 负控：把 required 判定的 `&&` 改成 `||`、或 `==Array` 改成 `!=` → EnumerateArray 在字符串上抛，本条红。
    [Fact]
    public async Task required不是数组时忽略必填校验()
    {
        var (_, run, tool) = await InvokeSchemaAsync(
            SchemaFor("x", "\"string\"", "\"not-array\""),
            new Dictionary<string, object?>());

        Assert.Equal(1, tool.Executions);
        Assert.Null(run.Traces.Single().Error);
    }

    // 负控：把 `item.ValueKind != String` 改成 `==` → GetString 在数字元素上抛，本条红。
    [Fact]
    public async Task required里的非字符串元素被跳过()
    {
        var (_, run, tool) = await InvokeSchemaAsync(
            SchemaFor("x", "\"string\"", "[123]"),
            new Dictionary<string, object?>());

        Assert.Equal(1, tool.Executions);
        Assert.Null(run.Traces.Single().Error);
    }

    // 负控：删掉缺少必填参数时的 return → 继续执行；或把提示文案清空 → 模型读不到参数名，本条红。
    [Fact]
    public async Task 缺少必填参数时拒绝并让模型读到参数名()
    {
        var (_, run, tool) = await InvokeSchemaAsync(
            SchemaFor("missingArg", "\"string\"", "[\"missingArg\"]"),
            new Dictionary<string, object?>());

        Assert.Equal(0, tool.Executions);
        var trace = run.Traces.Single();
        Assert.Equal(ToolValidationCodes.ArgumentValidationFailed, trace.Error);
        Assert.Contains("missingArg", trace.Result);
    }

    // 负控：删掉「非必填且未提供」分支的 continue → 缺失值按 null 判类型，本条红。
    [Fact]
    public async Task 未提供的可选属性不触发类型校验()
    {
        var (_, run, tool) = await InvokeSchemaAsync(
            SchemaFor("opt", "\"string\""),
            new Dictionary<string, object?>());

        Assert.Equal(1, tool.Executions);
        Assert.Null(run.Traces.Single().Error);
    }

    // 负控：把类型不符的提示文案清空、或校验拒绝载荷字典改成空字典 → 模型读不到失败原因，本条红。
    [Fact]
    public async Task 类型不符的拒绝载荷让模型读到参数名与期望类型()
    {
        var (_, run, tool) = await InvokeSchemaAsync(
            SchemaFor("quantity", "\"string\""),
            new Dictionary<string, object?> { ["quantity"] = JsonValue("42") });

        Assert.Equal(0, tool.Executions);
        var trace = run.Traces.Single();
        Assert.Equal(ToolValidationCodes.ArgumentValidationFailed, trace.Error);
        Assert.Contains("quantity", trace.Result);
        Assert.Contains("string", trace.Result);
        Assert.Contains("Number", trace.Result);
    }

    // 负控：把 Describe 的 CLR 分支（value.GetType().Name）清空 → 模型读不到实际类型，本条红。
    [Fact]
    public async Task CLR类型不符的拒绝载荷让模型读到实际类型()
    {
        var (_, run, tool) = await InvokeSchemaAsync(
            SchemaFor("count", "\"integer\""),
            new Dictionary<string, object?> { ["count"] = 1.5d });

        Assert.Equal(0, tool.Executions);
        var trace = run.Traces.Single();
        Assert.Equal(ToolValidationCodes.ArgumentValidationFailed, trace.Error);
        Assert.Contains("count", trace.Result);
        Assert.Contains("integer", trace.Result);
        Assert.Contains("Double", trace.Result);
    }

    // 负控：把拒绝载荷字典改成空字典 → 模型拿不到拒绝原因，本条红。
    [Fact]
    public async Task 拒绝载荷让模型读到拒绝原因()
    {
        var tool = CountingTool.NoArg("allowed_tool", () => "不该被执行");
        var model = new ScriptedChatClient().ToolCall("allowed_tool").Reply("换路");

        var result = await PipelineDriver.DriveAsync(
            model, tool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Deny));

        var trace = Assert.Single(result.Run.Traces);
        Assert.Equal(ToolApprovalCodes.PolicyDenied, trace.Error);
        Assert.Contains(ToolApprovalCodes.PolicyDenied, trace.Result);
    }

    // 负控：把 integer 的 `or` 链改成 `and` 或删掉某一整数类型 → 该类型被判不符，本条红。
    [Fact]
    public async Task integer声明接受全部整数CLR类型()
    {
        object[] integers = [(byte)1, (sbyte)1, (short)1, (ushort)1, 1, 1u, 1L, 1UL];
        foreach (var value in integers)
        {
            var (_, run, tool) = await InvokeSchemaAsync(
                SchemaFor("x", "\"integer\""),
                new Dictionary<string, object?> { ["x"] = value });
            Assert.Equal(1, tool.Executions);
            Assert.Null(run.Traces.Single().Error);
        }
    }

    // 负控：把 number 的 `or` 链改成 `and` 或删掉某一数值类型 → 该类型被判不符，本条红。
    [Fact]
    public async Task number声明接受全部数值CLR类型()
    {
        object[] numbers = [(byte)1, (sbyte)1, (short)1, (ushort)1, 1, 1u, 1L, 1UL, 1f, 1d, 1m];
        foreach (var value in numbers)
        {
            var (_, run, tool) = await InvokeSchemaAsync(
                SchemaFor("x", "\"number\""),
                new Dictionary<string, object?> { ["x"] = value });
            Assert.Equal(1, tool.Executions);
            Assert.Null(run.Traces.Single().Error);
        }
    }

    // 负控：把任一 CLR 类型判断改错或把 string 当集合 → 不符值被放行，本条红。
    [Fact]
    public async Task CLR值与声明类型不符时拒绝()
    {
        var cases = new (string Type, object Value)[]
        {
            ("integer", 1.5d),
            ("integer", "5"),
            ("number", "5"),
            ("boolean", 1),
            ("array", "not-array"),
            ("object", new List<int> { 1 }),
            ("null", 1)
        };

        foreach (var (type, value) in cases)
        {
            var (_, run, tool) = await InvokeSchemaAsync(
                SchemaFor("x", "\"" + type + "\""),
                new Dictionary<string, object?> { ["x"] = value });
            Assert.Equal(0, tool.Executions);
            Assert.Equal(ToolValidationCodes.ArgumentValidationFailed, run.Traces.Single().Error);
        }
    }

    // 负控：把任一 CLR 类型判断删掉（含 `type is "null"`）→ 相符值被拒，本条红。
    [Fact]
    public async Task CLR值与声明类型相符时放行()
    {
        var cases = new (string Type, object? Value)[]
        {
            ("string", "abc"),
            ("integer", 1),
            ("number", 1.5),
            ("boolean", true),
            ("array", new List<int> { 1 }),
            ("object", new Dictionary<string, int> { ["k"] = 1 }),
            ("null", null)
        };

        foreach (var (type, value) in cases)
        {
            var (_, run, tool) = await InvokeSchemaAsync(
                SchemaFor("x", "\"" + type + "\""),
                new Dictionary<string, object?> { ["x"] = value });
            Assert.Equal(1, tool.Executions);
            Assert.Null(run.Traces.Single().Error);
        }
    }

    // 负控：把 JsonElement 分支末端的 `_ => true` 改成 `false` → 未知类型被误拒，本条红。
    [Fact]
    public async Task JsonElement遇到未知声明类型时放行()
    {
        var (_, run, tool) = await InvokeSchemaAsync(
            SchemaFor("x", "\"weird\""),
            new Dictionary<string, object?> { ["x"] = JsonValue("\"abc\"") });

        Assert.Equal(1, tool.Executions);
        Assert.Null(run.Traces.Single().Error);
    }

    // 负控：把 CLR 分支末端的 `_ => true` 改成 `false` → 未知类型被误拒，本条红。
    [Fact]
    public async Task CLR值遇到未知声明类型时放行()
    {
        var (_, run, tool) = await InvokeSchemaAsync(
            SchemaFor("x", "\"weird\""),
            new Dictionary<string, object?> { ["x"] = "abc" });

        Assert.Equal(1, tool.Executions);
        Assert.Null(run.Traces.Single().Error);
    }

    // ══════ 截断边界 ══════

    // 负控：把 IsTruncated 的 `>` 改成 `>=` → 正好等长被误标截断，本条红。
    [Fact]
    public async Task 结果长度正好等于上界时不标记截断()
    {
        const int bound = 10;
        var payload = new string('A', bound);
        var tool = CountingTool.NoArg("search", () => payload);
        var model = new ScriptedChatClient().ToolCall("search").Reply("完成");

        var result = await PipelineDriver.DriveAsync(
            model, tool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Auto), maxResultChars: bound);

        var trace = Assert.Single(result.Run.Traces);
        Assert.Equal(payload, trace.Result);
        Assert.False(trace.Truncated);
    }

    // 负控：截断动作与截断标志必须同源；把任一阈值或动作改掉 → 长度/内容不符，本条红。
    [Fact]
    public async Task 结果超过上界一个字符时截断并同时置标志()
    {
        const int bound = 10;
        var payload = new string('B', bound + 1);
        var tool = CountingTool.NoArg("search", () => payload);
        var model = new ScriptedChatClient().ToolCall("search").Reply("完成");

        var result = await PipelineDriver.DriveAsync(
            model, tool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Auto), maxResultChars: bound);

        var trace = Assert.Single(result.Run.Traces);
        Assert.Equal(payload[..bound], trace.Result);
        Assert.True(trace.Truncated);
    }

    // ══════ 审批超时取值 ══════

    // 负控：把 `ApprovalTimeoutSeconds <= 0` 改成 `< 0` → 0 变成零超时立即拒绝，本条红。
    [Fact]
    public async Task 审批超时配置为零表示不设上限()
    {
        var approver = new StubApprover(async (_, token) =>
        {
            await Task.Delay(50, token);
            return true;
        });
        var tool = CountingTool.NoArg("allowed_tool", () => "已执行");
        var model = new ScriptedChatClient().ToolCall("allowed_tool").Reply("完成");

        var result = await PipelineDriver.DriveAsync(
            model, tool.Tool, new FixedApprovalPolicy(ToolApprovalMode.Ask),
            approver: approver, approvalTimeoutSeconds: 0);

        Assert.Equal(1, approver.Calls);
        Assert.Equal(1, tool.Executions);
        Assert.Null(Assert.Single(result.Run.Traces).Error);
    }

    // ══════ 异常交给框架 ══════

    // 负控：删掉 catch 里的 `throw;` → 异常被当成返回 null 的成功调用，框架拿不到失败，本条红。
    [Fact]
    public async Task 工具异常的原因交给框架转成模型可见的失败结果()
    {
        var tool = CountingTool.NoArg("boom", () => throw new InvalidOperationException("工具内部炸了"));
        var model = new ScriptedChatClient().ToolCall("boom").Reply("收到失败");

        var result = await ToolTestHarness.DriveAsync(model, tool.Tool);

        Assert.Null(result.Thrown);
        var fedBack = model.Requests[1]
            .SelectMany(message => message.Contents)
            .OfType<FunctionResultContent>()
            .Single();
        Assert.True(fedBack.Exception is not null || fedBack.Result is not null,
            "工具异常必须作为失败结果交给模型，不能伪装成返回 null 的成功调用");
    }

    // ══════ 参数指纹的键序 ══════

    // 负控：把 Serialize 的 `OrderBy` 改成 `OrderByDescending` → 键序反转，本条红。
    [Fact]
    public async Task 参数指纹按键名升序排列()
    {
        var (_, run, _) = await InvokeSchemaAsync(
            "{\"type\":\"object\"}",
            new Dictionary<string, object?> { ["b"] = 2, ["a"] = 1 });

        var fingerprint = Assert.Single(run.Traces).Arguments!;
        Assert.True(
            fingerprint.IndexOf("\"a\"", StringComparison.Ordinal) <
            fingerprint.IndexOf("\"b\"", StringComparison.Ordinal),
            $"参数指纹未按键名升序：{fingerprint}");
    }

    // 负控：删掉 Serialize 的排序（按插入顺序）→ 同一组参数的两种插入顺序得到不同指纹，本条红。
    [Fact]
    public async Task 同一组参数不同插入顺序得到相同指纹()
    {
        var (_, first, _) = await InvokeSchemaAsync(
            "{\"type\":\"object\"}",
            new Dictionary<string, object?> { ["a"] = 1, ["b"] = 2 });
        var (_, second, _) = await InvokeSchemaAsync(
            "{\"type\":\"object\"}",
            new Dictionary<string, object?> { ["b"] = 2, ["a"] = 1 });

        Assert.Equal(
            Assert.Single(first.Traces).Arguments,
            Assert.Single(second.Traces).Arguments);
    }
}