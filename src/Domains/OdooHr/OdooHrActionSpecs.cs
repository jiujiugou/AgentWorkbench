namespace AgentWorkbench.OdooHr;

/// <summary>
/// Odoo hr 模块的三个能力。为什么只有三个：这一域要证明的不是「能接多少动作」，
/// 是「跨系统动作的第二步真能失败，且失败后两边各是什么状态答得出来」。
/// create 造出对象、archive 收回、query 查现状——跨系统链路需要的最小集合。
///
/// <para>
/// 动作键一律带 <c>odoo.</c> 前缀。多域联用时 ActionSetRegistry 遇到同名键会直接抛，
/// 前缀是唯一的隔离手段（Dolibarr 的裸键在 2026-12-09 刚补上）。
/// </para>
///
/// <para>
/// 可回收性（<see cref="ActionSpec.RecallMode"/>）的三个取值都不是随手填的：
/// create 的逆动作是 archive，但一个已有子部门或员工的部门不能归档，
/// 所以只能 <c>manual_only</c>；archive 的逆动作是把 active 改回来，
/// 而恢复一个已归档的部门在很多企业里需要走另一次审批，同样 <c>manual_only</c>；
/// query 没有副作用，谈不上收回，留 <c>unspecified</c>——底座对未声明不授予任何自动能力。
/// </para>
/// </summary>
public static class OdooHrActionSpecs
{
    public const string DepartmentCreateKey = "odoo.hr.department.create";
    public const string DepartmentArchiveKey = "odoo.hr.department.archive";
    public const string DepartmentQueryKey = "odoo.hr.department.query";

    public const string DepartmentCreateSchemaId = "odoo.schema.hr.department.create";
    public const string DepartmentArchiveSchemaId = "odoo.schema.hr.department.archive";
    public const string DepartmentQuerySchemaId = "odoo.schema.hr.department.query";

    public static readonly ActionSpec DepartmentCreate = new(
        DepartmentCreateKey, DepartmentCreateSchemaId, SideEffecting: true, ActionPrimitives.Draft)
    {
        DisplayName = "新建部门",
        Description = "在 Odoo 人事体系里新建一个部门。父部门必须已存在且未归档。"
                    + "新建后 personnel 档案与汇报线归 Odoo 管，与成本中心是两套模型。",
        RiskLevel = RiskLevels.Medium,
        RequiresApproval = true,
        RecallMode = RecallModes.ManualOnly,
        // 建部门的前像是「不存在」：声明可收回（人工）就必须能回答「收回什么」，
        // 而新建类动作的答案是「对方原本没有它」。
        BeforeImageAbsent = true,
        Version = "1",
        InputSchemaJson = """
            {"type":"object",
             "required":["name"],
             "properties":{
               "name":{"type":"string","minLength":1,"maxLength":64},
               "parent_id":{"type":"integer","minimum":1},
               "manager_id":{"type":"integer","minimum":1}
             },
             "additionalProperties":false}
            """,
    };

    public static readonly ActionSpec DepartmentArchive = new(
        DepartmentArchiveKey, DepartmentArchiveSchemaId, SideEffecting: true, ActionPrimitives.Cancel)
    {
        DisplayName = "归档部门",
        Description = "把部门置为已归档（active=false）。记录保留、可再启用，不是删除——"
                    + "Odoo 的删除会连带处理子部门与员工归属，那个后果不该由一次动作触发。",
        RiskLevel = RiskLevels.High,
        RequiresApproval = true,
        RecallMode = RecallModes.ManualOnly,
        // 归档前读现状：active / parent_id 这些就是「收回时要不要恢复、恢复到哪」的依据。
        BeforeImageQueryKey = DepartmentQueryKey,
        Version = "1",
        InputSchemaJson = """
            {"type":"object",
             "required":["department_id"],
             "properties":{"department_id":{"type":"integer","minimum":1}},
             "additionalProperties":false}
            """,
    };

    public static readonly ActionSpec DepartmentQuery = new(
        DepartmentQueryKey, DepartmentQuerySchemaId, SideEffecting: false, ActionPrimitives.Query)
    {
        DisplayName = "查询部门",
        Description = "按 id 或按完整路径（如 R&D / Backend）读取部门：名称、父部门、"
                    + "负责人、是否归档。跨系统结案时用它回答「Odoo 那边现在是什么状态」。只读。",
        RiskLevel = RiskLevels.Low,
        RequiresApproval = false,
        RecallMode = RecallModes.Unspecified,
        Version = "1",
        InputSchemaJson = """
            {"type":"object",
             "properties":{
               "department_id":{"type":"integer","minimum":1},
               "complete_name":{"type":"string","minLength":1,"maxLength":200}
             },
             "anyOf":[{"required":["department_id"]},{"required":["complete_name"]}],
             "additionalProperties":false}
            """,
    };

    public static readonly IReadOnlyList<ActionSpec> All =
        [DepartmentCreate, DepartmentArchive, DepartmentQuery];

    /// <summary>
    /// 超时后用来查证的规格。必须与写动作同源（同一个域、同一个模型），
    /// 跨域查证问的是另一家的 id，等于没查。
    /// </summary>
    public static ActionSpec QuerySpec => DepartmentQuery;

    public static ActionSpec? Find(string actionKey) =>
        All.FirstOrDefault(s => string.Equals(s.ActionKey, actionKey, StringComparison.Ordinal));

    public static bool IsWrite(ActionSpec spec) => spec.SideEffecting;
}

/// <summary>
/// 规格注册表。与底座契约一致：<c>ListAsync</c> 返回的是「能做什么」，
/// 判定与执行都不在这里。
/// </summary>
public sealed class OdooHrActionSpecRegistry : IActionSpecRegistry
{
    public ValueTask<IReadOnlyList<ActionSpec>> ListAsync(CancellationToken ct)
        => ValueTask.FromResult(OdooHrActionSpecs.All);

    public ValueTask<ActionSpec?> FindAsync(string actionKey, CancellationToken ct)
        => ValueTask.FromResult(OdooHrActionSpecs.Find(actionKey));
}
