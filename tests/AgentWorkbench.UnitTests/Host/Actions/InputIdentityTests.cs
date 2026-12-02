using System.Text.Json;
using AgentWorkbench.Webapi.Actions;
using Xunit;

namespace AgentWorkbench.UnitTests.Host.Actions;

/// <summary>
/// <see cref="InputIdentity"/> 的单元测试：被测单元是这一个类，不启动宿主、不建 DI 容器。
/// </summary>
/// <remarks>
/// 这组是本项目「按类组织」的样板：文件放在与被测类对应的目录（<c>Actions/</c>），
/// 类名 = 被测类名 + Tests，断言只回答「这个类的行为对不对」。
/// <b>不</b>在这里验「编号进了作用域之后下游怎么用」——那是集成关注点，归端到端。
/// </remarks>
public sealed class InputIdentityTests
{
    private static JsonElement Args(string json = "{}")
        => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void IsPresent_空白串算缺()
    {
        Assert.False(InputIdentity.IsPresent(null));
        Assert.False(InputIdentity.IsPresent(""));
        Assert.False(InputIdentity.IsPresent("   "));
        Assert.True(InputIdentity.IsPresent("msg-1"));
    }

    [Fact]
    public void Derive_缺编号时抛且带归类码()
    {
        // 负控：把 IsPresent 判空删掉 → 本条红（会先走到 ActionRequestId.Derive 的随机回退）。
        var ex = Assert.Throws<ArgumentException>(
            () => InputIdentity.Derive("scope-1", "  ", "erp.query", Args()));
        Assert.StartsWith(InputIdentity.MissingCode, ex.Message);
    }

    [Fact]
    public void Derive_同一输入两次算同一个号()
    {
        // 号必须在重试之前就稳定：否则重发的那次会被判重表当成新意图。
        var a = InputIdentity.Derive("scope-1", "msg-1", "erp.query", Args("""{"document_id":"PO-1"}"""));
        var b = InputIdentity.Derive("scope-1", "msg-1", "erp.query", Args("""{"document_id":"PO-1"}"""));
        Assert.Equal(a, b);
    }

    [Fact]
    public void Derive_隔离维度不同则号不同()
    {
        var a = InputIdentity.Derive("scope-a", "msg-1", "erp.query", Args());
        var b = InputIdentity.Derive("scope-b", "msg-1", "erp.query", Args());
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Derive_参数不同则号不同()
    {
        var a = InputIdentity.Derive("s", "msg-1", "erp.query", Args("""{"document_id":"PO-1"}"""));
        var b = InputIdentity.Derive("s", "msg-1", "erp.query", Args("""{"document_id":"PO-2"}"""));
        Assert.NotEqual(a, b);
    }

    /// <summary>
    /// 参数只是键序不同，算出来的必须是同一个号。
    /// </summary>
    /// <remarks>
    /// 这条是「原样重试要被挡住」能不能成立的关键：模型把同一个对象写成
    /// <c>{"a":1,"b":2}</c> 还是 <c>{"b":2,"a":1}</c>，语义完全一样，
    /// 但如果直接拿参数字符串去算号，就会得到两个号，去重表把重试当成新请求放行——
    /// 「同一 request_id 只出一张单」当场失效。
    /// </remarks>
    // 负控：把 Canonicalize 的 OrderBy 去掉、改成按原始键序拼 → 本条红。
    [Fact]
    public void Derive_参数键序不同仍算同一个号()
    {
        var a = InputIdentity.Derive("s", "msg-1", "erp.query", Args("""{"a":1,"b":2}"""));
        var b = InputIdentity.Derive("s", "msg-1", "erp.query", Args("""{"b":2,"a":1}"""));
        Assert.Equal(a, b);
    }

    /// <summary>
    /// 同一个汉字写成「原字」还是「\u 转义」，算出来的也必须是同一个号。
    /// </summary>
    /// <remarks>
    /// 模型输出转义不转义是随机的，两者语义相同。所以规范化走序列化器而不是取原文。
    /// </remarks>
    // 负控：把 Canonicalize 里字符串那支改成 GetRawText() → 本条红。
    [Fact]
    public void Derive_参数转义写法不同仍算同一个号()
    {
        var a = InputIdentity.Derive("s", "msg-1", "erp.query", Args("""{"t":"中"}"""));
        var b = InputIdentity.Derive("s", "msg-1", "erp.query", Args("""{"t":"\u4e2d"}"""));
        Assert.Equal(a, b);
    }

    /// <summary>
    /// 数组顺序变了就是另一个请求，不能算成同一个号。
    /// </summary>
    /// <remarks>
    /// 规范化的边界在这里：对象按键名排序，<b>数组保持原序</b>——顺序在数组里是有语义的
    /// （先收货后开票和反过来的单据列表不是一回事）。把数组也排序，等于把两个真实不同的
    /// 请求合并成一个，第二次会被幂等回放掉，该执行的那一次就没人执行了。
    /// </remarks>
    // 负控：把 Canonicalize 里数组那支也排序 → 本条红。
    [Fact]
    public void Derive_数组顺序不同就是不同的号()
    {
        var a = InputIdentity.Derive("s", "msg-1", "erp.query", Args("""{"ids":["A","B"]}"""));
        var b = InputIdentity.Derive("s", "msg-1", "erp.query", Args("""{"ids":["B","A"]}"""));
        Assert.NotEqual(a, b);
    }
}
