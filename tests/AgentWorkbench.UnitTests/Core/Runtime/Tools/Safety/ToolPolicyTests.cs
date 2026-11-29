using AgentWorkbench.Runtime.Tools;
using AgentWorkbench.TestKit;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Tools;

/// <summary>
/// ToolPolicy：工具名是否被白名单允许。
/// 只支持精确名与尾部单个 <c>*</c>；白名单是安全边界，必须能被人一眼读完。
/// </summary>
public sealed class ToolPolicyTests
{
    // 负控：IsAllowed 改成无条件放行、或比较改成 OrdinalIgnoreCase → 后三行红。
    [Theory]
    [InlineData("calculator", "calculator", true)]
    [InlineData("calculator", "other", false)]
    [InlineData("calculator", "", false)]
    [InlineData("calculator", "Calculator", false)]
    [InlineData("   ", "anything", false)]
    public void 精确名匹配且区分大小写(string rule, string name, bool expected)
        => Assert.Equal(expected, ToolTestHarness.RealPolicy(rule).IsAllowed(name));

    // 负控：StartsWith 换成 Contains → 第 3 行红；实现中间通配 → 第 4 行红。
    [Theory]
    [InlineData("mcp__rag__*", "mcp__rag__search", true)]
    [InlineData("mcp__rag__*", "mcp__other__search", false)]
    [InlineData("rag__*", "mcp__rag__search", false)]
    [InlineData("mcp__rag__*", "mcp__rag__", true)]
    public void 尾部星号只按前缀放行(string rule, string name, bool expected)
        => Assert.Equal(expected, ToolTestHarness.RealPolicy(rule).IsAllowed(name));

    // 负控：把中间通配 / 正则 / 否定式实现出来 → 对应行红。
    // 白名单要能被一个人从头读完并逐条签字，所以只认「精确名 + 尾部星号」两种写法。
    [Theory]
    [InlineData("*document*", "get_document")]
    [InlineData("calc.*", "calculator")]
    [InlineData("!calculator", "calculator")]
    [InlineData("mcp__*__search", "mcp__rag__search")]
    public void 不支持的匹配形式不得被解释成放行(string rule, string name)
        => Assert.False(ToolTestHarness.RealPolicy(rule).IsAllowed(name));

    // 负控：IsAllowed 在空表时返回 true → 本条红。
    [Fact]
    public void 空白名单不放行任何工具()
    {
        var policy = ToolTestHarness.RealPolicy();

        Assert.False(policy.IsAllowed("calculator"));
        Assert.Empty(policy.Whitelist);
    }

    // 负控：Allowed 改成直接返回入参、或改成 Where(!IsAllowed) → 本条红。
    [Fact]
    public void 批量过滤保持输入顺序且剔除不放行的()
    {
        var policy = ToolTestHarness.RealPolicy("b", "mcp__x__*");

        Assert.Equal(["b", "mcp__x__y"], policy.Allowed(["a", "b", "mcp__x__y", "c"]));
    }

    // 负控：把 CurrentValue 缓存到构造函数里（读一次就存字段）→ 本条红。
    [Fact]
    public void 每次判定都读当前配置而不是启动时快照()
    {
        var current = new ToolPolicyOptions { Whitelist = ["a"] };
        var monitor = new Mock<IOptionsMonitor<ToolPolicyOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(() => current);
        var policy = new ToolPolicy(monitor.Object);

        Assert.True(policy.IsAllowed("a"));
        Assert.False(policy.IsAllowed("b"));

        current = new ToolPolicyOptions { Whitelist = ["b"] };

        Assert.False(policy.IsAllowed("a"));
        Assert.True(policy.IsAllowed("b"));
        monitor.VerifyGet(m => m.CurrentValue, Times.AtLeast(4));
    }

    // 负控：把 propose_action 加进代码默认白名单 → 本条红。
    [Fact]
    public void 代码默认白名单不含写动作工具()
        => Assert.DoesNotContain("propose_action", new ToolPolicyOptions().Whitelist);

    // 负控：删掉白名单里 `IsNullOrWhiteSpace(rule) continue` → 纯空白规则会与纯空白工具名精确相等，本条红。
    [Fact]
    public void 白名单里的纯空白规则不会与纯空白工具名相等()
        => Assert.False(ToolTestHarness.RealPolicy("   ").IsAllowed("   "));

    // 负控：把空工具名的前置拦截去掉 → 空串/纯空白可能被某条规则命中，本条红。
    [Fact]
    public void 空串null与纯空白工具名一律不放行()
    {
        var policy = ToolTestHarness.RealPolicy("calc");

        Assert.False(policy.IsAllowed(""));
        Assert.False(policy.IsAllowed(null!));
        Assert.False(policy.IsAllowed("   "));
    }
}
