namespace AgentWorkbench.Webapi.Action;

using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.Ports;

/// <summary>
/// 组合根预定义的流程目录。模型只能按名字选流程，不能自己拼步骤顺序——
/// 这是编排的核心判据：顺序来自定义，不来自运行时（文档 §3.1）。
/// <para>
/// 本类认识具体动作域的能力名，属于组合根职责；编排器与动作闸都在它下面，
/// 两者都保持不变。换动作域时流程定义跟着换，<c>src/Core</c> 一行不动（AC-01）。
/// </para>
/// </summary>
public interface IFlowCatalog
{
    IReadOnlyList<FlowDescriptor> List();
    bool TryGet(string flowId, out ActionFlow flow);
}

/// <summary>给模型看的流程摘要。只暴露名字、用途、步数，不暴露步骤内容。</summary>
public sealed record FlowDescriptor(string FlowId, string Description, int StepCount);

/// <summary>
/// 流程目录的业务参数。都是「这一家企业的说法」，不是机制：
/// 新部门开张要采购哪个供应商的哪个产品，写在配置里，不写在编排器里。
/// </summary>
/// <param name="DepartmentName">第 1 步要建的部门名。真跑时用一次性名字，便于事后清理。</param>
/// <param name="SupplierId">第 2 步采购单的供应商内部编号（Dolibarr 的 socid）。</param>
/// <param name="ProductId">第 2 步采购单行的产品内部编号。</param>
public sealed record FlowSettings(string DepartmentName, int SupplierId, int ProductId)
{
    /// <summary>缺任何一项就不注册这条流程——宁可目录里没有，也不要注册一条注定建不出单的流程。</summary>
    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(DepartmentName) && SupplierId > 0 && ProductId > 0;
}

public sealed class FlowCatalog : IFlowCatalog
{
    private readonly IReadOnlyDictionary<string, ActionFlow> _flows;
    private readonly IReadOnlyList<FlowDescriptor> _descriptors;

    /// <param name="owner">第一跳的仓库归属，来自连接配置，不是模型输入。</param>
    /// <param name="repo">第一跳的仓库名，来自连接配置。</param>
    /// <param name="actionSets">
    /// 本次装配的全部域。流程是否注册取决于「这些域合起来有没有声明某个能力」——
    /// 只读一个域会让「装了两个域但目录为空」变成静默错误（模型看不到流程，也不会报错）。
    /// </param>
    /// <param name="settings">跨系统流程的业务参数；缺失时那条流程不注册。</param>
    public FlowCatalog(
        IReadOnlyList<IActionSet> actionSets, string owner, string repo, FlowSettings? settings = null)
    {
        (_flows, _descriptors) = Build(actionSets, owner, repo, settings);
    }

    /// <summary>单域便捷构造：等价于只有一个域的目录。供既有单域调用方与测试使用。</summary>
    public FlowCatalog(IActionSet actionSet, string owner, string repo)
        : this([actionSet], owner, repo)
    {
    }

    public IReadOnlyList<FlowDescriptor> List() => _descriptors;

    public bool TryGet(string flowId, out ActionFlow flow)
    {
        if (_flows.TryGetValue(flowId, out var found))
        {
            flow = found;
            return true;
        }
        flow = null!;
        return false;
    }

