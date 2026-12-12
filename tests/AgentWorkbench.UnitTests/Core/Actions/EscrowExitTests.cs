namespace AgentWorkbench.UnitTests.Core.Actions;

using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Ports;
using Xunit;
using AgentWorkbench.TestKit;

/// <summary>
/// 托管出口（看见 + 结束）的判据。核心命题：
/// <b>「托管」如果只有状态没有出口，就是一个官方认证的黑洞</b>——
/// 条目会一直挂在库里，没人能列出来，也没人能让它结束。
///
/// <para>
/// 这组同时守三条边界，缺一条出口就会变形：
/// <list type="number">
/// <item>结束<b>不发起外部调用</b>：收回是人在对方系统里做的，这里只记录。
///       若这里也调对方系统，出口就成了第二条执行路径。</item>
/// <item>结束<b>不改写业务状态</b>：状态仍是 <c>escrowed</c>，只多一个收场标记。
///       把 rolled_back 映射成 failed、accepted 映射成 succeeded 都是替人编结论。</item>
/// <item>结束<b>只发生一次</b>：并发或重复点击不得让第二条结论覆盖第一条。</item>
/// </list>
/// </para>
/// <para>
/// 负控（改哪里会红），每条都实跑过，见文件末尾的对照表。
/// </para>
/// </summary>
public sealed class EscrowExitTests
{
    private static JsonElement Empty => JsonSerializer.SerializeToElement(new { });

    /// <summary>制造一条托管：写动作没收到答复，查证又被拒（我们没资格看）。</summary>
    private static (ActionRunService Service, InMemoryTraceStore Trace, InMemoryActionRunStore Store, TestActionSet Set)
        ArrangeEscrow(string recallMode = RecallModes.Unspecified)
    {
        var set = new TestActionSet().WithSpec(
            new TestActionSet().Spec with { RecallMode = recallMode });

        set.ExecutorStub.WriteResultOverride = new ActionResult(
            "req-1", ActionStatuses.Unknown, ActionRejectionCodes.Timeout, null,
            ActionRejectionCodes.Timeout, Empty);
        set.ExecutorStub.QueryResultOverride = new ActionResult(
            "req-1", ActionStatuses.Rejected, ActionRejectionCodes.PermissionDenied, null,
            ActionRejectionCodes.PermissionDenied, Empty);

        var (service, trace, store) = TestHarness.Create(set);
        return (service, trace, store, set);
    }

    private static EscrowExitService ExitFor(
        InMemoryActionRunStore store, InMemoryTraceStore trace, TestActionSet set)
        => new(store, store, new SingleActionSetResolver(set), trace);

    [Fact]
    public async Task 查证不可用的单_必须出现在待处置列表且带得动动作信息()
    {
        var (service, trace, store, set) = ArrangeEscrow();
        await service.RunAsync(TestRequests.Create(), CancellationToken.None);

        var exit = ExitFor(store, trace, set);
        var open = await exit.ListOpenAsync(CancellationToken.None);

        var row = Assert.Single(open);
        Assert.Equal("req-1", row.RequestId);
        // 人要在列表里看懂「这是哪件事、谁提的、为什么卡住」，缺一项这列表就没用。
        Assert.Equal("test.submit", row.ActionKey);
        Assert.Equal("测试提交动作", row.DisplayName);
        Assert.Equal("wang", row.Subject);
        Assert.Equal(ActionRejectionCodes.VerificationUnavailable, row.Code);
        Assert.Equal("TestActionSet", row.ActionSet);
        // 界面能不能给「已收回」按钮，由声明决定；底座不替它猜。
        Assert.Equal(RecallModes.Unspecified, row.RecallMode);
    }

    [Fact]
    public async Task 结束托管_不产生任何外部调用且不改写业务状态()
    {
        var (service, trace, store, set) = ArrangeEscrow();
        await service.RunAsync(TestRequests.Create(), CancellationToken.None);
        var writes = set.ExecutorStub.WriteCallCount;
        var reads = set.ExecutorStub.QueryCallCount;

        var exit = ExitFor(store, trace, set);
        var closed = await exit.CloseAsync(
            "req-1", EscrowOutcomes.Accepted, "王工", "已核对方系统，现状可接受", CancellationToken.None);

        Assert.NotNull(closed);
        // 状态仍是 escrowed：人接受的是「现状」，不是替系统断言成或不成。
        Assert.Equal(ActionStatuses.Escrowed, closed!.Status);
        // 收场是人在系统外做的事，这里一次外部调用都不该有。
        Assert.Equal(writes, set.ExecutorStub.WriteCallCount);
        Assert.Equal(reads, set.ExecutorStub.QueryCallCount);

        // 已收场的必须离开待处置队列，否则人会重复处理同一条。
        Assert.Empty(await exit.ListOpenAsync(CancellationToken.None));
        Assert.Equal(EscrowOutcomes.Accepted, await exit.LoadOutcomeAsync("req-1", CancellationToken.None));
    }

