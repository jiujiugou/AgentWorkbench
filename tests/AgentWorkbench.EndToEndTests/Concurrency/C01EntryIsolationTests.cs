using System.Net;
using AgentWorkbench.LabBooking;

namespace AgentWorkbench.EndToEndTests.Concurrency;

/// <summary>
/// C01 · 入口（AgentHub）的并发判据。
///
/// 场景：两个客户端、两个账号、两条连接，<b>同时</b>发一句话，各自起一次 run。
/// 判据四条：都推得动、答复不互见、会话不同、库里归属各自正确。
///
/// 负控（改哪里会红）：
///   1. 把 <c>AgentHub.Generations</c> 的键从 <c>Context.ConnectionId</c> 改成固定串，
///      第二条 Send 被「已有生成在进行中」挡掉 → 这里 <c>CountOf("ReceiveDone")</c> 少一条，红；
///   2. 把 <c>SignalRConversationSink</c> 里的 <c>Clients.Caller</c> 换成 <c>Clients.All</c>，
///      A 的正文里会出现 B 的标记 → <c>DoesNotContain</c> 红。
/// </summary>
public sealed class C01EntryIsolationTests(ConcurrencyFixture fixture) : IClassFixture<ConcurrencyFixture>
{
    private readonly ConcurrencyFixture _fixture = fixture;

    private static string Key(string hint) => $"{hint}{Guid.NewGuid():N}"[..12];

    [Fact]
    public async Task C01_两条连接同时生成_各自只收到自己的答复与会话()
    {
        var keyA = Key("a");
        var keyB = Key("b");

        var a = await _fixture.OpenAsync(keyA, "wang", "查一下 A 实验室的预约");
        var b = await _fixture.OpenAsync(keyB, "li", "查一下 B 实验室的预约");

        _fixture.ConcurrentModel.Configure(keyA, LabActionSpecs.QueryKey, """{"lab_id":"LAB-A"}""", $"{keyA} 的答复");
        _fixture.ConcurrentModel.Configure(keyB, LabActionSpecs.QueryKey, """{"lab_id":"LAB-B"}""", $"{keyB} 的答复");

        await Task.WhenAll(_fixture.SendAsync(a), _fixture.SendAsync(b));
        await Task.WhenAll(ConcurrencyFixture.WaitDoneAsync(a), ConcurrencyFixture.WaitDoneAsync(b));

        // 都推得动：并发不是靠拒绝一条来实现的。
        Assert.Equal(1, a.CountOf("ReceiveDone"));
        Assert.Equal(1, b.CountOf("ReceiveDone"));
        Assert.DoesNotContain("Error", a.EventNames);
        Assert.DoesNotContain("Error", b.EventNames);

        // 答复不互见。
        Assert.Contains(keyA, a.Streamed);
        Assert.DoesNotContain(keyB, a.Streamed);
        Assert.Contains(keyB, b.Streamed);
        Assert.DoesNotContain(keyA, b.Streamed);

        // 两个陌生人各自拿到自己的会话，不共用。
        Assert.False(string.IsNullOrWhiteSpace(a.ConversationId));
        Assert.False(string.IsNullOrWhiteSpace(b.ConversationId));
        Assert.NotEqual(a.ConversationId, b.ConversationId);

        // 归属列来自登录凭据，不是客户端自报：两个不同账号拿到两个不同的用户 id 与租户。
        // 这里只判"各归各的"；"能不能反查到 wang / li" 由 C02 判，那一格才有身份反查的口。
        var ownerA = _fixture.QueryConversationOwner(a.ConversationId);
        var ownerB = _fixture.QueryConversationOwner(b.ConversationId);
        Assert.True(Guid.TryParse(ownerA.UserId, out _), $"会话归属不是用户 id：{ownerA.UserId}");
        Assert.True(Guid.TryParse(ownerB.UserId, out _), $"会话归属不是用户 id：{ownerB.UserId}");
        Assert.NotEqual(ownerA.UserId, ownerB.UserId);
        Assert.NotEqual(ownerA.TenantId, ownerB.TenantId);
    }
}
