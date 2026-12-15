namespace AgentWorkbench.Webapi.Action;

using System.Text.Json;
using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.Ports;
using AgentWorkbench.Tools.Builtin;
using Microsoft.Extensions.Logging;

/// <summary>
/// 审批后的确定性续跑（P17）：某一步批了之后，由服务端用链级记录里的同一组
/// （主体, 会话号, 输入号）重建同一条链的步骤请求号并再次驱动编排，
/// 已完成的步骤靠动作闸按同请求号幂等回放，不靠模型再说一句话、不靠前端点按钮。
/// <para>
/// <b>不新增执行路径</b>：这里只调用 <see cref="ActionOrchestrator.SubmitAsync"/>，
/// 每一步仍是动作闸的一条完整链，判定、审批、幂等、审计一行不改。
/// </para>
/// <para>
/// 触发条件是链级记录「挂起中有这一步的待办」：批准后推进下一步（或走到终态），
/// 拒绝后被动作闸回放成拒绝、链归 failed——两种处置都让链离开挂起态，不会留下
/// 一条永远「悬着」的链挡住新输入。
/// </para>
/// <para>
/// 只读索引是入口筛选，不参与放行：续跑能不能推进、推进到哪一步，仍由动作闸的
/// 幂等结果与 checkpoint 决定。
/// </para>
/// </summary>
public interface IFlowContinuation
{
    /// <summary>若 requestId 是挂起链的待审步骤则续跑并返回流程终态；否则返回 null。</summary>
    ValueTask<FlowResult?> ContinueAsync(string requestId, CancellationToken ct);
}

public sealed class FlowContinuationService(
    IFlowAuditStore flowAudit,
    IFlowCatalog catalog,
    ActionOrchestrator orchestrator,
    ILogger<FlowContinuationService>? logger = null) : IFlowContinuation
{
    /// <summary>
    /// 若 <paramref name="requestId"/> 是一条挂起链的待审步骤，返回续跑后的流程终态；否则返回 null。
    /// 续跑异常只记日志、不外抛：审批本身已经落库，不能让已成功的批准因后续步错误而报 500。
    /// </summary>
    public async ValueTask<FlowResult?> ContinueAsync(string requestId, CancellationToken ct)
    {
        var record = await flowAudit.FindByRequestIdAsync(requestId, ct);
        if (record is null || !string.Equals(record.State, FlowStates.Suspended, StringComparison.Ordinal))
            return null;

        var stopped = record.Steps.FirstOrDefault(
            s => string.Equals(s.RequestId, requestId, StringComparison.Ordinal));
        if (stopped is null || !string.Equals(stopped.Status, ActionStatuses.Pending, StringComparison.Ordinal))
            return null;

        // 来源键缺失（旧格式记录）无法重建同一组请求号：不猜、不换号，留给人工处置。
        if (string.IsNullOrWhiteSpace(record.Subject)
            || string.IsNullOrWhiteSpace(record.ConversationId)
            || string.IsNullOrWhiteSpace(record.ClientMessageId))
        {
            logger?.LogWarning(
                "链级记录缺少来源键，无法确定性续跑 chain={ChainId} request={RequestId}",
                record.ChainId, requestId);
            return null;
        }

        if (!catalog.TryGet(record.FlowId, out var flow))
        {
            logger?.LogWarning(
                "流程目录里找不到该链的流程，无法续跑 chain={ChainId} flow={FlowId}",
                record.ChainId, record.FlowId);
            return null;
        }

        // 与 RunFlowTool 同一套派生输入：会话号 + 输入号 + 流程名 + 步序号。
        // 只认链级记录里存下的来源，不接受此刻任何请求体或模型输出。
        string RequestIdForStep(int index)
        {
            var argument = JsonSerializer.SerializeToElement(new { flow = record.FlowId, step = index });
            return ActionRequestId.Derive(
                record.ConversationId, record.ClientMessageId, "flow:" + record.FlowId, argument);
        }

        try
        {
            return await orchestrator.SubmitAsync(
                flow, record.Subject, record.ChainId, RequestIdForStep, ct,
                record.ConversationId, record.ClientMessageId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogError(
                ex,
                "确定性续跑失败 chain={ChainId} request={RequestId}",
                record.ChainId, requestId);
            return null;
        }
    }
}
