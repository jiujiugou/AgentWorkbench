namespace AgentWorkbench.ApplicationTests.ActionGateway;

using System.Text.Json;
using AgentWorkbench.Erp;
using AgentWorkbench.Ports;
using Xunit;

/// <summary>
/// 第 1 道闸（形状校验）按**动作键**分派，不按原语猜。
/// 采购单要 amount，收货单要明细行与行 ID —— 两者原语相同（Draft/Submit），必填却不同。
/// </summary>
public sealed class ErpSchemaValidatorTests
{
    private readonly ErpSchemaValidator _validator = new();

    [Fact]
    public async Task ReceiptCreate_有供应商与行Id_无金额也通过()
    {
        var decision = await Validate(ErpActionSpecs.ReceiptCreate, """
            {"document_id":"PR-1","supplier":"AW Test Supplier",
             "items":[{"item_code":"AW-PART-001","qty":4,"purchase_order_item":"eidirc1e90"}]}
            """);

        Assert.True(decision.Valid, decision.Reason);
    }

    [Fact]
    public async Task ReceiptCreate_缺行Id被拒()
    {
        // 负控点：把 purchase_order_item 的校验删掉 → 本条红。
        var decision = await Validate(ErpActionSpecs.ReceiptCreate, """
            {"document_id":"PR-2","supplier":"AW Test Supplier",
             "items":[{"item_code":"AW-PART-001","qty":4}]}
            """);

        Assert.False(decision.Valid);
        Assert.Contains("purchase_order_item", decision.Reason);
    }

    [Fact]
    public async Task PurchaseDraft_缺金额仍被拒_证明没把闸放开()
    {
        // 负控点：把 RequiresAmount 改成恒 false → 本条红。
        var decision = await Validate(ErpActionSpecs.Draft, """
            {"document_id":"PO-1","supplier":"AW Test Supplier","items":[{"item_code":"AW-PART-001","qty":1}]}
            """);

        Assert.False(decision.Valid);
        Assert.Contains("amount", decision.Reason);
    }

    [Fact]
    public async Task InvoiceCreate_有供应商与po_detail_无金额也通过()
    {
        // 发票没有顶层金额：金额由 qty×rate 算出，我们不重复对方的算术。
        var decision = await Validate(ErpActionSpecs.InvoiceCreate, """
            {"document_id":"PI-1","supplier":"AW Test Supplier",
             "items":[{"item_code":"AW-PART-001","qty":10,"rate":5,"po_detail":"eidirc1e90"}]}
            """);

        Assert.True(decision.Valid, decision.Reason);
    }

    [Fact]
    public async Task InvoiceCreate_缺po_detail被拒()
    {
        // 负控点：把 po_detail 的校验删掉 → 本条红（发票与采购单行的引用断开，
        // 「已收未开票」就再也算不出来）。
        var decision = await Validate(ErpActionSpecs.InvoiceCreate, """
            {"document_id":"PI-2","supplier":"AW Test Supplier",
             "items":[{"item_code":"AW-PART-001","qty":10,"rate":5}]}
            """);

        Assert.False(decision.Valid);
        Assert.Contains("po_detail", decision.Reason);
    }

    [Fact]
    public async Task InvoiceCreate_拿收货单的行字段名不被接受()
    {
        // purchase_order_item 是收货单的行 ID 字段名，发票上叫 po_detail。
        // 两个名字都必须存在，不能「哪个都行」—— 写错的那个会被对方静默丢掉。
        // 负控点：把 po_detail 的检查改成也接受 purchase_order_item → 本条红。
        var decision = await Validate(ErpActionSpecs.InvoiceCreate, """
            {"document_id":"PI-3","supplier":"AW Test Supplier",
             "items":[{"item_code":"AW-PART-001","qty":10,"purchase_order_item":"eidirc1e90"}]}
            """);

        Assert.False(decision.Valid);
        Assert.Contains("po_detail", decision.Reason);
    }

    [Fact]
    public async Task PaymentCreate_有收款方与核销行_通过()
    {
        var decision = await Validate(ErpActionSpecs.PaymentCreate, """
            {"document_id":"PE-1","party":"AW Test Supplier","paid_amount":50,"received_amount":50,
             "references":[{"reference_doctype":"Purchase Invoice",
                            "reference_name":"ACC-PINV-2026-00003","allocated_amount":50}]}
            """);

        Assert.True(decision.Valid, decision.Reason);
    }

