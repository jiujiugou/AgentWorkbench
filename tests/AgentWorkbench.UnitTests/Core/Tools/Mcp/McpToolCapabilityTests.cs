using AgentWorkbench.Tools.Mcp;
using Microsoft.Extensions.AI;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Tools.Mcp;

/// <summary>
/// McpToolCapability：把 MCP Server 的自报标注翻译成「能不能进目录」。
/// 标注来自 Server 自己，只是准入依据，不是安全证明。
/// </summary>
/// <remarks>
/// 已覆盖「没声明」的两种结果。<c>DestructiveHint=true</c> 永不进目录、
/// <c>ReadOnlyHint=true</c> 可以进目录两条分支需要真正的 <c>McpClientTool.ProtocolTool.Annotations</c>，
/// 当前测具造不出来——缺口登记在契约层，不写恒真测试冒充覆盖。
/// </remarks>
public sealed class McpToolCapabilityTests
{
    private static McpServerOptions Server(params string[] trusted)
        => new()
        {
            Name = "rag",
            ExposeToModel = true,
            TrustedReadOnly = [.. trusted],
        };

    // 负控：把 eligible 里的 trusted 条件去掉 → 本条红。
    [Fact]
    public void 未声明标注时只有逐个点名信任才进目录()
    {
        var tool = AIFunctionFactory.Create(() => "x", "search", "测试工具");
        var trusted = McpToolCapability.From(Server("search"), tool, "mcp__rag__search");
        var untrusted = McpToolCapability.From(Server(), tool, "mcp__rag__search");

        Assert.Null(trusted.ReadOnly);
        Assert.Null(trusted.Destructive);
        Assert.True(trusted.CatalogEligible);
        Assert.False(untrusted.CatalogEligible);
    }

    // 负控：把 server.ExposeToModel 从 eligible 判断里去掉 → 本条红。
    [Fact]
    public void server整体不暴露时逐个信任也不进目录()
    {
        var server = Server("search");
        server.ExposeToModel = false;
        var tool = AIFunctionFactory.Create(() => "x", "search", "测试工具");

        var capability = McpToolCapability.From(server, tool, "mcp__rag__search");

        Assert.Contains("search", server.TrustedReadOnly);
        Assert.False(capability.CatalogEligible);
    }
}
