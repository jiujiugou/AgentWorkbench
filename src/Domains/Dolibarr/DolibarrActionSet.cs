namespace AgentWorkbench.Dolibarr;

/// <summary>
/// 组合根只注入这一个对象即可启用 Dolibarr 动作域（第四个真实载体）。
/// 无参构造故意是「未配置」状态：任何动作都会 fail-closed 且零 HTTP，
/// 生产必须由组合根显式传入 <see cref="DolibarrOptions"/>。
/// </summary>
public sealed class DolibarrActionSet : IActionSet
{
    public DolibarrActionSet() : this(DolibarrOptions.Unconfigured)
    {
    }

    public DolibarrActionSet(DolibarrOptions options, IDolibarrTransport? transport = null,
        DolibarrPermissionSnapshot? permissionSnapshot = null, TimeSpan? permissionTtl = null)
    {
        Options = options;
        Adapter = new DolibarrAdapter(options, transport);
        ApprovalGate = new DolibarrApprovalGate();
        Pdp = permissionSnapshot is null
            ? new DolibarrPermissionPdp()
            : new DolibarrPermissionPdp(permissionSnapshot, permissionTtl ?? TimeSpan.FromSeconds(60));
        Rule = new DolibarrBusinessRule();
        SchemaValidator = new DolibarrSchemaValidator();
        Registry = new DolibarrActionSpecRegistry();
    }

    public DolibarrOptions Options { get; }
    public DolibarrAdapter Adapter { get; }
    public DolibarrApprovalGate ApprovalGate { get; }
    public DolibarrPermissionPdp Pdp { get; }
    public DolibarrBusinessRule Rule { get; }
    public DolibarrSchemaValidator SchemaValidator { get; }
    public DolibarrActionSpecRegistry Registry { get; }

    public string Name => "Dolibarr";
    public IActionSpecRegistry Specs => Registry;
    public ISchemaValidator Schema => SchemaValidator;
    public IPermissionQuery Permissions => Pdp;
    public IBusinessRule Rules => Rule;
    public IActionExecutor Executor => Adapter;
    public IApprovalGate Approvals => ApprovalGate;

    /// <summary>超时只查证，不重放写动作。</summary>
    public ActionSpec QuerySpec => DolibarrActionSpecs.QuerySpec;
}
