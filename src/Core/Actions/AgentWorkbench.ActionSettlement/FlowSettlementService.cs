namespace AgentWorkbench.ActionSettlement;

using System.Text.Json;
using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.Ports;

/// <summary>
/// 收场决定。四类，互不重叠：
/// <list type="bullet">
/// <item><see cref="None"/>：流程走完了，没有要收场的。</item>
/// <item><see cref="WaitApproval"/>：停在等审批，外部零调用，风险为零——既不能补偿也不能查证。</item>
/// <item><see cref="VerifyFirst"/>：这一步没拿到结论，<b>先问对方</b>，问清之前不许补偿。</item>
/// <item><see cref="Compensate"/>：对方明确说没做成，已把「抵消已完成步骤」作为一条独立动作提交。</item>
/// </list>
/// </summary>
public static class SettlementDecisions
{
    public const string None = "none";
    public const string WaitApproval = "wait_approval";
    public const string VerifyFirst = "verify_first";
    public const string Compensate = "compensate";

    /// <summary>
    /// 查明了该步<b>其实已经成立</b>：不是失败，是「后面那步还没做」。
    /// 处理方式是按原输入重跑（已完成步骤由幂等回放），不是补偿。
    /// </summary>
    public const string Resume = "resume";

    /// <summary>查不出、或这条流程没有可执行的补偿，人接手。托管状态原样保留。</summary>
    public const string Hold = "hold";
}

/// <summary>结案里对一步的现状描述。用动词「现在是什么」而不是「结果码」。</summary>
/// <param name="ExternalId">对方系统里的单号；没有就是 null，不补默认值。</param>
public sealed record SettledStep(
    int Index,
    string ActionKey,
    string RequestId,
    string Status,
    string? ExternalId,
    string? Code);

/// <summary>
/// 一次收场的结论。四段信息足以回答三句话：
/// <list type="number">
/// <item>已经做成的那些，在对方系统里变成了什么（<see cref="Completed"/> 的 ExternalId）。</item>
/// <item>停下的那一步，对方到底做没做（<see cref="Stopped"/> 的 Status/Code，必要时 <see cref="Verification"/>）。</item>
/// <item>抵消做到哪一步了（<see cref="Compensation"/> 的 Status，可能是等审批）。</item>
/// </list>
/// </summary>
public sealed record FlowSettlementResult(
    string FlowId,
    string Decision,
    string Reason,
    IReadOnlyList<SettledStep> Completed,
    SettledStep? Stopped,
    FlowStepOutcome? Verification,
    FlowStepOutcome? Compensation)
{
    /// <summary>把结案结论压成一行给日志/工具回话用——不含业务数据，只含码与号。</summary>
    public string Summary()
        => $"{FlowId} → {Decision}：{Reason}";
}

/// <summary>
/// 跨系统流程的收场：一条链停下来之后，决定「先问还是直接抵」。
///
/// <para>
/// <b>本类不发起任何外部调用，也不判断业务对错。</b>它只做一件事——把「该问对方」或
/// 「该抵消」翻译成一条普通动作请求，交给 <see cref="IActionRunSubmitter"/>。
/// 于是补偿与查证都要过完整的五道闸、幂等表与审计，和第一步、第二步没有任何区别。
/// 这一步不做的话，补偿就会变成编排内部的一段隐藏代码——那是第二条执行路径。
/// </para>
///
/// <para>
/// <b>确定与不确定的分界是本次收场的全部意义。</b>
/// 对方明确说没做成（<see cref="ActionStatuses.Failed"/>）才许抵消；
/// 超时、未知、托管一律先查证——在不知道对方做没做的时候去抵消，
/// 可能把「其实做成了」的副作用抹掉一半，留下一个更糟的中间态。
/// </para>
///
/// <para>
/// <b>无状态也是刻意的。</b>同一份 <see cref="FlowResult"/> 反复收场是安全的：
/// 请求号由调用方按「这次输入 + 流程 + 收场类型」稳定派生，动作闸的幂等表会让第二次
/// 直接回放既有终态、零外部副作用。收场不记「我收过了」——那份台账一旦被当成判据，
/// 就和编排自己记步骤完成一样危险。
/// </para>
/// </summary>
public sealed class FlowSettlementService(IActionRunSubmitter submitter, IActionSetResolver resolver)
{
    public async ValueTask<FlowSettlementResult> SettleAsync(
        ActionFlow flow,
        FlowResult result,
        string subject,
        Func<string, string> requestIdFor,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);

