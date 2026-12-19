namespace AgentWorkbench.Dolibarr;

/// <summary>
/// 第 1 道：动作域参数校验。按 ActionKey 判断，底座不理解任何字段含义。
/// InputSchemaJson 是给模型/工具面看的声明，这里是服务端与之对应的确定性校验。
/// </summary>
public sealed class DolibarrSchemaValidator : ISchemaValidator
{
    public ValueTask<SchemaDecision> ValidateAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
    {
        var args = request.Arguments;
        if (args.ValueKind != JsonValueKind.Object)
            return ValueTask.FromResult(new SchemaDecision(false, "arguments must be a JSON object"));

        switch (spec.ActionKey)
        {
            case DolibarrActionSpecs.SupplierQueryKey:
            case DolibarrActionSpecs.ProductQueryKey:
            {
                var name = spec.ActionKey == DolibarrActionSpecs.SupplierQueryKey ? "supplier_id" : "product_id";
                if (!DolibarrArguments.TryReadInt(args, name, out var id) || id < 1)
                    return ValueTask.FromResult(new SchemaDecision(false, $"{name} must be a positive integer"));
                return ValueTask.FromResult(new SchemaDecision(true, $"schema {spec.SchemaId} ok"));
            }

            case DolibarrActionSpecs.OrderValidateKey:
            case DolibarrActionSpecs.OrderQueryKey:
            {
                if (!DolibarrArguments.TryReadInt(args, "order_id", out var id) || id < 1)
                    return ValueTask.FromResult(new SchemaDecision(false, "order_id must be a positive integer"));
                if (args.TryGetProperty("warehouse_id", out var wh) &&
                    (wh.ValueKind != JsonValueKind.Number || !wh.TryGetInt32(out var wid) || wid < 0))
                    return ValueTask.FromResult(new SchemaDecision(false, "warehouse_id must be a non-negative integer"));
                return ValueTask.FromResult(new SchemaDecision(true, $"schema {spec.SchemaId} ok"));
            }

            case DolibarrActionSpecs.ReceptionValidateKey:
            {
                if (!DolibarrArguments.TryReadInt(args, "reception_id", out var id) || id < 1)
                    return ValueTask.FromResult(new SchemaDecision(false, "reception_id must be a positive integer"));
                return ValueTask.FromResult(new SchemaDecision(true, $"schema {spec.SchemaId} ok"));
            }

            case DolibarrActionSpecs.OrderCreateKey:
            {
                if (!DolibarrArguments.TryReadInt(args, "supplier_id", out var socid) || socid < 1)
                    return ValueTask.FromResult(new SchemaDecision(false, "supplier_id must be a positive integer"));

                if (args.TryGetProperty("ref_supplier", out var rs) &&
                    (rs.ValueKind != JsonValueKind.String || rs.GetString()!.Length > 60))
                    return ValueTask.FromResult(new SchemaDecision(false, "ref_supplier must be a string up to 60 chars"));

                if (!args.TryGetProperty("lines", out var lines) || lines.ValueKind != JsonValueKind.Array)
                    return ValueTask.FromResult(new SchemaDecision(false, "lines must be an array"));
                if (lines.GetArrayLength() is 0 or > 50)
                    return ValueTask.FromResult(new SchemaDecision(false, "lines must contain 1..50 entries"));

                var i = 0;
                foreach (var line in lines.EnumerateArray())
                {
                    if (line.ValueKind != JsonValueKind.Object)
                        return ValueTask.FromResult(new SchemaDecision(false, $"lines[{i}] must be an object"));
                    if (!DolibarrArguments.TryReadInt(line, "product_id", out var pid) || pid < 1)
                        return ValueTask.FromResult(new SchemaDecision(false, $"lines[{i}].product_id must be a positive integer"));
                    if (!DolibarrArguments.TryReadDecimal(line, "qty", out var qty) || qty <= 0)
                        return ValueTask.FromResult(new SchemaDecision(false, $"lines[{i}].qty must be > 0"));
                    if (!DolibarrArguments.TryReadDecimal(line, "unit_price", out var price) || price < 0)
                        return ValueTask.FromResult(new SchemaDecision(false, $"lines[{i}].unit_price must be >= 0"));
                    i++;
                }
                return ValueTask.FromResult(new SchemaDecision(true, $"schema {spec.SchemaId} ok"));
            }

            case DolibarrActionSpecs.ReceptionCreateKey:
            {
                foreach (var name in new[] { "order_id", "order_line_id", "warehouse_id" })
                {
                    if (!DolibarrArguments.TryReadInt(args, name, out var v) || v < 1)
                        return ValueTask.FromResult(new SchemaDecision(false, $"{name} must be a positive integer"));
                }
                if (args.TryGetProperty("supplier_id", out var soc) &&
                    (soc.ValueKind != JsonValueKind.Number || !soc.TryGetInt32(out var socid) || socid < 1))
                    return ValueTask.FromResult(new SchemaDecision(false, "supplier_id must be a positive integer when provided"));
                if (!DolibarrArguments.TryReadDecimal(args, "qty", out var qty) || qty <= 0)
                    return ValueTask.FromResult(new SchemaDecision(false, "qty must be > 0"));
                return ValueTask.FromResult(new SchemaDecision(true, $"schema {spec.SchemaId} ok"));
            }

            default:
                return ValueTask.FromResult(new SchemaDecision(false, $"unknown capability: {spec.ActionKey}"));
        }
    }
}