    private static (IReadOnlyDictionary<string, ActionFlow>, IReadOnlyList<FlowDescriptor>) Build(
        IReadOnlyList<IActionSet> sets, string owner, string repo, FlowSettings? settings)
    {
        var flows = new Dictionary<string, ActionFlow>(StringComparer.Ordinal);
        var descriptors = new List<FlowDescriptor>();

        // 汇总所有域声明的能力名。流程注册看的是「装的东西里有没有」，不是「某一个域里有没有」。
        var keys = sets
            .SelectMany(s => s.Specs.ListAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult())
            .Select(s => s.ActionKey)
            .ToHashSet(StringComparer.Ordinal);

        if (keys.Contains("repo.query"))
        {
            // 真 Gitea 只读链路。第二步的 owner/repo 来自第一步返回的 full_name——
            // 参数交接是真实发生的，交接物由上一步外部数据提供，不是模型填的。
            // 只读、零外部写，可在前端安全验证。
            var flow = new ActionFlow("gitea.repo.read", [
                new FlowStep("repo.query", _ => Obj(("owner", owner), ("repo", repo))),
                new FlowStep("repo.query", h => FromFullName(h, owner, repo)),
            ]);
            flows[flow.FlowId] = flow;
            descriptors.Add(new FlowDescriptor(
                flow.FlowId,
                "只读：查询仓库两次。第二步的 owner/repo 来自第一步返回的 full_name，验证参数交接与顺序。",
                flow.Steps.Count));
        }

        // 跨系统两步：人事系统建部门 → 采购系统建采购单草稿。
        //
        // 这是第一条<b>两边都是真系统、且第二步可能被对方明确拒绝</b>的流程，也是补偿定义的
        // 第一个真实用例。它要证明的不是「能串两步」，是「第二步失败后，第一步变成什么还答得出来」。
        //
        // 三个设计点，都不能换成更省事的写法：
        // 1. 第二步的采购单行 label 来自第一步返回的 complete_name——参数交接真的发生了；
        //    不是把配置里的名字再抄一遍（那样交接就退化成两次独立调用）。
        // 2. 第一步声明了「不确定时按 complete_name 查」：create 的 name 换不成 create 的 id，
        //    这个映射是业务知识，只能写在组合根。
        // 3. 补偿是 archive 而不是 delete：Odoo 的删除会连带处理子部门与员工归属，
        //    抵消一次失败的开张不该顺手删掉别人的组织结构。
        if (settings?.IsComplete == true
            && keys.Contains(OdooCreateKey)
            && keys.Contains(DolibarrDraftKey)
            && keys.Contains(OdooArchiveKey))
        {
            var flow = new ActionFlow(
                "hr.department.provision",
                [
                    new FlowStep(
                        OdooCreateKey,
                        _ => Obj(("name", settings.DepartmentName)),
                        new FlowVerification(
                            OdooQueryKey,
                            request => Obj(("complete_name", Str(request.Arguments, "name") ?? settings.DepartmentName)))),

                    new FlowStep(
                        DolibarrDraftKey,
                        h => Obj((
                            "supplier_id", settings.SupplierId),
                            ("lines", new object[]
                            {
                                new
                                {
                                    product_id = settings.ProductId,
                                    qty = 1,
                                    unit_price = 0,
                                    label = "新部门：" + (Str(h.Data, "complete_name") ?? settings.DepartmentName),
                                },
                            }))),
                ],
                new FlowCompensation(
                    OdooArchiveKey,
                    done =>
                    {
                        // 抵消的是第一步建出来的那个部门，键只能来自它自己留下的外部单号。
                        // 解析不出正整数就交一个空对象：schema 会拒绝，而拒绝是真话——
                        // 编一个 0 或拿配置名去猜 id，会让「抵消了别的部门」变成可能。
                        var externalId = done.Count > 0 ? done[0].Result.ExternalId : null;
                        return int.TryParse(externalId, out var id) && id > 0
                            ? Obj(("department_id", id))
                            : Obj();
                    }));

            flows[flow.FlowId] = flow;
            descriptors.Add(new FlowDescriptor(
                flow.FlowId,
                "新部门开张（跨两个系统）：先在人事系统建部门，再在采购系统为它建一张采购单草稿；"
                + "第二步被对方明确拒绝时归档该部门，第一步没拿到结论时先查证。",
                flow.Steps.Count));
        }

        return (flows, descriptors);
    }

    private const string OdooCreateKey = "odoo.hr.department.create";
    private const string OdooArchiveKey = "odoo.hr.department.archive";
    private const string OdooQueryKey = "odoo.hr.department.query";
    private const string DolibarrDraftKey = "dolibarr.supplierorder.create";

    private static System.Text.Json.JsonElement FromFullName(
        Handoff h, string fallbackOwner, string fallbackRepo)
    {
        // 解析 full_name 是组合根的业务知识，不进编排器（编排只认通用 Handoff）。
        var full = Str(h.Data, "full_name");
        if (!string.IsNullOrWhiteSpace(full))
        {
            var parts = full.Split('/', 2);
            if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]))
                return Obj(("owner", parts[0]), ("repo", parts[1]));
        }
        return Obj(("owner", fallbackOwner), ("repo", fallbackRepo));
    }

    private static string? Str(System.Text.Json.JsonElement data, string name)
        => data.ValueKind == System.Text.Json.JsonValueKind.Object && data.TryGetProperty(name, out var v)
           && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// 拼一个参数对象。值用 object 是为了让数字、数组与字符串都能直接写进来——
    /// 采购单的 <c>supplier_id</c> 是数字、<c>lines</c> 是数组，全转成字符串会被 schema 拒。
    /// </summary>
    private static System.Text.Json.JsonElement Obj(params (string Key, object Value)[] fields)
    {
        var dict = fields.ToDictionary(f => f.Key, f => f.Value);
        using var doc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(dict));
        return doc.RootElement.Clone();
    }
}
