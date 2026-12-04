using AgentWorkbench.Knowledge.Local.Retrieval;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Tools.Rag;

/// <summary>
/// <see cref="BigramTokenizer"/>：中文无词典切分，索引与查询必须走同一个实现。
/// </summary>
/// <remarks>
/// 这个类守着一条纪律：<b>索引侧和查询侧的切法不能分叉</b>。
/// 分叉了不会报错，结果是全部查不到——FTS 里存的是 "违约 约金"，
/// 查询侧若按整词 "违约金" 去 MATCH，命中数为 0，而日志一切正常。
///
/// 本文件不验「切得好不好」（那是召回质量，归真实语料评测），只验「切得准不准」。
/// </remarks>
public sealed class BigramTokenizerTests
{
    [Fact]
    public void 中文按两字滑窗切分()
    {
        Assert.Equal(["违约", "约金"], BigramTokenizer.Tokens("违约金"));
    }

    [Fact]
    public void 型号与错误码原样保留()
    {
        // 这些不是汉字，不参与滑窗：H5U 是一条完整 token，不是 H5 和 5U。
        Assert.Equal(["H5U"], BigramTokenizer.Tokens("H5U"));
        Assert.Equal(["0x02"], BigramTokenizer.Tokens("0x02"));
        Assert.Equal(["192.168.1.88"], BigramTokenizer.Tokens("192.168.1.88"));
    }

    [Fact]
    public void 中英混排时两侧各自处理()
    {
        Assert.Equal(["H5U", "故障", "障代", "代码"], BigramTokenizer.Tokens("H5U故障代码"));
    }

    [Fact]
    public void 单字不成片段()
    {
        // 单字进索引会命中几乎每一个块，把相关度稀释掉。查询侧由 SingleHanChars 交给 LIKE 兜底。
        Assert.Empty(BigramTokenizer.Tokens("泵"));
        Assert.Equal(["泵体"], BigramTokenizer.Tokens("泵体"));
    }

    [Fact]
    public void 索引文本与查询片段同源()
    {
        // 负控：给 ToIndexText 换成另一套切法（例如按空格切），本条红。
        //       这正是「索引与查询分叉」的形态——两边都能跑，只是永远对不上。
        const string text = "H5U 报警代码";

        Assert.Equal(string.Join(' ', BigramTokenizer.Tokens(text)), BigramTokenizer.ToIndexText(text));
    }

    [Fact]
    public void 空输入不抛异常()
    {
        Assert.Empty(BigramTokenizer.Tokens(null));
        Assert.Empty(BigramTokenizer.Tokens(string.Empty));
        Assert.Equal(string.Empty, BigramTokenizer.ToIndexText(null));
    }

    [Fact]
    public void 单字兜底只收单独的汉字()
    {
        Assert.Equal(["泵"], BigramTokenizer.SingleHanChars("泵"));
        Assert.Empty(BigramTokenizer.SingleHanChars("泵体"));
        Assert.Empty(BigramTokenizer.SingleHanChars("H5U"));
    }
}
