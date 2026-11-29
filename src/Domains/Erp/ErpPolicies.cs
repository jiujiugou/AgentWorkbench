namespace AgentWorkbench.Erp;

using AgentWorkbench.Ports;

/// <summary>
/// 第 1 道：动作域提供的 JSON Schema 校验。底座只按 SchemaId 调用，不理解字段含义。
/// 形状校验按**动作键**分派，不按原语猜 —— 采购单要 <c>amount</c>，收货单要明细行，两者原语相同但必填不同。
/// </summary>
public sealed class ErpSchemaValidator : ISchemaValidator
{
    public ValueTask<SchemaDecision> ValidateAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
    {
        var args = request.Arguments;
        if (args.ValueKind != JsonValueKind.Object)
            return ValueTask.FromResult(new SchemaDecision(false, "arguments must be a JSON object"));

        if (!args.TryGetProperty("document_id", out var documentId) ||
            documentId.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(documentId.GetString()))
            return ValueTask.FromResult(new SchemaDecision(false, "document_id is required"));

        // 金额档位只属于采购单的建/提。按原语判会把收货单也套上「必须给金额」——
        // 收货单没有金额，只有数量，那样它永远过不了第 1 道闸。
        if (RequiresAmount(spec.ActionKey))
        {
            if (!args.TryGetProperty("amount", out var amount) ||
                amount.ValueKind != JsonValueKind.Number ||
                amount.GetDecimal() <= 0)
                return ValueTask.FromResult(new SchemaDecision(false, "amount must be a positive number"));
        }

        // 付款单的「钱」叫 paid_amount 而不是 amount：名字不同是因为它们不是同一笔钱 ——
        // 一个是采购单的含税总额，一个是本次实际出账额。按原语一律读 amount 会让付款单永远缺金额。
        if (RequiresPaidAmount(spec.ActionKey))
        {
            if (!args.TryGetProperty("paid_amount", out var paid) ||
                paid.ValueKind != JsonValueKind.Number ||
                paid.GetDecimal() <= 0)
                return ValueTask.FromResult(new SchemaDecision(false, "paid_amount must be a positive number"));
        }

        if (string.Equals(spec.ActionKey, ErpActionSpecs.ReceiptCreateKey, StringComparison.Ordinal))
        {
            if (!args.TryGetProperty("supplier", out var supplier) ||
                supplier.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(supplier.GetString()))
                return ValueTask.FromResult(new SchemaDecision(false, "supplier is required"));

            if (!args.TryGetProperty("items", out var items) ||
                items.ValueKind != JsonValueKind.Array ||
                items.GetArrayLength() == 0)
                return ValueTask.FromResult(new SchemaDecision(false, "items must be a non-empty array"));

            foreach (var row in items.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object ||
                    !row.TryGetProperty("item_code", out var code) ||
                    code.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(code.GetString()))
                    return ValueTask.FromResult(new SchemaDecision(false, "items[].item_code is required"));

                if (!row.TryGetProperty("qty", out var qty) ||
                    qty.ValueKind != JsonValueKind.Number ||
                    qty.GetDecimal() <= 0)
                    return ValueTask.FromResult(new SchemaDecision(false, "items[].qty must be a positive number"));

                // 行 ID 是把收货单指回采购单那一行的唯一凭据；缺了它，收货就成了无源之水。
                if (!row.TryGetProperty("purchase_order_item", out var rowId) ||
                    rowId.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(rowId.GetString()))
                    return ValueTask.FromResult(new SchemaDecision(
                        false, "items[].purchase_order_item is required（先用 erp.query 取采购单 items[].name）"));
            }
        }

