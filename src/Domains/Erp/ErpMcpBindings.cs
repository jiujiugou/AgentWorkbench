namespace AgentWorkbench.Erp;

using AgentWorkbench.Ports;

/// <summary>
/// ERP 域的工具绑定：把已有动作键映射到某个外部工具的调用形状。
/// </summary>
/// <remarks>
/// 这份文件是四个动作的执行翻译表：<c>erp.query</c> / <c>erp.draft</c> / <c>erp.submit</c> / <c>erp.cancel</c>
/// 的规格、四道闸、审计都不变，这里只说「到了执行体，调哪个工具、参数怎么对应」。
/// <para>
/// 字段全部是声明，不含判定：允不允许仍由 <c>ErpPermissionPdp</c> 与 <c>ErpBusinessRule</c> 回答。
/// 写死常量（<c>doctype</c> / <c>docstatus</c>）由绑定持有，请求不能覆盖 —— 所以「提交」不可能顺手改金额，
/// 「取消」也不可能反向撤回；通用写工具不会直接暴露给模型。
/// </para>
/// </remarks>
public static class ErpMcpBindings
{
    /// <summary>本域期望的工具全名前缀（<c>mcp__{server}__</c>）。实际名字以配置为准。</summary>
    public const string DefaultQueryTool = "mcp__erpnext__frappe_get_doc";

    /// <summary>登记采购草稿用的工具：Frappe 侧「插入单据」得到一张未提交的草稿。</summary>
    public const string DefaultDraftTool = "mcp__erpnext__frappe_create_doc";

    /// <summary>提交采购单用的工具：Frappe 侧「提交」就是把 <c>docstatus</c> 从 0 改成 1。</summary>
    public const string DefaultSubmitTool = "mcp__erpnext__frappe_update_doc";

    /// <summary>取消采购单用的工具：与提交同一工具，区别只在绑定写死的 <c>docstatus</c> 值。</summary>
    public const string DefaultCancelTool = "mcp__erpnext__frappe_update_doc";

