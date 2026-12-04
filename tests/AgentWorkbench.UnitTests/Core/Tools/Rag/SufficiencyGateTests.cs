using AgentWorkbench.Knowledge.Abstractions.Retrieval;
using AgentWorkbench.Knowledge.Local.Sufficiency;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Tools.Rag;

/// <summary>
/// <see cref="SufficiencyGate"/>：检索结果够不够回答，四值判定。
/// </summary>
/// <remarks>
/// 这个类有三个容易写反的地方，本文件各给一条判据：
/// <list type="number">
/// <item><b>第一名取「集合里最小的距离」</b>，不是「排第一那条的距离」——排序是融合算的，
/// 排第一的块可能来自全文路、根本没有距离。</item>
/// <item><b>没有距离时必须返回未判定</b>，不能当 0 也不能当 1。当 0 会把无关块当完全匹配，
/// 当 1 会把相关块当无关。两种错都长得像正常结果。</item>
/// <item><b>两个阈值必须同时在场才判「已回答」</b>——只配一个时，「挤在一起但恰好都很近」
/// 会被判成已回答，而那正是没有赢家的形状。</item>
/// </list>
///
/// 本文件不验「阈值取多少合适」——那是校准，归真实语料评测。
/// </remarks>
public sealed class SufficiencyGateTests
{
    private static RetrievalHit Hit(double? distance, long chunkId = 1) =>
        new() { ChunkId = chunkId, VectorScore = distance };

    [Fact]
    public void 零命中判不足()
    {
        var result = SufficiencyGate.Judge([], SufficiencyOptions.Unset);

        Assert.Equal(SufficiencyVerdict.Insufficient, result.Verdict);
        Assert.Equal(SufficiencyReason.NoCandidates, result.Reason);
    }

    [Fact]
    public void 没有向量分时如实返回未判定()
    {
        // 这是向量路为空时的真实形态：候选存在，但一条距离都没有。
        // 此时最坏的做法是当成「已回答」——那等于在没有任何依据时放行。
        var hits = new[] { Hit(null, 1), Hit(null, 2) };

        var result = SufficiencyGate.Judge(hits, new SufficiencyOptions(0.05, 0.3));

        Assert.Equal(SufficiencyVerdict.Undetermined, result.Verdict);
        Assert.Equal(SufficiencyReason.NoVector, result.Reason);
    }

    [Fact]
    public void 第一名取集合里最小的距离而不是第一条()
    {
        // 负控：把 `distances[0]`（排序后）改成 `hits[0].VectorScore` → 本条红（0.50 != 0.10）。
        var hits = new[] { Hit(0.50, 1), Hit(0.10, 2), Hit(0.30, 3) };

        var result = SufficiencyGate.Judge(hits, SufficiencyOptions.Unset);

        Assert.Equal(0.10, result.TopDistance);
    }

    [Fact]
    public void 只有一条带距离的命中判偏弱()
    {
        var result = SufficiencyGate.Judge([Hit(0.10)], new SufficiencyOptions(0.05, 0.3));

        Assert.Equal(SufficiencyVerdict.Weak, result.Verdict);
        Assert.Equal(SufficiencyReason.SingleHit, result.Reason);
    }

    [Fact]
    public void 前几名挤在一起判没有赢家()
    {
        // margin = (0.11 + 0.12) / 2 - 0.10 = 0.015，低于 0.05。
        var hits = new[] { Hit(0.10, 1), Hit(0.11, 2), Hit(0.12, 3) };

        var result = SufficiencyGate.Judge(hits, new SufficiencyOptions(0.05, 0.3));

        Assert.Equal(SufficiencyVerdict.Insufficient, result.Verdict);
        Assert.Equal(SufficiencyReason.NoWinner, result.Reason);
    }

    [Fact]
    public void 有赢家且够近才判已回答()
    {
        // margin = (0.40 + 0.45) / 2 - 0.10 = 0.325，高于 0.05；top = 0.10，低于 0.30。
        var hits = new[] { Hit(0.10, 1), Hit(0.40, 2), Hit(0.45, 3) };

        var result = SufficiencyGate.Judge(hits, new SufficiencyOptions(0.05, 0.3));

        Assert.Equal(SufficiencyVerdict.Answered, result.Verdict);
        Assert.Null(result.Reason);
    }

    [Fact]
    public void 有赢家但第一名不够近判偏弱()
    {
        // margin 够大，但 top = 0.50 超过 0.30：有赢家，只是赢得不硬。
        var hits = new[] { Hit(0.50, 1), Hit(0.90, 2) };

        var result = SufficiencyGate.Judge(hits, new SufficiencyOptions(0.05, 0.3));

        Assert.Equal(SufficiencyVerdict.Weak, result.Verdict);
        Assert.Equal(SufficiencyReason.TooFar, result.Reason);
    }

    [Fact]
    public void 只配一个阈值不算有能力判断()
    {
        // 负控：把 `if (!options.IsComplete)` 那段删掉 → 本条红（会变成 Answered）。
        var hits = new[] { Hit(0.10, 1), Hit(0.40, 2) };

        var result = SufficiencyGate.Judge(hits, new SufficiencyOptions(RefuseMargin: null, SufficientDistance: 0.3));

        Assert.Equal(SufficiencyVerdict.Undetermined, result.Verdict);
        Assert.Equal(SufficiencyReason.ThresholdUnset, result.Reason);
    }

    [Fact]
    public void 非有限距离视同没有距离()
    {
        // NaN / Infinity 若被当成 0，会让「算不出来的分数」变成「完全匹配」。
        var hits = new[] { Hit(double.NaN, 1), Hit(double.PositiveInfinity, 2) };

        var result = SufficiencyGate.Judge(hits, new SufficiencyOptions(0.05, 0.3));

        Assert.Equal(SufficiencyVerdict.Undetermined, result.Verdict);
        Assert.Equal(SufficiencyReason.NoVector, result.Reason);
    }
}
