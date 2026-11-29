using System.Reflection;
using AgentWorkbench.Runtime.Harness;
using AgentWorkbench.Runtime.Model;
using AgentWorkbench.Shared;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Harness;

/// <summary>
/// RuntimeUsageSource：把模型运行时的用量快照转成执行控制认识的读取口。
///
/// 类型是 internal 且本程序集没有 InternalsVisibleTo（改 csproj 不在本任务范围），
/// 所以用反射实例化被测件——被测的仍是生产代码本身，不是复制出来的口径。
/// </summary>
public sealed class RuntimeUsageSourceTests
{
    // 负控：把 new AgentUsage(...) 的入参顺序改成 (Requests, OutputTokens, InputTokens) → 本条红。
    [Fact]
    public void 用量快照的请求数与进出token原样映射()
    {
        var runtime = new StubRuntime(new ModelUsageSnapshot(Requests: 7, InputTokens: 1200, OutputTokens: 340));

        var usage = NewSource(runtime).GetUsage();

        Assert.Equal(7L, usage.Requests);
        Assert.Equal(1200L, usage.InputTokens);
        Assert.Equal(340L, usage.OutputTokens);
    }

    // 负控：在构造函数里把 GetUsage() 的结果缓存成字段（构造期快照）→ 第二次读数不变，本条红。
    [Fact]
    public void 每次读用量都重新取快照_不缓存构造期的值()
    {
        var runtime = new StubRuntime(new ModelUsageSnapshot(1, 10, 5));
        var source = NewSource(runtime);

        Assert.Equal(10L, source.GetUsage().InputTokens);

        // 进程级计量器是共享的：新一轮模型调用后当前值会变大，守卫靠「当前 − 基线」判预算。
        runtime.Snapshot = new ModelUsageSnapshot(2, 30, 15);

        Assert.Equal(30L, source.GetUsage().InputTokens);
        Assert.Equal(15L, source.GetUsage().OutputTokens);
    }

    private static IAgentUsageSource NewSource(IModelRuntime runtime)
    {
        var type = typeof(AgentHarnessService).Assembly
            .GetType("AgentWorkbench.Runtime.Harness.RuntimeUsageSource", throwOnError: true)!;

        return (IAgentUsageSource)Activator.CreateInstance(
            type,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [runtime],
            culture: null)!;
    }

    private sealed class StubRuntime(ModelUsageSnapshot snapshot) : IModelRuntime
    {
        public ModelUsageSnapshot Snapshot { get; set; } = snapshot;

        public Microsoft.Extensions.AI.IChatClient Wrap(Microsoft.Extensions.AI.IChatClient innerClient) => innerClient;

        public ModelUsageSnapshot GetUsage() => Snapshot;
    }
}
