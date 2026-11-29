using AgentWorkbench.Runtime.Tools;
using AgentWorkbench.Shared;
using AgentWorkbench.TestKit;
using AgentWorkbench.Tools.Abstractions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Tools;

/// <summary>
/// ToolCatalog：汇总各提供方的工具，按白名单过滤，按名字去重。
/// 对话与编排共用这一份视图，所以两条链的白名单不会各写一套。
/// </summary>
public sealed class ToolCatalogTests
{
    // 负控：删掉 ToolCatalog 里的 .DistinctBy → 本条红。
    [Fact]
    public void 同名工具只登记一次()
    {
        var catalog = ToolTestHarness.BuildCatalog(
            ToolTestHarness.MockPolicy(["dup"]),
            ToolTestHarness.Tool("dup"), ToolTestHarness.Tool("dup"));

        Assert.Single(catalog.GetTools());
        Assert.Equal(["dup"], catalog.GetToolNames());
    }

    // 负控：把 SelectMany 改成只取第一个提供方 → 本条红。
    [Fact]
    public void 多个提供方汇总后统一过滤()
    {
        var policy = ToolTestHarness.MockPolicy(["from_second"]);
        var catalog = ToolTestHarness.BuildCatalogFromProviders(
            policy,
            [ToolTestHarness.Tool("from_first")],
            [ToolTestHarness.Tool("from_second")]);

        Assert.Equal(["from_second"], catalog.GetToolNames());
    }

    // 负控：删掉 .Where(_policy.IsAllowed) → 本条红。
    [Fact]
    public void 真实策略接进目录后只放行名单内的工具()
    {
        var policy = ToolTestHarness.RealPolicy("calculator", "mcp__rag__*");
        var catalog = ToolTestHarness.BuildCatalog(
            policy,
            ToolTestHarness.Tool("calculator"),
            ToolTestHarness.Tool("mcp__rag__search"),
            ToolTestHarness.Tool("mcp__other__write"),
            ToolTestHarness.Tool("list_documents"));

        Assert.Equal(["calculator", "mcp__rag__search"], catalog.GetToolNames());
    }

    // 负控：IsAllowed 在空表时返回 true → 本条红。
    [Fact]
    public void 空白名单时目录为空()
    {
        var catalog = ToolTestHarness.BuildCatalog(
            ToolTestHarness.RealPolicy(),
            ToolTestHarness.Tool("calculator"), ToolTestHarness.Tool("mcp__rag__search"));

        Assert.Empty(catalog.GetTools());
        Assert.Empty(catalog.GetToolNames());
    }

    // 负控：把 GetToolNames 改成返回全部可用名（不过滤）→ 本条红。
    [Fact]
    public void 名字列表与工具列表逐项一致()
    {
        var catalog = ToolTestHarness.BuildCatalog(
            ToolTestHarness.RealPolicy("b", "a"),
            ToolTestHarness.Tool("a"), ToolTestHarness.Tool("b"), ToolTestHarness.Tool("c"));

        Assert.Equal(
            catalog.GetTools().Select(t => t.Name),
            catalog.GetToolNames());
    }

    // 负控：在构造函数里把提供方解析一次存成字段（构造期快照）→ 本条红。
    [Fact]
    public void 每次取工具都重新解析提供方而不是构造期快照()
    {
        var current = new List<AITool> { ToolTestHarness.Tool("a") };
        var provider = new Mock<IAgentToolProvider>();
        provider.Setup(p => p.GetTools()).Returns(() => current);

        var services = new ServiceCollection();
        services.AddSingleton(provider.Object);
        var catalog = new ToolCatalog(
            services.BuildServiceProvider(),
            ToolTestHarness.RealPolicy("a", "b"),
            NullLogger<ToolCatalog>.Instance);

        Assert.Equal(["a"], catalog.GetToolNames());

        current.Add(ToolTestHarness.Tool("b"));

        Assert.Equal(["a", "b"], catalog.GetToolNames());
    }
}