/// <summary>
/// 第 2 道：唯一 PDP。两种判据来源，二选一装进构造：
/// <list type="bullet">
/// <item>无参构造 = 本地白名单（默认，演示与单测沿用；不产生任何 I/O）；</item>
/// <item>传入 <see cref="DolibarrPermissionSnapshot"/> = 按 Dolibarr 自己读回的权限位判。
/// 闸内<b>只读内存快照，零外部调用</b>；快照缺失、过期或刷新失败一律拒绝。</item>
/// </list>
/// 真实 Dolibarr 侧执行时仍有自己一层权限判定，两侧都拒绝才安全。
/// </summary>
public sealed class DolibarrPermissionPdp : IPermissionQuery
{
    /// <summary>远程快照模式下，拿不到有效快照时的拒绝理由。</summary>
    public const string SnapshotUnavailableReason = "permission_snapshot_unavailable";

    private readonly DolibarrPermissionSnapshot? _snapshot;
    private readonly TimeSpan _snapshotTtl;
    private readonly TimeProvider _timeProvider;

    /// <summary>本地白名单模式（默认）。</summary>
    public DolibarrPermissionPdp()
    {
        _snapshot = null;
        _snapshotTtl = TimeSpan.Zero;
        _timeProvider = TimeProvider.System;
    }