        // 采购发票：形状与收货单几乎一样，但行 ID 字段名是 po_detail。
        // 这两个名字不是笔误 —— 是 Frappe 自己对 Purchase Receipt 与 Purchase Invoice 的命名差异，
        // 写错了会在对方那一侧静默丢掉「指回采购单」这条引用，所以这里必须分开校验。
        if (string.Equals(spec.ActionKey, ErpActionSpecs.InvoiceCreateKey, StringComparison.Ordinal))
        {
            if (!args.TryGetProperty("supplier", out var supplier) ||
                supplier.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(supplier.GetString()))
                return ValueTask.FromResult(new SchemaDecision(false, "supplier is required"));

            if (!args.TryGetProperty("items", out var items) ||
                items.ValueKind != JsonValueKind.Array ||
                items.GetArrayLength() == 0)
                return ValueTask.FromResult(new SchemaDecision(false, "items must be a non-empty array"));

            foreach (var row in items.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object ||
                    !row.TryGetProperty("item_code", out var code) ||
                    code.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(code.GetString()))
                    return ValueTask.FromResult(new SchemaDecision(false, "items[].item_code is required"));

                if (!row.TryGetProperty("qty", out var qty) ||
                    qty.ValueKind != JsonValueKind.Number ||
                    qty.GetDecimal() <= 0)
                    return ValueTask.FromResult(new SchemaDecision(false, "items[].qty must be a positive number"));

                if (!row.TryGetProperty("po_detail", out var rowId) ||
                    rowId.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(rowId.GetString()))
                    return ValueTask.FromResult(new SchemaDecision(
                        false, "items[].po_detail is required（先用 erp.query 取采购单 items[].name）"));
            }
        }

        // 付款单：没有 items，只有 references。钱是按发票核销的，不是按物料付的。
        if (string.Equals(spec.ActionKey, ErpActionSpecs.PaymentCreateKey, StringComparison.Ordinal))
        {
            if (!args.TryGetProperty("party", out var party) ||
                party.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(party.GetString()))
                return ValueTask.FromResult(new SchemaDecision(false, "party is required"));

            // 对方要求「出账金额」与「实收金额」两个都写。我们不替它把其中一个算出来 ——
            // 那等于我们自己实现一遍它的金额规则。做法是让调用方两个都声明，我们只校验二者相等：
            // 同币种的供应商付款，出账与实收就是同一个数，不相等说明这次要么算错了、要么在试跨币种。
            if (!args.TryGetProperty("received_amount", out var received) ||
                received.ValueKind != JsonValueKind.Number ||
                received.GetDecimal() <= 0)
                return ValueTask.FromResult(new SchemaDecision(false, "received_amount must be a positive number"));

            if (args.TryGetProperty("paid_amount", out var paidForCompare) &&
                paidForCompare.ValueKind == JsonValueKind.Number &&
                paidForCompare.GetDecimal() != received.GetDecimal())
                return ValueTask.FromResult(new SchemaDecision(
                    false, "received_amount must equal paid_amount（本域只接同币种供应商付款）"));

            if (!args.TryGetProperty("references", out var refs) ||
                refs.ValueKind != JsonValueKind.Array ||
                refs.GetArrayLength() == 0)
                return ValueTask.FromResult(new SchemaDecision(false, "references must be a non-empty array"));

            foreach (var row in refs.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object ||
                    !row.TryGetProperty("reference_name", out var refName) ||
                    refName.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(refName.GetString()))
                    return ValueTask.FromResult(new SchemaDecision(false, "references[].reference_name is required"));

                if (!row.TryGetProperty("allocated_amount", out var allocated) ||
                    allocated.ValueKind != JsonValueKind.Number ||
                    allocated.GetDecimal() <= 0)
                    return ValueTask.FromResult(new SchemaDecision(
                        false, "references[].allocated_amount must be a positive number"));

                // 只允许核销采购发票。付款单也能核销销售发票/费用单，那是别的业务链，
                // 不在本域声明的能力里 —— 没声明的就不接。
                if (row.TryGetProperty("reference_doctype", out var refType) &&
                    refType.ValueKind == JsonValueKind.String &&
                    !string.Equals(refType.GetString(), "Purchase Invoice", StringComparison.Ordinal))
                    return ValueTask.FromResult(new SchemaDecision(
                        false, "references[].reference_doctype 只能是 Purchase Invoice"));
            }
        }

        return ValueTask.FromResult(new SchemaDecision(true, $"schema {spec.SchemaId} ok"));
    }

    /// <summary>哪些动作受金额档位约束。答案在动作域，不在底座。</summary>
    private static bool RequiresAmount(string actionKey)
        => string.Equals(actionKey, ErpActionSpecs.DraftKey, StringComparison.Ordinal)
           || string.Equals(actionKey, ErpActionSpecs.SubmitKey, StringComparison.Ordinal);

    /// <summary>哪些动作必须带 <c>paid_amount</c>。付款单的建与提都要（档位守在两侧）。</summary>
    private static bool RequiresPaidAmount(string actionKey)
        => string.Equals(actionKey, ErpActionSpecs.PaymentCreateKey, StringComparison.Ordinal)
           || string.Equals(actionKey, ErpActionSpecs.PaymentSubmitKey, StringComparison.Ordinal);
}

/// <summary>第 2 道：假 PDP。唯一权限判定点，底座只拿 allow/deny。</summary>
public sealed class ErpPermissionPdp : IPermissionQuery
{
    public bool DenyAll { get; set; }

    public ISet<string> AllowedSubjects { get; } =
        new HashSet<string>(StringComparer.Ordinal) { "wang", "approver" };

