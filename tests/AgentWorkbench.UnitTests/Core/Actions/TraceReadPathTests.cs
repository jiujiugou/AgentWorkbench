using AgentWorkbench.ActionGateway;
using AgentWorkbench.Ports;
using Xunit;
using AgentWorkbench.TestKit;

namespace AgentWorkbench.UnitTests.Core.Actions;

/// <summary>
/// 变异测试查出的「读口没人验」补测。不属于 S 系列流程验收，也不重复六句判据。
///
/// 盯的是 <see cref="InMemoryTraceStore"/> 的两个读口（审计反查 / 列表视图）与
/// <see cref="ActionRunService"/> 在未注入审计查询时的行为。这四处此前零覆盖——
/// 删掉过滤、把倒序改成正序、去掉截断、把 null 分支改成直接解引用，都没有测试会红。
///
/// 每条都写明负控（改哪里会红），并已实跑变异自证。
/// </summary>
public sealed class TraceReadPathTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 24, 9, 0, 0, TimeSpan.Zero);
    private static readonly string[] DescendingIds = ["req-new", "req-mid", "req-old"];

    private static TraceEvent Ev(
        string requestId, string stage, DateTimeOffset at, string? externalId = null, string? subject = "wang")
        => new(
            requestId,
            subject,
            stage,
            "allow",
            "test.submit",
            """{"document_id":"PO-1"}""",
            null,
            "stub allow",
            externalId,
            null,
            at);

    [Fact]
    public async Task T1_未注入审计查询时反查返回空集而不是抛异常()
    {
        // 负控：把 ActionRunService.AuditTrailAsync 的 `_audit is null ? 空集 : _audit.…`
        //       改成直接 `_audit.AuditTrailAsync(…)` → 对 null 解引用，本条抛异常而红。
        var set = new TestActionSet();
        var trace = new InMemoryTraceStore();
        var service = new ActionRunService(set, trace, new InMemoryActionRunStore());

        var trail = await service.AuditTrailAsync("req-any", CancellationToken.None);

        Assert.Empty(trail);
    }

    [Fact]
    public async Task T2_审计反查只返回该请求号的事件()
    {
        // 负控：删掉 InMemoryTraceStore.AuditTrailAsync 里的 Where(RequestId 相等)
        //       → 返回全部三条，本条红。
        var store = new InMemoryTraceStore();
        await store.WriteAsync(Ev("req-a", "schema", T0), CancellationToken.None);
        await store.WriteAsync(Ev("req-a", "execute", T0.AddSeconds(2), "EXT-1"), CancellationToken.None);
        await store.WriteAsync(Ev("req-b", "schema", T0.AddSeconds(1)), CancellationToken.None);

        var trail = await store.AuditTrailAsync("req-a", CancellationToken.None);

        Assert.Equal(2, trail.Count);
        Assert.All(trail, e => Assert.Equal("req-a", e.RequestId));
    }

    [Fact]
    public async Task T3_列表视图按提交时间倒序且能带出外部单号()
    {
        // 负控：把 InMemoryTraceStore.RecentAsync 的 OrderByDescending 改成 OrderBy
        //       → 顺序反转，本条红；把 Min(e.At) 改成 Max(e.At) → 下面那张单的
        //       「提交时间」变成最后一次落痕（+10 分），排序变成 old/new/mid，本条红；
        //       另把 LastOrDefault(非空 ExternalId) 改成 First() → 取到首条空值，外部单号断言红。
        //
        // 数据刻意让同一单的首末事件相隔 10 分钟、且晚于另一单的首条事件：
        // 这样「取最早」与「取最晚」会得出不同的排序，才杀得掉 Min/Max 那个突变。
        var store = new InMemoryTraceStore();
        await store.WriteAsync(Ev("req-old", "schema", T0), CancellationToken.None);
        await store.WriteAsync(Ev("req-old", "execute", T0.AddMinutes(10), "EXT-9"), CancellationToken.None);
        await store.WriteAsync(Ev("req-mid", "schema", T0.AddMinutes(2)), CancellationToken.None);
        await store.WriteAsync(Ev("req-new", "schema", T0.AddMinutes(5)), CancellationToken.None);

        var rows = await store.RecentAsync(10, CancellationToken.None);

        Assert.Equal(DescendingIds, rows.Select(r => r.RequestId));
        Assert.Equal("test.submit", rows[0].ActionKey);
        Assert.Equal("EXT-9", rows[2].ExternalId);
        Assert.Equal(T0, rows[2].At); // 提交时间 = 首次落痕，不是最后一次
        // 内存实现不持结果表：终态一律 null，表示「尚未收口」，不得读成待审批。
        Assert.All(rows, r => Assert.Null(r.Status));
    }

    [Fact]
    public async Task T5_列表视图带出发起人_且与审批人是两件事()
    {
        // 负控：把 InMemoryTraceStore.RecentAsync 聚合里那句
        //       g.Select(e => e.Subject).FirstOrDefault(...) 删掉并改成 null →
        //       下面两条 subject 断言全红。
        //
        // 为什么单列一条：T3 只验外部单号，「谁让做的」此前在列表读口零覆盖——
        // 轨迹里明明写了 subject，聚合却把它丢了，追溯页只剩审批人，六句的第 1 句断了。
        // 数据刻意让审批人 (approver) 与发起人 (subject) 不同名，杀掉「拿审批人顶替」的突变。
        var store = new InMemoryTraceStore();
        await store.WriteAsync(Ev("req-wang", "schema", T0, subject: "wang"), CancellationToken.None);
        await store.WriteAsync(Ev("req-li", "schema", T0.AddMinutes(1), subject: "li"), CancellationToken.None);

        var rows = await store.RecentAsync(10, CancellationToken.None);
        var byId = rows.ToDictionary(r => r.RequestId);

        Assert.Equal("wang", byId["req-wang"].Subject);
        Assert.Equal("li", byId["req-li"].Subject);
        // 发起人不等于审批人：两条轨迹的 approver 都是 null，却仍有发起人。
        Assert.All(store.Events, e => Assert.Null(e.Approver));
    }

    [Fact]
    public async Task T5b_列表视图在历史行没有发起人时留_null_不猜()
    {
        // 负控：把聚合改成「subject 为空就用 approver 或固定值顶上」→ 本条红。
        // 老库的轨迹行没有 subject 列（EnsureColumn 补列不回填），读回来必须是 null。
        var store = new InMemoryTraceStore();
        await store.WriteAsync(Ev("req-legacy", "schema", T0, subject: null), CancellationToken.None);

        var rows = await store.RecentAsync(10, CancellationToken.None);

        Assert.Null(Assert.Single(rows).Subject);
    }

    [Fact]
    public async Task T4_列表视图按上限截断()
    {
        // 负控：去掉 InMemoryTraceStore.RecentAsync 里的 .Take(take) → 返回三条，本条红。
        var store = new InMemoryTraceStore();
        await store.WriteAsync(Ev("req-old", "schema", T0), CancellationToken.None);
        await store.WriteAsync(Ev("req-mid", "schema", T0.AddMinutes(2)), CancellationToken.None);
        await store.WriteAsync(Ev("req-new", "schema", T0.AddMinutes(5)), CancellationToken.None);

        var rows = await store.RecentAsync(2, CancellationToken.None);

        Assert.Equal(2, rows.Count);
        Assert.Equal("req-new", rows[0].RequestId);
        Assert.Equal("req-mid", rows[1].RequestId);
    }

    [Fact]
    public async Task T6_挂起时留下待审轨迹且零外部调用()
    {
        // 负控：把 SubmitDeferredAsync 里挂起之后那句
        //       WriteAsync(…, "approval", "pending", …) 整句删掉 → 轨迹里没有待审记录，本条红。
        //
        // 为什么单列一条：S07 只断言了 allow / deny 两种审批结论的轨迹，挂起这一格此前
        // 没人验。而审计反查只读轨迹——没有这条，就说不清「它从什么时候起在等人」，
        // 只剩 store 里的执行进度，那不是审计证据。
        var set = new TestActionSet();
        var (service, trace, _) = TestHarness.Create(set);
        var request = TestRequests.Create(requestId: "req-pending", actionKey: set.Spec.ActionKey);

        var result = await service.SubmitDeferredAsync(request, CancellationToken.None);

        Assert.Equal(ActionStatuses.Pending, result.Status);
        var pending = Assert.Single(trace.Events, e => e.Outcome == "pending");
        Assert.Equal("approval", pending.Stage);
        Assert.Equal(request.RequestId, pending.RequestId);
        Assert.Equal(0, set.ExecutorStub.CallCount);
    }
}
