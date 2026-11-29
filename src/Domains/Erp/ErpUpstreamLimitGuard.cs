namespace AgentWorkbench.Erp;

using System.Text.Json;
using AgentWorkbench.Ports;

/// <summary>上游上限判定的拒绝码。判定在域里，底座只负责把结论记进轨迹。</summary>
public static class ErpLimitCodes
{
    /// <summary>收货数量超过采购单该行待收量。</summary>
    public const string ReceiptExceedsPending = "receipt_exceeds_pending";

    /// <summary>开票数量超过已收未开票数量。</summary>
    public const string InvoiceExceedsReceived = "invoice_exceeds_received";

    /// <summary>付款金额超过发票未结金额。</summary>
    public const string PaymentExceedsOutstanding = "payment_exceeds_outstanding";

    /// <summary>付款单上的收款方与发票上的供应商不是同一家。</summary>
    public const string PaymentPartyMismatch = "payment_party_mismatch";

    /// <summary>读不到上游单据，无法判定 —— 宁可不做，也不瞎做。</summary>
    public const string UpstreamUnreadable = "upstream_unreadable";
}

/// <summary>
/// 链上「不能超过上游」的判定：收货 ≤ 采购单待收、开票 ≤ 已收未开、付款 ≤ 发票未结。
/// </summary>
/// <remarks>
/// <para>
/// 为什么需要它：第 3 道业务规则只能看请求参数，看不到上游单据当前收了多少、开了多少票。
/// 而「超收」恰恰是链上最常见的一种错 —— 只靠对方系统兜底等于我们的闸没守。
/// </para>
/// <para>
/// 怎么读上游：走同一个只读工具（<c>frappe_get_doc</c>），只读、不改、不产生副作用；
/// 读不到就拒绝（fail-closed），把「不知道」当成「不许」，而不是放行。
/// </para>
/// <para>
/// 它包在 <see cref="IActionExecutor"/> 外面，不改 <c>src/Core</c>：
/// 底座不理解的业务判断，全部留在域里。
/// </para>
/// </remarks>
public sealed class ErpUpstreamLimitGuard : IActionExecutor
{
    private readonly IActionExecutor _inner;
    private readonly IToolInvoker _invoker;

    public ErpUpstreamLimitGuard(IActionExecutor inner, IToolInvoker invoker)
    {
        _inner = inner;
        _invoker = invoker;
    }

    public async ValueTask<ActionResult> ExecuteAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
    {
        if (string.Equals(spec.ActionKey, ErpActionSpecs.ReceiptCreateKey, StringComparison.Ordinal))
        {
            var verdict = await CheckReceiptAsync(request, ct);
            if (verdict is not null) return verdict;
        }
        else if (string.Equals(spec.ActionKey, ErpActionSpecs.InvoiceCreateKey, StringComparison.Ordinal))
        {
            var verdict = await CheckInvoiceAsync(request, ct);
            if (verdict is not null) return verdict;
        }
        else if (string.Equals(spec.ActionKey, ErpActionSpecs.PaymentCreateKey, StringComparison.Ordinal))
        {
            var verdict = await CheckPaymentAsync(request, ct);
            if (verdict is not null) return verdict;
        }

        return await _inner.ExecuteAsync(spec, request, ct);
    }