    [Fact]
    public async Task 结束托管_必须留下谁在何时依据什么()
    {
        var (service, trace, store, set) = ArrangeEscrow();
        await service.RunAsync(TestRequests.Create(), CancellationToken.None);

        var exit = ExitFor(store, trace, set);
        await exit.CloseAsync(
            "req-1", EscrowOutcomes.HandedOver, "王工", "转给财务线下核", CancellationToken.None);

        var evt = Assert.Single(trace.Events, e =>
            string.Equals(e.Stage, AuditStages.Escrow, StringComparison.Ordinal));
        Assert.Equal(EscrowOutcomes.HandedOver, evt.Outcome);
        Assert.Equal("王工", evt.Approver);
        Assert.Equal("转给财务线下核", evt.Result);
        Assert.Equal("test.submit", evt.Intent);
    }

    [Fact]
    public async Task 声明没有逆动作的动作_不得被结束成已收回()
    {
        var (service, trace, store, set) = ArrangeEscrow(RecallModes.Unavailable);
        await service.RunAsync(TestRequests.Create(), CancellationToken.None);

        var exit = ExitFor(store, trace, set);
        var rejected = await exit.CloseAsync(
            "req-1", EscrowOutcomes.RolledBack, "王工", "我在对方系统里撤了", CancellationToken.None);

        Assert.NotNull(rejected);
        Assert.Equal(ActionStatuses.Rejected, rejected!.Status);
        Assert.Equal(ActionRejectionCodes.EscrowNoInverseAction, rejected.Code);

        // 拒绝不能留下痕迹：一旦写入，审计里就有一条「已收回」，
        // 而那个动作根本没有逆动作——比没有托管更糟。
        Assert.Null(await exit.LoadOutcomeAsync("req-1", CancellationToken.None));
        Assert.Single(await exit.ListOpenAsync(CancellationToken.None));
    }

    [Fact]
    public async Task 同一条托管_第二次结束不得覆盖第一次的结论()
    {
        var (service, trace, store, set) = ArrangeEscrow();
        await service.RunAsync(TestRequests.Create(), CancellationToken.None);

        var exit = ExitFor(store, trace, set);
        var first = await exit.CloseAsync(
            "req-1", EscrowOutcomes.RolledBack, "王工", "已撤", CancellationToken.None);
        Assert.NotNull(first);

        // 第二个人（或同一个人再点一次）换了结论：必须无效。
        // 否则审计里会出现「已收回」和「接受现状」两个互相矛盾的终局。
        var second = await exit.CloseAsync(
            "req-1", EscrowOutcomes.Accepted, "李工", "其实我觉得可以", CancellationToken.None);

        Assert.Null(second);
        Assert.Equal(EscrowOutcomes.RolledBack, await exit.LoadOutcomeAsync("req-1", CancellationToken.None));
        // 审计里也只能有一条收场记录。
        Assert.Single(trace.Events, e =>
            string.Equals(e.Stage, AuditStages.Escrow, StringComparison.Ordinal));
    }

    [Fact]
    public async Task 结束动作不认识时_不得写任何状态()
    {
        var (service, trace, store, set) = ArrangeEscrow();
        await service.RunAsync(TestRequests.Create(), CancellationToken.None);

        var exit = ExitFor(store, trace, set);
        var rejected = await exit.CloseAsync(
            "req-1", "rolledback", "王工", "拼写错的动词", CancellationToken.None);

        Assert.NotNull(rejected);
        Assert.Equal(ActionRejectionCodes.EscrowOutcomeInvalid, rejected!.Code);
        Assert.Null(await exit.LoadOutcomeAsync("req-1", CancellationToken.None));
        Assert.Single(await exit.ListOpenAsync(CancellationToken.None));
    }

    // 负控对照（每条都实跑过一次，改回去即红）：
    //   ① 让 ExecuteAsync 在 escrowed 时照常 ResumeAsync（删队列项）→ 第一条红：列表为空。
    //   ② 把 CloseAsync 的 rolled_back/unavailable 判断删掉 → 第四条红：拒绝变成了接受。
    //   ③ 把 TryCloseEscrowAsync 改成只写不判前置条件（无条件 UPDATE）→ 第五条红：
    //      第二次结束把 escrow_outcome 覆盖成 accepted。
    //   ④ 把 CloseAsync 里的 EscrowOutcomes.IsKnown 判断删掉 → 第六条红：
    //      拼写错的动词被当成合法结论写进库。
}