    public ValueTask<PermissionDecision> QueryAsync(PermissionQuery query, CancellationToken ct)
    {
        var allow = !DenyAll && AllowedSubjects.Contains(query.Subject);
        return ValueTask.FromResult(new PermissionDecision(
            allow,
            allow ? "subject holds erp role" : "subject has no erp role"));
    }
}

/// <summary>
/// 第 3 道：假业务判据（《备件采购审批制度》档位）。
/// EvidenceRef 是条款快照引用，供「依据哪条规则」复核，底座不复制正文。
/// </summary>
public sealed class ErpBusinessRule : IBusinessRule
{
    public const decimal AmountCeiling = 50000m;

    public ValueTask<RuleDecision> EvaluateAsync(ActionRequest request, CancellationToken ct)
    {
        IReadOnlyList<EvidenceRef> evidence =
        [
            new EvidenceRef("clause-3", "备件采购审批制度.md", 3, 1),
            new EvidenceRef("clause-7", "备件采购审批制度.md", 7, 2),
        ];

        // 金额档位管的是「要花钱的动作」。查单、取消不涉及金额 ——
        // 早先这里对所有原语一律读 amount，导致只读查询被「金额缺失」拒掉，
        // 唯一绕法是让调用方多传一个 schema 里根本没有的字段。那是判定与声明脱节的样本。
        if (!RequiresAmount(request.ActionKey))
        {
            return ValueTask.FromResult(new RuleDecision(
                true, $"动作 {request.ActionKey} 不涉及金额档位", evidence));
        }

        if (!ErpArguments.TryReadAmount(request.Arguments, request.ActionKey, out var amount))
            return ValueTask.FromResult(new RuleDecision(false, "金额字段缺失或非法", null));

        var allow = amount <= AmountCeiling;
        return ValueTask.FromResult(new RuleDecision(
            allow,
            allow
                ? $"金额 {amount} 未超 {AmountCeiling} 档位，按第 3 条可由车间主任审批"
                : $"金额 {amount} 超 {AmountCeiling} 档位，按第 7 条须升级审批",
            evidence));
    }

    /// <summary>哪些动作受金额档位约束。答案在动作域，不在底座。</summary>
    /// <remarks>
    /// 采购发票不在名单里，不是因为「开票不花钱」，而是因为它的金额由明细算出（<c>qty × rate</c>），
    /// 我们没有第二套算术去核它。它并不因此绕过档位：开票量受「已收未开票」约束、
    /// 已收量受采购单约束，而采购单提交时已经过了档位 —— 档位是传递下来的。
    /// </remarks>
    private static bool RequiresAmount(string actionKey)
        => string.Equals(actionKey, ErpActionSpecs.SubmitKey, StringComparison.Ordinal)
           || string.Equals(actionKey, ErpActionSpecs.DraftKey, StringComparison.Ordinal)
           || string.Equals(actionKey, ErpActionSpecs.PaymentCreateKey, StringComparison.Ordinal)
           || string.Equals(actionKey, ErpActionSpecs.PaymentSubmitKey, StringComparison.Ordinal);
}

/// <summary>审批闸：审批人 / 层级 / 时长由动作域注入，底座只拿 Approved 与 Approver。</summary>
public sealed class ErpApprovalGate : IApprovalGate
{
    public bool Approved { get; set; } = true;
    public string ApproverName { get; set; } = "车间主任·王";

    public ValueTask<ApprovalDecision> RequestAsync(ActionRequest request, CancellationToken ct)
        => ValueTask.FromResult(new ApprovalDecision(
            Approved,
            Approved ? ApproverName : null,
            Approved ? "人工审批通过" : "人工审批拒绝"));
}

/// <summary>动作域内部的参数读取 helper。底座不做这件事。</summary>
internal static class ErpArguments
{
    /// <summary>
    /// 读这次动作声明的金额。字段名按动作定：采购单叫 <c>amount</c>，付款单叫 <c>paid_amount</c>。
    /// </summary>
    /// <remarks>
    /// 不用「先试 amount 再试 paid_amount」的顺序回退：回退会让一个同时带两个字段的请求
    /// 悄悄按其中一个判档，另一个变成没人看的摆设。字段名与动作绑定，只认一个。
    /// </remarks>
    public static bool TryReadAmount(JsonElement arguments, string actionKey, out decimal amount)
    {
        amount = 0;
        if (arguments.ValueKind != JsonValueKind.Object)
            return false;

        var field = string.Equals(actionKey, ErpActionSpecs.PaymentCreateKey, StringComparison.Ordinal)
                    || string.Equals(actionKey, ErpActionSpecs.PaymentSubmitKey, StringComparison.Ordinal)
            ? "paid_amount"
            : "amount";

        return arguments.TryGetProperty(field, out var node)
               && node.ValueKind == JsonValueKind.Number
               && node.TryGetDecimal(out amount);
    }
}
