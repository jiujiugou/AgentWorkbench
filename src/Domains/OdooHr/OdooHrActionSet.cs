namespace AgentWorkbench.OdooHr;

/// <summary>
/// 组合根只注入这一个对象即可启用 Odoo hr 动作域（第五个真实载体）。
/// 无参构造故意是「未配置」状态：任何动作都会 fail-closed 且零 HTTP，
/// 生产必须由组合根显式传入 <see cref="OdooHrOptions"/>。
/// </summary>
public sealed class OdooHrActionSet : IActionSet
{
    public OdooHrActionSet() : this(OdooHrOptions.Unconfigured)
    {
    }

    public OdooHrActionSet(OdooHrOptions options, IOdooHrTransport? transport = null)
    {
        Options = options;
        Adapter = new OdooHrAdapter(options, transport);
        ApprovalGate = new OdooHrApprovalGate();
        Pdp = new OdooHrPermissionPdp();
        Rule = new OdooHrBusinessRule();
        SchemaValidator = new OdooHrSchemaValidator();
        Registry = new OdooHrActionSpecRegistry();
    }

    public OdooHrOptions Options { get; }
    public OdooHrAdapter Adapter { get; }
    public OdooHrApprovalGate ApprovalGate { get; }
    public OdooHrPermissionPdp Pdp { get; }
    public OdooHrBusinessRule Rule { get; }
    public OdooHrSchemaValidator SchemaValidator { get; }
    public OdooHrActionSpecRegistry Registry { get; }

    public string Name => "OdooHr";
    public IActionSpecRegistry Specs => Registry;
    public ISchemaValidator Schema => SchemaValidator;
    public IPermissionQuery Permissions => Pdp;
    public IBusinessRule Rules => Rule;
    public IActionExecutor Executor => Adapter;
    public IApprovalGate Approvals => ApprovalGate;

    /// <summary>超时只查证，不重放写动作。查的是同一个模型，不是另一家的 id。</summary>
    public ActionSpec QuerySpec => OdooHrActionSpecs.QuerySpec;
}
