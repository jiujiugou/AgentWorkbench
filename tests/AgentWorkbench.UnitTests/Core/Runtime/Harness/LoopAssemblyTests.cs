using AgentWorkbench.Runtime.ExecutionControl;
using AgentWorkbench.Runtime.Harness;
using AgentWorkbench.Runtime.Tools;
using AgentWorkbench.Shared;
using Moq;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Harness;

/// <summary>
/// LoopAssembly：② 循环驱动装配决定的唯一产地。
///
/// 这里只补「③ / 调用方给的输入原样落到 ④ 的限额上」这一段——常量取值、预算来自 Loop、
/// 四项决定真的落到框架实例上，已经由 Runtime/循环驱动装配.cs 钉住，不重复。
/// </summary>
public sealed class LoopAssemblyTests
{
    // 负控：把 CreateLimits 构造式里 approver / veto 两个位置参数写反（或漏传一个）→ 本条红。
    [Fact]
    public void 审批者与否决器按位置透传给限额_不会互串()
    {
        var approver = new Mock<IToolApprover>().Object;
        var veto = new Mock<IToolResultVeto>().Object;

        var limits = LoopAssembly.CreateLimits(
            LoopWithBudget(6), new Mock<IAgentRunGuard>().Object, approver, veto);

        Assert.Same(approver, limits.Approver);
        Assert.Same(veto, limits.Veto);
    }

    private static IAgentExecutionControl LoopWithBudget(int maxIterations)
    {
        var loop = new Mock<IAgentExecutionControl>();
        loop.Setup(x => x.MaxIterations).Returns(maxIterations);
        return loop.Object;
    }
}
