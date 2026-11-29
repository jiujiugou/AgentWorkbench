namespace AgentWorkbench.Erp;

using AgentWorkbench.Ports;

/// <summary>
/// 组合根只注入这一个对象即可启用第一动作域（M1 设计 §5.1 / §7）。
/// 换域时替换成另一套 IActionSet 实现，src/Core 一行不改（AC-01）。
/// </summary>
public sealed class ErpActionSet : IActionSet
{
    private readonly IActionExecutor _executor;

    /// <summary>
    /// 无参构造：执行体指向内存假件。仅用于本地演练与判据测试，
    /// 生产/真连路径必须由组合根传入真执行体（当前为 <c>McpActionExecutor</c>，见组合根装配）。
    /// </summary>
    public ErpActionSet() : this(null)
    {
    }

    /// <summary>
    /// 传入真执行体即「接真 ERP」；<c>null</c> 退回内存假件。
    /// 假件始终构造出来，是因为判据测试要读它的调用计数（<c>FakeErp.SubmitCallCount</c>），
    /// 而真连时它必须**不被当作执行体使用** —— 这一点由 <see cref="Executor"/> 的唯一取值点保证。
    /// </summary>
    public ErpActionSet(IActionExecutor? executor) : this(executor, null)
    {
    }

    /// <summary>
    /// 同时给执行体与只读工具入口时，外面再包一层上游上限守卫。
    /// </summary>
    /// <remarks>
    /// 为什么守卫要包在这里而不是组合根里：链上的规则（收货 ≤ 待收、开票 ≤ 已收未开、
    /// 付款 ≤ 未结）是这个域的规则，装配它也是这个域的责任。放进组合根，
    /// 换一个宿主就会有人漏装一次，而漏装的症状是「闸看上去在，其实没判」。
    /// <para>
    /// 没有 <paramref name="invoker"/> 时不包装：守卫要靠只读工具读上游，没有工具就没法判，
    /// 装个只会拒绝的空壳反而会把内存假件的演练路径全部堵死。
    /// </para>
    /// </remarks>
    public ErpActionSet(IActionExecutor? executor, IToolInvoker? invoker)
    {
        // 假件始终构造：判据测试要读它的调用计数，真连时靠 Executor 不指向它来保证不被使用。
        FakeErp = new InMemoryFakeErp();
        var inner = executor ?? FakeErp;
        _executor = invoker is null
            ? inner
            : new ErpUpstreamLimitGuard(new ErpTaxTemplateResolver(inner, invoker), invoker);

        ApprovalGate = new ErpApprovalGate();
        Pdp = new ErpPermissionPdp();
        Rule = new ErpBusinessRule();
        SchemaValidator = new ErpSchemaValidator();
        Registry = new ErpActionSpecRegistry();
    }

    public InMemoryFakeErp FakeErp { get; }
    public ErpApprovalGate ApprovalGate { get; }
    public ErpPermissionPdp Pdp { get; }
    public ErpBusinessRule Rule { get; }
    public ErpSchemaValidator SchemaValidator { get; }
    public ErpActionSpecRegistry Registry { get; }

    public string Name => "Erp";
    public IActionSpecRegistry Specs => Registry;
    public ISchemaValidator Schema => SchemaValidator;
    public IPermissionQuery Permissions => Pdp;
    public IBusinessRule Rules => Rule;
    public IActionExecutor Executor => _executor;
    public IApprovalGate Approvals => ApprovalGate;
    public ActionSpec QuerySpec => ErpActionSpecs.Query;
}