    private async ValueTask<ActionResult?> CheckReceiptAsync(ActionRequest request, CancellationToken ct)
    {
        if (!request.Arguments.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return null; // 形状不合法交给第 1 道闸，这里不重复报错

        foreach (var row in items.EnumerateArray())
        {
            var po = Text(row, "purchase_order");
            var rowId = Text(row, "purchase_order_item");
            var qty = Number(row, "qty");
            if (po is null || rowId is null || qty is null) continue;

            var doc = await ReadDocAsync("Purchase Order", po, ct);
            if (doc is null)
                return Reject(request.RequestId, ErpLimitCodes.UpstreamUnreadable,
                    $"读不到采购单 {po}，无法判定收货量是否超限");

            var pending = PendingReceive(doc.Value, rowId);
            if (pending is null)
                return Reject(request.RequestId, ErpLimitCodes.UpstreamUnreadable,
                    $"采购单 {po} 上找不到行 {rowId}，无法判定");

            if (qty.Value > pending.Value)
                return Reject(request.RequestId, ErpLimitCodes.ReceiptExceedsPending,
                    $"收货 {qty} 超过采购单 {po} 该行待收量 {pending}");
        }

        return null;
    }

    private async ValueTask<ActionResult?> CheckInvoiceAsync(ActionRequest request, CancellationToken ct)
    {
        if (!request.Arguments.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var row in items.EnumerateArray())
        {
            var po = Text(row, "purchase_order");
            var rowId = Text(row, "po_detail");
            var qty = Number(row, "qty");
            if (po is null || rowId is null || qty is null) continue;

            var doc = await ReadDocAsync("Purchase Order", po, ct);
            if (doc is null)
                return Reject(request.RequestId, ErpLimitCodes.UpstreamUnreadable,
                    $"读不到采购单 {po}，无法判定开票量是否超限");

            var pending = PendingBill(doc.Value, rowId);
            if (pending is null)
                return Reject(request.RequestId, ErpLimitCodes.UpstreamUnreadable,
                    $"采购单 {po} 上找不到行 {rowId}，无法判定");

            if (qty.Value > pending.Value + 0.001m)
                return Reject(request.RequestId, ErpLimitCodes.InvoiceExceedsReceived,
                    $"开票 {qty} 超过采购单 {po} 该行已收未开票量 {pending:F3}");
        }

        return null;
    }

    private async ValueTask<ActionResult?> CheckPaymentAsync(ActionRequest request, CancellationToken ct)
    {
        if (!request.Arguments.TryGetProperty("references", out var refs) || refs.ValueKind != JsonValueKind.Array)
            return null;

        var party = Text(request.Arguments, "party");

        foreach (var row in refs.EnumerateArray())
        {
            if (!string.Equals(Text(row, "reference_doctype"), "Purchase Invoice", StringComparison.Ordinal))
                continue;

            var invoice = Text(row, "reference_name");
            var allocated = Number(row, "allocated_amount");
            if (invoice is null || allocated is null) continue;

            var doc = await ReadDocAsync("Purchase Invoice", invoice, ct);
            if (doc is null)
                return Reject(request.RequestId, ErpLimitCodes.UpstreamUnreadable,
                    $"读不到发票 {invoice}，无法判定付款额是否超限");

            // 付给 A 却核销 B 的发票，是「拿别人的应付抵自己的钱」的一种错法。
            // 对方系统可能也拦，但那是它的校验；我们这条要能独立回答「凭什么付给这家」。
            var invoiceSupplier = Text(doc.Value, "supplier");
            if (party is not null && invoiceSupplier is not null &&
                !string.Equals(party, invoiceSupplier, StringComparison.Ordinal))
                return Reject(request.RequestId, ErpLimitCodes.PaymentPartyMismatch,
                    $"付款对象 {party} 与发票 {invoice} 的供应商 {invoiceSupplier} 不一致");

            var outstanding = Number(doc.Value, "outstanding_amount");
            if (outstanding is null)
                return Reject(request.RequestId, ErpLimitCodes.UpstreamUnreadable,
                    $"发票 {invoice} 没有未结金额字段，无法判定");

            if (allocated.Value > outstanding.Value + 0.001m)
                return Reject(request.RequestId, ErpLimitCodes.PaymentExceedsOutstanding,
                    $"付款 {allocated} 超过发票 {invoice} 未结金额 {outstanding}");
        }

        return null;
    }

    /// <summary>该行还能收多少 = 订购量 − 已收量。</summary>
    private static decimal? PendingReceive(JsonElement po, string rowId)
    {
        if (!po.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return null;
        foreach (var row in items.EnumerateArray())
        {
            if (!string.Equals(Text(row, "name"), rowId, StringComparison.Ordinal)) continue;
            var qty = Number(row, "qty") ?? 0m;
            var received = Number(row, "received_qty") ?? 0m;
            return qty - received;
        }
        return null;
    }

    /// <summary>该行还能开多少票 = 已收量 − 已开票量（按金额除以单价折算）。</summary>
    private static decimal? PendingBill(JsonElement po, string rowId)
    {
        if (!po.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return null;
        foreach (var row in items.EnumerateArray())
        {
            if (!string.Equals(Text(row, "name"), rowId, StringComparison.Ordinal)) continue;
            var received = Number(row, "received_qty") ?? 0m;
            var billedAmount = Number(row, "billed_amt") ?? 0m;
            var rate = Number(row, "rate") ?? 0m;
            var billedQty = rate > 0 ? billedAmount / rate : 0m;
            return received - billedQty;
        }
        return null;
    }

    private ValueTask<JsonElement?> ReadDocAsync(string doctype, string name, CancellationToken ct)
        => ErpDocReader.ReadAsync(_invoker, doctype, name, ct);

    /// <summary>拒绝：动作没做，原因进轨迹。与执行体的 Reject 同形，但不依赖它。</summary>
    private static ActionResult Reject(string requestId, string code, string reason)
        => new(requestId, ActionStatuses.Rejected, code, null, code,
            JsonSerializer.SerializeToElement(new { reason }));

    private static string? Text(JsonElement element, string name) => ErpDocReader.Text(element, name);

    private static decimal? Number(JsonElement element, string name) => ErpDocReader.Number(element, name);
}
