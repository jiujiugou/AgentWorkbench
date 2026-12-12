namespace AgentWorkbench.UnitTests.Core.Actions;

using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Ports;
using Xunit;
using AgentWorkbench.TestKit;

/// <summary>
/// 托管（escrowed）的三条判据。核心命题：<b>「查证没查成」不等于「确定没成」</b>。
///
/// <para>
/// 改之前的代码只有两分支：查证成功 → succeeded，其余 → failed。
/// 于是查询自己超时/报错/被拒时，系统写 failed——而 failed 的意思是「确定没成」，
/// 调用方看到就会重做，副作用可能因此发生第二次。这是本轮修的缺陷本身。
/// </para>
/// <para>
/// 负控（改哪里会红）：
/// <list type="bullet">
/// <item>把 <see cref="ActionStatuses.Failed"/> 分支删掉（让一切非成功都落托管）→ 第一条红。</item>
/// <item>把 <c>_ =&gt; Escrow</c> 改回 <c>Fail</c> → 第二条红。</item>
/// <item>让托管结果不被幂等挡住（例如清掉去重表）→ 第三条红，外部写次数变 2。</item>
/// </list>
/// </para>
/// </summary>
public sealed class EscrowOnUnverifiableQueryTests
{
    private static JsonElement Empty => JsonSerializer.SerializeToElement(new { });

    /// <summary>模拟「请求已发出、响应没回来」：进入查证分支的唯一入口。</summary>
    private static ActionResult WriteUnknown(string requestId)
        => new(requestId, ActionStatuses.Unknown, ActionRejectionCodes.Timeout, null,
            ActionRejectionCodes.Timeout, Empty);

    [Fact]
    public async Task 查证确认对方没有这条_判失败而不是托管()
    {
        var set = new TestActionSet();
        set.ExecutorStub.WriteResultOverride = WriteUnknown("req-1");
        set.ExecutorStub.QueryResultOverride = new ActionResult(
            "req-1", ActionStatuses.Failed, "not_found", null, "not_found", Empty);

        var (service, _, _) = TestHarness.Create(set);
        var result = await service.RunAsync(TestRequests.Create(), CancellationToken.None);

        // 查证给出了确定答案：对方没有这条记录，所以就是没成。
        // 这里必须是 failed —— 判成托管会让一条根本没建成的单永远等人，而它该直接失败。
        Assert.Equal(ActionStatuses.Failed, result.Status);
        Assert.Equal(1, set.ExecutorStub.QueryCallCount);
        Assert.Equal(1, set.ExecutorStub.WriteCallCount);  // 写动作只发生一次，绝不重放
    }

    [Fact]
    public async Task 查证本身没查成_落托管而不是失败()
    {
        var set = new TestActionSet();
        set.ExecutorStub.WriteResultOverride = WriteUnknown("req-1");

        // 查证被拒 = 我们没资格看，不是对方说没有。这一格以前被写成 failed。
        set.ExecutorStub.QueryResultOverride = new ActionResult(
            "req-1", ActionStatuses.Rejected, ActionRejectionCodes.PermissionDenied, null,
            ActionRejectionCodes.PermissionDenied, Empty);

        var (service, _, _) = TestHarness.Create(set);
        var result = await service.RunAsync(TestRequests.Create(), CancellationToken.None);

        Assert.Equal(ActionStatuses.Escrowed, result.Status);
        Assert.Equal(ActionRejectionCodes.VerificationUnavailable, result.Code);
        Assert.Equal(1, set.ExecutorStub.WriteCallCount);
    }

    [Fact]
    public async Task 托管之后同一请求号再提交_不得产生第二次外部调用()
    {
        var set = new TestActionSet();
        set.ExecutorStub.WriteResultOverride = WriteUnknown("req-1");
        set.ExecutorStub.QueryResultOverride = new ActionResult(
            "req-1", ActionStatuses.Unknown, ActionRejectionCodes.Timeout, null,
            ActionRejectionCodes.Timeout, Empty);

        var (service, _, _) = TestHarness.Create(set);

        var first = await service.RunAsync(TestRequests.Create(), CancellationToken.None);
        Assert.Equal(ActionStatuses.Escrowed, first.Status);
        Assert.Equal(1, set.ExecutorStub.WriteCallCount);

        // 托管之后重提同一请求号：幂等必须继续挡住。
        // 这是整条托管语义里最硬的一条——托管 → 重试 → 又执行一次，是这类系统最典型的灾难路径。
        var second = await service.RunAsync(TestRequests.Create(), CancellationToken.None);

        Assert.Equal(1, set.ExecutorStub.WriteCallCount);
        // 重放回来的是「既有的托管态」，不是新算出来的结论：
        // 状态必须仍然是 escrowed（不能被回放成 succeeded/failed），
        // code 是幂等回放的归类码，与首次的 verification_unavailable 刻意的不同——
        // 首次回答「为什么被托管」，回放回答「为什么没再执行」。
        Assert.Equal(ActionStatuses.Escrowed, second.Status);
        Assert.Equal(ActionSuccessCodes.ReplayedFromIdempotency, second.Code);
    }
}
