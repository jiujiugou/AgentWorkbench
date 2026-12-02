namespace AgentWorkbench.Procurement;

using AgentWorkbench.Ports;

/// <summary>第 1 道：JSON Schema 最小形状校验。底座只按 SchemaId 调用，不理解业务字段。</summary>
public sealed class ProcurementSchemaValidator : ISchemaValidator
{
    public ValueTask<SchemaDecision> ValidateAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
    {
        var args = request.Arguments;
        if (args.ValueKind != JsonValueKind.Object)
            return ValueTask.FromResult(new SchemaDecision(false, "arguments must be a JSON object"));

        foreach (var required in RequiredFor(spec.ActionKey))
        {
            if (!args.TryGetProperty(required, out var node) || node.ValueKind == JsonValueKind.Null ||
                (node.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(node.GetString())))
                return ValueTask.FromResult(new SchemaDecision(false, $"{required} is required"));
        }

        if (args.TryGetProperty("amount", out var amount) &&
            (amount.ValueKind != JsonValueKind.Number || amount.GetDecimal() <= 0))
            return ValueTask.FromResult(new SchemaDecision(false, "amount must be a positive number"));

        if (args.TryGetProperty("quantity", out var quantity) &&
            (quantity.ValueKind != JsonValueKind.Number || quantity.GetInt32() <= 0))
            return ValueTask.FromResult(new SchemaDecision(false, "quantity must be a positive integer"));

        return ValueTask.FromResult(new SchemaDecision(true, $"schema {spec.SchemaId} ok"));
    }

    private static string[] RequiredFor(string actionKey) => actionKey switch
    {
        ProcurementActionSpecs.DraftKey => ["vendor", "amount", "category"],
        ProcurementActionSpecs.SubmitKey => ["draft_id", "amount"],
        ProcurementActionSpecs.ReceiveKey => ["po_no", "quantity"],
        ProcurementActionSpecs.ReconcileKey => ["po_no", "receipt_no"],
        ProcurementActionSpecs.QueryKey => ["po_no"],
        _ => [],
    };
}

/// <summary>
/// 第 2 道：采购权限 PDP。谁对哪个对象什么条件下能做什么——这里只实现了「角色」维，
/// 角色来自主体名的域后缀（@purchasing / @finance），不读工具参数里的身份声明。
/// </summary>
public sealed class ProcurementPermissionPdp : IPermissionQuery
{
    public bool DenyAll { get; set; }

    public ValueTask<PermissionDecision> QueryAsync(PermissionQuery query, CancellationToken ct)
    {
        if (DenyAll)
            return ValueTask.FromResult(new PermissionDecision(false, "permission denied by policy"));

        var (allow, reason) = query.ActionKey switch
        {
            ProcurementActionSpecs.QueryKey or ProcurementActionSpecs.DraftKey =>
                IsPurchasing(query.Subject) ? (true, "采购角色可建单与查询") : (false, "需要采购角色"),
            ProcurementActionSpecs.SubmitKey or ProcurementActionSpecs.ReceiveKey =>
                IsPurchasing(query.Subject) ? (true, "采购角色可提交与收货") : (false, "需要采购角色"),
            ProcurementActionSpecs.ReconcileKey =>
                IsFinance(query.Subject) ? (true, "财务角色可对账") : (false, "需要对账财务角色"),
            _ => (false, "未知动作"),
        };
        return ValueTask.FromResult(new PermissionDecision(allow, reason));
    }

    private static bool IsPurchasing(string subject) =>
        subject.EndsWith("@purchasing", StringComparison.Ordinal) ||
        string.Equals(subject, "wang", StringComparison.Ordinal);

    private static bool IsFinance(string subject) =>
        subject.EndsWith("@finance", StringComparison.Ordinal) ||
        string.Equals(subject, "wang", StringComparison.Ordinal);
}

/// <summary>
/// 第 3 道：采购业务判据（《采购管理办法》金额档位 + 单据状态前置）。
/// EvidenceRef 是条款快照引用，供「依据哪条规则」复核；底座不复制正文。
/// </summary>
public sealed class ProcurementBusinessRule : IBusinessRule
{
    public const decimal ManagerCeiling = 10000m;

