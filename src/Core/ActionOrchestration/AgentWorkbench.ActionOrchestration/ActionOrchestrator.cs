using System.Text.Json;
using AgentWorkbench.Ports;

namespace AgentWorkbench.ActionOrchestration;

/// <summary>
/// 动作编排（链外第二格）的执行器：把 N 条动作闸链按业务定义的顺序串成一次可复核流程。
/// <para>
/// 只做四件事——顺序、参数交接、挂起传播、终态归并。判定、审批、幂等、审计、补偿
/// 都不在这里：每一步仍是提交给 <see cref="IActionRunSubmitter"/> 的一条完整动作闸链，
/// 五道判定与批后复查由动作闸做，「同一请求号只出一条」由动作闸的幂等做，五字段由动作闸写。
/// </para>
/// <para>
/// 无状态是刻意的：本类不持有「哪步已完成」的台账。恢复时调用方重新 SubmitAsync，
/// 已完成的步骤因请求号不变而被动作闸幂等回放（返回既有终态、零外部副作用），
/// 编排据此跳过交接、继续下一步。放行判据始终留在动作闸的 checkpoint 与审计里，
/// 不在编排自己的内存或状态表里——台账被当成判据是这一格最容易犯的错。
/// </para>
/// </summary>
public sealed class ActionOrchestrator(
    IActionRunSubmitter submitter,
    IFlowAuditStore? flowAudit = null)
{
    /// <summary>
    /// 链级审计只记、不读回：终态确定后落一行索引（P03）。
    /// 它不参与「下一步做什么」的任何判断——那份判据始终在动作闸。
    /// 审计写失败不影响流程结论（外部副作用已经发生，不能因为记账失败否认它）；
    /// 与动作审计不同，链级索引是事后追溯用，缺一行不撤销任何已做的动作。
    /// <paramref name="chainId"/> 是这一次运行的链实例号（宿主派生、不透明）：
    /// 同一个流程跑第二次必须落到另一行，否则第一轮的步骤与收场决定会被覆盖。
    /// </summary>
    private async ValueTask<FlowResult> RecordAsync(
        FlowResult result,
        string subject,
        string chainId,
        string? conversationId,
        string? clientMessageId,
        CancellationToken ct)
    {
        if (flowAudit is null) return result;
        var steps = result.Completed
            .Concat(result.Stopped is null ? [] : [result.Stopped])
            .Select(o => new FlowAuditStep(
                o.Index, o.ActionKey, o.Request.RequestId, o.Result.Status, o.Result.ExternalId,
                o.Request.Arguments.ValueKind == System.Text.Json.JsonValueKind.Undefined
                    ? "{}" : o.Request.Arguments.GetRawText()))
            .ToArray();
        await flowAudit.SaveAsync(new FlowAuditRecord(
            chainId, result.FlowId, result.State, steps, null, DateTimeOffset.UtcNow.ToString("O"),
            subject, conversationId, clientMessageId), ct);
        return result;
    }

    /// <summary>
    /// 驱动一次流程。返回流程级终态。
    /// <paramref name="subject"/> 由宿主作用域提供，编排不猜身份。
    /// <paramref name="chainId"/> 是这一次运行的链实例号，由宿主从同一组输入派生；
    /// 编排只把它透传给链级记录，不解析其构成。
    /// <paramref name="requestIdForStep"/> 由宿主按步骤序号派生稳定请求号——
    /// 编排不自己造号，也不读工具参数里的同名字段（那是模型的输入，不可信）。
    /// <paramref name="conversationId"/> 与 <paramref name="clientMessageId"/> 是宿主提供的来源关联键，
    /// 编排只原样落进链级记录（审批后的确定性续跑要靠它们重建同一组请求号）；不解析、不校验。
    /// </summary>
    public async ValueTask<FlowResult> SubmitAsync(
        ActionFlow flow,
        string subject,
        string chainId,
        Func<int, string> requestIdForStep,
        CancellationToken ct,
        string? conversationId = null,
        string? clientMessageId = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(chainId);

        var completed = new List<FlowStepOutcome>();
        var handoff = new Handoff(null, default);

        for (var i = 0; i < flow.Steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var step = flow.Steps[i];
            var requestId = requestIdForStep(i);
            var arguments = step.Arguments(handoff);
            var request = new ActionRequest(requestId, subject, step.ActionKey, arguments, requestId);

            var result = await submitter.SubmitDeferredAsync(request, ct);
            var outcome = new FlowStepOutcome(i, step.ActionKey, request, result);

            // 挂起传播：一步在等人批，后续所有步都不能动手。整条链停在这一步。
            // 外部零调用由动作闸保证（pending 是它的返回值），这里只负责「不再提交后续」。
            if (string.Equals(result.Status, ActionStatuses.Pending, StringComparison.Ordinal))
                return await RecordAsync(new FlowResult(flow.FlowId, FlowStates.Suspended, completed, outcome),
                    subject, chainId, conversationId, clientMessageId, ct);

            // 托管：这一步已经碰过对方系统，但不知道成没成。整条链停在这里，且不能归成 failed——
            // 上游看到 failed 会重试，而重试正是托管要防的那件事。
            // 编排仍然不判断「该不该补偿」：那是域的事，由人发起（§5.3）。
            if (string.Equals(result.Status, ActionStatuses.Escrowed, StringComparison.Ordinal))
                return await RecordAsync(new FlowResult(flow.FlowId, FlowStates.Escrowed, completed, outcome),
                    subject, chainId, conversationId, clientMessageId, ct);

            // 除挂起外，只有「成功」才算这一步成了——这是 fail-closed，不是逐个枚举状态。
            // 拒绝与失败走同一出口（§5.2）：编排不解读业务错误的含义，区别留在 ActionResult 里。
            // 动作闸还有通过态、进行中态、超时态、未知态，以及将来可能新增的状态：
            // 它们都不是终态成功，一律停链，绝不拿可能为空的外部单号去构造下一步参数。
            // 也别指望这里补一次「抵消」：补偿是对对方系统的又一次写，
            // 必须由动作域定义成独立动作、走它自己的五道闸与审批、由人决定发起（§5.3）。
            if (!string.Equals(result.Status, ActionStatuses.Succeeded, StringComparison.Ordinal))
                return await RecordAsync(new FlowResult(flow.FlowId, FlowStates.Failed, completed, outcome),
                    subject, chainId, conversationId, clientMessageId, ct);

            // 成功：把这一步在对方系统里的外部单号交给下一步。交接只传通用两样，不读业务字段。
            completed.Add(outcome);
            handoff = new Handoff(result.ExternalId, result.Data);
        }

        return await RecordAsync(new FlowResult(flow.FlowId, FlowStates.Completed, completed, null),
            subject, chainId, conversationId, clientMessageId, ct);
    }
}
