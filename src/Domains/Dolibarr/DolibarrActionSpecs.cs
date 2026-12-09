namespace AgentWorkbench.Dolibarr;

/// <summary>
/// Dolibarr 业务能力目录：采购链八件事——查供应商、查产品、建采购单、校验采购单、
/// 查采购单、查收货单、建收货单、校验收货单。
///
/// 与 Gitea 域同一套命名原则：<b>ActionKey 按业务对象命名，不按原语命名</b>。
/// 原语（Query/Stage/Submit）只是 spec 的一个属性，模型看到 <c>supplierorder.create</c>
/// 就知道能做什么，不必在参数里猜。
///
/// 七个能力覆盖的正是 2026-12-03 在本机 24.0.3 上实测跑通的那条链：
/// 供应商 → 产品 → 采购单草稿 → 校验（引擎自己出单号 PO2612-xxxx）
/// → 收货单（挂采购单行）→ 校验收货（按配置入库）。
///
/// 风险等级只用于展示/排序，决策只看 RequiresApproval 与 PDP/业务规则结论。
///
/// <para>
/// 动作键一律带 <c>dolibarr.</c> 前缀。这不是洁癖：2016-12-09 之前它们是裸的
/// （<c>supplier.query</c> / <c>order.create</c>），当时全仓只有这一家用裸名字，
/// 所以不冲突。但多域联用一旦打开，<c>ActionSetRegistry</c> 遇到同名键会直接抛、
/// 让宿主起不来——这是它对的设计，代价是改名要趁早。七个键现在改是七行，
/// 等第三个域带着 <c>product.query</c> 进来，就要同时改配置、流程、前端与判据。
/// </para>
/// </summary>
public static class DolibarrActionSpecs
{
    public const string SupplierQueryKey = "dolibarr.supplier.query";
    public const string ProductQueryKey = "dolibarr.product.query";
    public const string OrderCreateKey = "dolibarr.supplierorder.create";
    public const string OrderValidateKey = "dolibarr.supplierorder.validate";
    public const string OrderQueryKey = "dolibarr.supplierorder.query";
    public const string ReceptionQueryKey = "dolibarr.reception.query";
    public const string ReceptionCreateKey = "dolibarr.reception.create";
    public const string ReceptionValidateKey = "dolibarr.reception.validate";

    public const string SupplierQuerySchemaId = "dolibarr.schema.supplier.query";
    public const string ProductQuerySchemaId = "dolibarr.schema.product.query";
    public const string OrderCreateSchemaId = "dolibarr.schema.order.create";
    public const string OrderValidateSchemaId = "dolibarr.schema.order.validate";
    public const string OrderQuerySchemaId = "dolibarr.schema.order.query";
    public const string ReceptionQuerySchemaId = "dolibarr.schema.reception.query";
    public const string ReceptionCreateSchemaId = "dolibarr.schema.reception.create";
    public const string ReceptionValidateSchemaId = "dolibarr.schema.reception.validate";