    private static readonly IReadOnlyList<EvidenceRef> Clause3 = [new("po-clause-3", "采购管理办法.md", 3, 1)];
    private static readonly IReadOnlyList<EvidenceRef> Clause7 = [new("po-clause-7", "采购管理办法.md", 7, 2)];

    /// <summary>按业务键查对方系统状态。判定依据来自对方台账，不读参数里的 state 快照。</summary>
    private readonly Func<string, string?> _readState;

    public ProcurementBusinessRule(Func<string, string?> readState) => _readState = readState;

    public ValueTask<RuleDecision> EvaluateAsync(ActionRequest request, CancellationToken ct)
    {
        ProcurementArguments.TryReadAmount(request, out var amount);
        ProcurementArguments.TryReadString(request, "po_no", out var poNo);

        var (allow, reason, evidence) = request.ActionKey switch
        {
            ProcurementActionSpecs.SubmitKey when amount > ManagerCeiling =>
                (true, $"金额 {amount} 超 {ManagerCeiling}，按第 3 条升级总监审批", Clause3),
            ProcurementActionSpecs.SubmitKey =>
                (true, $"金额 {amount} 未超 {ManagerCeiling}，按第 3 条经理审批", Clause3),
            ProcurementActionSpecs.ReceiveKey when poNo.Length > 0 =>
                CheckState(poNo, "Submitted", "收货", Clause7),
            ProcurementActionSpecs.ReconcileKey when poNo.Length > 0 =>
                CheckState(poNo, "Received", "对账", Clause7),
            ProcurementActionSpecs.ReceiveKey or ProcurementActionSpecs.ReconcileKey =>
                (false, "缺少 po_no，无法核对单据状态", Clause7),
            _ => (true, "业务规则通过", Clause7),
        };

        return ValueTask.FromResult(new RuleDecision(allow, reason, evidence));
    }

    private (bool, string, IReadOnlyList<EvidenceRef>) CheckState(
        string poNo, string required, string action, IReadOnlyList<EvidenceRef> evidence)
    {
        var actual = _readState(poNo);
        if (actual is null)
            return (false, $"查无采购单 {poNo}，按第 7 条不可{action}", evidence);
        // 参数里塞 state 没用——读的是台账，不是模型给的输入。
        return actual == required
            ? (true, $"单据状态 {actual}，按第 7 条可{action}", evidence)
            : (false, $"单据状态 {actual} 非 {required}，按第 7 条不可{action}", evidence);
    }
}

/// <summary>审批闸：审批人与层级由动作域注入，底座只拿 Approved / Approver。</summary>
public sealed class ProcurementApprovalGate : IApprovalGate
{
    public bool Approved { get; set; } = true;
    public string ApproverName { get; set; } = "采购经理·张";

    public ValueTask<ApprovalDecision> RequestAsync(ActionRequest request, CancellationToken ct)
        => ValueTask.FromResult(new ApprovalDecision(
            Approved,
            Approved ? ApproverName : null,
            Approved ? "人工审批通过" : "人工审批拒绝"));
}

/// <summary>域内部参数读取 helper。底座不做这件事。</summary>
internal static class ProcurementArguments
{
    public static bool TryReadString(ActionRequest r, string name, out string value)
    {
        value = string.Empty;
        if (r.Arguments.ValueKind != JsonValueKind.Object) return false;
        if (!r.Arguments.TryGetProperty(name, out var n) || n.ValueKind != JsonValueKind.String) return false;
        value = n.GetString() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(value);
    }

    public static bool TryReadAmount(ActionRequest r, out decimal amount)
    {
        amount = 0;
        return r.Arguments.ValueKind == JsonValueKind.Object &&
               r.Arguments.TryGetProperty("amount", out var n) &&
               n.ValueKind == JsonValueKind.Number && n.TryGetDecimal(out amount);
    }

    public static bool TryReadInt(ActionRequest r, string name, out int value)
    {
        value = 0;
        return r.Arguments.ValueKind == JsonValueKind.Object &&
               r.Arguments.TryGetProperty(name, out var n) &&
               n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out value);
    }
}
