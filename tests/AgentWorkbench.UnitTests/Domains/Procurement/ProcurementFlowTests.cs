using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.Ports;
using AgentWorkbench.Procurement;
using Xunit;

namespace AgentWorkbench.UnitTests.Domains.Procurement;

/// <summary>
/// 合成采购动作域的全量单元测试（第二部分：域接进真实底座与编排后的整链）。
/// 三层真件：真 ActionGateway（五道闸 + 批后复查 + 幂等）+ 真 InMemoryActionRunStore
/// + 真 ActionOrchestrator；只有审计通道是记录假件。
/// 验的是「域声明的语义能否被编排正确串成一次可复核流程」——不是域自己能不能跑。
/// </summary>
public sealed class ProcurementFlowTests
{
    // ── 供应链：四环全走完 ───────────────────────────────────────

    [Fact]
    public async Task 四环经两次挂起批准后走完且每步留证()
    {
        var (orchestrator, service, set, trace) = Build();
        var flow = FourStepFlow();
        string Id(int i) => $"flow-a-{i}";

        // 两轮：第一轮在 po.submit 挂起；批准后续跑，在 po.reconcile 再挂起；再批准才走完。
        var round1 = await orchestrator.SubmitAsync(flow, "wang", "chain-1", Id, default);
        Assert.Equal(FlowStates.Suspended, round1.State);
        Assert.Equal(ProcurementActionSpecs.SubmitKey, round1.Stopped!.ActionKey);
        await service.ApproveAsync(round1.Stopped.Result.RequestId, "mgr@purchasing", default);

        var round2 = await orchestrator.SubmitAsync(flow, "wang", "chain-1", Id, default);
        Assert.Equal(FlowStates.Suspended, round2.State);
        Assert.Equal(ProcurementActionSpecs.ReconcileKey, round2.Stopped!.ActionKey);
        await service.ApproveAsync(round2.Stopped.Result.RequestId, "fin@finance", default);

        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", Id, default);
        Assert.Equal(FlowStates.Completed, result.State);
        Assert.Equal(4, result.Completed.Count);
        Assert.Null(result.Stopped);
        // 四环各留下自己的外部单号：草稿无号，提交 PO-，收货 RC-，对账 RE-。
        Assert.Collection(result.Completed,
            s => Assert.Null(s.Result.ExternalId),
            s => Assert.StartsWith("PO-", s.Result.ExternalId),
            s => Assert.StartsWith("RC-", s.Result.ExternalId),
            s => Assert.StartsWith("RE-", s.Result.ExternalId));
        Assert.Equal(1, set.Ledger.OrderCount);
        // 每一步都有审计轨迹，编排只是把它们串起来，没有另起一套。
        Assert.All(result.Completed, s => Assert.NotEmpty(trace.For(s.Result.RequestId)));
    }

    // ── 挂起传播：提交审批挂起，收货/对账零调用 ──────────────────

    [Fact]
    public async Task 提交审批挂起时收货与对账一步都不动()
    {
        var (orchestrator, service, set, trace) = Build();
        var flow = FourStepFlow();

        // 真动作闸：RequiresApproval 的 po.submit 挂起返回 Pending，编排据此停住后续。
        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", i => $"flow-b-{i}", default);

        Assert.Equal(FlowStates.Suspended, result.State);
        Assert.Equal(ProcurementActionSpecs.SubmitKey, result.Stopped!.ActionKey);
        Assert.Single(result.Completed);                // 只有第一环完成
        Assert.Equal(0, set.Ledger.ReceiveCallCount);   // 收货没被调用
        Assert.Equal(0, set.Ledger.ReconcileCallCount); // 对账没被调用
        Assert.Equal(0, set.Ledger.OrderCount);         // 挂起期间外部零副作用
    }

    // ── 恢复：批准后从挂起点续跑 ──────────────────────────────────

    [Fact]
    public async Task 批准后恢复走到对账且已挂起步骤不重做()
    {
        var (orchestrator, service, set, trace) = Build();
        var flow = FourStepFlow();
        string Id(int i) => $"flow-c-{i}";

        var first = await orchestrator.SubmitAsync(flow, "wang", "chain-1", Id, default);
        Assert.Equal(FlowStates.Suspended, first.State);
        var approved = await service.ApproveAsync(first.Stopped!.Result.RequestId, "mgr@purchasing", default);
        Assert.NotNull(approved);
        Assert.Equal(ActionStatuses.Succeeded, approved!.Status);

        // 恢复：从头提交，草稿与提交靠幂等回放，收货首次跑，对账又挂起。
        var resumed = await orchestrator.SubmitAsync(flow, "wang", "chain-1", Id, default);
        Assert.Equal(FlowStates.Suspended, resumed.State);
        Assert.Equal(ProcurementActionSpecs.ReconcileKey, resumed.Stopped!.ActionKey);
        Assert.Equal(1, set.Ledger.OrderCount);         // 采购单没有第二张
        Assert.Equal(1, set.Ledger.ReceiveCallCount);   // 收货只跑一次
        Assert.Equal(0, set.Ledger.ReconcileCallCount); // 对账还没执行

        // 批准对账后恢复，才走到终态。
        await service.ApproveAsync(resumed.Stopped.Result.RequestId, "fin@finance", default);
        var final = await orchestrator.SubmitAsync(flow, "wang", "chain-1", Id, default);
        Assert.Equal(FlowStates.Completed, final.State);
        Assert.Equal(1, set.Ledger.ReconcileCallCount);
    }

