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
/// 流程里的一步：能力名 + 如何从上一步的交接物构造本步参数 + 不确定时按什么查证。
/// 参数构造函数由业务域提供——「单号填到哪个字段」是业务语义，底座不猜。
/// </summary>
/// <param name="Verification">
/// 这一步没拿到结论（超时 / 未知 / 托管）时，用什么动作、什么参数去问对方。
/// <c>null</c> 表示读动作天生可查（原参数原样再问一次），写动作则必须显式声明——
/// 写请求里的字段往往换不成查询键（<c>create</c> 没有 <c>order_id</c>），
/// 不声明就只能交人，不能猜一个键去查。
/// </param>
public sealed record FlowStep(
    string ActionKey,
    Func<Handoff, JsonElement> Arguments,
    FlowVerification? Verification = null);

/// <summary>
/// 查证定义：问对方「刚才那一下到底成没成」。
/// <para>
/// 目标动作必须<b>只读</b>——收场服务在提交前会验证；用写动作去查证，等于在不确定的地方
/// 再制造一次副作用，那正是六句里「超时只查证不重放」要防的。
/// </para>
/// <para>
/// 参数从<b>原请求</b>构造，不是从交接物：交接物只有成功了才有，而这里处理的正是不确定。
/// 例如 create 的 <c>name</c> 换成 query 的 <c>complete_name</c>——这是业务知识，写在组合根。
/// </para>
/// </summary>
public sealed record FlowVerification(
    string QueryActionKey,
    Func<ActionRequest, JsonElement> Arguments);

/// <summary>
/// 流程里的补偿定义：整条链<b>确定失败</b>时，用来抵消已完成步骤的那一个动作。
///
/// <para>
/// 为什么不叫「回滚」：动作域只提供「逆动作」（<c>archive</c> 不是 <c>delete</c>，
/// <c>cancel</c> 不是撤销写入），它本身是一次有副作用的外部写，可能失败、可能被拒、可能挂起等审批。
/// 所以它是<b>一条独立动作</b>，走完整的五道闸，不是回滚。
/// </para>
/// <para>
/// 参数从「已完成的步骤结果」构造，不从停止步构造：停止步没有外部单号，
/// 用它构造参数只会得到一条空请求。谁被抵消、用哪个键，由业务定义写在组合根里。
/// </para>
/// </summary>
public sealed record FlowCompensation(
    string ActionKey,
    Func<IReadOnlyList<FlowStepOutcome>, JsonElement> Arguments);

/// <summary>
/// 流程定义：一组有序步骤。顺序来自这里（业务定义 / 组合根），不来自模型即兴输出。
/// 定义只描述「先做什么、再做什么、参数怎么传」，以及「确定失败时抵消哪一个」，
/// 不含判定、审批与补偿的<b>执行</b>——那三样在动作闸和收场服务里。
/// </summary>
public sealed class ActionFlow
{
    public ActionFlow(string flowId, IReadOnlyList<FlowStep> steps, FlowCompensation? compensation = null)
    {
        if (string.IsNullOrWhiteSpace(flowId))
            throw new ArgumentException("流程号不能为空。", nameof(flowId));
        if (steps is null || steps.Count == 0)
            throw new ArgumentException("流程至少要有一一步。", nameof(steps));

        FlowId = flowId;
        // 防御性拷贝：调用方持有的 List 日后被改，不能改掉已经构造好的流程顺序。
        // 顺序来自定义、且定义一旦构造就固定——这是「顺序不来自运行时改写」的落点。
        Steps = steps.ToArray();
        Compensation = compensation;
    }

    /// <summary>流程号。给调用方把多步串成一次业务流程用；不写进单条动作请求。</summary>
    public string FlowId { get; }

    public IReadOnlyList<FlowStep> Steps { get; }

    /// <summary>
    /// 确定失败时抵消已完成步骤的那一个动作；<c>null</c> 表示这条流程没有可抵消的动作。
    /// 声明「没有」与「没写」是同一件事，都当作不能补偿——不猜、不回落默认动作。
    /// </summary>
    public FlowCompensation? Compensation { get; }
}

/// <summary>一步的结果。RequestId / ExternalId / Code 都来自动作闸，编排不另造。</summary>
/// <remarks>
/// 保留 <see cref="Request"/> 是为了收场：不确定时要知道「当初想做什么」才能问对方，
/// 而结局 <see cref="Result"/> 里没有请求参数。编排自己不读这些参数，原样交给查证定义。
/// </remarks>
public sealed record FlowStepOutcome(int Index, string ActionKey, ActionRequest Request, ActionResult Result);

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