    public static readonly ActionSpec SupplierQuery = new(SupplierQueryKey, SupplierQuerySchemaId, false, ActionPrimitives.Query)
    {
        DisplayName = "查询供应商",
        Description = "按内部编号读取一个供应商的名称、供应商编码与启停状态。只读。参数 supplier_id 为正整数（Dolibarr 的 socid）。",
        RiskLevel = RiskLevels.Low,
        RequiresApproval = false,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["supplier_id"],"properties":{"supplier_id":{"type":"integer","minimum":1}},"additionalProperties":false}
            """,
    };

    public static readonly ActionSpec ProductQuery = new(ProductQueryKey, ProductQuerySchemaId, false, ActionPrimitives.Query)
    {
        DisplayName = "查询产品与库存",
        Description = "按内部编号读取产品的参考号、名称、是否可采购（status_buy）与当前实际库存。只读。用于下单前确认这个物料真的能买。参数 product_id 为正整数。",
        RiskLevel = RiskLevels.Low,
        RequiresApproval = false,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["product_id"],"properties":{"product_id":{"type":"integer","minimum":1}},"additionalProperties":false}
            """,
    };

    public static readonly ActionSpec OrderCreate = new(OrderCreateKey, OrderCreateSchemaId, true, ActionPrimitives.Stage)
    {
        DisplayName = "创建采购单",
        Description = "为某个供应商建一张采购单草稿，返回草稿编号。有外部副作用（对方系统里真的多一张单），需要人工审批。lines 至少一行；每行 qty 必须大于 0、unit_price 不得为负。产品必须已开启可采购，否则后续校验会被对方拒绝。",
        RiskLevel = RiskLevels.Medium,
        RequiresApproval = true,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["supplier_id","lines"],"properties":{"supplier_id":{"type":"integer","minimum":1},"ref_supplier":{"type":"string","minLength":1,"maxLength":60},"lines":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"object","required":["product_id","qty","unit_price"],"properties":{"product_id":{"type":"integer","minimum":1},"qty":{"type":"number","exclusiveMinimum":0},"unit_price":{"type":"number","minimum":0},"vat_rate":{"type":"number","minimum":0},"label":{"type":"string","maxLength":200}},"additionalProperties":false}}},"additionalProperties":false}
            """,
        QueryKey = OrderQueryKey,
        // 前像：对方系统里还没有这张单，「之前」是一个已知事实——不去问一个不存在的对象
        // （读它会得到 404，而 404 与「读口坏了」在底座眼里无法区分）。
        BeforeImageAbsent = true,
    };

    public static readonly ActionSpec OrderValidate = new(OrderValidateKey, OrderValidateSchemaId, true, ActionPrimitives.Submit)
    {
        DisplayName = "校验采购单",
        Description = "把采购单从草稿置为已校验；单号由对方系统的编号规则生成（如 PO2612-0003），不是我们编的。有外部副作用且状态不可回退，需要人工审批。重复校验对方也返回成功，所以「是否真的改变了状态」必须靠查证判断。",
        RiskLevel = RiskLevels.High,
        RequiresApproval = true,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["order_id"],"properties":{"order_id":{"type":"integer","minimum":1},"warehouse_id":{"type":"integer","minimum":0}},"additionalProperties":false}
            """,
        QueryKey = OrderQueryKey,
        // 校验会把草稿改成已校验、且不可回退：写之前必须留下对方当时的样子，
        // 否则审计只能答「改之后是什么」，「这次写造成了多大变化」答不出来。
        BeforeImageQueryKey = OrderQueryKey,
    };

    public static readonly ActionSpec OrderQuery = new(OrderQueryKey, OrderQuerySchemaId, false, ActionPrimitives.Query)
    {
        DisplayName = "查询采购单",
        Description = "按内部编号读取采购单的单号、状态、已收/已开票标记、金额与明细行。只读。明细行里的 id 是后续建收货单必须传的 order_line_id —— 这是采购链的参数交接点。也是超时后「只查证、不重放」的目标能力。",
        RiskLevel = RiskLevels.Low,
        RequiresApproval = false,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["order_id"],"properties":{"order_id":{"type":"integer","minimum":1}},"additionalProperties":false}
            """,
    };

    /// <summary>
    /// 收货单回查口（P04）：写动作超时后按业务键问对方，绝不重放写。
    /// 建收货单时新单号对方才知道，原请求里只有 order_id/line_id/qty，所以必须支持按
    /// order_id 反查它名下的收货单；已知 reception_id 时直接按 id 读。
    /// </summary>
    public static readonly ActionSpec ReceptionQuery = new(ReceptionQueryKey, ReceptionQuerySchemaId, false, ActionPrimitives.Query)
    {
        DisplayName = "查询收货单",
        Description = "按 reception_id 读一张收货单的状态与行；或按 order_id 列出该采购单名下的收货单。只读，用于收货写动作超时后的查证——不重放建单。对方明确返回不存在时如实判没有。",
        RiskLevel = RiskLevels.Low,
        RequiresApproval = false,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","properties":{"reception_id":{"type":"integer","minimum":1},"order_id":{"type":"integer","minimum":1}},"additionalProperties":false}
            """,
    };

    public static readonly ActionSpec ReceptionCreate = new(ReceptionCreateKey, ReceptionCreateSchemaId, true, ActionPrimitives.Stage)
    {
        DisplayName = "创建收货单",
        Description = "针对一张已校验采购单建收货单草稿。必须带 order_line_id（来自查询采购单返回的明细行 id）、warehouse_id 与 qty；供应商与产品由执行体从该采购单里读，不用传。有外部副作用，需要人工审批。注意：对方不校验超收，超量收货要由我们的业务判据拦住。",
        RiskLevel = RiskLevels.Medium,
        RequiresApproval = true,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["order_id","order_line_id","qty","warehouse_id"],"properties":{"order_id":{"type":"integer","minimum":1},"order_line_id":{"type":"integer","minimum":1},"qty":{"type":"number","exclusiveMinimum":0},"warehouse_id":{"type":"integer","minimum":1},"supplier_id":{"type":"integer","minimum":1}},"additionalProperties":false}
            """,
        QueryKey = ReceptionQueryKey,
        BeforeImageAbsent = true,
    };

    public static readonly ActionSpec ReceptionValidate = new(ReceptionValidateKey, ReceptionValidateSchemaId, true, ActionPrimitives.Submit)
    {
        DisplayName = "校验收货单",
        Description = "把收货单从草稿置为已校验；对方系统按 STOCK_CALCULATE_ON_RECEPTION 配置决定是否同时入库。有外部副作用，需要人工审批。",
        RiskLevel = RiskLevels.High,
        RequiresApproval = true,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["reception_id"],"properties":{"reception_id":{"type":"integer","minimum":1}},"additionalProperties":false}
            """,
        QueryKey = ReceptionQueryKey,
        BeforeImageQueryKey = ReceptionQueryKey,
    };

    public static IReadOnlyList<ActionSpec> All =>
    [
        SupplierQuery, ProductQuery, OrderCreate, OrderValidate, OrderQuery,
        ReceptionQuery, ReceptionCreate, ReceptionValidate,
    ];

    /// <summary>超时查证专用：只读，绝不重放写动作。</summary>
    public static ActionSpec QuerySpec => OrderQuery;

    public static ActionSpec? Find(string actionKey)
        => All.FirstOrDefault(s => string.Equals(s.ActionKey, actionKey, StringComparison.Ordinal));

    public static bool IsWrite(ActionSpec spec)
        => spec.SideEffecting || spec.Primitive is ActionPrimitives.Stage or ActionPrimitives.Submit or ActionPrimitives.Cancel;
}

/// <summary>能力目录注册表：Find 供网关，List 供工具面。</summary>
public sealed class DolibarrActionSpecRegistry : IActionSpecRegistry
{
    public ValueTask<ActionSpec?> FindAsync(string actionKey, CancellationToken ct)
        => ValueTask.FromResult(DolibarrActionSpecs.Find(actionKey));

    public ValueTask<IReadOnlyList<ActionSpec>> ListAsync(CancellationToken ct)
        => ValueTask.FromResult(DolibarrActionSpecs.All);
}
