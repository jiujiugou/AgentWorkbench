namespace AgentWorkbench.ApplicationTests.Gates;

using System.Text.Json;
using AgentWorkbench.Erp;
using AgentWorkbench.Ports;
using Xunit;
using AgentWorkbench.TestKit;

/// <summary>
/// 链上「不能超过上游」的判据：收货 ≤ 待收、开票 ≤ 已收未开、付款 ≤ 未结，以及付给谁必须与发票一致。
/// </summary>
/// <remarks>
/// <para>
/// 这一组与前几组的分工要说清：<c>ErpMcpBindingTests</c> 验「请求能写哪些字段」，
/// 本组验「数值允不允许」。两者都在 <c>IActionExecutor</c> 这一层，但守的是不同的洞 ——
/// 字段闸管「能不能改金额」，本组管「这个金额合不合理」。
/// </para>
/// <para>
/// 每个用例都用一个「上游单据的 JSON 回放」当输入，不碰真站点；
/// 真站点上的同一件事在 <c>tools/erp-live-probe</c> §3/§4/§5 里跑。
/// </para>
/// </remarks>
public sealed class ErpUpstreamLimitGuardTests
{
    // ── 收货：不得超过采购单该行待收量 ────────────────────────────

    [Fact]
    public async Task 收货超过待收量被拒_并给出拒绝码()
    {
        // 采购 25，已收 20，待收 5。这次要收 6 → 拒。
        var po = Po(items: """[{"name":"row-1","qty":25,"received_qty":20}]""");
        var rig = Build(("Purchase Order", po));

        var result = await rig.Guard.ExecuteAsync(
            ErpActionSpecs.ReceiptCreate,
            Request(ErpActionSpecs.ReceiptCreateKey, """
                {"document_id":"PR-x","supplier":"AW Test Supplier",
                 "items":[{"item_code":"AW-PART-001","qty":6,
                           "purchase_order":"PO-1","purchase_order_item":"row-1"}]}
                """), CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ErpLimitCodes.ReceiptExceedsPending, result.Code);
        Assert.Equal(0, rig.Inner.Calls); // 拒绝必须发生在调用之前
    }

    [Fact]
    public async Task 收货等于待收量放行_边界是不超过而不是小于()
    {
        var po = Po(items: """[{"name":"row-1","qty":25,"received_qty":20}]""");
        var rig = Build(("Purchase Order", po));

        var result = await rig.Guard.ExecuteAsync(
            ErpActionSpecs.ReceiptCreate,
            Request(ErpActionSpecs.ReceiptCreateKey, """
                {"document_id":"PR-x","supplier":"AW Test Supplier",
                 "items":[{"item_code":"AW-PART-001","qty":5,
                           "purchase_order":"PO-1","purchase_order_item":"row-1"}]}
                """), CancellationToken.None);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal(1, rig.Inner.Calls);
    }

    [Fact]
    public async Task 读不到采购单直接拒_不猜也不放行()
    {
        // fail-closed：不知道上游现在收了多少，就不许再收。
        var rig = Build(); // 上游回放为空 → 读不到

        var result = await rig.Guard.ExecuteAsync(
            ErpActionSpecs.ReceiptCreate,
            Request(ErpActionSpecs.ReceiptCreateKey, """
                {"document_id":"PR-x","supplier":"AW Test Supplier",
                 "items":[{"item_code":"AW-PART-001","qty":1,
                           "purchase_order":"PO-missing","purchase_order_item":"row-1"}]}
                """), CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ErpLimitCodes.UpstreamUnreadable, result.Code);
        Assert.Equal(0, rig.Inner.Calls);
    }

    [Fact]
    public async Task 采购单上找不到该行也拒_行Id写错不能当成收够了()
    {
        var po = Po(items: """[{"name":"row-1","qty":25,"received_qty":0}]""");
        var rig = Build(("Purchase Order", po));

        var result = await rig.Guard.ExecuteAsync(
            ErpActionSpecs.ReceiptCreate,
            Request(ErpActionSpecs.ReceiptCreateKey, """
                {"document_id":"PR-x","supplier":"AW Test Supplier",
                 "items":[{"item_code":"AW-PART-001","qty":1,
                           "purchase_order":"PO-1","purchase_order_item":"row-typo"}]}
                """), CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ErpLimitCodes.UpstreamUnreadable, result.Code);
        Assert.Equal(0, rig.Inner.Calls);
    }

