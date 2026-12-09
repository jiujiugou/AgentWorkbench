using System.Text.Json;
using AgentWorkbench.Ports;

namespace AgentWorkbench.ActionOrchestration;

/// <summary>
/// 交接物：上一步在对方系统里留下的外部单号与结果数据。
/// 底座只知道这两样通用东西，不认识业务单据字段。
/// 第一步拿到 <see cref="ExternalId"/> 为 null 的空交接。
/// </summary>
public sealed record Handoff(string? ExternalId, JsonElement Data);

/// <summary>
/// 流程里的一步：能力名 + 如何从上一步的交接物构造本步参数。
/// 参数构造函数由业务域提供——「单号填到哪个字段」是业务语义，底座不猜。
/// </summary>
public sealed record FlowStep(string ActionKey, Func<Handoff, JsonElement> Arguments);

/// <summary>
/// 流程定义：一组有序步骤。顺序来自这里（业务定义 / 组合根），不来自模型即兴输出。
/// 定义只描述「先做什么、再做什么、参数怎么传」，不含判定、审批与补偿。
/// </summary>
public sealed class ActionFlow
{
    public ActionFlow(string flowId, IReadOnlyList<FlowStep> steps)
    {
        if (string.IsNullOrWhiteSpace(flowId))
            throw new ArgumentException("流程号不能为空。", nameof(flowId));
        if (steps is null || steps.Count == 0)
            throw new ArgumentException("流程至少要有一一步。", nameof(steps));

        FlowId = flowId;
        // 防御性拷贝：调用方持有的 List 日后被改，不能改掉已经构造好的流程顺序。
        // 顺序来自定义、且定义一旦构造就固定——这是「顺序不来自运行时改写」的落点。
        Steps = steps.ToArray();
    }

    /// <summary>流程号。给调用方把多步串成一次业务流程用；不写进单条动作请求。</summary>
    public string FlowId { get; }

    public IReadOnlyList<FlowStep> Steps { get; }
}

/// <summary>一步的结果。RequestId / ExternalId / Code 都来自动作闸，编排不另造。</summary>
public sealed record FlowStepOutcome(int Index, string ActionKey, ActionResult Result);

/// <summary>流程级终态字符串。与单条动作的 <see cref="ActionStatuses"/> 不同层级。</summary>
public static class FlowStates
{
    public const string Completed = "flow_completed";

    /// <summary>某一步在等人批：还没碰对方系统，整条链停在这里，风险为零。</summary>
    public const string Suspended = "flow_suspended";

    public const string Failed = "flow_failed";

    /// <summary>
    /// 某一步被托管：已碰过对方系统但不知道成没成，整条链停在托管。
    /// 对人而言这一轮结束了，对业务而言没有。
    /// 与 <see cref="Failed"/> 分开的理由同上：failed 会被重试，托管不能。
    /// </summary>
    public const string Escrowed = "flow_escrowed";
}

/// <summary>
/// 一次编排的终态。三步归并成一种对外状态：
/// 全成 → Completed；某步挂起 → Suspended；某步被拒或失败 → Failed。
/// <para>
/// <see cref="Completed"/> 是已完成步骤的证据列表，调用方用其中的 RequestId
/// 去动作闸反查五字段审计。编排不另起审计表——这只是一个返回给调用方的只读列表。
/// </para>
/// </summary>
public sealed record FlowResult(
    string FlowId,
    string State,
    IReadOnlyList<FlowStepOutcome> Completed,
    FlowStepOutcome? Stopped);
