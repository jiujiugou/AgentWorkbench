namespace AgentWorkbench.Procurement;

using AgentWorkbench.Ports;

/// <summary>
/// 合成采购动作域的组合根。换域时组合根只替换这一个对象，Core 一行不改（AC-01）。
/// 七个口子对应底座的七项注入：规格、Schema、权限、业务规则、执行体、审批、查证规格。
/// </summary>
public sealed class ProcurementActionSet : IActionSet
{
    public ProcurementActionSet()
    {
        Ledger = new InMemoryProcurementLedger();
        ApprovalGate = new ProcurementApprovalGate();
        Pdp = new ProcurementPermissionPdp();
        // 判定依据来自对方台账：把账本的真实状态查询口注入规则，不让它读模型给的参数。
        Rule = new ProcurementBusinessRule((poNo) =>
            Ledger.TryGetState(poNo, out var state) ? state : null);
        SchemaValidator = new ProcurementSchemaValidator();
        Registry = new ProcurementSpecRegistry();
    }

    public InMemoryProcurementLedger Ledger { get; }
    public ProcurementApprovalGate ApprovalGate { get; }
    public ProcurementPermissionPdp Pdp { get; }
    public ProcurementBusinessRule Rule { get; }
    public ProcurementSchemaValidator SchemaValidator { get; }
    public ProcurementSpecRegistry Registry { get; }

    public string Name => "ProcurementActionSet";
    public IActionSpecRegistry Specs => Registry;
    public ISchemaValidator Schema => SchemaValidator;
    public IPermissionQuery Permissions => Pdp;
    public IBusinessRule Rules => Rule;
    public IActionExecutor Executor => Ledger;
    public IApprovalGate Approvals => ApprovalGate;
    public ActionSpec QuerySpec => ProcurementActionSpecs.Query;
}