    /// <summary>
    /// 只读查询的绑定：业务参数 <c>document_id</c> → 工具参数 <c>name</c>，
    /// 并固定 <c>doctype</c>（请求不能覆盖它，否则一次查询就能指到别的表）。
    /// </summary>
    /// <param name="toolName">工具全名；默认 <see cref="DefaultQueryTool"/>。</param>
    public static McpActionBinding Query(string? toolName = null) => new(
        ActionKey: ErpActionSpecs.QueryKey,
        ToolName: string.IsNullOrWhiteSpace(toolName) ? DefaultQueryTool : toolName,
        ArgumentNames: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["document_id"] = "name",
        },
        FixedArguments: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["doctype"] = "Purchase Order",
        },
        BusinessKeyPath: "data.name");

    /// <summary>
    /// 草稿的绑定：调「创建单据」而不是「更新单据」。
    /// </summary>
    /// <remarks>
    /// 为什么 <c>document_id</c> 不映射成 <c>name</c>：<c>frappe_create_doc</c> 的 name 由对方命名序列分配，
    /// 传入的 name 会被忽略。所以「拟用单号」只是请求侧的判定字段（供幂等与审计引用），不能冒充对方主键；
    /// 真正的业务键从返回体 <c>data.name</c> 取回 —— 这正是「对方说了算」而不是我们指定主键。
    /// <para>
    /// <c>amount</c> 通过 <see cref="McpActionBinding.DataFields"/> 落进 <c>data.remarks</c>：它不是顶层工具参数，
    /// 只能出现在 data 对象里。这里选备注作为落点而非 Frappe 的只读金额字段（<c>grand_total</c> 由明细算出），
    /// 保证「写进去的值真的留下」。一张完整采购单还需要 supplier / items 等必填字段 —— 那是业务语义的重量，
    /// 不属于「传输绑定」这一层；真跑时若被 Frappe 拒绝，会明确失败，不会假装成功。
    /// </para>
    /// </remarks>
    public static McpActionBinding Draft(string? toolName = null) => new(
        ActionKey: ErpActionSpecs.DraftKey,
        ToolName: string.IsNullOrWhiteSpace(toolName) ? DefaultDraftTool : toolName,
        FixedArguments: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["doctype"] = "Purchase Order",
        },
        BusinessKeyPath: "data.name",
        WritableFieldsArgument: "data",
        // taxes_and_charges 是对方系统里的一张**税务模板**名字，不是金额本身。
        // 放行它 = 让调用方选用对方哪条税制；税额仍由对方按模板算，我们不复制它的算术。
        // taxes 由 ErpTaxTemplateResolver 从对方模板展开后注入，调用方自带会被拒。
        WritableFields: ["remarks", "supplier", "items", "taxes_and_charges", "taxes"],
        DataFields: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["amount"] = "remarks",
            ["supplier"] = "supplier",
            ["items"] = "items",
            ["taxes_and_charges"] = "taxes_and_charges",
            ["taxes"] = "taxes",
        },
        // 子表逐行白名单：明细行只允许这几个键。行内 amount/rate 决定单据金额，
        // 不在这里点名就等于谁都能塞 —— 2026-11-28 补的洞。
        RowFields: new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["items"] = ["item_code", "qty", "rate", "warehouse", "uom", "schedule_date", "conversion_factor"],
            // 税额行只由解析器注入，列在这里是为了让执行体的字段闸认得它；
            // 调用方若自己带 taxes，解析器会在执行体之前就拒掉。
            ["taxes"] = ["charge_type", "account_head", "rate", "description", "category"],
        });

    /// <summary>
    /// 提交的绑定：只写 <c>docstatus</c>，且值由绑定写死。
    /// </summary>
    /// <remarks>
    /// 这条绑定是「一个动作只能改一个字段」的样板：<c>WritableFields</c> 是空集 ——
    /// 请求<b>不得</b>提供任何字段；<c>FixedFieldsJson</c> 提供唯一的写入内容。
    /// 于是「提交」既不可能顺手改金额，也不可能把 <c>docstatus</c> 改成 0 去反向撤回。
    /// <para>
    /// 反过来，通用的 <c>frappe_update_doc</c> 不带这条绑定的话，一次调用既能改备注也能提交 ——
    /// 那正是准入层把写工具挡在模型目录之外的最后一个原因。
    /// </para>
    /// </remarks>
    public static McpActionBinding Submit(string? toolName = null) => new(
        ActionKey: ErpActionSpecs.SubmitKey,
        ToolName: string.IsNullOrWhiteSpace(toolName) ? DefaultSubmitTool : toolName,
        ArgumentNames: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["document_id"] = "name",
        },
        FixedArguments: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["doctype"] = "Purchase Order",
        },
        BusinessKeyPath: "data.name",
        WritableFieldsArgument: "data",
        WritableFields: [],
        FixedFieldsJson: """{"docstatus":1}""");

    /// <summary>
    /// 取消的绑定：与提交同一工具、同一参数形状，只有写死的 <c>docstatus</c> 不同（2 = 已取消）。
    /// </summary>
    /// <remarks>
    /// 和提交严格对称：请求只提供 <c>document_id</c> → <c>name</c>，<c>WritableFields</c> 为空集，
    /// 写入内容只有 <c>{"docstatus":2}</c>。于是「取消」既不能顺手改金额，也不能被请求塞回 1 变相提交。
    /// <c>reason</c> 不进写入对象 —— 它属于我们的审计留痕，不属于对方单据字段。
    /// </remarks>
    public static McpActionBinding Cancel(string? toolName = null) => new(
        ActionKey: ErpActionSpecs.CancelKey,
        ToolName: string.IsNullOrWhiteSpace(toolName) ? DefaultCancelTool : toolName,
        ArgumentNames: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["document_id"] = "name",
        },
        FixedArguments: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["doctype"] = "Purchase Order",
        },
        BusinessKeyPath: "data.name",
        WritableFieldsArgument: "data",
        WritableFields: [],
        FixedFieldsJson: """{"docstatus":2}""");

    /// <summary>
    /// 收货单：<b>第二个业务对象</b>。同一个 <c>frappe_create_doc</c> 工具，靠 <c>doctype</c> 与行级白名单区分。
    /// </summary>
    /// <remarks>
    /// 行里比采购单多两列：<c>purchase_order</c> 与 <c>purchase_order_item</c>（采购单行 ID）。
    /// 它们是「指回上游」的引用，不是金额，所以放行；但**行级白名单仍然只列这几列**，
    /// 请求塞 <c>received_qty</c>、<c>docstatus</c> 这类字段一律拒。
    /// </remarks>
    public static McpActionBinding ReceiptCreate(string? toolName = null) => new(
        ActionKey: ErpActionSpecs.ReceiptCreateKey,
        ToolName: string.IsNullOrWhiteSpace(toolName) ? DefaultDraftTool : toolName,
        FixedArguments: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["doctype"] = "Purchase Receipt",
        },
        BusinessKeyPath: "data.name",
        WritableFieldsArgument: "data",
        WritableFields: ["supplier", "items"],
        DataFields: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["supplier"] = "supplier",
            ["items"] = "items",
        },
        RowFields: new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["items"] = ["item_code", "qty", "rate", "warehouse", "purchase_order", "purchase_order_item"],
        });

    /// <summary>提交收货单：与提交采购单同形——请求不得提供字段，只写 <c>docstatus=1</c>。</summary>
    public static McpActionBinding ReceiptSubmit(string? toolName = null) => new(
        ActionKey: ErpActionSpecs.ReceiptSubmitKey,
        ToolName: string.IsNullOrWhiteSpace(toolName) ? DefaultSubmitTool : toolName,
        ArgumentNames: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["document_id"] = "name",
        },
        FixedArguments: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["doctype"] = "Purchase Receipt",
        },
        BusinessKeyPath: "data.name",
        WritableFieldsArgument: "data",
        WritableFields: [],
        FixedFieldsJson: """{"docstatus":1}""");

    // ── 站点相关的科目常量 ───────────────────────────────────────
    // 三个常量是**部署参数，不是业务规则**：换一个站点就要改，值来自对方的会计科目表。
    // 它们只能出现在绑定里，不能出现在请求里 —— 「付款从哪个账户出」不是调用方可以提议的事。
    // 当前取值来自验证站点（company=123 / abbr=1 / USD）：
    //   Creditors - 1 是 account_type=Payable 的唯一科目；Petty Cash - 1 是 Cash 类出账账户。

    /// <summary>采购发票的贷方（应付）科目。发票必须挂在应付上，否则不进往来账。</summary>
    public const string DefaultPayableAccount = "Creditors - 1";

    /// <summary>付款单的出账账户。</summary>
    public const string DefaultPaidFromAccount = "Petty Cash - 1";

    /// <summary>
    /// 采购发票：链上第三环。<c>credit_to</c>（应付科目）由绑定写死，
    /// 行级字段是 <c>po_detail</c> 而不是 <c>purchase_order_item</c>。
    /// </summary>
    /// <remarks>
    /// 行级白名单里有 <c>rate</c> 没有 <c>amount</c>：金额由对方按 <c>qty × rate</c> 算，
    /// 我们不接受「行内金额」这种可以任意填写的东西。
    /// </remarks>
    public static McpActionBinding InvoiceCreate(string? toolName = null) => new(
        ActionKey: ErpActionSpecs.InvoiceCreateKey,
        ToolName: string.IsNullOrWhiteSpace(toolName) ? DefaultDraftTool : toolName,
        FixedArguments: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["doctype"] = "Purchase Invoice",
        },
        BusinessKeyPath: "data.name",
        WritableFieldsArgument: "data",
        WritableFields: ["supplier", "items"],
        DataFields: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["supplier"] = "supplier",
            ["items"] = "items",
        },
        RowFields: new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["items"] = ["item_code", "qty", "rate", "warehouse", "purchase_order", "po_detail"],
        },
        FixedFieldsJson: $$"""{"credit_to":"{{DefaultPayableAccount}}"}""");

    /// <summary>提交采购发票：同形，只写 <c>docstatus=1</c>。</summary>
    public static McpActionBinding InvoiceSubmit(string? toolName = null) => new(
        ActionKey: ErpActionSpecs.InvoiceSubmitKey,
        ToolName: string.IsNullOrWhiteSpace(toolName) ? DefaultSubmitTool : toolName,
        ArgumentNames: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["document_id"] = "name",
        },
        FixedArguments: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["doctype"] = "Purchase Invoice",
        },
        BusinessKeyPath: "data.name",
        WritableFieldsArgument: "data",
        WritableFields: [],
        FixedFieldsJson: """{"docstatus":1}""");

    /// <summary>
    /// 付款单：链上第四环。<b>没有 <c>items</c></b>，只有 <c>references</c>（按发票核销）。
    /// </summary>
    /// <remarks>
    /// 四个字段写死在 <see cref="McpActionBinding.FixedFieldsJson"/> 里：
    /// 付款类型（Pay）、往来类型（Supplier）、出账账户、应付科目。
    /// 请求能给的只有「付给谁、付多少、核销哪张发票」——
    /// 一旦请求能指定 <c>paid_from</c>，一次付款就能从任意账户划走钱。
    /// <para>
    /// <c>references</c> 行级只放三个字段：核销对象、核销单据号、核销金额。
    /// <c>total_amount</c> / <c>outstanding_amount</c> 这类由对方回填的字段一律不放行 ——
    /// 让请求自己报「这张发票还欠多少」，等于让它自己批准自己的超付。
    /// </para>
    /// </remarks>
    public static McpActionBinding PaymentCreate(string? toolName = null) => new(
        ActionKey: ErpActionSpecs.PaymentCreateKey,
        ToolName: string.IsNullOrWhiteSpace(toolName) ? DefaultDraftTool : toolName,
        FixedArguments: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["doctype"] = "Payment Entry",
        },
        BusinessKeyPath: "data.name",
        WritableFieldsArgument: "data",
        WritableFields: ["party", "paid_amount", "received_amount", "references", "reference_no", "reference_date"],
        DataFields: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["party"] = "party",
            ["paid_amount"] = "paid_amount",
            ["received_amount"] = "received_amount",
            ["reference_no"] = "reference_no",
            ["reference_date"] = "reference_date",
            ["references"] = "references",
        },
        RowFields: new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["references"] = ["reference_doctype", "reference_name", "allocated_amount"],
        },
        FixedFieldsJson: $$"""
            {"payment_type":"Pay","party_type":"Supplier",
             "paid_from":"{{DefaultPaidFromAccount}}","paid_to":"{{DefaultPayableAccount}}"}
            """);

    /// <summary>提交付款单：只写 <c>docstatus=1</c>。<c>paid_amount</c> 不进写入对象 —— 它是判定与审计用的。</summary>
    public static McpActionBinding PaymentSubmit(string? toolName = null) => new(
        ActionKey: ErpActionSpecs.PaymentSubmitKey,
        ToolName: string.IsNullOrWhiteSpace(toolName) ? DefaultSubmitTool : toolName,
        ArgumentNames: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["document_id"] = "name",
        },
        FixedArguments: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["doctype"] = "Payment Entry",
        },
        BusinessKeyPath: "data.name",
        WritableFieldsArgument: "data",
        WritableFields: [],
        FixedFieldsJson: """{"docstatus":1}""");

    /// <summary>
    /// 三类单据的取消：与 PO 的 <see cref="Cancel"/> 同形 —— 请求只给单号，
    /// 写入只有 <c>docstatus=2</c>。<c>reason</c> 进我们的审计，不进对方单据。
    /// </summary>
    /// <remarks>
    /// 取消和「提交」用同一个工具，区别只在绑定写死的 docstatus 值。
    /// 因此请求不可能把「取消」变成「再提交一次」，也不可能顺手改金额或核销额。
    /// </remarks>
    public static McpActionBinding ObjectCancel(string actionKey, string doctype, string? toolName = null) => new(
        ActionKey: actionKey,
        ToolName: string.IsNullOrWhiteSpace(toolName) ? DefaultCancelTool : toolName,
        ArgumentNames: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["document_id"] = "name",
        },
        FixedArguments: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["doctype"] = doctype,
        },
        BusinessKeyPath: "data.name",
        WritableFieldsArgument: "data",
        WritableFields: [],
        FixedFieldsJson: """{"docstatus":2}""");

    public static McpActionBinding ReceiptCancel(string? toolName = null)
        => ObjectCancel(ErpActionSpecs.ReceiptCancelKey, "Purchase Receipt", toolName);

    public static McpActionBinding InvoiceCancel(string? toolName = null)
        => ObjectCancel(ErpActionSpecs.InvoiceCancelKey, "Purchase Invoice", toolName);

    public static McpActionBinding PaymentCancel(string? toolName = null)
        => ObjectCancel(ErpActionSpecs.PaymentCancelKey, "Payment Entry", toolName);

    /// <summary>
    /// 三类单据各自的只读查询：工具与参数形状都一样，只有写死的 <c>doctype</c> 不同。
    /// </summary>
    /// <remarks>
    /// 一条查询动作只能看一张表。让 <c>doctype</c> 从请求里来，一次查询就能指到别的表 ——
    /// 那正是 <see cref="Query"/> 把 <c>doctype</c> 放进 <c>FixedArguments</c> 的原因。
    /// 所以「看别的单」只能是另一个动作，而不是同一动作换参数。
    /// </remarks>
    public static McpActionBinding ObjectQuery(string actionKey, string doctype, string? toolName = null) => new(
        ActionKey: actionKey,
        ToolName: string.IsNullOrWhiteSpace(toolName) ? DefaultQueryTool : toolName,
        ArgumentNames: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["document_id"] = "name",
        },
        FixedArguments: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["doctype"] = doctype,
        },
        BusinessKeyPath: "data.name");

    /// <summary>查收货单。</summary>
    public static McpActionBinding ReceiptQuery(string? toolName = null)
        => ObjectQuery(ErpActionSpecs.ReceiptQueryKey, "Purchase Receipt", toolName);

    /// <summary>查采购发票。</summary>
    public static McpActionBinding InvoiceQuery(string? toolName = null)
        => ObjectQuery(ErpActionSpecs.InvoiceQueryKey, "Purchase Invoice", toolName);

    /// <summary>查付款单。</summary>
    public static McpActionBinding PaymentQuery(string? toolName = null)
        => ObjectQuery(ErpActionSpecs.PaymentQueryKey, "Payment Entry", toolName);

    /// <summary>本域全部绑定。新增动作在这里加一条，执行体与闸都不需要改。</summary>
    /// <remarks>
    /// 最后一个参数只覆盖「采购订单以外」的三类单据：它们共用同一组工具
    /// （读 <c>frappe_get_doc</c> / 建 <c>frappe_create_doc</c> / 改 <c>frappe_update_doc</c>），
    /// 区别全在 <c>doctype</c> 与字段白名单里，所以不需要三套工具名参数。
    /// </remarks>
    public static IReadOnlyList<McpActionBinding> All(
        string? queryToolName = null,
        string? draftToolName = null,
        string? submitToolName = null,
        string? cancelToolName = null,
        string? objectToolName = null)
        => [Query(queryToolName), Draft(draftToolName), Submit(submitToolName), Cancel(cancelToolName),
            ReceiptQuery(objectToolName), ReceiptCreate(objectToolName), ReceiptSubmit(objectToolName),
            ReceiptCancel(objectToolName),
            InvoiceQuery(objectToolName), InvoiceCreate(objectToolName), InvoiceSubmit(objectToolName),
            InvoiceCancel(objectToolName),
            PaymentQuery(objectToolName), PaymentCreate(objectToolName), PaymentSubmit(objectToolName),
            PaymentCancel(objectToolName)];
}
