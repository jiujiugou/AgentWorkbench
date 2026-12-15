namespace AgentWorkbench.ActionGateway;

using System.Linq;
using AgentWorkbench.Ports;
using Microsoft.Extensions.Logging;

/// <summary>
/// 托管出口：把 <see cref="ActionStatuses.Escrowed"/> 从「一个值」变成「能被看见、能被结束的一格」。
///
/// <para>
/// 它只做两件事，多一件都算越界：
/// <list type="number">
/// <item><b>列</b>——哪些托管仍待处置，带着它当初为什么被冻结（<c>code</c>）与域声明的可回收性。</item>
/// <item><b>关</b>——记下人做了什么（收回 / 接受 / 转交），写一条审计，然后把队列项摘掉。</item>
/// </list>
/// 它<b>不</b>发起任何外部调用。收场是人在对方系统里做的动作，这里只记录与核对；
/// 一旦这里去调外部系统，托管出口就变成了第二条执行路径，而唯一的执行路径必须还是动作闸。
/// </para>
///
/// <para>
/// 结束<b>不改结果状态</b>：托管结束后状态仍是 <c>escrowed</c>，多出来的只是
/// <c>escrow_outcome</c> 标记。理由见 <see cref="EscrowOutcomes"/>——只有 rolled_back
/// 能诚实地二值化，其余两个不能，而审计不该替人编结论。
/// </para>
/// </summary>
public sealed class EscrowExitService : IEscrowExit
{
    private readonly IActionRunStore _runs;
    private readonly IEscrowStore _escrows;
    private readonly IActionSetResolver _resolver;
    private readonly ITraceSink _trace;
    private readonly ILogger<EscrowExitService>? _logger;

    public EscrowExitService(
        IActionRunStore runs,
        IEscrowStore escrows,
        IActionSetResolver resolver,
        ITraceSink trace,
        ILogger<EscrowExitService>? logger = null)
    {
        _runs = runs;
        _escrows = escrows;
        _resolver = resolver;
        _trace = trace;
        _logger = logger;
    }

    /// <summary>
    /// 待处置列表。队列项取自 checkpoint（<c>state=escrowed</c>），再逐个用结果行校验——
    /// 两者不一致时<b>以结果行为准</b>并跳过：关掉时先写标记再删队列项，中间断掉会留下
    /// 「已收场但仍在队列」的残项，跳过它就是自愈，不需要额外的清理任务。
    /// </summary>
    public async ValueTask<IReadOnlyList<EscrowRecord>> ListOpenAsync(CancellationToken ct)
    {
        var checkpoints = await _runs.ListCheckpointsAsync(ActionStatuses.Escrowed, ct);
        var rows = new List<EscrowRecord>(checkpoints.Count);

        foreach (var checkpoint in checkpoints)
        {
            var result = await _runs.LoadResultAsync(checkpoint.RequestId, ct);
            if (result is null || !string.Equals(result.Status, ActionStatuses.Escrowed, StringComparison.Ordinal))
                continue;

            if (await _escrows.LoadEscrowOutcomeAsync(checkpoint.RequestId, ct) is not null)
                continue;

            // 快照坏了也照样列出来：这一单已经产生过外部副作用，看不见比看得难看危险得多。
            var request = PendingRequestCodec.TryDecode(checkpoint.ProgressBlob);
            var (recallMode, displayName, actionSet, _) = request is null
                ? (RecallModes.Unspecified, (string?)null, "unknown", (string?)null)
                : await DescribeAsync(request.ActionKey, ct);

            rows.Add(new EscrowRecord(
                checkpoint.RequestId,
                request?.ActionKey,
                displayName,
                request?.Subject ?? "unknown",
                result.Code,
                result.ExternalId,
                recallMode,
                actionSet,
                request?.Arguments ?? ActionResults.Empty,
                checkpoint.At));
        }

        return rows;
    }

    public ValueTask<string?> LoadOutcomeAsync(string requestId, CancellationToken ct)
        => _escrows.LoadEscrowOutcomeAsync(requestId, ct);