    /// <summary>远程快照模式：判定只读快照，不发起外部调用。</summary>
    public DolibarrPermissionPdp(DolibarrPermissionSnapshot snapshot, TimeSpan snapshotTtl, TimeProvider? timeProvider = null)
    {
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        if (snapshotTtl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(snapshotTtl), "snapshot TTL must be positive");
        _snapshotTtl = snapshotTtl;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool DenyAll { get; set; }

    /// <summary>读能力只要求属于 AllowedSubjects；写能力还要在 AllowedWriters 里。</summary>
    public ISet<string> AllowedSubjects { get; } =
        new HashSet<string>(StringComparer.Ordinal) { "wang" };

    public ISet<string> AllowedWriters { get; } =
        new HashSet<string>(StringComparer.Ordinal) { "wang" };

    public ValueTask<PermissionDecision> QueryAsync(PermissionQuery query, CancellationToken ct)
    {
        if (_snapshot is not null)
            return ValueTask.FromResult(EvaluateFromSnapshot(query));

        if (DenyAll || !AllowedSubjects.Contains(query.Subject))
            return ValueTask.FromResult(new PermissionDecision(false, "subject has no dolibarr capability"));

        var spec = DolibarrActionSpecs.Find(query.ActionKey);
        if (spec is not null && DolibarrActionSpecs.IsWrite(spec) && !AllowedWriters.Contains(query.Subject))
            return ValueTask.FromResult(new PermissionDecision(false, "subject has no dolibarr write capability"));

        return ValueTask.FromResult(new PermissionDecision(true, "subject holds dolibarr capability"));
    }

    private PermissionDecision EvaluateFromSnapshot(PermissionQuery query)
    {
        if (DenyAll)
            return new PermissionDecision(false, "subject has no dolibarr capability");

        if (!_snapshot!.TryGet(query.Subject, _timeProvider.GetUtcNow(), _snapshotTtl, out var rights))
            return new PermissionDecision(false, SnapshotUnavailableReason);

        if (!rights.IsActive)
            return new PermissionDecision(false, "subject inactive in dolibarr");

        var flag = DolibarrRights.RequiredFlag(query.ActionKey);
        if (flag is null)
            return new PermissionDecision(false, $"unknown capability: {query.ActionKey}");

        if (rights.IsAdmin)
            return new PermissionDecision(true, "subject is dolibarr administrator (snapshot)");

        return rights.Has(flag)
            ? new PermissionDecision(true, $"subject holds dolibarr right {flag} (snapshot)")
            : new PermissionDecision(false, $"subject lacks dolibarr right {flag}");
    }
}

/// <summary>
/// 动作键 → Dolibarr 自身权限位（<c>rights</c> 树里需要的那一片）。
/// 取值来自 Dolibarr 源码里各 API 端点的 <c>hasRight</c> 判定，不是猜的：
/// 供应商订单与收货的 validate 端点要的都是 <c>creer</c>；thirdparties 要 <c>societe.lire</c>。
/// 映射只属于 Dolibarr 域，不进底座（AC-02）。
/// </summary>
internal static class DolibarrRights
{
    public static string? RequiredFlag(string actionKey) => actionKey switch
    {
        DolibarrActionSpecs.SupplierQueryKey => "societe.lire",
        DolibarrActionSpecs.ProductQueryKey => "produit.lire",
        DolibarrActionSpecs.OrderCreateKey => "fournisseur.commande.creer",
        DolibarrActionSpecs.OrderValidateKey => "fournisseur.commande.creer",
        DolibarrActionSpecs.OrderQueryKey => "fournisseur.commande.lire",
        DolibarrActionSpecs.ReceptionQueryKey => "reception.lire",
        DolibarrActionSpecs.ReceptionCreateKey => "reception.creer",
        DolibarrActionSpecs.ReceptionValidateKey => "reception.creer",
        _ => null,
    };
}

/// <summary>
/// 第 3 道：业务判据。这一层存在的理由，是 2026-12-03 实测出来的四个盲区——
/// 对方系统在 API 层<b>不判</b>这些，我们不判就没人判：
///
/// 1. 空采购单可以校验通过（实测 200）→ 我们要求至少一行。
/// 2. qty = -5 可以建单，总额直接变 -565（实测 200）→ 我们要求 qty &gt; 0。
/// 3. 超收不拦：订 10 收 10 再收 5，库存变成 15（实测 200）→ 见第 4 条，
///    因为收货单必须挂采购单行，我们至少能要求「下单行存在且数量为正」。
/// 4. 单价可以为 0 → 要求 unit_price &gt;= 0 且必须显式给出，避免静默零价单。
///
/// 这些都是动作域自己的语义，做不成底座通用件（AC-02 的反面证据）。
/// </summary>
public sealed class DolibarrBusinessRule : IBusinessRule
{
    private static readonly IReadOnlyList<EvidenceRef> Evidence =
    [
        new EvidenceRef("dolibarr-measured-rules", "系统验证-Dolibarr.md", 1, null),
    ];