    // ── 文档 §2.3 第 2 条：回放必须带回同一个外部单号 ─────────────

    /// <summary>
    /// 恢复时编排从头提交，已完成的步骤被动作闸幂等回放。回放必须带回**同一个**外部单号，
    /// 否则编排在交接处拿不到值，链就断在第二步——这是动作闸对编排的隐含承诺（§5.4）。
    /// 只断言「非空」不够：一个新建的号也能非空，但那意味着又出了一张单。
    /// </summary>
    [Fact]
    public async Task 幂等回放返回同一外部单号供编排继续交接()
    {
        var (orchestrator, service, set, trace) = Build();
        var flow = FourStepFlow();
        string Id(int i) => $"flow-replay-{i}";

        var first = await orchestrator.SubmitAsync(flow, "wang", "chain-1", Id, default);
        Assert.Equal(FlowStates.Suspended, first.State);       // 停在 po.submit

        var approved = await service.ApproveAsync(first.Stopped!.Result.RequestId, "mgr@purchasing", default);
        Assert.Equal(ActionStatuses.Succeeded, approved!.Status);
        var poFromExecution = approved.ExternalId;
        Assert.False(string.IsNullOrEmpty(poFromExecution));

        // 再走一次：草稿与提交都靠回放，编排据此拿到同一个采购单号继续往下。
        var again = await orchestrator.SubmitAsync(flow, "wang", "chain-1", Id, default);

        var submitReplay = again.Completed.Single(o => o.ActionKey == ProcurementActionSpecs.SubmitKey);
        Assert.Equal(ActionSuccessCodes.ReplayedFromIdempotency, submitReplay.Result.Code);
        Assert.Equal(poFromExecution, submitReplay.Result.ExternalId);  // 逐字相同，不是「另一个非空号」
        Assert.Equal(1, set.Ledger.OrderCount);                          // 也没有第二张单
    }

    // ── 文档 §2.3 第 4 条：结果数据要带够下游字段 ─────────────────

    /// <summary>
    /// 交接只有一格（最近一步的单号 + 结果数据），所以跨步取数只能靠前一步把上游单号带在 Data 里。
    /// 四环里对账要的是采购单号，不是收货单号——它只能从收货返回的 Data 里取。
    /// 这条钉住合成域的这份自觉：收货的结果数据必须带 po_no，否则换一个不带它的域，链当场断。
    /// </summary>
    [Fact]
    public async Task 收货结果数据带着上游单号_对账才取得回采购单()
    {
        var (orchestrator, service, set, trace) = Build();
        var flow = FourStepFlow();
        string Id(int i) => $"flow-data-{i}";

        var first = await orchestrator.SubmitAsync(flow, "wang", "chain-1", Id, default);
        await service.ApproveAsync(first.Stopped!.Result.RequestId, "mgr@purchasing", default);

        // 这一轮：草稿与提交回放，收货首次执行，对账挂起。
        var second = await orchestrator.SubmitAsync(flow, "wang", "chain-1", Id, default);
        Assert.Equal(FlowStates.Suspended, second.State);

        var submit = second.Completed.Single(o => o.ActionKey == ProcurementActionSpecs.SubmitKey);
        var receive = second.Completed.Single(o => o.ActionKey == ProcurementActionSpecs.ReceiveKey);

        Assert.Equal(JsonValueKind.Object, receive.Result.Data.ValueKind);
        Assert.True(receive.Result.Data.TryGetProperty("po_no", out var poNo),
            "收货结果数据里没有 po_no——对账环拿不到采购单号，交接就断了。");
        Assert.Equal(submit.Result.ExternalId, poNo.GetString());
        Assert.StartsWith("RC-", receive.Result.ExternalId);
    }

    // ── 批后复查：挂起期间权限撤销挡住执行 ────────────────────────

    [Fact]
    public async Task 挂起期间撤销权限则批准被复查挡住后续全停()
    {
        var (orchestrator, service, set, trace) = Build();
        var flow = FourStepFlow();

        var first = await orchestrator.SubmitAsync(flow, "wang", "chain-1", i => $"flow-d-{i}", default);
        Assert.True(first.Stopped is not null,
            $"期望挂起，实际 state={first.State}，停步={first.Stopped?.ActionKey ?? "无"}，码={first.Stopped?.Result.Code ?? "无"}");
        var submitRequestId = first.Stopped!.Result.RequestId;

        set.Pdp.DenyAll = true; // 挂起期间采购权限被撤
        var blocked = await service.ApproveAsync(submitRequestId, "finance@finance", default);

        Assert.NotNull(blocked);
        Assert.Equal(ActionRejectionCodes.PermissionDenied, blocked!.Code);
        Assert.Equal(0, set.Ledger.ReceiveCallCount);
        // 批后复查挡在执行前：采购单一张都不该生成。
        Assert.Equal(0, set.Ledger.OrderCount);
    }

