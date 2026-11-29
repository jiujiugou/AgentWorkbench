using AgentWorkbench.Observability;
using AgentWorkbench.Runtime.Harness;
using AgentWorkbench.Shared;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Harness;

/// <summary>
/// HarnessTraceMapping：把一条已落库的轨迹还原成调用方看到的 run 结果。
///
/// 它服务回放查询（应用层），不是内核判定的一部分，所以判据只锁「形状转换有没有丢字段、
/// 最终答复取的是不是最后一条」——这里最容易出的错是取错步骤和位置参数写串。
/// </summary>
public sealed class HarnessTraceMappingTests
{
    // 负控：把 LastOrDefault 改成 FirstOrDefault → 拿到「第一版答复」，本条红。
    [Fact]
    public void 最终答复取最后一条助手步而不是第一条()
    {
        var trace = Trace(
            Step(0, "assistant", result: "第一版答复"),
            Step(1, "tool", tool: "search", result: "工具结果"),
            Step(2, "assistant", result: "最终答复"));

        var result = HarnessTraceMapping.ToResult(42, trace);

        Assert.Equal("最终答复", result.Text);
    }

    // 负控：去掉 `?? string.Empty`（让 null 直接流到结果里）→ 本条红。
    [Fact]
    public void 轨迹里没有助手步时最终答复是空串而不是null()
    {
        var trace = Trace(Step(0, "tool", tool: "search", result: "工具结果"));

        var result = HarnessTraceMapping.ToResult(7, trace);

        Assert.Equal(string.Empty, result.Text);
    }

    // 负控：把 HarnessStep 的构造参数位置写串（如 s.Arguments 填进 Tool）
    //       或漏搬 Error / Truncated → 本条红。
    [Fact]
    public void 轨迹元数据与每个步骤字段都逐项搬进结果()
    {
        var trace = new ExecutionTrace(
            SessionId: "session-9",
            Status: AgentRunStatus.Failed,
            Iterations: 3,
            Model: "test-model",
            LatencyMs: 1234,
            Error: "工具炸了",
            ErrorCode: AgentRunCode.ToolError,
            Steps:
            [
                new ExecutionStep(0, "tool", "search", "{\"q\":\"a\"}", "长结果", "InvalidOperationException: boom", true),
                new ExecutionStep(1, "assistant", null, null, "收口文本")
            ]);

        var result = HarnessTraceMapping.ToResult(99, trace);

        Assert.Equal(99L, result.RunId);
        Assert.Equal("session-9", result.SessionId);
        Assert.Equal(3, result.Iterations);
        Assert.Equal("test-model", result.Model);
        Assert.Equal(1234L, result.LatencyMs);
        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Equal(AgentRunCode.ToolError, result.Code);

        Assert.Equal(2, result.Steps.Count);
        var tool = result.Steps[0];
        Assert.Equal(0, tool.Iteration);
        Assert.Equal("tool", tool.Kind);
        Assert.Equal("search", tool.Tool);
        Assert.Equal("{\"q\":\"a\"}", tool.Arguments);
        Assert.Equal("长结果", tool.Result);
        Assert.Equal("InvalidOperationException: boom", tool.Error);
        Assert.True(tool.Truncated);

        var assistant = result.Steps[1];
        Assert.Equal("assistant", assistant.Kind);
        Assert.Null(assistant.Tool);
        Assert.Equal("收口文本", assistant.Result);
    }

    private static ExecutionTrace Trace(params ExecutionStep[] steps)
        => new("session-1", AgentRunStatus.Succeeded, 2, "test-model", 10, null, null, steps);

    private static ExecutionStep Step(int iteration, string kind, string? tool = null, string? result = null)
        => new(iteration, kind, tool, null, result);
}
