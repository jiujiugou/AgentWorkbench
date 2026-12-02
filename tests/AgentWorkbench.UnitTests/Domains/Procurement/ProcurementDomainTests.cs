using System.Text.Json;
using AgentWorkbench.Ports;
using AgentWorkbench.Procurement;
using Xunit;

namespace AgentWorkbench.UnitTests.Domains.Procurement;

/// <summary>
/// 合成采购动作域的全量单元测试（第一部分：七个口子各自的行为）。
/// 七个口子 = 规格目录 / Schema / 权限 / 业务规则 / 执行体 / 审批门 / 查证规格。
/// 这些测的是「域自己声明的语义」；第二部分 ProcurementFlowTests 测域接进底座与编排后的链。
/// 本域是合成载体（用通用采购知识造），不是任何真企业的接入实现。
/// </summary>
public sealed class ProcurementDomainTests
{
    // ── ① 规格目录 ───────────────────────────────────────────────

    [Fact]
    public async Task 规格目录列出四环加查证且按能力名可取()
    {
        var registry = new ProcurementSpecRegistry();

        var all = await registry.ListAsync(default);
        Assert.Equal(5, all.Count);
        foreach (var key in new[]
        {
            ProcurementActionSpecs.QueryKey, ProcurementActionSpecs.DraftKey, ProcurementActionSpecs.SubmitKey,
            ProcurementActionSpecs.ReceiveKey, ProcurementActionSpecs.ReconcileKey,
        })
        {
            var spec = await registry.FindAsync(key, default);
            Assert.NotNull(spec);
            Assert.Equal(key, spec!.ActionKey);
        }
        Assert.Null(await registry.FindAsync("po.unknown", default));
    }

    [Fact]
    public void 需要审批的只有提交与对账且与副作用解耦()
    {
        Assert.False(ProcurementActionSpecs.Draft.RequiresApproval); // 有副作用但免批
        Assert.False(ProcurementActionSpecs.Query.RequiresApproval);
        Assert.True(ProcurementActionSpecs.Submit.RequiresApproval);
        Assert.True(ProcurementActionSpecs.Reconcile.RequiresApproval);
        // 收货有副作用（改库存）但按域的声明免批——审批不是从副作用推出来的。
        Assert.True(ProcurementActionSpecs.Receive.SideEffecting);
        Assert.False(ProcurementActionSpecs.Receive.RequiresApproval);
    }

    // ── ② Schema 校验 ────────────────────────────────────────────

    [Fact]
    public async Task Schema拒绝非对象与缺必填字段()
    {
        var validator = new ProcurementSchemaValidator();

        var notObject = await validator.ValidateAsync(ProcurementActionSpecs.Draft,
            Req("r1", ProcurementActionSpecs.DraftKey, "[]"), default);
        Assert.False(notObject.Valid);

        var missing = await validator.ValidateAsync(ProcurementActionSpecs.Draft,
            Req("r2", ProcurementActionSpecs.DraftKey, """{"vendor":"ACME"}"""), default);
        Assert.False(missing.Valid);

        var badAmount = await validator.ValidateAsync(ProcurementActionSpecs.Draft,
            Req("r3", ProcurementActionSpecs.DraftKey, """{"vendor":"ACME","amount":-1,"category":"office"}"""), default);
        Assert.False(badAmount.Valid);

        var ok = await validator.ValidateAsync(ProcurementActionSpecs.Draft,
            Req("r4", ProcurementActionSpecs.DraftKey, """{"vendor":"ACME","amount":100,"category":"office"}"""), default);
        Assert.True(ok.Valid);
    }

    // ── ③ 权限 PDP ───────────────────────────────────────────────

    [Fact]
    public async Task 采购角色能建单但对账要财务角色()
    {
        var pdp = new ProcurementPermissionPdp();

        var buyerCanDraft = await pdp.QueryAsync(
            new PermissionQuery("buyer@purchasing", ProcurementActionSpecs.DraftKey, "tenant"), default);
        Assert.True(buyerCanDraft.Allow);

        var buyerCannotReconcile = await pdp.QueryAsync(
            new PermissionQuery("buyer@purchasing", ProcurementActionSpecs.ReconcileKey, "tenant"), default);
        Assert.False(buyerCannotReconcile.Allow);

        var financeCanReconcile = await pdp.QueryAsync(
            new PermissionQuery("fin@finance", ProcurementActionSpecs.ReconcileKey, "tenant"), default);
        Assert.True(financeCanReconcile.Allow);
    }

