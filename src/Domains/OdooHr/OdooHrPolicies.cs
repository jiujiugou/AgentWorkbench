namespace AgentWorkbench.OdooHr;

/// <summary>
/// 第 1 道：动作域参数校验。按 ActionKey 判断，底座不理解任何字段含义。
/// <c>InputSchemaJson</c> 是给模型/工具面看的声明，这里是服务端与之对应的确定性校验——
/// 两者必须说同一件事，否则模型以为能提交、服务端却拒，那种不一致最难查。
/// </summary>
public sealed class OdooHrSchemaValidator : ISchemaValidator
{
    public ValueTask<SchemaDecision> ValidateAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
    {
        var args = request.Arguments;
        if (args.ValueKind != JsonValueKind.Object)
            return ValueTask.FromResult(new SchemaDecision(false, "arguments must be a JSON object"));

        switch (spec.ActionKey)
        {
            case OdooHrActionSpecs.DepartmentCreateKey:
            {
                if (!OdooHrArguments.TryReadString(args, "name", out var name))
                    return ValueTask.FromResult(new SchemaDecision(false, "name must be a non-empty string"));
                if (name.Length > 64)
                    return ValueTask.FromResult(new SchemaDecision(false, "name must be at most 64 chars"));

                foreach (var key in new[] { "parent_id", "manager_id" })
                {
                    if (args.TryGetProperty(key, out _)
                        && (!OdooHrArguments.TryReadInt(args, key, out var id) || id < 1))
                        return ValueTask.FromResult(new SchemaDecision(false, $"{key} must be a positive integer when provided"));
                }

                return ValueTask.FromResult(new SchemaDecision(true, $"schema {spec.SchemaId} ok"));
            }

            case OdooHrActionSpecs.DepartmentArchiveKey:
            {
                if (!OdooHrArguments.TryReadInt(args, "department_id", out var id) || id < 1)
                    return ValueTask.FromResult(new SchemaDecision(false, "department_id must be a positive integer"));
                return ValueTask.FromResult(new SchemaDecision(true, $"schema {spec.SchemaId} ok"));
            }

            case OdooHrActionSpecs.DepartmentQueryKey:
            {
                var hasId = OdooHrArguments.TryReadInt(args, "department_id", out var qid) && qid >= 1;
                var hasName = OdooHrArguments.TryReadString(args, "complete_name", out var cname) && cname.Length > 0;

                if (!hasId && !hasName)
                    return ValueTask.FromResult(new SchemaDecision(false, "either department_id or complete_name is required"));
                if (args.TryGetProperty("department_id", out _) && !hasId)
                    return ValueTask.FromResult(new SchemaDecision(false, "department_id must be a positive integer"));
                if (hasName && cname.Length > 200)
                    return ValueTask.FromResult(new SchemaDecision(false, "complete_name must be at most 200 chars"));

                return ValueTask.FromResult(new SchemaDecision(true, $"schema {spec.SchemaId} ok"));
            }

            default:
                return ValueTask.FromResult(new SchemaDecision(false, $"unknown capability: {spec.ActionKey}"));
        }
    }
}

/// <summary>
/// 第 2 道：唯一 PDP。**这一道判的不是 Odoo 的权限**，是我们侧「这个主体有没有资格
/// 对本域动作说话」。Odoo 那边还有一层 <c>group_hr_user</c> / <c>base.group_user</c> 判定，
/// 由它自己拒绝。两侧都通过才执行——安全来自「都拒绝」，不来自「都放行」。
/// </summary>
public sealed class OdooHrPermissionPdp : IPermissionQuery
{
    public bool DenyAll { get; set; }

    /// <summary>读能力只要求属于 AllowedSubjects；写能力还要在 AllowedWriters 里。</summary>
    public ISet<string> AllowedSubjects { get; } =
        new HashSet<string>(StringComparer.Ordinal) { "wang" };

    public ISet<string> AllowedWriters { get; } =
        new HashSet<string>(StringComparer.Ordinal) { "wang" };

    public ValueTask<PermissionDecision> QueryAsync(PermissionQuery query, CancellationToken ct)
    {
        if (DenyAll || !AllowedSubjects.Contains(query.Subject))
            return ValueTask.FromResult(new PermissionDecision(false, "subject has no odoo capability"));

        var spec = OdooHrActionSpecs.Find(query.ActionKey);
        if (spec is not null && OdooHrActionSpecs.IsWrite(spec) && !AllowedWriters.Contains(query.Subject))
            return ValueTask.FromResult(new PermissionDecision(false, "subject has no odoo write capability"));

        return ValueTask.FromResult(new PermissionDecision(true, "subject holds odoo capability"));
    }
}

