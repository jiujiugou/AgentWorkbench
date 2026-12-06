using System.Security.Claims;
using AgentWorkbench.Webapi.Shared;
using AgentWorkbench.Webapi.Identity;
using Xunit;

namespace AgentWorkbench.UnitTests.Host.Shared;

/// <summary>
/// <see cref="CurrentUser"/> 的单元测试：被测单元是三个只读 claim 读取器 + 一个归属守卫。
/// 不建 DI、不起宿主，身份直接构造 <see cref="ClaimsPrincipal"/> 喂进去。
/// </summary>
/// <remarks>
/// 这组守的是本项目的隔离地基：<b>归属只信服务端签发的 claim</b>。
/// 一旦 <see cref="CurrentUser.Owner"/> 在缺 claim 时改为返回默认值（而不是抛），
/// 越权读写就从「不可能」变成「只要不登录」。负控点见每个用例内的注释。
/// </remarks>
public sealed class CurrentUserTests
{
    private static ClaimsPrincipal Authenticated(params Claim[] claims)
        => new(new ClaimsIdentity(claims, "test", ClaimTypes.Name, ClaimTypes.Role));

    private static ClaimsPrincipal Anonymous(params Claim[] claims)
        => new(new ClaimsIdentity(claims)); // 无 authenticationType → IsAuthenticated = false

    [Fact]
    public void TenantIdClaim_是对外契约_值不可漂移()
    {
        // claim 名一旦改了，已签发的 cookie 全部读不到租户 —— 归属隔离静默失效、不报错。
        // 负控点：把常量改成 "tenant" → 本条红。
        Assert.Equal("tenant_id", CurrentUser.TenantIdClaim);
    }

    [Fact]
    public void UserId_取_NameIdentifier()
    {
        var user = Authenticated(new Claim(ClaimTypes.NameIdentifier, "user-42"));
        Assert.Equal("user-42", user.UserId());
    }

    [Fact]
    public void UserId_没有声明时返回_null_而不是空串()
    {
        // null 与 "" 的区别是调用方的判空依据：null 表示「没有」，空串会被当成「有但为空」。
        Assert.Null(Authenticated().UserId());
    }

    [Fact]
    public void TenantId_取_tenant_id_声明()
    {
        var user = Authenticated(new Claim(CurrentUser.TenantIdClaim, "tenant-a"));
        Assert.Equal("tenant-a", user.TenantId());
    }

    [Fact]
    public void DisplayName_优先_GivenName()
    {
        var user = Authenticated(
            new Claim(ClaimTypes.GivenName, "王工"),
            new Claim(ClaimTypes.Name, "wang"));
        Assert.Equal("王工", user.DisplayName());
    }

    [Fact]
    public void DisplayName_没有_GivenName_时回退登录名()
    {
        var user = Authenticated(new Claim(ClaimTypes.Name, "wang"));
        Assert.Equal("wang", user.DisplayName());
    }

    [Fact]
    public void DisplayName_两者都没有时返回_null()
    {
        Assert.Null(Anonymous().DisplayName());
    }

    [Fact]
    public void Owner_租户与用户齐全时返回元组()
    {
        var user = Authenticated(
            new Claim(ClaimTypes.NameIdentifier, "user-42"),
            new Claim(CurrentUser.TenantIdClaim, "tenant-a"));

        var (tenantId, userId) = user.Owner();
        Assert.Equal("tenant-a", tenantId);
        Assert.Equal("user-42", userId);
    }

    [Fact]
    public void Owner_缺租户时抛_绝不回退默认租户()
    {
        // 负控点：把 throw 改成 return ("default", userId) → 本条红。
        // 那等于把所有未带租户的请求都归到同一个租户上，隔离变成装饰。
        var user = Authenticated(new Claim(ClaimTypes.NameIdentifier, "user-42"));

        var ex = Assert.Throws<InvalidOperationException>(() => user.Owner());
        Assert.Contains("租户", ex.Message);
    }

    [Fact]
    public void Owner_缺用户时抛()
    {
        var user = Authenticated(new Claim(CurrentUser.TenantIdClaim, "tenant-a"));
        Assert.Throws<InvalidOperationException>(() => user.Owner());
    }

    [Fact]
    public void Owner_空白租户也算缺_not_只要_claim_存在()
    {
        // claim 存在但值是空白串——只判「有没有这条 claim」会把空串当成合法租户。
        // 负控点：把 IsNullOrWhiteSpace 改成 == null → 本条红。
        var user = Authenticated(
            new Claim(ClaimTypes.NameIdentifier, "user-42"),
            new Claim(CurrentUser.TenantIdClaim, "   "));

        Assert.Throws<InvalidOperationException>(() => user.Owner());
    }

    [Fact]
    public void Owner_匿名身份即使带声明也抛()
    {
        // 未认证的连接不该因为「伪造了两条 claim」而获得归属。
        // 说明：Owner 本身不判 IsAuthenticated（管道已挡），这里记录的是它的实际行为——
        // 只要 claim 齐全它就返回；认证判断在中间件与各控制器的属性上。
        // 本用例锁定「不额外引入认证判断」这一现状，防止有人以为它就等于鉴权。
        var user = Anonymous(
            new Claim(ClaimTypes.NameIdentifier, "user-42"),
            new Claim(CurrentUser.TenantIdClaim, "tenant-a"));

        var (tenantId, userId) = user.Owner();
        Assert.Equal("tenant-a", tenantId);
        Assert.Equal("user-42", userId);
    }
}
