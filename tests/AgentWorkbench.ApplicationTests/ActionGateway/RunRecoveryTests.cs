using AgentWorkbench.ActionGateway;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.ApplicationTests.ActionGateway;

/// <summary>
/// 执行中记录的扫尾：动作已发出、终态未落时，进程崩了谁负责查证。
///
/// <para>
/// 这一组验的不是「扫尾服务能跑」，是三条不能破的约束：
/// 1. 崩溃后必须有人去查证，不能把「不知道成没成」当没发生；
/// 2. 查证只读，写动作一次都不许重放；
/// 3. 没有结论时如实标未知，不猜参数、不猜域。
/// </para>
///
/// <para>
/// 装置：<see cref="CountingExecutor.WriteException"/> 模拟「写发出去了、进程死了」；
/// 之后清掉异常、让 <see cref="IActionSet.QuerySpec"/> 返回成功，模拟「对方系统其实做成了」。
/// 计数直接证明「写只发生了一次、查证发生了一次」。
/// </para>
/// </summary>
public sealed class RunRecoveryTests
{
    private static RunRecoveryService Recovery(
        ActionRunService service, InMemoryTraceStore trace, InMemoryActionRunStore store)
        => new(store, service, trace, TimeProvider.System);

    /// <summary>跑一次会崩在执行阶段的动作，留下 executing 记录。</summary>
    private static async Task CrashAfterSubmitAsync(
        ActionRunService service, TestActionSet set, ActionRequest request)
    {
        set.ExecutorStub.WriteException = new IOException("connection reset by peer");
        await Assert.ThrowsAsync<IOException>(
            async () => await service.RunAsync(request, CancellationToken.None));
    }

