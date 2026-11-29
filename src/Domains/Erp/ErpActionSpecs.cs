namespace AgentWorkbench.Erp;

using AgentWorkbench.Ports;

/// <summary>
/// 动作域侧声明的 ActionSpec 实例（M1 设计 §3.1：类型在底座、实例在动作域）。
/// 全部业务语义集中在本文件与本工程，Core 不认识这些字段。
///
/// 当前覆盖采购到付款（P2P）四个业务对象：
/// <c>Purchase Order</c>（旧四键）/ <c>Purchase Receipt</c> / <c>Purchase Invoice</c> / <c>Payment Entry</c>。
/// 前三对键是 <c>erp.{对象}.{动作}</c>；最前面四个键是「只有采购订单」时代留下的原语粒度写法
/// （<c>erp.query</c> 而非 <c>po.query</c>），已固定绑 PO，保留不改。
/// </summary>
public static class ErpActionSpecs
{
    public const string QueryKey = "erp.query";
    public const string DraftKey = "erp.draft";
    public const string SubmitKey = "erp.submit";
    public const string CancelKey = "erp.cancel";

    /// <summary>
    /// 收货单的两个动作。<b>键名带对象前缀</b>：旧四个键是「只有采购订单」时代留下的，
    /// 只写原语不写对象；接第二个对象起必须带前缀，否则 <c>erp.submit</c> 就分不清提交的是哪类单。
    /// 旧键保留不改（它们已固定绑 PO），新键一律 <c>erp.{对象}.{动作}</c>。
    /// </summary>
    public const string ReceiptCreateKey = "erp.pr.create";

    public const string ReceiptSubmitKey = "erp.pr.submit";

    /// <summary>
    /// 三个对象各自的查询动作。
    /// </summary>
    /// <remarks>
    /// 为什么不复用 <c>erp.query</c>：它的 <c>doctype</c> 在绑定里写死成 <c>Purchase Order</c>，
    /// 而且「请求不能指定 doctype」是它的一条保证。要查别的单，只能另给一个键 ——
    /// 让一个查询动作按参数改目标表，等于把「一次查询指到别的表」这个洞重新打开。
    /// <para>
    /// 每个业务对象都必须有<b>独立的读现状入口</b>：只能建、不能查的对象，
    /// 事后无法回答「这张单现在怎么样」，也就没法核对动作到底改成了什么。
    /// </para>
    /// </remarks>
    public const string ReceiptQueryKey = "erp.pr.query";

    public const string InvoiceQueryKey = "erp.pi.query";

    public const string PaymentQueryKey = "erp.pe.query";

    /// <summary>采购发票：链上第三环。开票数量不得超过「已收未开票」。</summary>
    public const string InvoiceCreateKey = "erp.pi.create";

    public const string InvoiceSubmitKey = "erp.pi.submit";

    /// <summary>付款单：链上第四环。金额档、收付账户由绑定写死，请求不得改。</summary>
    public const string PaymentCreateKey = "erp.pe.create";

    public const string PaymentSubmitKey = "erp.pe.submit";

    /// <summary>
    /// 三个下游对象的取消（红冲）。<b>顺序必须是逆序</b>：付款 → 发票 → 收货 → 采购单。
    /// 这不是我们发明的规矩，是 Frappe 的引用关系决定的：发票被付款核销着就不能取消。
    /// </summary>
    public const string ReceiptCancelKey = "erp.pr.cancel";

    public const string InvoiceCancelKey = "erp.pi.cancel";

    public const string PaymentCancelKey = "erp.pe.cancel";

    public const string QuerySchemaId = "erp.schema.query";
    public const string DraftSchemaId = "erp.schema.draft";
    public const string SubmitSchemaId = "erp.schema.submit";
    public const string CancelSchemaId = "erp.schema.cancel";
    public const string ReceiptCreateSchemaId = "erp.schema.pr.create";
    public const string ReceiptSubmitSchemaId = "erp.schema.pr.submit";
    public const string InvoiceCreateSchemaId = "erp.schema.pi.create";
    public const string InvoiceSubmitSchemaId = "erp.schema.pi.submit";
    public const string PaymentCreateSchemaId = "erp.schema.pe.create";
    public const string PaymentSubmitSchemaId = "erp.schema.pe.submit";
    public const string ReceiptQuerySchemaId = "erp.schema.pr.query";
    public const string InvoiceQuerySchemaId = "erp.schema.pi.query";
    public const string PaymentQuerySchemaId = "erp.schema.pe.query";
    public const string ReceiptCancelSchemaId = "erp.schema.pr.cancel";
    public const string InvoiceCancelSchemaId = "erp.schema.pi.cancel";
    public const string PaymentCancelSchemaId = "erp.schema.pe.cancel";

