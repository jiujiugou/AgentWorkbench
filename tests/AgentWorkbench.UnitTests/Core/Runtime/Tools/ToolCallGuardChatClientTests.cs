using AgentWorkbench.Runtime.Tools;
using AgentWorkbench.TestKit;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Tools;

/// <summary>
/// ToolCallGuardChatClient：模型请求了清单外的工具名时记一笔，然后原样放行。
/// 只观察、不改语义——「工具找不到」由框架回填给模型，中止整轮等于剥夺自我纠正的机会。
/// </summary>
public sealed class ToolCallGuardChatClientTests
{
    // 负控：把 pipeline 里的 ToolCallGuardChatClient 包装去掉 → 本条红。
    [Fact]
    public async Task 清单外的工具调用被记录下来()
    {
        var allowed = CountingTool.NoArg("allowed_tool", () => "工具结果");
        var model = new ScriptedChatClient()
            .ToolCall("not_in_whitelist")
            .Reply("那我换个方式回答");

        var result = await ToolTestHarness.DriveAsync(model, allowed.Tool);

        Assert.Equal(["not_in_whitelist"], result.Run.UnknownCalls);
    }

    // 负控：把「未知名字直接跳过且不继续」改成中止整轮 → 本条红。
    [Fact]
    public async Task 未知工具名不执行任何工具且模型仍能换路()
    {
        var allowed = CountingTool.NoArg("allowed_tool", () => "工具结果");
        var model = new ScriptedChatClient()
            .ToolCall("not_in_whitelist")
            .Reply("那我换个方式回答");

        var result = await ToolTestHarness.DriveAsync(model, allowed.Tool);

        Assert.Equal(0, allowed.Executions);
        Assert.Empty(result.Run.Traces);
        Assert.Null(result.Thrown);
        Assert.Equal(2, model.CallCount);
        Assert.Contains("not_in_whitelist", ToolTestHarness.ResultPayload(model.Requests[1]));
    }

    // 负控：删掉 GetStreamingResponseAsync 里的 seen / Report → 本条红。
    [Fact]
    public async Task 流式响应里的清单外工具调用也被记录()
    {
        var allowed = CountingTool.NoArg("allowed_tool", () => "工具结果");
        var model = new ScriptedChatClient()
            .ToolCall("not_in_whitelist")
            .Reply("那我换个方式回答");

        var run = await ToolTestHarness.DriveStreamingAsync(model, allowed.Tool);

        Assert.Equal(0, allowed.Executions);
        Assert.Equal(["not_in_whitelist"], run.UnknownCalls);
    }

    // 负控：把「整轮结束后统一报告」改成逐片立即报告 → 会记两笔，本条红。
    [Fact]
    public async Task 同一次调用的多个分片只记一笔()
    {
        var allowed = CountingTool.NoArg("allowed_tool", () => "工具结果");
        var model = new ScriptedChatClient()
            .ToolCallFragmented("not_in_whitelist")
            .Reply("那我换个方式回答");

        var run = await ToolTestHarness.DriveStreamingAsync(model, allowed.Tool);

        Assert.Equal(["not_in_whitelist"], run.UnknownCalls);
    }

    // 负控：Report 里不缓存 _allowed（每轮都用当轮 options.Tools）→ 本条红。
    [Fact]
    public async Task 后续轮次清单被清空时仍沿用上一次的工具清单()
    {
        var allowed = CountingTool.NoArg("allowed_tool", () => "工具结果");
        var model = new ScriptedChatClient()
            .ToolCall("allowed_tool")
            .Reply("完成");

        var result = await ToolTestHarness.DriveAsync(model, allowed.Tool);

        Assert.Empty(result.Run.UnknownCalls);
        Assert.Equal(1, allowed.Executions);
    }
}
