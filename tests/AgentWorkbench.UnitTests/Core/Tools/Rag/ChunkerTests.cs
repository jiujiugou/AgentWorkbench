using AgentWorkbench.Documents.Parsing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Tools.Rag;

/// <summary>
/// <see cref="Chunker"/>：把带页码的页文本切成块，页码必须跟着块走。
/// </summary>
/// <remarks>
/// 这个类的判据全部指向同一件事：<b>块是能回到原文的最小单位</b>。
/// 页码错了，引用就指不回原文；块边界落在句子中间，检索命中的就是半句话。
///
/// 本文件不验「切得好不好」（语义完整性要人工看原文），只验三条结构与长度约束。
/// </remarks>
public sealed class ChunkerTests
{
    private static Chunker Build() => new(NullLogger<Chunker>.Instance);

    [Fact]
    public void 页码跟着块走而不是跟着顺序走()
    {
        // 负控：把 Chunk 里的 page.PageNumber 改成 seq 或常量 1 → 本条红。
        var pages = new[]
        {
            new ExtractedPage(1, "第一页的正文内容。"),
            new ExtractedPage(2, "第二页的正文内容。"),
            new ExtractedPage(3, "第三页的正文内容。")
        };

        var chunks = Build().Chunk(pages);

        Assert.Equal([1, 2, 3], chunks.Select(c => c.PageFrom).ToArray());
        // 单页内的块不该跨页：PageTo 与 PageFrom 同页。
        Assert.All(chunks, c => Assert.Equal(c.PageFrom, c.PageTo));
    }

    [Fact]
    public void 空白页不产出块()
    {
        var chunks = Build().Chunk([
            new ExtractedPage(1, "   "),
            new ExtractedPage(2, "有内容的第二页。")
        ]);

        var chunk = Assert.Single(chunks);
        Assert.Equal(2, chunk.PageFrom);
    }

    [Fact]
    public void 超长文本被切成多块且不超过目标长度()
    {
        // 100 句 × 约 20 字 ≈ 2000 字，明显超过单块目标 800，必须切。
        // 只用 800 字会正好卡在目标长度上，测不出切分是否发生。
        var text = string.Concat(Enumerable.Repeat("违约方应支付合同总额百分之五的违约金。", 100));

        var chunks = Build().Chunk([new ExtractedPage(1, text)]);

        Assert.True(chunks.Count > 1, "超长文本应当被切成多块");
        Assert.All(chunks, c => Assert.True(
            c.Content.Length <= 800,
            $"块长 {c.Content.Length} 超过目标 800——超出部分会被模型截断，而向量只代表被截断的前半段"));
    }

    [Fact]
    public void 序号从零开始且连续()
    {
        var pages = new[]
        {
            new ExtractedPage(1, string.Concat(Enumerable.Repeat("第一页内容比较长需要切分。", 60))),
            new ExtractedPage(2, "第二页内容。")
        };

        var chunks = Build().Chunk(pages);

        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => c.Seq).ToArray());
    }

    [Fact]
    public void 空页集合不抛异常()
    {
        Assert.Empty(Build().Chunk([]));
    }

    [Fact]
    public void 不跨页合并()
    {
        // 两页各一句话：若切块器把相邻页拼成一块，PageFrom 与 PageTo 就会不同，
        // 引用只能指向一页，读者翻到那一页却看不到全部原文。
        var chunks = Build().Chunk([
            new ExtractedPage(1, "第一页只有一句话。"),
            new ExtractedPage(2, "第二页也只有一句话。")
        ]);

        Assert.Equal(2, chunks.Count);
        Assert.All(chunks, c => Assert.Equal(c.PageFrom, c.PageTo));
    }
}
