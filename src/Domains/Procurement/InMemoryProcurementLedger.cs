namespace AgentWorkbench.Procurement;

using System.Text.Json;
using AgentWorkbench.Ports;

internal sealed record PurchaseOrder(
    string ExternalId,
    string RequestId,
    string Vendor,
    decimal Amount,
    string Category,
    string State);

internal static class ProcurementResults
{
    private static JsonElement Data(object payload) => JsonSerializer.SerializeToElement(payload);

    public static ActionResult Succeeded(string requestId, string? externalId, object payload)
        => new(requestId, ActionStatuses.Succeeded, "completed", externalId, null, Data(payload));

    public static ActionResult Failed(string requestId, string code, string reason)
        => new(requestId, ActionStatuses.Failed, code, null, code, Data(new { state = "failed", reason }));
}

/// <summary>
/// 合成采购台账：四环状态机的内存实现。用来逼出编排的形状，不是真 ERP。
/// - 每个写动作按 request_id 去重，同号只生成一张单 / 一个后续单号；
/// - 状态严格递进：Draft → Submitted → Approved → Received → Reconciled；
/// - 每一步把本步产生的单号放进 Data，供编排的交接物（Handoff.ExternalId）取用；
/// - 超时模拟：单据已落库但响应丢失，返回 Unknown，只允许 Query 查证，绝不重放写动作。
/// </summary>
public sealed class InMemoryProcurementLedger : IActionExecutor
{
    private readonly object _gate = new();
    private readonly Dictionary<string, PurchaseOrder> _byRequestId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PurchaseOrder> _byPoNo = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _drafts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _receipts = new(StringComparer.Ordinal);
    private int _poSequence;
    private int _receiptSequence;

    public bool SimulateTimeoutOnNextSubmit { get; set; }
    public int SubmitCallCount { get; private set; }
    public int ReceiveCallCount { get; private set; }
    public int ReconcileCallCount { get; private set; }
    public int QueryCallCount { get; private set; }

    public int OrderCount { get { lock (_gate) return _byPoNo.Count; } }

    public ValueTask<ActionResult> ExecuteAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
    {
        lock (_gate)
        {
            return spec.ActionKey switch
            {
                ProcurementActionSpecs.QueryKey => ValueTask.FromResult(DoQuery(request)),
                ProcurementActionSpecs.DraftKey => ValueTask.FromResult(DoDraft(request)),
                ProcurementActionSpecs.SubmitKey => ValueTask.FromResult(DoSubmit(request)),
                ProcurementActionSpecs.ReceiveKey => ValueTask.FromResult(DoReceive(request)),
                ProcurementActionSpecs.ReconcileKey => ValueTask.FromResult(DoReconcile(request)),
                _ => ValueTask.FromResult(ProcurementResults.Failed(request.RequestId, "unknown_action", spec.ActionKey)),
            };
        }
    }

    private ActionResult DoQuery(ActionRequest request)
    {
        QueryCallCount++;
        if (!ProcurementArguments.TryReadString(request, "po_no", out var poNo) ||
            !_byPoNo.TryGetValue(poNo, out var doc))
            return ProcurementResults.Failed(request.RequestId, "not_found", "查无此采购单");
        return ProcurementResults.Succeeded(request.RequestId, doc.ExternalId,
            new { state = doc.State, po_no = doc.ExternalId, vendor = doc.Vendor, amount = doc.Amount });
    }

    private ActionResult DoDraft(ActionRequest request)
    {
        // 草稿不占额度、不生成正式单号，重复调用无副作用。返回 draft_id 供提交用。
        ProcurementArguments.TryReadString(request, "vendor", out var vendor);
        ProcurementArguments.TryReadAmount(request, out var amount);
        ProcurementArguments.TryReadString(request, "category", out var category);
        return ProcurementResults.Succeeded(request.RequestId, null,
            new { state = "draft", draft_id = request.RequestId, vendor, amount, category });
    }

