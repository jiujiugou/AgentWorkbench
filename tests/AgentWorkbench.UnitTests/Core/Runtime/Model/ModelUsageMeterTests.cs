using AgentWorkbench.Runtime.Model;
using Microsoft.Extensions.AI;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Model;

/// <summary>
/// ModelUsageMeter：只如实累计「请求数 + 输入/输出 token」，不做阈值判定。
/// 它是 token 预算的数据源，累计口径错一位，预算就会误判。
/// </summary>
public sealed class ModelUsageMeterTests
{
    // 负控：删掉 RecordRequest 里的 Interlocked.Increment(ref _requests) → 本条红。
    [Fact]
    public void 记录一次请求只增加请求数_不动token()
    {
        var meter = new ModelUsageMeter();

        meter.RecordRequest();

        var snapshot = meter.Snapshot();
        Assert.Equal(1, snapshot.Requests);
        Assert.Equal(0, snapshot.InputTokens);
        Assert.Equal(0, snapshot.OutputTokens);
    }

    // 负控：把 RecordUsage 的判空去掉、直接解引用 usage → 本条红（空用量会抛）。
    [Fact]
    public void 未上报用量时只保留请求数()
    {
        var meter = new ModelUsageMeter();

        meter.RecordRequest();
        meter.RecordUsage(null);

        var snapshot = meter.Snapshot();
        Assert.Equal(1, snapshot.Requests);
        Assert.Equal(0, snapshot.InputTokens);
        Assert.Equal(0, snapshot.OutputTokens);
    }

    // 负控：把逐项累加改成「只有输入有值时才两项一起加」→ 本条红。
    [Fact]
    public void 只回传输入token时_输出计数保持不变()
    {
        var meter = new ModelUsageMeter();

        meter.RecordUsage(new UsageDetails { InputTokenCount = 7 });

        var snapshot = meter.Snapshot();
        Assert.Equal(7, snapshot.InputTokens);
        Assert.Equal(0, snapshot.OutputTokens);
    }

    // 负控：把输出那一行 Interlocked.Add 删掉 → 本条红。
    [Fact]
    public void 只回传输出token时_输入计数保持不变()
    {
        var meter = new ModelUsageMeter();

        meter.RecordUsage(new UsageDetails { OutputTokenCount = 9 });

        var snapshot = meter.Snapshot();
        Assert.Equal(0, snapshot.InputTokens);
        Assert.Equal(9, snapshot.OutputTokens);
    }

    // 负控：把累加换成赋值（= input）→ 本条红。
    [Fact]
    public void 多次上报的token按分项累加()
    {
        var meter = new ModelUsageMeter();

        meter.RecordUsage(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 4 });
        meter.RecordUsage(new UsageDetails { InputTokenCount = 5, OutputTokenCount = 6 });

        var snapshot = meter.Snapshot();
        Assert.Equal(15, snapshot.InputTokens);
        Assert.Equal(10, snapshot.OutputTokens);
    }

    // 负控：把 Interlocked.Add 等换成普通自增 / 赋值 → 并发下丢计数，本条红。
    [Fact]
    public void 并发记录时请求数与token一个都不丢()
    {
        var meter = new ModelUsageMeter();

        Parallel.For(0, 1000, _ =>
        {
            meter.RecordRequest();
            meter.RecordUsage(new UsageDetails { InputTokenCount = 1, OutputTokenCount = 1 });
        });

        var snapshot = meter.Snapshot();
        Assert.Equal(1000, snapshot.Requests);
        Assert.Equal(1000, snapshot.InputTokens);
        Assert.Equal(1000, snapshot.OutputTokens);
    }

    // 负控：把 Snapshot 改成返回构造时缓存的旧值 → 本条红。
    [Fact]
    public void 快照反映调用时刻的累计值()
    {
        var meter = new ModelUsageMeter();
        var before = meter.Snapshot();

        meter.RecordRequest();

        Assert.Equal(new ModelUsageSnapshot(0, 0, 0), before);
        Assert.Equal(new ModelUsageSnapshot(1, 0, 0), meter.Snapshot());
    }
}
