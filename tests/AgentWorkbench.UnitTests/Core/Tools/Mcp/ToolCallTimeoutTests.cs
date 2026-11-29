using AgentWorkbench.Tools.Mcp;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Tools.Mcp;

/// <summary>
/// ToolCallTimeout：给一次工具调用加墙钟，超时抛 <see cref="TimeoutException"/>，
/// 调用方取消原样抛——两者必须分开，否则取消会被误记成「对方可能已经做了」。
/// </summary>
public sealed class ToolCallTimeoutTests
{
    // 负控：去掉 WaitAsync 的超时分支、或把超时改成 OperationCanceledException → 本条红。
    [Fact]
    public async Task 超时抛TimeoutException()
    {
        static async ValueTask<string> NeverFinishes(CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return "never";
        }

        await Assert.ThrowsAsync<TimeoutException>(async () =>
            await ToolCallTimeout.RunAsync(NeverFinishes, TimeSpan.FromMilliseconds(30), CancellationToken.None));
    }

    // 负控：把取消连同超时一起吞成 TimeoutException → 本条红。
    [Fact]
    public async Task 外部取消原样抛而非超时()
    {
        using var cts = new CancellationTokenSource();

        static async ValueTask<string> NeverFinishes(CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return "never";
        }

        cts.CancelAfter(20);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await ToolCallTimeout.RunAsync(NeverFinishes, TimeSpan.FromSeconds(30), cts.Token));
    }

    // 负控：把结果改成超时后的默认值 → 本条红。
    [Fact]
    public async Task 正常完成返回值不被超时打断()
    {
        static async ValueTask<string> Quick(CancellationToken ct)
        {
            await Task.Delay(5, ct);
            return "ok";
        }

        var result = await ToolCallTimeout.RunAsync(Quick, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal("ok", result);
    }

    // 负控：把「零或负超时」当成立即超时 → 本条红。
    [Fact]
    public async Task 不设超时时只受取消约束()
    {
        static async ValueTask<int> Slow(CancellationToken ct)
        {
            await Task.Delay(50, ct);
            return 1;
        }

        var result = await ToolCallTimeout.RunAsync(Slow, Timeout.InfiniteTimeSpan, CancellationToken.None);

        Assert.Equal(1, result);
    }
}