        var completed = result.Completed.Select(View).ToList();

        // ① 走完的流程：没有要收场的。仍然把每一步的现状交回去，结案问「两边现在什么状态」时有答案。
        if (string.Equals(result.State, FlowStates.Completed, StringComparison.Ordinal))
            return new FlowSettlementResult(
                flow.FlowId, SettlementDecisions.None, "流程已走完，无需收场", completed, null, null, null);

        // ② 停在等审批：这一步一次外部调用都没有（动作闸的 pending 语义），
        //    所以既没有东西要抵消，也没有东西要查证。此时去补偿会把「还没发生」的东西抵掉。
        if (string.Equals(result.State, FlowStates.Suspended, StringComparison.Ordinal))
            return new FlowSettlementResult(
                flow.FlowId, SettlementDecisions.WaitApproval,
                "有一处在等人工审批，外部零调用；批准或驳回后按同一句话重跑即可",
                completed, result.Stopped is null ? null : View(result.Stopped), null, null);

        var stopped = result.Stopped;
        if (stopped is null)
            return new FlowSettlementResult(
                flow.FlowId, SettlementDecisions.Hold,
                "流程停在失败/托管态但没有停止步，无法判断该问还是该抵", completed, null, null, null);

        var stoppedView = View(stopped);

        // ③ 对方明确说没做成 → 抵消。这是唯一允许直接补偿的分支。
        if (string.Equals(stopped.Result.Status, ActionStatuses.Failed, StringComparison.Ordinal))
            return await CompensateAsync(flow, result, completed, stoppedView, subject, requestIdFor, ct);