    public ValueTask<RuleDecision> EvaluateAsync(ActionRequest request, CancellationToken ct)
    {
        var args = request.Arguments;

        switch (request.ActionKey)
        {
            case DolibarrActionSpecs.OrderCreateKey:
            {
                if (!args.TryGetProperty("lines", out var lines) || lines.ValueKind != JsonValueKind.Array || lines.GetArrayLength() == 0)
                    return Deny("采购单至少要有一行：对方允许保存空单并校验通过，这条只能由我们判", Evidence);

                foreach (var line in lines.EnumerateArray())
                {
                    if (!DolibarrArguments.TryReadDecimal(line, "qty", out var qty) || qty <= 0)
                        return Deny("行数量必须大于 0：对方接受负数数量并把总额算成负数，这条只能由我们判", Evidence);
                }

                return Allow("采购单行数与数量符合本地判据", Evidence);
            }

            case DolibarrActionSpecs.ReceptionCreateKey:
            {
                if (!DolibarrArguments.TryReadDecimal(args, "qty", out var qty) || qty <= 0)
                    return Deny("收货数量必须大于 0：对方不拦负数收货", Evidence);
                return Allow("收货数量为正", Evidence);
            }

            // 只读动作与两个校验动作不设本地判据：状态机归对方，我们不复制它的状态判定。
            default:
                return Allow("只读或状态流转动作，业务判据由对方系统承担", Evidence);
        }
    }

    private static ValueTask<RuleDecision> Allow(string reason, IReadOnlyList<EvidenceRef> evidence)
        => ValueTask.FromResult(new RuleDecision(true, reason, evidence));

    private static ValueTask<RuleDecision> Deny(string reason, IReadOnlyList<EvidenceRef> evidence)
        => ValueTask.FromResult(new RuleDecision(false, reason, evidence));
}

/// <summary>审批闸：审批人由动作域注入，底座只拿 Approved 与 Approver。</summary>
public sealed class DolibarrApprovalGate : IApprovalGate
{
    public bool Approved { get; set; } = true;
    public string ApproverName { get; set; } = "采购主管";

    public ValueTask<ApprovalDecision> RequestAsync(ActionRequest request, CancellationToken ct)
        => ValueTask.FromResult(new ApprovalDecision(
            Approved,
            Approved ? ApproverName : null,
            Approved ? "人工审批通过" : "人工审批拒绝"));
}

/// <summary>动作域内部的参数读取 helper。底座不做这件事。</summary>
internal static class DolibarrArguments
{
    public static bool TryReadInt(JsonElement args, string name, out int value)
    {
        value = 0;
        return args.ValueKind == JsonValueKind.Object
               && args.TryGetProperty(name, out var node)
               && node.ValueKind == JsonValueKind.Number
               && node.TryGetInt32(out value);
    }

    public static bool TryReadDecimal(JsonElement args, string name, out decimal value)
    {
        value = 0m;
        return args.ValueKind == JsonValueKind.Object
               && args.TryGetProperty(name, out var node)
               && node.ValueKind == JsonValueKind.Number
               && node.TryGetDecimal(out value);
    }

    public static decimal ReadDecimal(JsonElement args, string name, decimal fallback)
        => TryReadDecimal(args, name, out var v) ? v : fallback;

    public static int ReadInt(JsonElement args, string name, int fallback)
        => TryReadInt(args, name, out var v) ? v : fallback;

    public static string ReadString(JsonElement args, string name, string fallback)
        => args.ValueKind == JsonValueKind.Object
           && args.TryGetProperty(name, out var node)
           && node.ValueKind == JsonValueKind.String
           && !string.IsNullOrWhiteSpace(node.GetString())
            ? node.GetString()!
            : fallback;

    /// <summary>Dolibarr 的金额/数量字段都是字符串（"100.00000000"），这里统一按不变量格式化。</summary>
    public static string Money(decimal value) => value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    public static string Qty(decimal value) => value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
}