    // ── 开票：不得超过已收未开票 ─────────────────────────────────

    [Fact]
    public async Task 开票超过已收未开票被拒()
    {
        // 已收 10，已开票金额 25（rate=5 → 折 5 件），待开 5。这次开 6 → 拒。
        var po = Po(items: """[{"name":"row-1","qty":25,"received_qty":10,"billed_amt":25,"rate":5}]""");
        var rig = Build(("Purchase Order", po));

        var result = await rig.Guard.ExecuteAsync(
            ErpActionSpecs.InvoiceCreate,
            Request(ErpActionSpecs.InvoiceCreateKey, """
                {"document_id":"PI-x","supplier":"AW Test Supplier",
                 "items":[{"item_code":"AW-PART-001","qty":6,"rate":5,
                           "purchase_order":"PO-1","po_detail":"row-1"}]}
                """), CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ErpLimitCodes.InvoiceExceedsReceived, result.Code);
        Assert.Equal(0, rig.Inner.Calls);
    }

    [Fact]
    public async Task 开票不超过已收未开票放行()
    {
        var po = Po(items: """[{"name":"row-1","qty":25,"received_qty":10,"billed_amt":25,"rate":5}]""");
        var rig = Build(("Purchase Order", po));

        var result = await rig.Guard.ExecuteAsync(
            ErpActionSpecs.InvoiceCreate,
            Request(ErpActionSpecs.InvoiceCreateKey, """
                {"document_id":"PI-x","supplier":"AW Test Supplier",
                 "items":[{"item_code":"AW-PART-001","qty":5,"rate":5,
                           "purchase_order":"PO-1","po_detail":"row-1"}]}
                """), CancellationToken.None);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal(1, rig.Inner.Calls);
    }

    // ── 付款：不得超过发票未结，且必须是同一家供应商 ─────────────

    [Fact]
    public async Task 付款超过发票未结金额被拒()
    {
        var pi = """{"data":{"name":"ACC-PINV-1","supplier":"AW Test Supplier","outstanding_amount":50}}""";
        var rig = Build(("Purchase Invoice", pi));

        var result = await rig.Guard.ExecuteAsync(
            ErpActionSpecs.PaymentCreate,
            Request(ErpActionSpecs.PaymentCreateKey, """
                {"document_id":"PE-x","party":"AW Test Supplier","paid_amount":60,"received_amount":60,
                 "references":[{"reference_doctype":"Purchase Invoice",
                                "reference_name":"ACC-PINV-1","allocated_amount":60}]}
                """), CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ErpLimitCodes.PaymentExceedsOutstanding, result.Code);
        Assert.Equal(0, rig.Inner.Calls);
    }

    [Fact]
    public async Task 付给这家却核销那家的发票被拒()
    {
        // 对方系统可能也拦，但那是它的校验。我们这条要能独立回答「凭什么付给这家」。
        // 负控点：删掉 CheckPaymentAsync 里那段 supplier 比对 → 本条红。
        var pi = """{"data":{"name":"ACC-PINV-1","supplier":"AW Supplier Hardware","outstanding_amount":50}}""";
        var rig = Build(("Purchase Invoice", pi));

        var result = await rig.Guard.ExecuteAsync(
            ErpActionSpecs.PaymentCreate,
            Request(ErpActionSpecs.PaymentCreateKey, """
                {"document_id":"PE-x","party":"AW Test Supplier","paid_amount":50,"received_amount":50,
                 "references":[{"reference_doctype":"Purchase Invoice",
                                "reference_name":"ACC-PINV-1","allocated_amount":50}]}
                """), CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ErpLimitCodes.PaymentPartyMismatch, result.Code);
        Assert.Equal(0, rig.Inner.Calls);
    }

    [Fact]
    public async Task 付款等于未结金额且同一家放行()
    {
        var pi = """{"data":{"name":"ACC-PINV-1","supplier":"AW Test Supplier","outstanding_amount":50}}""";
        var rig = Build(("Purchase Invoice", pi));

        var result = await rig.Guard.ExecuteAsync(
            ErpActionSpecs.PaymentCreate,
            Request(ErpActionSpecs.PaymentCreateKey, """
                {"document_id":"PE-x","party":"AW Test Supplier","paid_amount":50,"received_amount":50,
                 "references":[{"reference_doctype":"Purchase Invoice",
                                "reference_name":"ACC-PINV-1","allocated_amount":50}]}
                """), CancellationToken.None);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal(1, rig.Inner.Calls);
    }

