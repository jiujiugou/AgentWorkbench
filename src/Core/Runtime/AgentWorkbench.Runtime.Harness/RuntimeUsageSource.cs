using AgentWorkbench.Runtime.Model;
using AgentWorkbench.Shared;

namespace AgentWorkbench.Runtime.Harness;

/// <summary>
/// 把模型运行时的用量计数器接到执行控制守卫上：ExecutionControl 要判 token 预算，但不能依赖 ModelRuntime，
/// 所以由编排层（本层同时依赖两者）把读数转成 <see cref="IAgentUsageSource"/>。
/// </summary>
/// <remarks>
/// 这是「运行时没有暴露本次 run 专用读数」时的兜底口：<see cref="ModelUsageMeter"/> 是进程级单例，
/// 守卫在构造时取一次基线、之后读「当前值 − 基线」，它只在串行 run 下成立。
/// 生产路径优先使用 <see cref="RunUsageSource"/>；只有降级实现或旧装配才会走到这里。
/// </remarks>
internal sealed class RuntimeUsageSource(IModelRuntime runtime) : IAgentUsageSource
{
    /// <inheritdoc />
    public AgentUsage GetUsage()
    {
        var snapshot = runtime.GetUsage();
        return new AgentUsage(snapshot.Requests, snapshot.InputTokens, snapshot.OutputTokens);
    }
}

/// <summary>
/// 一次 run 的用量来源：直接读本次 run 专用装饰客户端的实例计数，不读进程累计。
/// </summary>
internal sealed class RunUsageSource(IModelUsageSource source) : IAgentUsageSource
{
    /// <inheritdoc />
    public AgentUsage GetUsage()
    {
        var snapshot = source.GetUsage();
        return new AgentUsage(snapshot.Requests, snapshot.InputTokens, snapshot.OutputTokens);
    }
}
