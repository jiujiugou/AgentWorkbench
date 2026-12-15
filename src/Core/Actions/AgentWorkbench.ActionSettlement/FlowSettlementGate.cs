using System.Text.Json;
using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.Ports;

namespace AgentWorkbench.ActionSettlement;

/// <summary>
/// 收场入口与触发人权限（P01）。把「谁能对哪条链发起收场」变成可判定的代码，
/// 而不是 HTTP 层的一句 <c>[Authorize]</c>——后者只回答「是不是 owner」，
/// 不回答「是不是这条链的人」。宿主可注入更细的规则（如「必须是原发起人」）。
///
/// <para>
/// 本类不新增执行路径：它从链级审计只读地取回一条链，鉴权后调用
/// <see cref="FlowSettlementService.SettleAsync"/>，补偿与查证仍走同一个动作闸。
/// 鉴权拒绝时零动作提交、零外部调用。
/// </para>
/// </summary>
public sealed class FlowSettlementGate(
    IFlowAuditStore audit,
    FlowSettlementService settler,
    Func<string, string, ActionFlow> flowFor,
    Func<string, FlowAuditRecord, bool>? authorizer = null)
{
    /// <summary>鉴权拒绝码。与动作闸分层：这里是「谁有权发起」，不是「动作能不能做」。</summary>
    public const string Forbidden = "settlement_forbidden";

    /// <summary>链级记录或流程定义不存在。</summary>
    public const string FlowNotFound = "settlement_flow_not_found";

    /// <summary>
    /// 发起一次收场。<paramref name="chainId"/> 是链实例号，不是流程定义号——
    /// 同一条流程跑第二次是另一条链，收场只作用于这一次运行。
    /// <paramref name="subject"/> 来自宿主登录态，不接受请求体提供的名字。
    /// <paramref name="requestIdFor"/> 由宿主按 (chainId, 收场类型) 稳定派生；
    /// 重复发起时动作闸的幂等表保证只产生一条补偿。
    /// </summary>
    public async ValueTask<FlowSettlementGateResult> SettleAsync(
        string chainId,
        string subject,
        Func<string, string> requestIdFor,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(chainId);
        ArgumentException.ThrowIfNullOrEmpty(subject);

        var record = await audit.LoadAsync(chainId, ct);
        if (record is null)
            return new FlowSettlementGateResult(null, FlowNotFound);

        var allowed = authorizer?.Invoke(subject, record) ?? true;
        if (!allowed)
            return new FlowSettlementGateResult(null, Forbidden);

        ActionFlow flow;
        try { flow = flowFor(subject, record.FlowId); }
        catch (KeyNotFoundException) { return new FlowSettlementGateResult(null, FlowNotFound); }

        var reconstruction = Reconstruct(record);
        if (reconstruction is null)
            return new FlowSettlementGateResult(null, FlowNotFound);

        var settled = await settler.SettleAsync(flow, reconstruction, subject, requestIdFor, ct);

        // 收场决定落进链级记录（P03）：同号重复发起只有第一次写得进去。
        // 这份标记是审计事实，不是执行判据——幂等仍由动作闸的 requestId 负责。
        //
        // wait_approval 不是收场决定：链只是在等审批，批准后还会续跑并可能完成。
        // 把它写进「只写一次」的决定栏，会锁死之后真正收场时该写进去的结论。
        if (!string.Equals(settled.Decision, SettlementDecisions.WaitApproval, StringComparison.Ordinal))
            await audit.RecordSettlementAsync(chainId, settled.Decision, ct);

        return new FlowSettlementGateResult(settled, null);
    }

    private static FlowResult? Reconstruct(FlowAuditRecord record)
    {
        var emptyData = JsonDocument.Parse("{}").RootElement.Clone();
        var outcomes = new List<FlowStepOutcome>();
        foreach (var s in record.Steps)
        {
            using var doc = JsonDocument.Parse(s.ArgumentsJson);
            var request = new ActionRequest(s.RequestId, "reconstructed", s.ActionKey,
                doc.RootElement.Clone(), s.RequestId);
            // 链级记录只存通用字段。收场分叉只看 Status，Code 与 Data 留在动作审计里按 requestId 反查。
            var result = new ActionResult(s.RequestId, s.Status, "", s.ExternalId, null, emptyData);
            outcomes.Add(new FlowStepOutcome(s.Index, s.ActionKey, request, result));
        }

        var stop = outcomes.LastOrDefault(o =>
            !string.Equals(o.Result.Status, ActionStatuses.Succeeded, StringComparison.Ordinal));
        if (stop is not null && outcomes.Any(o => o.Index > stop.Index))
            return null; // 停止步之后还有记录，顺序不可信，不猜。

        var completed = stop is null
            ? outcomes
            : outcomes.Where(o => o.Index < stop.Index).ToList();
        return new FlowResult(record.FlowId, record.State, completed, stop);
    }
}

/// <summary>收场入口结论：成功时带收场结果；拒绝时带拒绝码（零动作提交）。</summary>
public sealed record FlowSettlementGateResult(FlowSettlementResult? Settled, string? RejectionCode);
