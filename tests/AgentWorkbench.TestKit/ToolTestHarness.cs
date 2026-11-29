using AgentWorkbench.Runtime.Tools;
using AgentWorkbench.Shared;
using AgentWorkbench.Tools.Abstractions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace AgentWorkbench.TestKit;

/// <summary>工具执行判据的共享测具。原先散在 S04 / S09 各文件尾部，按文档重组后收在这里：</summary>
/// <remarks>一处装配被两个测试文件各抄一份，就是漂移的起点。</remarks>
internal static class ToolTestHarness
{
    internal sealed record ToolDriveResult(
        ToolExecutionRun Run, string Text, Exception? Thrown, ScriptedChatClient Model);

    internal static AITool Tool(string name)
        => AIFunctionFactory.Create(() => "x", name, "测试工具");

    /// <summary>真 ToolPolicy，只把配置来源换成假的；匹配逻辑一行不替。</summary>
    internal static IToolPolicy RealPolicy(params string[] rules)
    {
        var monitor = new Mock<IOptionsMonitor<ToolPolicyOptions>>();
        monitor.SetupGet(m => m.CurrentValue)
               .Returns(new ToolPolicyOptions { Whitelist = [.. rules] });
        return new ToolPolicy(monitor.Object);
    }

    internal static IToolPolicy MockPolicy(IReadOnlyList<string> whitelist)
    {
        var policy = new Mock<IToolPolicy>();
        policy.SetupGet(p => p.Whitelist).Returns(whitelist.ToList());
        policy.Setup(p => p.IsAllowed(It.IsAny<string>()))
              .Returns<string>(name => whitelist.Contains(name, StringComparer.Ordinal));
        return policy.Object;
    }

    internal static ToolCatalog BuildCatalog(IToolPolicy policy, params AITool[] available)
        => BuildCatalogFromProviders(policy, available.ToList());

    internal static ToolCatalog BuildCatalogFromProviders(
        IToolPolicy policy, params IReadOnlyList<AITool>[] providers)
    {
        var services = new ServiceCollection();
        foreach (var tools in providers)
        {
            var provider = new Mock<IAgentToolProvider>();
            provider.Setup(p => p.GetTools()).Returns(tools.ToList());
            services.AddSingleton(provider.Object);
        }
        return new ToolCatalog(services.BuildServiceProvider(), policy, NullLogger<ToolCatalog>.Instance);
    }

    internal static Task<ToolDriveResult> DriveAsync(
        ScriptedChatClient model,
        AITool tool,
        IToolApprovalPolicy? approval = null,
        IAgentRunGuard? guard = null,
        IToolResultVeto? veto = null,
        int maxIterations = 4,
        int maxResultChars = 400,
        bool includeTool = true)
        => DriveManyAsync(model, includeTool ? [tool] : [], approval, guard, veto, maxIterations, maxResultChars);

    internal static async Task<ToolDriveResult> DriveManyAsync(
        ScriptedChatClient model,
        IReadOnlyList<AITool> tools,
        IToolApprovalPolicy? approval = null,
        IAgentRunGuard? guard = null,
        IToolResultVeto? veto = null,
        int maxIterations = 4,
        int maxResultChars = 400)
    {
        var pipeline = PipelineDriver.NewPipeline(
            approval ?? new FixedApprovalPolicy(ToolApprovalMode.Auto), maxResultChars);
        var run = pipeline.Create(model, new ToolExecutionLimits(
            maxIterations, Guard: guard, Veto: veto));

        var text = string.Empty;
        Exception? thrown = null;
        try
        {
            var response = await run.Client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "开始")],
                new ChatOptions { Tools = [.. tools] });
            text = response.Text ?? string.Empty;
        }
        catch (Exception ex)
        {
            thrown = ex;
        }
        return new ToolDriveResult(run, text, thrown, model);
    }

    internal static async Task<ToolExecutionRun> DriveStreamingAsync(ScriptedChatClient model, AITool tool)
    {
        var pipeline = PipelineDriver.NewPipeline(new FixedApprovalPolicy(ToolApprovalMode.Auto));
        var run = pipeline.Create(model, new ToolExecutionLimits(MaxIterations: 4));
        await foreach (var update in run.Client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, "开始")],
                           new ChatOptions { Tools = [tool] }))
        {
            GC.KeepAlive(update);
        }
        return run;
    }

    /// <summary>反射取 AIContent 的 Result 属性，避免依赖具体的内容类型。</summary>
    internal static string ResultPayload(IReadOnlyList<ChatMessage> messages)
        => string.Concat(messages
            .SelectMany(m => m.Contents)
            .Select(c => c.GetType().GetProperty("Result")?.GetValue(c)?.ToString() ?? string.Empty));
}