    [Fact]
    public async Task PaymentCreate_缺paid_amount被拒()
    {
        // 负控点：把 RequiresPaidAmount 里的 PaymentCreateKey 去掉 → 本条红。
        var decision = await Validate(ErpActionSpecs.PaymentCreate, """
            {"document_id":"PE-2","party":"AW Test Supplier",
             "references":[{"reference_name":"ACC-PINV-2026-00003","allocated_amount":50}]}
            """);

        Assert.False(decision.Valid);
        Assert.Contains("paid_amount", decision.Reason);
    }

    [Fact]
    public async Task PaymentCreate_缺核销行被拒()
    {
        // 没有 references 的付款单 = 钱出去了却不知道冲哪笔应付。
        var decision = await Validate(ErpActionSpecs.PaymentCreate, """
            {"document_id":"PE-3","party":"AW Test Supplier","paid_amount":50,"received_amount":50,"references":[]}
            """);

        Assert.False(decision.Valid);
        Assert.Contains("references", decision.Reason);
    }

    [Fact]
    public async Task PaymentCreate_不允许核销采购发票以外的单据()
    {
        // 本域只声明了「采购到付款」这条链；核销销售发票是另一条链，没声明的就不接。
        var decision = await Validate(ErpActionSpecs.PaymentCreate, """
            {"document_id":"PE-4","party":"AW Test Supplier","paid_amount":50,"received_amount":50,
             "references":[{"reference_doctype":"Sales Invoice","reference_name":"ACC-SINV-1","allocated_amount":50}]}
            """);

        Assert.False(decision.Valid);
        Assert.Contains("Purchase Invoice", decision.Reason);
    }

    [Fact]
    public async Task PaymentSubmit_带paid_amount才通过_证明档位守在提交那一步()
    {
        // 提交付款单是钱真正出账的一步，档位只守登记不守提交等于留了正门。
        var withoutAmount = await Validate(ErpActionSpecs.PaymentSubmit, """{"document_id":"ACC-PAY-2026-00010"}""");
        Assert.False(withoutAmount.Valid);
        Assert.Contains("paid_amount", withoutAmount.Reason);

        var withAmount = await Validate(ErpActionSpecs.PaymentSubmit,
            """{"document_id":"ACC-PAY-2026-00010","paid_amount":50}""");
        Assert.True(withAmount.Valid, withAmount.Reason);
    }

    [Fact]
    public async Task PaymentCreate_出账与实收不等被拒()
    {
        // 同币种的供应商付款，出账与实收就是同一个数。不等说明要么算错了，要么在试跨币种 ——
        // 本域只声明了同币种付款，所以不猜，直接拒。
        // 负控点：删掉 received_amount 与 paid_amount 的相等校验 → 本条红。
        var decision = await Validate(ErpActionSpecs.PaymentCreate, """
            {"document_id":"PE-5","party":"AW Test Supplier","paid_amount":50,"received_amount":45,
             "references":[{"reference_name":"ACC-PINV-2026-00003","allocated_amount":50}]}
            """);

        Assert.False(decision.Valid);
        Assert.Contains("received_amount must equal paid_amount", decision.Reason);
    }

    [Fact]
    public async Task PaymentCreate_缺实收金额被拒_不替对方算()
    {
        // 对方要求两个金额都写；我们不把 paid_amount 复制一份冒充 received_amount。
        // 负控点：把 received_amount 的校验删掉 → 本条红。
        var decision = await Validate(ErpActionSpecs.PaymentCreate, """
            {"document_id":"PE-6","party":"AW Test Supplier","paid_amount":50,
             "references":[{"reference_name":"ACC-PINV-2026-00003","allocated_amount":50}]}
            """);

        Assert.False(decision.Valid);
        Assert.Contains("received_amount", decision.Reason);
    }

    private async Task<SchemaDecision> Validate(ActionSpec spec, string json)
    {
        var request = new ActionRequest(
            "req-schema", "wang", spec.ActionKey,
            JsonDocument.Parse(json).RootElement.Clone(), null);
        return await _validator.ValidateAsync(spec, request, CancellationToken.None);
    }
}
