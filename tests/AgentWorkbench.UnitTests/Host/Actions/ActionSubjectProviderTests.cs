using System.Security.Claims;
using AgentWorkbench.Webapi.Actions;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace AgentWorkbench.UnitTests.Host.Actions;

/// <summary>
/// <see cref="ActionSubjectProvider"/> 的单元测试：被测单元是「身份从哪来」这一个问题，
/// 三种来源（作用域 → HTTP 请求 → 没有）的优先级与还原语义。
/// </summary>
/// <remarks>
/// 这组守的是「身份不会串」：并发请求之间不串号、作用域结束自动还原、取不到时返回 null 而不是兜底。
/// 兜底是最危险的失败形态——它会让人以为写了，其实记在了别人名下。
/// </remarks>
public sealed class ActionSubjectProviderTests
{
    private sealed class FakeHttpContextAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private static ClaimsPrincipal Authenticated(string? name, bool nameIdentifierToo = false)
    {
        var claims = new List<Claim>();
        if (nameIdentifierToo) claims.Add(new Claim(ClaimTypes.NameIdentifier, "uid-fallback"));
        var identity = name is null
            ? new ClaimsIdentity(claims, "test")                    // 已认证但无 Name
            : new ClaimsIdentity(claims, "test", ClaimTypes.Name, ClaimTypes.Role);
        if (name is not null) identity.AddClaim(new Claim(ClaimTypes.Name, name));
        return new ClaimsPrincipal(identity);
    }

    private static ActionSubjectProvider Provider(ClaimsPrincipal? user, out FakeHttpContextAccessor http)
    {
        http = new FakeHttpContextAccessor();
        if (user is not null)
            http.HttpContext = new DefaultHttpContext { User = user };
        return new ActionSubjectProvider(http);
    }

    // ── 来源一：没有身份 ─────────────────────────────────────────

    [Fact]
    public void 没有_HttpContext_时返回_null_不兜底()
    {
        var provider = Provider(null, out _);
        Assert.Null(provider.CurrentSubject);
    }

    [Fact]
    public void 未认证时返回_null_即使带了_NameIdentifier()
    {
        // 认证判断在取值之前：只带 claim 的匿名身份不该被当成「已登录的某人」。
        // 负控点：把 IsAuthenticated 判断删掉 → 本条红（会回退到 NameIdentifier）。
        var anonymous = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "uid")]));
        var provider = Provider(anonymous, out _);

        Assert.Null(provider.CurrentSubject);
    }

    // ── 来源二：HTTP 请求 ───────────────────────────────────────

    [Fact]
    public void 已认证时取登录名()
    {
        var provider = Provider(Authenticated("wang"), out _);
        Assert.Equal("wang", provider.CurrentSubject);
    }

    [Fact]
    public void 登录名为空时回退到_NameIdentifier()
    {
        var provider = Provider(Authenticated(null, nameIdentifierToo: true), out _);
        Assert.Equal("uid-fallback", provider.CurrentSubject);
    }

    [Fact]
    public void 登录名与_NameIdentifier_都空时返回_null()
    {
        var provider = Provider(Authenticated(null), out _);
        Assert.Null(provider.CurrentSubject);
    }

    [Fact]
    public void HTTP_入口不建作用域_会话与消息标识为_null()
    {
        // 这条路由不走工具环，由 InputIdentity.Derive 用归属 id 算号；这里为 null 是正确的。
        var provider = Provider(Authenticated("wang"), out _);

        Assert.Null(provider.ConversationId);
        Assert.Null(provider.ClientMessageId);
    }

    // ── 来源三：作用域（优先级最高）──────────────────────────────

    [Fact]
    public void 作用域内的主体覆盖_HTTP_身份()
    {
        // 负控点：把 CurrentSubject 的取值顺序改成「先 HTTP 后作用域」→ 本条红。
        var provider = Provider(Authenticated("from-http"), out _);

        using (provider.Begin("from-scope", "conv-1", "msg-1"))
            Assert.Equal("from-scope", provider.CurrentSubject);
    }

    [Fact]
    public void 作用域内可读会话与消息标识()
    {
        var provider = Provider(null, out _);

        using (provider.Begin("wang", "conv-1", "msg-1"))
        {
            Assert.Equal("conv-1", provider.ConversationId);
            Assert.Equal("msg-1", provider.ClientMessageId);
        }
    }

    [Fact]
    public void 作用域释放后还原到_HTTP_身份()
    {
        // 长连接整段生成期间建作用域，结束必须还原——否则下一次调用会继承上一轮的主体。
        var provider = Provider(Authenticated("from-http"), out _);

        using (provider.Begin("from-scope", "conv-1", "msg-1"))
            Assert.Equal("from-scope", provider.CurrentSubject);

        Assert.Equal("from-http", provider.CurrentSubject);
        Assert.Null(provider.ConversationId);
    }

    [Fact]
    public void 作用域主体为空时不会盖掉_HTTP_身份()
    {
        // Begin(null, ...) 的作用是只带会话/消息标识，不改变「谁在提」。
        var provider = Provider(Authenticated("from-http"), out _);

        using (provider.Begin(null, "conv-1", "msg-1"))
        {
            Assert.Equal("from-http", provider.CurrentSubject);
            Assert.Equal("conv-1", provider.ConversationId);
        }
    }

    [Fact]
    public void 嵌套作用域释放后回到外层而不是清空()
    {
        var provider = Provider(null, out _);

        using (provider.Begin("outer", "conv-outer", "msg-outer"))
        {
            using (provider.Begin("inner", "conv-inner", "msg-inner"))
            {
                Assert.Equal("inner", provider.CurrentSubject);
                Assert.Equal("conv-inner", provider.ConversationId);
            }

            Assert.Equal("outer", provider.CurrentSubject);
            Assert.Equal("conv-outer", provider.ConversationId);
        }

        Assert.Null(provider.CurrentSubject);
    }

    [Fact]
    public void 重复释放不会把外层一起清掉()
    {
        // 负控点：删掉 _disposed 守卫 → 第二次 Dispose 会把 _previous 再写一次，
        // 若中途又建了新作用域，就会把它抹掉。本用例钉住「重复释放是空操作」。
        var provider = Provider(null, out _);

        using (provider.Begin("outer", "conv-outer", "msg-outer"))
        {
            var inner = provider.Begin("inner", "conv-inner", "msg-inner");
            inner.Dispose();
            inner.Dispose();

            Assert.Equal("outer", provider.CurrentSubject);
        }
    }

    [Fact]
    public async Task 并发作用域互不串号()
    {
        // 用 AsyncLocal 而不是三个单例字段的全部理由就是这条：
        // 两个并发请求各自 Begin，读到的必须是自己那组值。
        var provider = Provider(null, out _);

        async Task<(string? Subject, string? Conversation, string? Message)> Run(
            string subject, string conversation, string message, int delayMs)
        {
            using (provider.Begin(subject, conversation, message))
            {
                await Task.Delay(delayMs);
                return (provider.CurrentSubject, provider.ConversationId, provider.ClientMessageId);
            }
        }

        var slow = Run("alice", "conv-a", "msg-a", 40);
        var fast = Run("bob", "conv-b", "msg-b", 5);
        var results = await Task.WhenAll(slow, fast);

        Assert.Equal(("alice", "conv-a", "msg-a"), results[0]);
        Assert.Equal(("bob", "conv-b", "msg-b"), results[1]);
    }
}
