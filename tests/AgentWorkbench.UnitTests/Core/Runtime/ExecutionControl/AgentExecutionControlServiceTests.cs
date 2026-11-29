using AgentWorkbench.Runtime.ExecutionControl;
using AgentWorkbench.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.ExecutionControl;

/// <summary>
/// F1.2 / F1.5 / F1.6：run 级墙钟、取消与超时的区分、预算属性透出。
/// AgentExecutionControlService 只依赖 IOptions + ILogger，可直接实例化。
/// </summary>
public sealed class AgentExecutionControlServiceTests
{
    private static AgentExecutionControlService Loop(int timeoutSeconds = 1, int maxIterations = 6)
        => new(Options.Create(new AgentExecutionControlOptions
        {
            TimeoutSeconds = timeoutSeconds,
            MaxIterations = maxIterations
        }), NullLogger<AgentExecutionControlService>.Instance);

    [Fact]
    public async Task 整轮超时_抛_AgentRunTimeoutException()
    {
        var loop = Loop(timeoutSeconds: 1);

        var ex = await Assert.ThrowsAsync<AgentRunTimeoutException>(() =>
            loop.ExecuteAsync(async ct =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return 42;
            }));

        Assert.Equal(1, ex.TimeoutSeconds);
        // 负控 [F1.2]：删掉 ExecuteAsync 的 catch、让 OperationCanceledException 原样冒泡 → 本条必须红。
    }

    [Fact]
    public async Task 正常完成_原样返回结果()
    {
        var loop = Loop(timeoutSeconds: 30);

        var result = await loop.ExecuteAsync(_ => Task.FromResult(42));

        Assert.Equal(42, result);
        // 对照组 [F1.2]：证明超时测试不是「ExecuteAsync 永远抛」。
    }

    [Fact]
    public async Task 调用方取消_不得被归类成超时()
    {
        var loop = Loop(timeoutSeconds: 1);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            loop.ExecuteAsync(ct =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(42);
            }, cts.Token));

        Assert.IsNotType<AgentRunTimeoutException>(ex);
        // 负控 [F1.6]：去掉 catch 的 `when (!cancellationToken.IsCancellationRequested)`
        // → 取消被吞成 AgentRunTimeoutException，本条必须红。
    }

    [Fact]
    public void 预算属性从配置透出_且每次_create_独立守卫()
    {
        var loop = Loop(timeoutSeconds: 7, maxIterations: 3);

        Assert.Equal(3, loop.MaxIterations);
        Assert.Equal(7, loop.TimeoutSeconds);
        var a = loop.CreateGuard();
        var b = loop.CreateGuard(new Mock<IAgentUsageSource>().Object);
        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.NotSame(a, b);
        // 负控 [F1.4]：让 CreateGuard 返回同一个静态实例 → 本条必须红。
    }

    [Fact]
    public void 两种超时_归类码不能合并()
    {
        Assert.NotEqual(AgentRunCode.RunTimeout, AgentRunCode.ModelTimeout);
        Assert.Equal("timeout", AgentRunStatus.Timeout);
        // 负控 [F1.5]：把两个 code 写成同一字符串 → 本条必须红。
    }

    // 负控：把 ExecuteAsync 的 catch 放宽成 `catch (Exception)` → 业务异常被吞成超时 → 本条必须红。
    [Fact]
    public async Task 动作自身抛的异常原样穿透_不包装成超时()
    {
        // 只有「令牌被超时取消」才允许改写成 AgentRunTimeoutException；别的异常必须原样出去，
        // 否则真正的工具 / 逻辑故障会被伪装成「跑太久」，排查方向被带偏。
        var loop = Loop(timeoutSeconds: 30);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            loop.ExecuteAsync<int>(_ => throw new InvalidOperationException("工具炸了")));

        Assert.Equal("工具炸了", ex.Message);
        Assert.IsNotType<AgentRunTimeoutException>(ex);
    }

    // 负控：CreateGuard 丢掉 usage 参数（`new AgentRunGuard(_options)`）→ 守卫看不到用量 → 本条必须红。
    [Fact]
    public void CreateGuard接上的用量源_真的参与预算判定()
    {
        // 测的是工厂的接线：options 里的预算只有和调用方给的用量源一起进守卫才生效。
        var loop = new AgentExecutionControlService(
            Options.Create(new AgentExecutionControlOptions { MaxTokensPerRun = 50 }),
            NullLogger<AgentExecutionControlService>.Instance);

        var stop = loop.CreateGuard(new RisingUsage(100))
            .InspectToolCall(new ToolCallObservation(0, "t", "{}"));

        Assert.NotNull(stop);
        Assert.Equal(AgentRunCode.BudgetExceeded, stop!.Code);
    }

    // 负控：AgentRunTimeoutException 的基类从 TimeoutException 换成别的 → 本条必须红。
    [Fact]
    public void run超时异常仍是TimeoutException_调用方catch得住()
    {
        // 契约写在 IAgentExecutionControl：调用方可以只 catch (TimeoutException) 就兜住整轮超时。
        Assert.IsAssignableFrom<TimeoutException>(new AgentRunTimeoutException(7));
    }
}
