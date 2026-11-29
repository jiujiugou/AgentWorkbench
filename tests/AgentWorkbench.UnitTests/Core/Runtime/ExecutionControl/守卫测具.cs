using AgentWorkbench.Runtime.ExecutionControl;
using AgentWorkbench.Shared;

namespace AgentWorkbench.UnitTests.Core.Runtime.ExecutionControl;

/// <summary>守卫与用量源的最小构造，供本目录需要真工具环的用例共用。</summary>
internal static class 守卫测具
{
    internal static AgentRunGuard Create(
        int maxIterations = 6,
        int maxRepeated = 3,
        int maxTokens = 0,
        IAgentUsageSource? usage = null)
        => new(new AgentExecutionControlOptions
        {
            MaxIterations = maxIterations,
            MaxRepeatedToolCalls = maxRepeated,
            MaxTokensPerRun = maxTokens,
        }, usage);
}

/// <summary>每次读取都涨 <paramref name="step"/>，用来模拟本 run 的用量增量。</summary>
internal sealed class RisingUsage(long step) : IAgentUsageSource
{
    private long _tokens;

    public AgentUsage GetUsage()
    {
        _tokens += step;
        return new AgentUsage(0, _tokens, 0);
    }
}
