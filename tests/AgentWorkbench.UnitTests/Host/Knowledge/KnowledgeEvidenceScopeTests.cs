using AgentWorkbench.Knowledge.Abstractions.Retrieval;
using AgentWorkbench.Webapi.Knowledge;
using Xunit;

namespace AgentWorkbench.UnitTests.Host.Knowledge;

/// <summary>
/// <see cref="KnowledgeEvidenceScope"/>：检索工具自己交证据的落点。
/// </summary>
/// <remarks>
/// 它守四件事，每件错了都不报错：
/// <list type="number">
/// <item><b>只留最后一次</b>。每次检索的块各自从 1 编号，累积会撞号，
/// 于是「编号对得上、内容对不上」。</item>
/// <item><b>空结果不覆盖</b>。第二次检索零命中时若清空，前一批证据连同引用一起失效。</item>
/// <item><b>作用域外登记静默丢弃</b>。工具可能被测试或后台任务直接调用，
/// 没有 run 就没有引用基准，此时不该抛异常打断调用方。</item>
/// <item><b>并发不串</b>。两条连接同时生成时，各自的证据不能互相污染——
/// 串了会「A 的来源面板显示 B 的资料」，而两边都不报错。</item>
/// </list>
/// </remarks>
public sealed class KnowledgeEvidenceScopeTests
{
    private static IReadOnlyList<RetrievalHit> Hits(long chunkId) =>
        [new RetrievalHit { ChunkId = chunkId, Content = $"块{chunkId}" }];

    [Fact]
    public void 作用域内登记的命中可读回()
    {
        var scope = new KnowledgeEvidenceScope();
        using var _ = scope.Begin();

        scope.Add(Hits(7));

        Assert.Equal(7, Assert.Single(scope.Last!).ChunkId);
    }

    [Fact]
    public void 两次登记只留最后一次()
    {
        var scope = new KnowledgeEvidenceScope();
        using var _ = scope.Begin();

        scope.Add(Hits(1));
        scope.Add(Hits(2));

        Assert.Equal(2, Assert.Single(scope.Last!).ChunkId);
    }

    [Fact]
    public void 空结果不覆盖已有基准()
    {
        var scope = new KnowledgeEvidenceScope();
        using var _ = scope.Begin();
        scope.Add(Hits(1));

        scope.Add([]);

        Assert.Equal(1, Assert.Single(scope.Last!).ChunkId);
    }

    [Fact]
    public void 作用域外登记不抛也不留存()
    {
        // 工具被直接调用（测试、后台任务）时没有 run：丢弃，但绝不能抛。
        var scope = new KnowledgeEvidenceScope();

        scope.Add(Hits(9));

        Assert.Null(scope.Last);
    }

    [Fact]
    public void 作用域结束后还原为建立前的值()
    {
        var scope = new KnowledgeEvidenceScope();

        using (scope.Begin())
        {
            scope.Add(Hits(1));
            Assert.Equal(1, scope.Last![0].ChunkId);
        }

        // 退出后回到「没有 run」的状态：不能把上一次的证据留给下一次。
        Assert.Null(scope.Last);
    }

    [Fact]
    public void 嵌套作用域互不污染()
    {
        var scope = new KnowledgeEvidenceScope();

        using (scope.Begin())
        {
            scope.Add(Hits(1));

            using (scope.Begin())
            {
                scope.Add(Hits(2));
                Assert.Equal(2, scope.Last![0].ChunkId);
            }

            // 内层结束后回到外层那份。
            Assert.Equal(1, scope.Last![0].ChunkId);
        }
    }

    [Fact]
    public async Task 并发作用域互不串()
    {
        var scope = new KnowledgeEvidenceScope();

        async Task<long?> RunAsync(long chunkId)
        {
            using var _ = scope.Begin();
            scope.Add(Hits(chunkId));
            await Task.Delay(20);
            return scope.Last?[0].ChunkId;
        }

        var results = await Task.WhenAll(RunAsync(11), RunAsync(22));

        Assert.Equal(new long?[] { 11, 22 }, results);
    }
}
