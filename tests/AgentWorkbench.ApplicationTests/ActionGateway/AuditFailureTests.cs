using AgentWorkbench.ActionGateway;
using AgentWorkbench.ApplicationTests.ActionGateway;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.ApplicationTests.ActionGateway;

/// <summary>
/// 审计写失败的两种结局：执行前拒绝、执行后标记。
///
/// <para>
/// 这里区分的是「副作用有没有发生」，而不是「错误大小」：
/// 执行前写不进去，拒绝是安全的，也符合第四道闸的承诺；执行后写不进去，
/// 副作用已经在对方系统里了，此时拒绝等于撒谎——只能让结果自己声明「证据缺一段」。
/// </para>
/// <para>
/// 负控均已实跑：把执行段的标记改成恒 true → F1 红；把 approval/allow 的检查去掉 → F3/F4 红
/// （执行体被调用）；把挂起失败后的 Resume 去掉 → F4 的待办残留断言红。
/// </para>
/// </summary>
public sealed class AuditFailureTests
{
    [Fact]
    public async Task F1_执行后审计写失败时结果照落并标记不完整()
    {
        // 负控：SaveResultAsync 的 auditComplete 参数写死 true → 本条红。
        var set = new TestActionSet();
        var (service, trace, store) = TestHarness.Create(set);
        trace.FailOnStage = AuditStages.Execute;

        var result = await service.RunAsync(TestRequests.Create(), CancellationToken.None);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal(1, set.ExecutorStub.WriteCallCount);
        // 结果必须还在：拒绝保存等于把已经发生的事抹掉。
        Assert.NotNull(await store.LoadResultAsync("req-1", CancellationToken.None));
        Assert.False(store.AuditComplete("req-1"));
    }

    [Fact]
    public async Task F2_审计正常时结果标记为完整()
    {
        var set = new TestActionSet();
        var (service, _, store) = TestHarness.Create(set);

        await service.RunAsync(TestRequests.Create(), CancellationToken.None);

        Assert.True(store.AuditComplete("req-1"));
    }

    [Fact]
    public async Task F3_挂起留痕写不进去时不挂起也不执行()
    {
        // 负控：去掉 SubmitDeferredAsync 里对 WriteAsync 返回值的判断 → 仍返回 Pending，本条红。
        var set = new TestActionSet();
        var (service, trace, store) = TestHarness.Create(set);
        trace.FailOnStage = "approval";

        var result = await service.SubmitDeferredAsync(TestRequests.Create(), CancellationToken.None);

        Assert.Equal(ActionRejectionCodes.AuditWriteFailed, result.Code);
        Assert.Equal(0, set.ExecutorStub.WriteCallCount);
        // 待办必须撤销：留一条没有审计的待办，等于让人去批一件查不到来历的事。
        Assert.Null(await store.LoadCheckpointAsync("req-1", CancellationToken.None));
    }

    [Fact]
    public async Task F4_审批留痕写不进去时不执行且待办留在原地()
    {
        // 负控：把 ApproveAsync 里的 WriteAsync 判断去掉 → 执行体被调用一次，本条红。
        var set = new TestActionSet();
        var (service, trace, store) = TestHarness.Create(set);

        var submitted = await service.SubmitDeferredAsync(TestRequests.Create(), CancellationToken.None);
        Assert.Equal(ActionStatuses.Pending, submitted.Status);

        trace.FailOnStage = "approval";
        var approved = await service.ApproveAsync("req-1", "王工", CancellationToken.None);

        Assert.NotNull(approved);
        Assert.Equal(ActionRejectionCodes.AuditWriteFailed, approved!.Code);
        Assert.Equal(0, set.ExecutorStub.WriteCallCount);
        // 待办没被清：这一单还没碰外部系统，人可以再批一次，不会造成第二次副作用。
        Assert.NotNull(await store.LoadCheckpointAsync("req-1", CancellationToken.None));
    }
}