    // ── 不越权：只守链上三类建单动作 ────────────────────────────

    [Fact]
    public async Task 与链无关的动作原样透传_一次上游都不读()
    {
        // 查询/提交/取消没有上游数值要判，守卫不能因此变成瓶颈或噪音。
        var rig = Build();

        foreach (var spec in new[]
                 {
                     ErpActionSpecs.Query, ErpActionSpecs.Draft, ErpActionSpecs.Submit,
                     ErpActionSpecs.ReceiptSubmit, ErpActionSpecs.InvoiceSubmit,
                     ErpActionSpecs.PaymentSubmit,
                 })
        {
            var result = await rig.Guard.ExecuteAsync(
                spec, Request(spec.ActionKey, """{"document_id":"X-1","amount":1,"paid_amount":1}"""), CancellationToken.None);
            Assert.Equal(ActionStatuses.Succeeded, result.Status);
        }

        Assert.Empty(rig.Upstream.Calls);
        Assert.Equal(6, rig.Inner.Calls);
    }

    [Fact]
    public void 组合根装了守卫_ErpActionSet的外部接口认的是它()
    {
        // 守卫包在 ErpActionSet 里，不是包在组合根里 —— 换宿主不会漏装。
        var set = new ErpActionSet(new CountingExecutor(), new RecordingInvoker());
        Assert.IsType<ErpUpstreamLimitGuard>(set.Executor);
    }

    [Fact]
    public void 没有只读工具时不装守卫_内存假件演练路径不受影响()
    {
        var set = new ErpActionSet();
        Assert.IsNotType<ErpUpstreamLimitGuard>(set.Executor);
    }

    // ── 装置 ────────────────────────────────────────────────────

    /// <summary>把 items 数组拼进一张采购单的返回体（形如 <c>{"data":{...,"items":[...]}}</c>）。</summary>
    private static string Po(string items)
        => "{\"data\":{\"name\":\"PO-1\",\"items\":" + items + "}}";

    /// <summary>三层都显式持有：守卫、被包的执行体、以及守卫读上游用的只读入口。</summary>
    private sealed record Rig(ErpUpstreamLimitGuard Guard, CountingExecutor Inner, RecordingInvoker Upstream);

    private static Rig Build(params (string Doctype, string Reply)[] upstream)
    {
        var invoker = new RecordingInvoker();
        foreach (var (doctype, reply) in upstream)
            invoker.Replies[doctype] = reply;

        var inner = new CountingExecutor();
        return new Rig(new ErpUpstreamLimitGuard(inner, invoker), inner, invoker);
    }

    private static ActionRequest Request(string key, string json)
        => new("req-limit", "wang", key, JsonDocument.Parse(json).RootElement.Clone(), "idem-limit");

    /// <summary>内层执行体：只数被调用几次，不产生任何副作用。</summary>
    private sealed class CountingExecutor : IActionExecutor
    {
        public int Calls { get; private set; }

        public ValueTask<ActionResult> ExecuteAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
        {
            Calls++;
            return ValueTask.FromResult(new ActionResult(
                request.RequestId, ActionStatuses.Succeeded, "ok", "EXT-1", null,
                JsonSerializer.SerializeToElement(new { ok = true })));
        }
    }

    /// <summary>
    /// 只读工具桩：按 <c>doctype</c> 回放上游单据。没有回放的 doctype 返回「找不到」，
    /// 于是守卫读到的是 null —— 正好覆盖 fail-closed 那条。
    /// </summary>
    private sealed class RecordingInvoker : IToolInvoker
    {
        public Dictionary<string, string> Replies { get; } = new(StringComparer.Ordinal);

        public List<string> Calls { get; } = [];

        public bool Has(string toolName) => true;

        public ValueTask<ToolInvocationResult> InvokeAsync(
            string toolName, JsonElement arguments, CancellationToken ct)
        {
            var doctype = arguments.TryGetProperty("doctype", out var node) ? node.GetString() : null;
            Calls.Add(doctype ?? "(none)");

            return ValueTask.FromResult(doctype is not null && Replies.TryGetValue(doctype, out var reply)
                ? ToolInvocationResult.Success(reply)
                : ToolInvocationResult.Failure(ToolInvocationCodes.NotFound, "桩里没有这张单"));
        }
    }
}