/// <summary>
/// 第 3 道：业务判据。**这一层刻意不查对方**——查一次就是一次外部调用，
/// 而「五道闸没过就零外呼」是要被审计证明的判据，规则闸自己破坏它就没人守了。
/// 所以它只判「对方不判、或判了也拦不住」的那些：
///
/// 1. 名字里出现 <c>/</c>：Odoo 用 <c>/</c> 拼 <c>complete_name</c>（"R&amp;D / Backend"），
///    名字里带斜杠会把路径解析错，而 ORM 不拦。
/// 2. 名字是纯空白或纯数字：前者建出无名部门，后者看不出是部门还是编码。
/// 3. 归档动作不接受 department_id 之外的东西——归档不是删除，不处理子部门；
///    有子部门时该走业务流程，这条只能由人判断，不由代码猜。
///
/// 父子成环、同公司约束这些<b>对方拦得住</b>的，不在这一层重复实现：
/// 重复实现等于同一件事有两个判定源，两边一旦不同步就没人知道该信谁。
/// </summary>
public sealed class OdooHrBusinessRule : IBusinessRule
{
    private static readonly IReadOnlyList<EvidenceRef> Evidence =
    [
        new EvidenceRef("odoo-measured-rules", "系统验证-Odoo.md", 1, null),
    ];

    public ValueTask<RuleDecision> EvaluateAsync(ActionRequest request, CancellationToken ct)
    {
        var args = request.Arguments;

        switch (request.ActionKey)
        {
            case OdooHrActionSpecs.DepartmentCreateKey:
            {
                if (!OdooHrArguments.TryReadString(args, "name", out var name))
                    return Deny("部门名不能为空", Evidence);

                if (name.Contains('/', StringComparison.Ordinal))
                    return Deny("部门名不能含 '/'：Odoo 用它拼 complete_name 路径，含斜杠会让路径解析错位，而 ORM 不拦", Evidence);

                if (name.Trim().Length == 0)
                    return Deny("部门名不能只有空白", Evidence);

                if (name.All(char.IsDigit))
                    return Deny("部门名不能是纯数字：分不清是部门还是编码", Evidence);

                return Allow("部门名符合本地判据", Evidence);
            }

            case OdooHrActionSpecs.DepartmentArchiveKey:
                return Allow("归档只改 active，不处理子部门与员工归属；后者归业务流程", Evidence);

            default:
                return Allow("只读动作，业务判据由对方系统承担", Evidence);
        }
    }

    private static ValueTask<RuleDecision> Allow(string reason, IReadOnlyList<EvidenceRef> evidence)
        => ValueTask.FromResult(new RuleDecision(true, reason, evidence));

    private static ValueTask<RuleDecision> Deny(string reason, IReadOnlyList<EvidenceRef> evidence)
        => ValueTask.FromResult(new RuleDecision(false, reason, evidence));
}

/// <summary>审批闸：审批人由动作域注入，底座只拿 Approved 与 Approver。</summary>
public sealed class OdooHrApprovalGate : IApprovalGate
{
    public bool Approved { get; set; } = true;
    public string ApproverName { get; set; } = "人事主管";

    public ValueTask<ApprovalDecision> RequestAsync(ActionRequest request, CancellationToken ct)
        => ValueTask.FromResult(new ApprovalDecision(
            Approved,
            Approved ? ApproverName : null,
            Approved ? "人工审批通过" : "人工审批拒绝"));
}

/// <summary>动作域内部的参数读取 helper。底座不做这件事。</summary>
internal static class OdooHrArguments
{
    public static bool TryReadInt(JsonElement args, string name, out int value)
    {
        value = 0;
        return args.ValueKind == JsonValueKind.Object
               && args.TryGetProperty(name, out var node)
               && node.ValueKind == JsonValueKind.Number
               && node.TryGetInt32(out value);
    }

    public static bool TryReadString(JsonElement args, string name, out string value)
    {
        value = "";
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty(name, out var node)
            || node.ValueKind != JsonValueKind.String)
            return false;

        var s = node.GetString();
        if (string.IsNullOrWhiteSpace(s)) return false;
        value = s;
        return true;
    }

    public static int ReadInt(JsonElement args, string name, int fallback)
        => TryReadInt(args, name, out var v) ? v : fallback;
}