    public async ValueTask<ActionResult?> CloseAsync(
        string requestId, string outcome, string approver, string reason, CancellationToken ct)
    {
        // 先把「这个动词存不存在」判掉：不认识的值绝不能写进库，否则审计里会出现
        // 一个没人定义的结束动作，之后谁也解释不了它是什么意思。
        if (!EscrowOutcomes.IsKnown(outcome))
            return ActionResults.Reject(requestId, ActionRejectionCodes.EscrowOutcomeInvalid);

        if (string.IsNullOrWhiteSpace(approver))
            // 谁结束的必须有人：托管的全部意义就是「有人负责」，匿名的收场等于没有收场。
            return ActionResults.Reject(requestId, ActionRejectionCodes.EscrowOutcomeInvalid);

        var result = await _runs.LoadResultAsync(requestId, ct);
        if (result is null || !string.Equals(result.Status, ActionStatuses.Escrowed, StringComparison.Ordinal))
            return null;

        var checkpoint = await _runs.LoadCheckpointAsync(requestId, ct);
        var request = checkpoint is null ? null : PendingRequestCodec.TryDecode(checkpoint.ProgressBlob);

        // 可回收性来自域声明。快照读不出来时按未声明处理——那条规则只放宽「能不能点已收回」，
        // 不放宽任何自动能力，安全侧不受影响。
        var (recallMode, _, _, specVersion) = request is null
            ? (RecallModes.Unspecified, (string?)null, "unknown", (string?)null)
            : await DescribeAsync(request.ActionKey, ct);

        if (!EscrowOutcomes.AllowedFor(recallMode).Contains(outcome, StringComparer.Ordinal))
        {
            // 只有一种情况会走到这里：该动作声明了「连逆动作都没有」，却被要求结束成「已收回」。
            return ActionResults.Reject(requestId, ActionRejectionCodes.EscrowNoInverseAction);
        }

        // 条件写决定「这一次是不是真的归我结束」。并发下第二次必然拿到 false，
        // 此时返回 null 而不是覆盖——第一次的结论已经写进审计，不能有第二个版本。
        if (!await _escrows.TryCloseEscrowAsync(requestId, outcome, ct))
            return null;

        // 摘队列项：从待处置列表里消失。失败也不致命——列表会按结果行自愈（见 ListOpenAsync）。
        await _runs.ResumeAsync(requestId, ct);

        // 审计：谁 / 何时 / 依据什么 / 对方最终是什么状态。
        // 这是「执行结果」这一类的补录，不是第六类证据；没有它，收场就只是一次没人负责的点击。
        var trace = TraceEvents.Create(
            request ?? SyntheticRequest(requestId, result),
            AuditStages.Escrow,
            outcome,
            reason,
            approver,
            result.ExternalId,
            specVersion);
        var written = await _trace.WriteAsync(trace, ct);
        if (!written.Written)
        {
            // 收场已经发生（标记写进去了），不能因为没记上账就否认它；
            // 但必须有人知道这里缺了一段证据。如实记日志，不改结论。
            _logger?.LogError(
                "托管收场审计写入失败 request={RequestId} outcome={Outcome} approver={Approver} reason={Reason}",
                requestId, outcome, approver, written.Reason);
        }

        return result;
    }

    /// <summary>
    /// 快照不可读时造一个最小请求，只为让审计行能落下来。
    /// 动作键留空而不是猜一个：审计里空白是「不知道」，猜一个就成了假信息。
    /// </summary>
    private static ActionRequest SyntheticRequest(string requestId, ActionResult result)
        => new(requestId, "unknown", string.Empty, ActionResults.Empty, result.ExternalId);

    private async ValueTask<(string RecallMode, string? DisplayName, string ActionSet, string? SpecVersion)> DescribeAsync(
        string actionKey, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(actionKey))
            return (RecallModes.Unspecified, null, "unknown", null);

        var set = _resolver.Resolve(actionKey);
        if (set is null)
            // 域没装配（例如换了部署、撤了一个域）：这一单还是托管，但不能假装知道它撤不撤得回来。
            return (RecallModes.Unspecified, null, "unknown", null);

        var spec = await set.Specs.FindAsync(actionKey, ct);
        return (spec?.RecallMode ?? RecallModes.Unspecified, spec?.DisplayName, set.Name, spec?.Version);
    }
}
