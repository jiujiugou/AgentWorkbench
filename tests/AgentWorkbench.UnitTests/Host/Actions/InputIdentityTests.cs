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
}
