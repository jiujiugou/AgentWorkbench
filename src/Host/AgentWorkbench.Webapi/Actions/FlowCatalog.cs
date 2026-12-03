namespace AgentWorkbench.Webapi.Actions;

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
    public FlowCatalog(IReadOnlyList<IActionSet> actionSets, string owner, string repo)
    {
        (_flows, _descriptors) = Build(actionSets, owner, repo);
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
        IReadOnlyList<IActionSet> sets, string owner, string repo)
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

        return (flows, descriptors);
    }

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

    private static System.Text.Json.JsonElement Obj(params (string Key, string Value)[] fields)
    {
        var dict = fields.ToDictionary(f => f.Key, f => (object)f.Value);
        using var doc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(dict));
        return doc.RootElement.Clone();
    }
}
