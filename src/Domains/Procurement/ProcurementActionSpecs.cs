namespace AgentWorkbench.Procurement;

using AgentWorkbench.Ports;

/// <summary>
/// 采购动作域的五个 ActionSpec。业务语义全部集中在本工程，底座不认识这些字段。
/// 四环：建单（草稿）→ 提交审批 → 收货 → 对账；外加一个只读查证口用于超时核对。
/// 交接物是采购单号 PO-YYYY-NNNN——它由本域的执行体产生、交给下一步填进参数。
/// </summary>
public static class ProcurementActionSpecs
{
    public const string QueryKey = "po.query";
    public const string DraftKey = "po.draft";
    public const string SubmitKey = "po.submit";
    public const string ReceiveKey = "po.receive";
    public const string ReconcileKey = "po.reconcile";

    public static readonly ActionSpec Query = new(QueryKey, "po.schema.query", false, ActionPrimitives.Query)
    {
        DisplayName = "查询采购单",
        Description = "按采购单号查询状态、金额与审批层级。只读。参数 po_no 为采购单号。",
        RiskLevel = RiskLevels.Low,
        RequiresApproval = false,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["po_no"],"properties":{"po_no":{"type":"string","minLength":1}},"additionalProperties":false}
            """,
    };

    public static readonly ActionSpec Draft = new(DraftKey, "po.schema.draft", false, ActionPrimitives.Draft)
    {
        DisplayName = "创建采购申请草稿",
        Description = "创建采购申请草稿，不占额度、不生成正式单号。参数 vendor、amount、category。",
        RiskLevel = RiskLevels.Low,
        RequiresApproval = false,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["vendor","amount","category"],"properties":{"vendor":{"type":"string","minLength":1},"amount":{"type":"number","exclusiveMinimum":0},"category":{"type":"string","minLength":1}},"additionalProperties":false}
            """,
    };

    public static readonly ActionSpec Submit = new(SubmitKey, "po.schema.submit", true, ActionPrimitives.Submit)
    {
        DisplayName = "提交采购单审批",
        Description = "正式提交采购单并生成 PO- 单号，按金额档位决定审批层级。参数 draft_id、amount。需要人工审批。",
        RiskLevel = RiskLevels.High,
        RequiresApproval = true,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["draft_id","amount"],"properties":{"draft_id":{"type":"string","minLength":1},"amount":{"type":"number","exclusiveMinimum":0}},"additionalProperties":false}
            """,
    };

    public static readonly ActionSpec Receive = new(ReceiveKey, "po.schema.receive", true, ActionPrimitives.Submit)
    {
        DisplayName = "采购收货",
        Description = "对已批准的采购单登记收货，生成收货单号。参数 po_no、quantity。仅 Approved 状态可收货。",
        RiskLevel = RiskLevels.Medium,
        RequiresApproval = false,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["po_no","quantity"],"properties":{"po_no":{"type":"string","minLength":1},"quantity":{"type":"integer","minimum":1}},"additionalProperties":false}
            """,
    };

    public static readonly ActionSpec Reconcile = new(ReconcileKey, "po.schema.reconcile", true, ActionPrimitives.Submit)
    {
        DisplayName = "采购对账",
        Description = "对已收货的采购单完成对账，生成对账单号。参数 po_no、receipt_no。需财务审批。仅 Received 状态可对账。",
        RiskLevel = RiskLevels.High,
        RequiresApproval = true,
        Version = "1",
        InputSchemaJson = """
            {"type":"object","required":["po_no","receipt_no"],"properties":{"po_no":{"type":"string","minLength":1},"receipt_no":{"type":"string","minLength":1}},"additionalProperties":false}
            """,
    };

    public static ActionSpec QuerySpec => Query;
    public static IReadOnlyList<ActionSpec> All => [Query, Draft, Submit, Receive, Reconcile];

    public static ActionSpec? Find(string actionKey)
        => All.FirstOrDefault(s => string.Equals(s.ActionKey, actionKey, StringComparison.Ordinal));
}

/// <summary>动作类型注册表：底座按 ActionKey 取规格。</summary>
public sealed class ProcurementSpecRegistry : IActionSpecRegistry
{
    public ValueTask<ActionSpec?> FindAsync(string actionKey, CancellationToken ct)
        => ValueTask.FromResult(ProcurementActionSpecs.Find(actionKey));

    public ValueTask<IReadOnlyList<ActionSpec>> ListAsync(CancellationToken ct)
        => ValueTask.FromResult(ProcurementActionSpecs.All);
}