    [Fact]
    public async Task 权限总开关一开全拒()
    {
        var pdp = new ProcurementPermissionPdp { DenyAll = true };
        var decision = await pdp.QueryAsync(
            new PermissionQuery("buyer@purchasing", ProcurementActionSpecs.SubmitKey, "tenant"), default);
        Assert.False(decision.Allow);
    }

    // ── ④ 业务规则：金额档位 + 状态前置 ─────────────────────────

    [Fact]
    public async Task 金额超一万走总监审批且带制度条款引用()
    {
        var ledger = new InMemoryProcurementLedger();
        var rule = new ProcurementBusinessRule(poNo =>
            ledger.TryGetState(poNo, out var s) ? s : null);
        var high = await rule.EvaluateAsync(
            Req("r5", ProcurementActionSpecs.SubmitKey, """{"draft_id":"d1","amount":25000}"""), default);

        Assert.True(high.Allow);
        Assert.Contains("总监", high.Reason);
        Assert.NotNull(high.Evidence);
        Assert.Contains(high.Evidence!, e => e.FragmentId == "po-clause-3");
    }

    [Fact]
    public async Task 状态前置读台账真实状态参数里伪造无效()
    {
        var ledger = new InMemoryProcurementLedger();
        var rule = new ProcurementBusinessRule(poNo =>
            ledger.TryGetState(poNo, out var s) ? s : null);

        // 先建一张单，真实状态是 Submitted。
        await ledger.ExecuteAsync(ProcurementActionSpecs.Submit,
            Req("s0", ProcurementActionSpecs.SubmitKey, """{"draft_id":"d0","amount":500}"""), default);
        var poNo = "PO-2026-0001";

        // 参数里塞 state=Received 想骗过对账前置——规则读台账，不吃这套。
        var forged = await rule.EvaluateAsync(
            Req("r7", ProcurementActionSpecs.ReconcileKey,
                $$"""{"po_no":"{{poNo}}","receipt_no":"RC-1","state":"Received"}"""), default);
        Assert.False(forged.Allow);

        // 收货前置：Submitted 可收货。
        var receiveOk = await rule.EvaluateAsync(
            Req("r6", ProcurementActionSpecs.ReceiveKey, $$"""{"po_no":"{{poNo}}","quantity":2}"""), default);
        Assert.True(receiveOk.Allow);

        // 推进台账到 Received 后，对账才通过——依据来自对方系统，不是参数。
        Assert.True(ledger.TryAdvanceState(poNo, "Received"));
        var reconcileOk = await rule.EvaluateAsync(
            Req("r8", ProcurementActionSpecs.ReconcileKey, $$"""{"po_no":"{{poNo}}","receipt_no":"RC-1"}"""), default);
        Assert.True(reconcileOk.Allow);
    }

    // ── ⑤ 审批门 ─────────────────────────────────────────────────

    [Fact]
    public async Task 审批拒绝时给出拒绝理由且无审批人()
    {
        var gate = new ProcurementApprovalGate { Approved = false };
        var decision = await gate.RequestAsync(
            Req("r9", ProcurementActionSpecs.SubmitKey, """{"draft_id":"d1","amount":100}"""), default);

        Assert.False(decision.Approved);
        Assert.Null(decision.Approver);
        Assert.Contains("拒绝", decision.Reason);
    }

    // ── ⑥ 执行体：状态机、幂等、超时查证 ─────────────────────────