        // ④ 其余（超时 / 未知 / 托管 / 进行中）都是「不知道」。先去问。
        return await VerifyFirstAsync(flow, result, completed, stopped, stoppedView, subject, requestIdFor, ct);
    }

    // ---------- 抵消 ----------

    /// <param name="verification">
    /// 由「先查证」转入抵消时，把查证那一步的结论一并放进结案。
    /// 不留它，结论里就只剩「已提交补偿」——凭什么是「确定没做成」就没有证据了。
    /// </param>
    private async ValueTask<FlowSettlementResult> CompensateAsync(
        ActionFlow flow,
        FlowResult result,
        List<SettledStep> completed,
        SettledStep stoppedView,
        string subject,
        Func<string, string> requestIdFor,
        CancellationToken ct,
        FlowStepOutcome? verification = null)
    {
        if (flow.Compensation is null)
            return new FlowSettlementResult(
                flow.FlowId, SettlementDecisions.Hold,
                "对方已明确拒绝，但这条流程没有声明补偿动作；已完成步骤需人工处理",
                completed, stoppedView, null, null);

        if (result.Completed.Count == 0)
            return new FlowSettlementResult(
                flow.FlowId, SettlementDecisions.Hold,
                "对方已明确拒绝，且没有任何已完成步骤需要抵消——这一轮什么都没碰",
                completed, stoppedView, null, null);

        var arguments = flow.Compensation.Arguments(result.Completed);
        var requestId = requestIdFor("compensate");
        var request = new ActionRequest(requestId, subject, flow.Compensation.ActionKey, arguments, requestId);

        // 与第一步、第二步同一条入口：补偿也要过五道闸。它多半会被判成 pending（等审批），
        // 那正是对的——抵消一次已经发生的外部副作用，本来就不该由代码自己点头。
        var compensation = await submitter.SubmitDeferredAsync(request, ct);

        return new FlowSettlementResult(
            flow.FlowId, SettlementDecisions.Compensate,
            $"第二步被对方明确拒绝（{stoppedView.Code}）；已提交补偿动作 {flow.Compensation.ActionKey}，" +
            $"当前状态 {compensation.Status}（过闸结论见其 requestId 的审计）",
            completed, stoppedView, verification,
            new FlowStepOutcome(-1, flow.Compensation.ActionKey, request, compensation));
    }

    // ---------- 先查证 ----------

    private async ValueTask<FlowSettlementResult> VerifyFirstAsync(
        ActionFlow flow,
        FlowResult result,
        List<SettledStep> completed,
        FlowStepOutcome stopped,
        SettledStep stoppedView,
        string subject,
        Func<string, string> requestIdFor,
        CancellationToken ct)
    {
        var step = stopped.Index >= 0 && stopped.Index < flow.Steps.Count ? flow.Steps[stopped.Index] : null;

        // 查什么：定义里写了就用它；没写则只有只读动作能「原样再问一次」。
        // 写动作没写查证定义 → 交人。猜一个键去查，等于用错的键证明「没有」。
        string queryKey;
        JsonElement queryArguments;
        if (step?.Verification is { } declared)
        {
            queryKey = declared.QueryActionKey;
            queryArguments = declared.Arguments(stopped.Request);
        }
        else
        {
            var owner = resolver.Resolve(stopped.ActionKey);
            var spec = owner is null ? null : await owner.Specs.FindAsync(stopped.ActionKey, ct);
            if (spec is null || spec.SideEffecting)
                return new FlowSettlementResult(
                    flow.FlowId, SettlementDecisions.Hold,
                    $"这一步没拿到结论（{stoppedView.Status}），而它是写动作且未声明怎么查证；" +
                    "不能猜参数去问，交人接手",
                    completed, stoppedView, null, null);

            queryKey = spec.ActionKey;
            queryArguments = stopped.Request.Arguments;
        }

        // 查证动作必须是只读。用写动作查证 = 在不确定的地方再造一次副作用。
        var queryOwner = resolver.Resolve(queryKey);
        var querySpec = queryOwner is null ? null : await queryOwner.Specs.FindAsync(queryKey, ct);
        if (querySpec is null)
            return new FlowSettlementResult(
                flow.FlowId, SettlementDecisions.Hold,
                $"查证目标 '{queryKey}' 不在任何已装配的动作域里，无法问对方",
                completed, stoppedView, null, null);
        if (querySpec.SideEffecting)
            return new FlowSettlementResult(
                flow.FlowId, SettlementDecisions.Hold,
                $"查证目标 '{queryKey}' 有副作用，不能用它查证——查证必须只读",
                completed, stoppedView, null, null);

        var requestId = requestIdFor("verify");
        var request = new ActionRequest(requestId, subject, queryKey, queryArguments, requestId);
        var verification = await submitter.SubmitDeferredAsync(request, ct);
        var verificationOutcome = new FlowStepOutcome(stopped.Index, queryKey, request, verification);

        // 问出来的三种答案，三种处理。
        if (string.Equals(verification.Status, ActionStatuses.Succeeded, StringComparison.Ordinal))
            return new FlowSettlementResult(
                flow.FlowId, SettlementDecisions.Resume,
                $"查证显示这一步其实已经成立（外部单号 {verification.ExternalId ?? "无"}）；" +
                "不需要抵消，按同一句话重跑即可从未完成的步骤继续",
                completed, stoppedView, verificationOutcome, null);

        if (string.Equals(verification.Status, ActionStatuses.Failed, StringComparison.Ordinal))
            // 对方明确说「没有这条」→ 现在才是确定没做成 → 走抵消。
            // 把查证那一步原样带进结案：它是「为什么现在可以抵」的唯一证据。
            return await CompensateAsync(
                flow, result, completed, stoppedView, subject, requestIdFor, ct, verificationOutcome);

        // 仍然问不出（查证本身超时/托管/被拒）→ 保持托管，交人。
        return new FlowSettlementResult(
            flow.FlowId, SettlementDecisions.Hold,
            $"查证未给出可判断的结论（{verification.Status}/{verification.Code}）；" +
            "托管状态保留，不要重试原动作",
            completed, stoppedView, verificationOutcome, null);
    }

    private static SettledStep View(FlowStepOutcome outcome)
        => new(outcome.Index, outcome.ActionKey,
            outcome.Result.RequestId,
            outcome.Result.Status,
            outcome.Result.ExternalId,
            outcome.Result.Code);
}
