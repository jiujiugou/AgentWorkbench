using AgentWorkbench.Runtime.Tools;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Tools;

/// <summary>
/// ToolApprovalPolicy：某个工具名的审批级别（Auto / Ask / Deny）。
/// 与白名单正交——「能不能用」和「要不要先问人」是两个维度，不合并。
/// </summary>
public sealed class ToolApprovalPolicyTests
{
    private static ToolApprovalPolicy Policy(
        ToolApprovalMode @default = ToolApprovalMode.Auto,
        params (string Tool, ToolApprovalMode Mode)[] overrides)
    {
        var options = new ToolApprovalOptions { Default = @default };
        foreach (var (tool, mode) in overrides)
            options.Overrides[tool] = mode;

        var monitor = new Mock<IOptionsMonitor<ToolApprovalOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(options);
        return new ToolApprovalPolicy(monitor.Object);
    }

    // 负控：Decision 改成只返回 Default、忽略 Overrides → 本条红。
    [Fact]
    public void 覆盖表优先于默认级别()
    {
        var policy = Policy(ToolApprovalMode.Auto, ("update_ticket", ToolApprovalMode.Ask));

        Assert.Equal(ToolApprovalMode.Ask, policy.Decision("update_ticket"));
        Assert.Equal(ToolApprovalMode.Auto, policy.Decision("read_ticket"));
    }

    // 负控：把 ToolApprovalOptions.Default 改成 Ask 或 Deny → 本条红。
    [Fact]
    public void 未显式提升的工具默认不打扰用户()
    {
        Assert.Equal(ToolApprovalMode.Auto, new ToolApprovalOptions().Default);
        Assert.Empty(new ToolApprovalOptions().Overrides);
        Assert.Equal(ToolApprovalMode.Auto, Policy().Decision("anything"));
    }

    // 负控：把 Overrides 的比较改成忽略大小写 → 本条红。
    [Fact]
    public void 覆盖表按工具名精确匹配且区分大小写()
    {
        var policy = Policy(ToolApprovalMode.Auto, ("update_ticket", ToolApprovalMode.Deny));

        Assert.Equal(ToolApprovalMode.Deny, policy.Decision("update_ticket"));
        Assert.Equal(ToolApprovalMode.Auto, policy.Decision("Update_Ticket"));
    }

    // 负控：AutoToolApprovalPolicy.Decision 改成返回 Ask/Deny → 本条红。
    [Fact]
    public void 全自动策略对任何工具都给自动放行()
    {
        var policy = AutoToolApprovalPolicy.Instance;

        Assert.Same(policy, AutoToolApprovalPolicy.Instance);
        Assert.Equal(ToolApprovalMode.Auto, policy.Decision("write_anything"));
        Assert.Equal(ToolApprovalMode.Auto, policy.Decision(""));
    }

    // 负控：把 CurrentValue 缓存到构造函数里 → 本条红。
    [Fact]
    public void 每次判定都读当前配置而不是启动时快照()
    {
        var current = new ToolApprovalOptions();
        var monitor = new Mock<IOptionsMonitor<ToolApprovalOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(() => current);
        var policy = new ToolApprovalPolicy(monitor.Object);

        Assert.Equal(ToolApprovalMode.Auto, policy.Decision("t"));

        current.Overrides["t"] = ToolApprovalMode.Deny;

        Assert.Equal(ToolApprovalMode.Deny, policy.Decision("t"));
    }
}