    [Fact]
    public async Task 四环状态严格递进且每步交接单号()
    {
        var ledger = new InMemoryProcurementLedger();

        var draft = await ledger.ExecuteAsync(ProcurementActionSpecs.Draft,
            Req("d1", ProcurementActionSpecs.DraftKey, """{"vendor":"ACME","amount":500,"category":"office"}"""), default);
        Assert.Equal(ActionStatuses.Succeeded, draft.Status);
        Assert.Null(draft.ExternalId); // 草稿不生成正式单号

        var submit = await ledger.ExecuteAsync(ProcurementActionSpecs.Submit,
            Req("s1", ProcurementActionSpecs.SubmitKey, """{"draft_id":"d1","amount":500}"""), default);
        var poNo = submit.ExternalId!;
        Assert.StartsWith("PO-", poNo);

        // 提交后台账状态就是 Submitted（审批由动作闸保证，不塞进单据状态机）。
        Assert.True(ledger.TryGetState(poNo, out var stateAfterSubmit));
        Assert.Equal("Submitted", stateAfterSubmit);
        var receive = await ledger.ExecuteAsync(ProcurementActionSpecs.Receive,
            Req("rc1", ProcurementActionSpecs.ReceiveKey, $$"""{"po_no":"{{poNo}}","quantity":2}"""), default);
        Assert.StartsWith("RC-", receive.ExternalId);

        var reconcile = await ledger.ExecuteAsync(ProcurementActionSpecs.Reconcile,
            Req("re1", ProcurementActionSpecs.ReconcileKey,
                $$"""{"po_no":"{{poNo}}","receipt_no":"{{receive.ExternalId}}"}"""), default);
        Assert.StartsWith("RE-", reconcile.ExternalId);
        Assert.Equal(1, ledger.OrderCount);
    }

    [Fact]
    public async Task 同一请求号重复提交只生成一张采购单()
    {
        var ledger = new InMemoryProcurementLedger();
        var request = Req("same", ProcurementActionSpecs.SubmitKey, """{"draft_id":"d1","amount":500}""");

        var first = await ledger.ExecuteAsync(ProcurementActionSpecs.Submit, request, default);
        var second = await ledger.ExecuteAsync(ProcurementActionSpecs.Submit, request, default);

        Assert.Equal(first.ExternalId, second.ExternalId);
        Assert.Equal(1, ledger.OrderCount);
    }

    [Fact]
    public async Task 超时返回未知且只允许查证不重放()
    {
        var ledger = new InMemoryProcurementLedger { SimulateTimeoutOnNextSubmit = true };
        var submit = await ledger.ExecuteAsync(ProcurementActionSpecs.Submit,
            Req("t1", ProcurementActionSpecs.SubmitKey, """{"draft_id":"d1","amount":500}"""), default);

        Assert.Equal(ActionStatuses.Unknown, submit.Status);
        Assert.StartsWith("PO-", submit.ExternalId!); // 单据已落库，只是响应丢了

        // 查证能按业务键查到那张单；再次写不会生成第二张。
        var query = await ledger.ExecuteAsync(ProcurementActionSpecs.QuerySpec,
            Req("t2", ProcurementActionSpecs.QueryKey, $$"""{"po_no":"{{submit.ExternalId}}"}"""), default);
        Assert.Equal(ActionStatuses.Succeeded, query.Status);

        var again = await ledger.ExecuteAsync(ProcurementActionSpecs.Submit,
            Req("t1", ProcurementActionSpecs.SubmitKey, """{"draft_id":"d1","amount":500}"""), default);
        Assert.Equal(submit.ExternalId, again.ExternalId);
        Assert.Equal(1, ledger.OrderCount);
    }

    [Fact]
    public async Task 状态不对时收货与对账被执行体挡住()
    {
        var ledger = new InMemoryProcurementLedger();
        var submit = await ledger.ExecuteAsync(ProcurementActionSpecs.Submit,
            Req("x1", ProcurementActionSpecs.SubmitKey, """{"draft_id":"d1","amount":500}"""), default);

        // 把单据推到 Received（已收货），再收一次 → 执行体挡住（不靠规则那道也守得住）。
        Assert.True(ledger.TryAdvanceState(submit.ExternalId!, "Received"));
        var receive = await ledger.ExecuteAsync(ProcurementActionSpecs.Receive,
            Req("x2", ProcurementActionSpecs.ReceiveKey, $$"""{"po_no":"{{submit.ExternalId}}","quantity":1}"""), default);
        Assert.Equal(ActionStatuses.Failed, receive.Status);
    }

    // ── 装置 ──────────────────────────────────────────────────────

    private static ActionRequest Req(string id, string actionKey, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new ActionRequest(id, "buyer@purchasing", actionKey, doc.RootElement.Clone(), id);
    }
}