    public static readonly ActionSpec Query = new(QueryKey, QuerySchemaId, false, ActionPrimitives.Query)
    {
        DisplayName = "查询采购订单",
        Description = "按采购单号查询单据当前状态、金额、供应商与最后变更时间。只读取，不修改任何数据。用于回答「这张单现在怎么样」。参数 document_id 形如 PO-2026-1108。",
        RiskLevel = RiskLevels.Low,
        RequiresApproval = false,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["document_id"],"properties":{"document_id":{"type":"string","minLength":1,"description":"采购单号"}},"additionalProperties":false}
            """,
    };

    public static readonly ActionSpec Draft = new(DraftKey, DraftSchemaId, false, ActionPrimitives.Draft)
    {
        DisplayName = "登记采购草稿",
        Description = "在系统内登记一张采购草稿，不向外部系统提交。用于先把意图落成可核对的记录。参数 document_id 为拟用单号，amount 为含税金额（元）。",
        RiskLevel = RiskLevels.Medium,
        RequiresApproval = false,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["document_id","amount"],"properties":{
              "document_id":{"type":"string","minLength":1},
              "amount":{"type":"number","exclusiveMinimum":0},
              "supplier":{"type":"string","minLength":1},
              "taxes_and_charges":{"type":"string","minLength":1},
              "items":{"type":"array","minItems":1,"items":{"type":"object","required":["item_code","qty"],
                "properties":{"item_code":{"type":"string","minLength":1},
                  "qty":{"type":"number","exclusiveMinimum":0},
                  "rate":{"type":"number","minimum":0},
                  "warehouse":{"type":"string"},
                  "uom":{"type":"string"},
                  "schedule_date":{"type":"string"},
                  "conversion_factor":{"type":"number"}},
                "additionalProperties":false}}},
            "additionalProperties":false}
            """,
    };

    public static readonly ActionSpec Submit = new(SubmitKey, SubmitSchemaId, true, ActionPrimitives.Submit)
    {
        DisplayName = "提交采购订单",
        Description = "把采购单正式提交到外部系统，产生真实外部副作用。需要人工审批；金额超过 5 万档位需更高权限。同一 request_id 只允许产生一张单，超时只查证不重放。",
        RiskLevel = RiskLevels.High,
        RequiresApproval = true,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["document_id","amount"],"properties":{"document_id":{"type":"string","minLength":1},"amount":{"type":"number","exclusiveMinimum":0}},"additionalProperties":false}
            """,
    };

    public static readonly ActionSpec Cancel = new(CancelKey, CancelSchemaId, true, ActionPrimitives.Cancel)
    {
        DisplayName = "取消采购订单",
        Description = "撤销一张已登记的采购单。有外部副作用且难以回滚（可能需要红冲），必须人工审批。已取消的单据不可重复取消。",
        RiskLevel = RiskLevels.Critical,
        RequiresApproval = true,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["document_id"],"properties":{"document_id":{"type":"string","minLength":1},"reason":{"type":"string"}},"additionalProperties":false}
            """,
    };

    /// <summary>
    /// 登记收货单：把一张已提交采购单的明细收进来，产生库存。
    /// </summary>
    /// <remarks>
    /// 明细里的 <c>purchase_order_item</c> 是 <b>采购单那一行的行 ID</b>（如 <c>eidirc1e90</c>），
    /// 不是单号。调用方必须先用 <c>erp.query</c> 查采购单、从 <c>items[].name</c> 取到它，
    /// 再带着它建收货单——这和人在界面上「打开采购单 → 创建 → 收货」是同一条路径。
    /// 不提供「一步生成」的捷径：那要用 <c>make_purchase_receipt</c> 这类服务端方法，
    /// 属于被排除的逃逸口。
    /// </remarks>
    public static readonly ActionSpec ReceiptCreate = new(
        ReceiptCreateKey, ReceiptCreateSchemaId, true, ActionPrimitives.Draft)
    {
        DisplayName = "登记采购收货单",
        Description = "把一张已提交采购单的部分或全部明细收进仓库。参数 document_id 是本次收货的意图编号（供审计与幂等），"
                      + "supplier 为供应商，items 为要收的明细，每行必须带 purchase_order_item（采购单行 ID，先用 erp.query 取）。",
        RiskLevel = RiskLevels.Medium,
        RequiresApproval = false,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["document_id","supplier","items"],"properties":{
              "document_id":{"type":"string","minLength":1},
              "supplier":{"type":"string","minLength":1},
              "items":{"type":"array","minItems":1,"items":{"type":"object",
                "required":["item_code","qty","purchase_order_item"],
                "properties":{"item_code":{"type":"string","minLength":1},
                  "qty":{"type":"number","exclusiveMinimum":0},
                  "rate":{"type":"number","minimum":0},
                  "warehouse":{"type":"string"},
                  "purchase_order":{"type":"string"},
                  "purchase_order_item":{"type":"string","minLength":1}},
                "additionalProperties":false}}},
            "additionalProperties":false}
            """,
    };

    /// <summary>提交收货单：把 <c>docstatus</c> 从 0 改成 1，真正产生库存流水。</summary>
    public static readonly ActionSpec ReceiptSubmit = new(
        ReceiptSubmitKey, ReceiptSubmitSchemaId, true, ActionPrimitives.Submit)
    {
        DisplayName = "提交采购收货单",
        Description = "提交一张已登记的收货单，提交后库存才会真正增加。有外部副作用，需人工审批。"
                      + "参数 document_id 为收货单号（由登记动作返回）。",
        RiskLevel = RiskLevels.Medium,
        RequiresApproval = true,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["document_id"],"properties":{"document_id":{"type":"string","minLength":1}},"additionalProperties":false}
            """,
    };

    /// <summary>
    /// 登记采购发票：链上第三环。明细里的 <c>po_detail</c> 是<b>采购单行 ID</b> ——
    /// 字段名与收货单的 <c>purchase_order_item</c> 不同，这是 Frappe 自己的命名，不是我们挑的。
    /// </summary>
    /// <remarks>
    /// 这里<b>不</b>要求顶层 <c>amount</c>：发票金额由明细算出（<c>**qty × rate</c>），
    /// 我们重复算一遍就是两份实现，且必然与对方不一致。
    /// 金额档位并不因此漏掉 —— 发票数量受「已收未开票」约束，而已收量受采购单约束，
    /// 采购单提交时已过金额档位，所以档位是传递性的。
    /// </remarks>
    public static readonly ActionSpec InvoiceCreate = new(
        InvoiceCreateKey, InvoiceCreateSchemaId, true, ActionPrimitives.Draft)
    {
        DisplayName = "登记采购发票",
        Description = "按已收货的采购单行登记一张应付发票。参数 document_id 为本次开票的意图编号，"
                      + "supplier 为供应商，items 为要开票的明细，每行必须带 po_detail（采购单行 ID，先用 erp.query 取）。"
                      + "贷方科目由系统写死，请求不能指定。",
        RiskLevel = RiskLevels.Medium,
        RequiresApproval = false,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["document_id","supplier","items"],"properties":{
              "document_id":{"type":"string","minLength":1},
              "supplier":{"type":"string","minLength":1},
              "items":{"type":"array","minItems":1,"items":{"type":"object",
                "required":["item_code","qty","po_detail"],
                "properties":{"item_code":{"type":"string","minLength":1},
                  "qty":{"type":"number","exclusiveMinimum":0},
                  "rate":{"type":"number","minimum":0},
                  "warehouse":{"type":"string"},
                  "purchase_order":{"type":"string"},
                  "po_detail":{"type":"string","minLength":1}},
                "additionalProperties":false}}},
            "additionalProperties":false}
            """,
    };

    /// <summary>提交采购发票：提交后才形成真正的应付账款。</summary>
    public static readonly ActionSpec InvoiceSubmit = new(
        InvoiceSubmitKey, InvoiceSubmitSchemaId, true, ActionPrimitives.Submit)
    {
        DisplayName = "提交采购发票",
        Description = "提交一张已登记的采购发票，提交后才形成对外应付。有外部副作用，需人工审批。"
                      + "参数 document_id 为发票号（由登记动作返回）。",
        RiskLevel = RiskLevels.High,
        RequiresApproval = true,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["document_id"],"properties":{"document_id":{"type":"string","minLength":1}},"additionalProperties":false}
            """,
    };

    /// <summary>
    /// 登记付款单：链上第四环。注意它<b>没有 <c>items</c></b>，钱不是按物料付的，
    /// 是按<b>发票引用</b>付的 —— 子表叫 <c>references</c>。
    /// </summary>
    /// <remarks>
    /// 付款方式（<c>payment_type</c>）、往来类型（<c>party_type</c>）、
    /// 出账账户（<c>paid_from</c>）、应付科目（<c>paid_to</c>）全部由绑定写死，
    /// 请求连看都看不到这四个字段 —— 一次「付款」不可能把钱从别的账户划出去。
    /// </remarks>
    public static readonly ActionSpec PaymentCreate = new(
        PaymentCreateKey, PaymentCreateSchemaId, true, ActionPrimitives.Draft)
    {
        DisplayName = "登记付款单",
        Description = "针对一张已提交的采购发票登记付款。参数 document_id 为本次付款的意图编号，"
                      + "party 为收款供应商（必须与发票上的供应商一致），paid_amount 为出账金额，"
                      + "received_amount 为对方实收金额（同币种下必须与 paid_amount 相等），"
                      + "references 为要核销的发票，每行给 reference_name（发票号）与 allocated_amount（本次核销额）。"
                      + "出账账户与付款类型由系统写死，请求不能指定。",
        RiskLevel = RiskLevels.High,
        RequiresApproval = false,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["document_id","party","paid_amount","received_amount","references"],"properties":{
              "document_id":{"type":"string","minLength":1},
              "party":{"type":"string","minLength":1},
              "paid_amount":{"type":"number","exclusiveMinimum":0},
              "received_amount":{"type":"number","exclusiveMinimum":0},
              "reference_no":{"type":"string"},
              "reference_date":{"type":"string"},
              "references":{"type":"array","minItems":1,"items":{"type":"object",
                "required":["reference_name","allocated_amount"],
                "properties":{"reference_doctype":{"type":"string"},
                  "reference_name":{"type":"string","minLength":1},
                  "allocated_amount":{"type":"number","exclusiveMinimum":0}},
                "additionalProperties":false}}},
            "additionalProperties":false}
            """,
    };

    /// <summary>
    /// 提交付款单：钱真正出账的一步。
    /// </summary>
    /// <remarks>
    /// 与采购单提交同形要求 <c>paid_amount</c>：金额档位只在「有副作用的那一步」判定才有意义，
    /// 只守登记不守提交，等于给绕过档位留了正门。
    /// </remarks>
    public static readonly ActionSpec PaymentSubmit = new(
        PaymentSubmitKey, PaymentSubmitSchemaId, true, ActionPrimitives.Submit)
    {
        DisplayName = "提交付款单",
        Description = "提交付款单，提交后款项真正出账且难以回滚。需人工审批；金额超过 5 万档位需更高权限。"
                      + "参数 document_id 为付款单号（由登记动作返回），paid_amount 为本次付款金额（供档位判定与审计）。",
        RiskLevel = RiskLevels.Critical,
        RequiresApproval = true,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["document_id","paid_amount"],"properties":{"document_id":{"type":"string","minLength":1},"paid_amount":{"type":"number","exclusiveMinimum":0}},"additionalProperties":false}
            """,
    };

    /// <summary>
    /// 取消收货单：把已入库的数量冲回去，采购单的 <c>per_received</c> 随之回退。
    /// </summary>
    /// <remarks>
    /// 必须<b>先取消下游</b>：这张收货单如果已经开了票，Frappe 会拒绝取消。
    /// 我们的层不替调用方排顺序，但会在真跑时把这个约束暴露出来（对方拒绝就是拒绝，不假装成功）。
    /// </remarks>
    public static readonly ActionSpec ReceiptCancel = new(
        ReceiptCancelKey, ReceiptCancelSchemaId, true, ActionPrimitives.Cancel)
    {
        DisplayName = "取消采购收货单",
        Description = "撤销一张已提交的收货单，已入库数量随之冲回。不可逆，需人工审批。"
                      + "若该收货单已开票，须先取消下游发票。参数 document_id 为收货单号。",
        RiskLevel = RiskLevels.Critical,
        RequiresApproval = true,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["document_id"],"properties":{"document_id":{"type":"string","minLength":1},"reason":{"type":"string"}},"additionalProperties":false}
            """,
    };

    /// <summary>取消采购发票：冲回应付。已核销的发票须先取消付款单。</summary>
    public static readonly ActionSpec InvoiceCancel = new(
        InvoiceCancelKey, InvoiceCancelSchemaId, true, ActionPrimitives.Cancel)
    {
        DisplayName = "取消采购发票",
        Description = "撤销一张已提交的采购发票，应付账款随之冲回。不可逆，需人工审批。"
                      + "若该发票已有付款核销，须先取消付款单。参数 document_id 为发票号。",
        RiskLevel = RiskLevels.Critical,
        RequiresApproval = true,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["document_id"],"properties":{"document_id":{"type":"string","minLength":1},"reason":{"type":"string"}},"additionalProperties":false}
            """,
    };

    /// <summary>
    /// 取消付款单：把已核销的发票未结金额还原。
    /// </summary>
    /// <remarks>
    /// 这是链上最需要外部核对的一步：单子上 <c>docstatus=2</c> 不算完成，
    /// 必须再查一次发票，确认 <c>outstanding_amount</c> 真的回去了 ——
    /// 否则就是「状态改了、账没冲」，比不改更危险。
    /// </remarks>
    public static readonly ActionSpec PaymentCancel = new(
        PaymentCancelKey, PaymentCancelSchemaId, true, ActionPrimitives.Cancel)
    {
        DisplayName = "取消付款单",
        Description = "撤销一张已提交的付款单，被核销的发票未结金额随之还原。不可逆，需人工审批。"
                      + "参数 document_id 为付款单号。取消后必须回查发票未结金额才算完成。",
        RiskLevel = RiskLevels.Critical,
        RequiresApproval = true,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["document_id"],"properties":{"document_id":{"type":"string","minLength":1},"reason":{"type":"string"}},"additionalProperties":false}
            """,
    };

    /// <summary>查收货单：读取某张收货单当前状态、明细与是否已入库。</summary>
    public static readonly ActionSpec ReceiptQuery = new(
        ReceiptQueryKey, ReceiptQuerySchemaId, false, ActionPrimitives.Query)
    {
        DisplayName = "查询采购收货单",
        Description = "按收货单号查询当前状态、供应商、明细与提交状态。只读取，不修改任何数据。"
                      + "参数 document_id 形如 MAT-PRE-2026-00004。",
        RiskLevel = RiskLevels.Low,
        RequiresApproval = false,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["document_id"],"properties":{"document_id":{"type":"string","minLength":1}},"additionalProperties":false}
            """,
    };

    /// <summary>查采购发票：读取某张发票的应付、未结金额与提交状态。</summary>
    public static readonly ActionSpec InvoiceQuery = new(
        InvoiceQueryKey, InvoiceQuerySchemaId, false, ActionPrimitives.Query)
    {
        DisplayName = "查询采购发票",
        Description = "按发票号查询当前状态、供应商、金额与未结余额。只读取，不修改任何数据。"
                      + "参数 document_id 形如 ACC-PINV-2026-00007。",
        RiskLevel = RiskLevels.Low,
        RequiresApproval = false,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["document_id"],"properties":{"document_id":{"type":"string","minLength":1}},"additionalProperties":false}
            """,
    };

    /// <summary>查付款单：读取某张付款单的金额、核销对象与提交状态。</summary>
    public static readonly ActionSpec PaymentQuery = new(
        PaymentQueryKey, PaymentQuerySchemaId, false, ActionPrimitives.Query)
    {
        DisplayName = "查询付款单",
        Description = "按付款单号查询当前状态、收款方、付款金额与核销明细。只读取，不修改任何数据。"
                      + "参数 document_id 形如 ACC-PAY-2026-00010。",
        RiskLevel = RiskLevels.Low,
        RequiresApproval = false,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["document_id"],"properties":{"document_id":{"type":"string","minLength":1}},"additionalProperties":false}
            """,
    };

    public static IReadOnlyList<ActionSpec> All =>
    [
        Query, Draft, Submit, Cancel,
        ReceiptQuery, ReceiptCreate, ReceiptSubmit, ReceiptCancel,
        InvoiceQuery, InvoiceCreate, InvoiceSubmit, InvoiceCancel,
        PaymentQuery, PaymentCreate, PaymentSubmit, PaymentCancel,
    ];

    public static ActionSpec? Find(string actionKey)
        => All.FirstOrDefault(s => string.Equals(s.ActionKey, actionKey, StringComparison.Ordinal));
}

public sealed class ErpActionSpecRegistry : IActionSpecRegistry
{
    public ValueTask<ActionSpec?> FindAsync(string actionKey, CancellationToken ct)
        => ValueTask.FromResult(ErpActionSpecs.Find(actionKey));

    public ValueTask<IReadOnlyList<ActionSpec>> ListAsync(CancellationToken ct)
        => ValueTask.FromResult(ErpActionSpecs.All);
}