    // ── 已知约束：编排的 subject 是整条流程共用的 ─────────────────

    [Fact]
    public async Task 只有采购角色的主体在对账环被权限挡住()
    {
        var (orchestrator, service, set, trace) = Build();
        var flow = FourStepFlow();
        string Id(int i) => $"flow-role-{i}";

        var r1 = await orchestrator.SubmitAsync(flow, "buyer@purchasing", "chain-1", Id, default);
        await service.ApproveAsync(r1.Stopped!.Result.RequestId, "mgr@purchasing", default);
        var r2 = await orchestrator.SubmitAsync(flow, "buyer@purchasing", "chain-1", Id, default);

        // 对账要财务角色，采购主体走到这一环被拒。当前编排只有一个 subject 贯穿全程——
        // 这是已知约束：多角色流程要么用双角色主体，要么将来给 FlowStep 加身份来源。
        Assert.Equal(FlowStates.Failed, r2.State);
        Assert.Equal(ProcurementActionSpecs.ReconcileKey, r2.Stopped!.ActionKey);
        Assert.Equal(ActionRejectionCodes.PermissionDenied, r2.Stopped.Result.Code);
        Assert.Equal(0, set.Ledger.ReconcileCallCount);
    }

    // ── 权限时机：无权限的提议在入口就被拒 ────────────────────────

    [Fact]
    public async Task 无权限主体提议的第一步就被网关拒掉()
    {
        var (orchestrator, service, set, trace) = Build();
        var flow = new ActionFlow("flow-e", [
            new FlowStep(ProcurementActionSpecs.ReconcileKey, _ => Json("""{"po_no":"PO-X","receipt_no":"RC-X"}""")),
        ]);

        var result = await orchestrator.SubmitAsync(flow, "stranger@unknown", "chain-1", i => $"flow-e-{i}", default);

        Assert.Equal(FlowStates.Failed, result.State);
        Assert.Empty(result.Completed);
        Assert.Equal(0, set.Ledger.ReconcileCallCount);
        Assert.Equal(ActionRejectionCodes.PermissionDenied, result.Stopped!.Result.Code);
    }

    // ── 装置 ──────────────────────────────────────────────────────

    private static (ActionOrchestrator, ActionRunService, ProcurementActionSet, RecordingTrace) Build()
    {
        var set = new ProcurementActionSet();
        var trace = new RecordingTrace();
        var store = new InMemoryActionRunStore();
        var service = new ActionRunService(set, trace, store, trace);
        return (new ActionOrchestrator(service), service, set, trace);
    }

    private static ActionFlow FourStepFlow() => new("flow-procurement", [
        new FlowStep(ProcurementActionSpecs.DraftKey,
            _ => Json("""{"vendor":"ACME","amount":500,"category":"office"}""")),
        new FlowStep(ProcurementActionSpecs.SubmitKey, _ =>
            Json("""{"draft_id":"d1","amount":500}""")),
        new FlowStep(ProcurementActionSpecs.ReceiveKey, h =>
            Json($$"""{"po_no":"{{h.ExternalId}}","quantity":2}""")),
        // 对账要的是采购单号，不是上一环的收货单号——从上一环 Data 的 po_no 取。
        // 交接只传通用两样（ExternalId + Data），具体读哪个字段是域的事。
        new FlowStep(ProcurementActionSpecs.ReconcileKey, h =>
            Json($$"""{"po_no":"{{ReadPo(h)}}","receipt_no":"{{h.ExternalId}}"}""")),
    ]);

    private static string ReadPo(Handoff h) =>
        h.Data.ValueKind == JsonValueKind.Object && h.Data.TryGetProperty("po_no", out var n)
            ? n.GetString() ?? string.Empty
            : string.Empty;

    private static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private sealed class RecordingTrace : ITraceSink, IAuditQuery
    {
        private readonly List<TraceEvent> _events = [];
        public ValueTask<AuditWriteResult> WriteAsync(TraceEvent trace, CancellationToken ct)
        {
            _events.Add(trace);
            return ValueTask.FromResult(new AuditWriteResult(true, null));
        }
        public ValueTask<IReadOnlyList<TraceEvent>> AuditTrailAsync(string id, CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<TraceEvent>>(
                _events.Where(e => string.Equals(e.RequestId, id, StringComparison.Ordinal)).ToList());
        public IReadOnlyList<TraceEvent> For(string id) => _events
            .Where(e => string.Equals(e.RequestId, id, StringComparison.Ordinal)).ToList();
    }
}