    private ActionResult DoSubmit(ActionRequest request)
    {
        SubmitCallCount++;
        if (_byRequestId.TryGetValue(request.RequestId, out var existing))
            return ProcurementResults.Succeeded(request.RequestId, existing.ExternalId,
                new { state = existing.State, po_no = existing.ExternalId, duplicated = true });

        ProcurementArguments.TryReadAmount(request, out var amount);
        var poNo = $"PO-2026-{++_poSequence:D4}";
        var doc = new PurchaseOrder(poNo, request.RequestId, "", amount, "", "Submitted");
        _byRequestId[request.RequestId] = doc;
        _byPoNo[poNo] = doc;

        if (SimulateTimeoutOnNextSubmit)
        {
            SimulateTimeoutOnNextSubmit = false;
            return new ActionResult(request.RequestId, ActionStatuses.Unknown, ActionRejectionCodes.Timeout,
                poNo, ActionRejectionCodes.Timeout,
                JsonSerializer.SerializeToElement(new { state = "unknown", po_no = poNo }));
        }

        return ProcurementResults.Succeeded(request.RequestId, poNo,
            new { state = doc.State, po_no = poNo, amount });
    }

    private ActionResult DoReceive(ActionRequest request)
    {
        ReceiveCallCount++;
        if (!ProcurementArguments.TryReadString(request, "po_no", out var poNo) ||
            !_byPoNo.TryGetValue(poNo, out var doc))
            return ProcurementResults.Failed(request.RequestId, "not_found", "查无此采购单");
        if (doc.State != "Submitted")
            return ProcurementResults.Failed(request.RequestId, "invalid_state", $"状态 {doc.State} 不可收货");

        var receiptNo = $"RC-2026-{++_receiptSequence:D4}";
        _receipts[receiptNo] = poNo;
        var received = doc with { State = "Received" };
        _byPoNo[poNo] = received;
        _byRequestId[received.RequestId] = received;
        return ProcurementResults.Succeeded(request.RequestId, receiptNo,
            new { state = received.State, po_no = poNo, receipt_no = receiptNo });
    }

    private ActionResult DoReconcile(ActionRequest request)
    {
        ReconcileCallCount++;
        if (!ProcurementArguments.TryReadString(request, "po_no", out var poNo) ||
            !_byPoNo.TryGetValue(poNo, out var doc))
            return ProcurementResults.Failed(request.RequestId, "not_found", "查无此采购单");
        if (doc.State != "Received")
            return ProcurementResults.Failed(request.RequestId, "invalid_state", $"状态 {doc.State} 不可对账");

        var reconcileNo = $"RE-2026-{++_receiptSequence:D4}";
        var done = doc with { State = "Reconciled" };
        _byPoNo[poNo] = done;
        _byRequestId[done.RequestId] = done;
        return ProcurementResults.Succeeded(request.RequestId, reconcileNo,
            new { state = done.State, po_no = poNo, reconcile_no = reconcileNo });
    }

    /// <summary>按业务键读单据真实状态，供业务规则判定前置条件。只读，不改状态。</summary>
    public bool TryGetState(string poNo, out string state)
    {
        if (_byPoNo.TryGetValue(poNo, out var doc))
        {
            state = doc.State;
            return true;
        }
        state = string.Empty;
        return false;
    }

    /// <summary>测试用：把某单推进到指定状态，用于构造前置条件。</summary>
    public bool TryAdvanceState(string poNo, string state)
    {
        if (!_byPoNo.TryGetValue(poNo, out var doc)) return false;
        _byPoNo[poNo] = doc with { State = state };
        _byRequestId[doc.RequestId] = doc with { State = state };
        return true;
    }

    public void Reset()
    {
        lock (_gate)
        {
            _byRequestId.Clear();
            _byPoNo.Clear();
            _drafts.Clear();
            _receipts.Clear();
            _poSequence = 0;
            _receiptSequence = 0;
            SubmitCallCount = ReceiveCallCount = ReconcileCallCount = QueryCallCount = 0;
            SimulateTimeoutOnNextSubmit = false;
        }
    }
}