    [Fact]
    public async Task R1_执行中崩溃后扫尾查证收口且不重放写动作()
    {
        // 负控：把 RunRecoveryService 的查证换成 ExecuteAsync(spec, ...) → WriteCallCount 变 2，本条红；
        //      把 ActionRunService 里写 executing 记录那段删掉 → 崩溃后扫不到记录，Scanned=0，红。
        var set = new TestActionSet();
        var (service, trace, store) = TestHarness.Create(set);
        var request = TestRequests.Create(requestId: "req-recovery-1");

        await CrashAfterSubmitAsync(service, set, request);

        var executing = await store.ListCheckpointsAsync(ActionRunStates.Executing, CancellationToken.None);
        var checkpoint = Assert.Single(executing);
        Assert.Equal(request.RequestId, checkpoint.RequestId);

        // 对方其实做成了：查证返回成功。
        set.ExecutorStub.WriteException = null;
        var report = await Recovery(service, trace, store).RecoverStaleAsync(TimeSpan.Zero, CancellationToken.None);

        Assert.Equal(1, report.Scanned);
        Assert.Equal(1, report.Verified);
        Assert.Equal(1, set.ExecutorStub.WriteCallCount);   // 写只发生一次，没有重放
        Assert.Equal(1, set.ExecutorStub.QueryCallCount);   // 查证发生一次

        var result = await store.LoadResultAsync(request.RequestId, CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal(ActionStatuses.Succeeded, result!.Status);
        Assert.Equal(ActionSuccessCodes.VerifiedByQuery, result.Code);

        Assert.Empty(await store.ListCheckpointsAsync(ActionRunStates.Executing, CancellationToken.None));
    }

    [Fact]
    public async Task R2_查证没有结论时标未知且不重放()
    {
        // 负控：把「查证非成功 → 标 Unknown」改成标 Succeeded → 本条红。
        var set = new TestActionSet();
        var (service, trace, store) = TestHarness.Create(set);
        var request = TestRequests.Create(requestId: "req-recovery-2");

        await CrashAfterSubmitAsync(service, set, request);

        set.ExecutorStub.WriteException = null;
        set.ExecutorStub.QueryResultOverride = new ActionResult(
            request.RequestId, ActionStatuses.Failed, "not_found", null, "not_found", ActionResults.Empty);

        var report = await Recovery(service, trace, store).RecoverStaleAsync(TimeSpan.Zero, CancellationToken.None);

        Assert.Equal(1, report.Unverified);
        Assert.Equal(1, set.ExecutorStub.WriteCallCount);

        var result = await store.LoadResultAsync(request.RequestId, CancellationToken.None);
        Assert.Equal(ActionStatuses.Unknown, result!.Status);
        Assert.Equal("verify_inconclusive", result.ErrorCode);
        Assert.Empty(await store.ListCheckpointsAsync(ActionRunStates.Executing, CancellationToken.None));
    }

    [Fact]
    public async Task R3_已有终态时直接清记录不查证()
    {
        // 负控：把「已有终态直接清」这一段删掉 → 会走查证，QueryCallCount 变 1，本条红。
        // 场景：执行成功、写结果成功、清记录前进程死了——这是事务边界之外剩下的窗口。
        var set = new TestActionSet();
        var (service, trace, store) = TestHarness.Create(set);
        var request = TestRequests.Create(requestId: "req-recovery-3");

        var done = await service.RunAsync(request, CancellationToken.None);
        Assert.Equal(ActionStatuses.Succeeded, done.Status);

        // 模拟「结果在、记录没清」：手工补一条 executing。
        await store.SuspendAsync(
            request.RequestId, ActionRunStates.Executing, "blob-not-needed", CancellationToken.None);

        var report = await Recovery(service, trace, store).RecoverStaleAsync(TimeSpan.Zero, CancellationToken.None);

        Assert.Equal(1, report.AlreadyCompleted);
        Assert.Equal(0, set.ExecutorStub.QueryCallCount);   // 有终态就不查
        Assert.Empty(await store.ListCheckpointsAsync(ActionRunStates.Executing, CancellationToken.None));
    }

    [Fact]
    public async Task R4_未超阈值的记录不动()
    {
        // 负控：把 staleAfter 判断删掉 → Scanned 变 1、记录被清，本条红。
        // 理由：刚写下的记录可能真的还在执行，抢跑会把「正在做」误判成「做了一半」。
        var set = new TestActionSet();
        var (service, trace, store) = TestHarness.Create(set);
        var request = TestRequests.Create(requestId: "req-recovery-4");

        await CrashAfterSubmitAsync(service, set, request);
        set.ExecutorStub.WriteException = null;

        var report = await Recovery(service, trace, store)
            .RecoverStaleAsync(TimeSpan.FromHours(1), CancellationToken.None);

        Assert.Equal(0, report.Scanned);
        Assert.Single(await store.ListCheckpointsAsync(ActionRunStates.Executing, CancellationToken.None));
        Assert.Equal(0, set.ExecutorStub.QueryCallCount);
    }

    [Fact]
    public async Task R5_正常执行完不留执行中记录()
    {
        // 负控：把 ExecuteAsync 末尾的 ResumeAsync 删掉 → 本条红（记录会永远留在表里）。
        var set = new TestActionSet();
        var (service, _, store) = TestHarness.Create(set);

        await service.RunAsync(TestRequests.Create(requestId: "req-recovery-5"), CancellationToken.None);

        Assert.Empty(await store.ListCheckpointsAsync(ActionRunStates.Executing, CancellationToken.None));
    }

    [Fact]
    public async Task R6_请求快照解码失败时不猜参数直接标未知()
    {
        // 负控：把 TryDecode 失败分支改成「用空参数继续查证」→ QueryCallCount 变 1，本条红。
        // 猜参数去查，等于拿编造的单号问对方，查到的结论没有意义。
        var set = new TestActionSet();
        var (service, trace, store) = TestHarness.Create(set);

        await store.SuspendAsync(
            "req-recovery-6", ActionRunStates.Executing, "not-a-valid-blob", CancellationToken.None);

        var report = await Recovery(service, trace, store).RecoverStaleAsync(TimeSpan.Zero, CancellationToken.None);

        Assert.Equal(1, report.Undecodable);
        Assert.Equal(0, set.ExecutorStub.QueryCallCount);

        var result = await store.LoadResultAsync("req-recovery-6", CancellationToken.None);
        Assert.Equal(ActionStatuses.Unknown, result!.Status);
        Assert.Equal("checkpoint_unreadable", result.ErrorCode);
        Assert.Empty(await store.ListCheckpointsAsync(ActionRunStates.Executing, CancellationToken.None));
    }

    [Fact]
    public async Task R7_查证本身失败时保留记录下次再试()
    {
        // 负控：把 catch 分支改成「标 Unknown 并清记录」→ RetryLater 变 0、记录消失，本条红。
        // 理由：对方不可达不等于对方没做。把「查不了」当「没发生」是最危险的误判。
        var set = new TestActionSet();
        var (service, trace, store) = TestHarness.Create(set);
        var request = TestRequests.Create(requestId: "req-recovery-7");

        await CrashAfterSubmitAsync(service, set, request);
        set.ExecutorStub.WriteException = null;
        set.ExecutorStub.QueryException = new HttpRequestException("dolibarr unreachable");

        var first = await Recovery(service, trace, store).RecoverStaleAsync(TimeSpan.Zero, CancellationToken.None);

        Assert.Equal(1, first.RetryLater);
        Assert.Single(await store.ListCheckpointsAsync(ActionRunStates.Executing, CancellationToken.None));
        Assert.Null(await store.LoadResultAsync(request.RequestId, CancellationToken.None));

        // 对方恢复后下一轮收口。
        set.ExecutorStub.QueryException = null;
        var second = await Recovery(service, trace, store).RecoverStaleAsync(TimeSpan.Zero, CancellationToken.None);

        Assert.Equal(1, second.Verified);
        Assert.Equal(1, set.ExecutorStub.WriteCallCount);
        Assert.Empty(await store.ListCheckpointsAsync(ActionRunStates.Executing, CancellationToken.None));
    }
}
