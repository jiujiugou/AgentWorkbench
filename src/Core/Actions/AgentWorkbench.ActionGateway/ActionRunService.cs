namespace AgentWorkbench.ActionGateway;

using System.Linq;
using AgentWorkbench.Ports;

/// <summary>
/// 一次动作 run 的编排（M1 设计 §2.2 六步 / §2.4 状态机 / §6 幂等与审计）。
/// 输入必须是结构化 ActionRequest —— 模型只负责把自然语言翻成它，本类不依赖模型，
/// 因此「拿掉模型系统仍能安全拒绝」在结构上成立，而不是靠提示词保证。
///
/// 两种审批形态：
/// - <see cref="RunAsync"/>：同步审批（IApprovalGate 当场给结论），用于测试与无人工场景；
/// - <see cref="SubmitDeferredAsync"/> + <see cref="ApproveAsync"/> / <see cref="RejectAsync"/>：
///   两阶段挂起，供宿主「待办 + 同意/拒绝」最小闭环使用。挂起期间零外部调用。
///
/// 共同顺序铁律：解析域 → 五道校验 → 审批 → 幂等领取 → 执行 → 超时只查证 → 收口。
///
/// <para>
/// 域只解析一次（<see cref="ResolveOnce"/>）：一个动作进来，按 <see cref="ActionRequest.ActionKey"/>
/// 定下归属域，之后五道闸、审批门、执行体、查证规格全部取自<b>同一个实例</b>。
/// 这条约束是结构性的，不是习惯：闸必须针对同一套规则判定，
/// 执行与查证必须落在同一家系统上——分开取值就会出现「写 A 家、查 B 家」。
/// </para>
/// </summary>
public sealed class ActionRunService : IActionRunAdmin
{
    private readonly IActionSetResolver _resolver;
    private readonly ITraceSink _trace;
    private readonly IActionRunStore _store;
    private readonly IAuditQuery? _audit;
    private readonly IPolicyBasisGate? _policyGate;

    public ActionRunService(
        IActionSetResolver resolver,
        ITraceSink trace,
        IActionRunStore store,
        IAuditQuery? audit = null,
        IPolicyBasisGate? policyGate = null)
    {
        _resolver = resolver;
        _trace = trace;
        _store = store;
        _audit = audit;
        _policyGate = policyGate;
    }

    /// <summary>
    /// 单域部署的便捷构造：等价于只装配一个域的解析器。
    /// 保留它是为了让「一个进程只接一套体系」这种真实形态不必写解析器样板，
    /// 而不是为了让调用方绕过域解析——多域一律用上面的构造。
    /// <b>不带制度闸</b>：声明了 PolicyBasis 的动作在单域便捷构造下会被拒绝（闸未接线）。
    /// 需要制度闸的调用方（测试、宿主工厂）一律走上面的解析器构造。
    /// </summary>
    public ActionRunService(
        IActionSet actionSet,
        ITraceSink trace,
        IActionRunStore store,
        IAuditQuery? audit = null)
        : this(new SingleActionSetResolver(actionSet), trace, store, audit, null)
    {
    }

    /// <summary>已装配的域名。多域时按装配顺序拼接，单域时与原值一致。</summary>
    public string ActionSetName => string.Join(",", _resolver.Sets.Select(s => s.Name));

    /// <summary>同步审批路径：审批由注入口当场给结论。</summary>
    public async ValueTask<ActionResult> RunAsync(ActionRequest request, CancellationToken ct)
    {
        var (set, rejected) = ResolveOnce(request);
        if (rejected is not null)
            return rejected;

        var blocked = await GateAsync(set!, request, ct);
        if (blocked.Blocked is not null)
            return blocked.Blocked;

        var spec = await set!.Specs.FindAsync(request.ActionKey, ct);
        if (spec is null)
            return ActionResults.Reject(request.RequestId, ActionRejectionCodes.SpecNotFound);

        // 制度闸判 weak 时升级人工，即使该动作原本免审批：
        // 判定说「像但分不出」，这种事不该由代码替人决定。
        string? approver = null;
        if (spec.RequiresApproval || blocked.PolicyEscalated)
        {
            await _store.SuspendAsync(
                request.RequestId,
                ActionRunStates.PendingApproval,
                blocked.PolicyEscalated
                    ? "gate=validated;stage=policy-escalation"
                    : "gate=validated;stage=awaiting-approval",
                ct);
            var decision = await set.Approvals.RequestAsync(request, ct);
            if (!decision.Approved)
            {
                await WriteAsync(request, "approval", "deny", decision.Reason, null, null, ct);
                return ActionResults.Reject(request.RequestId, ActionRejectionCodes.ApprovalDenied);
            }

            approver = decision.Approver;
            await _store.ResumeAsync(request.RequestId, ct);
            await WriteAsync(request, "approval", "allow", decision.Reason, approver, null, ct);
        }

        return await ExecuteAsync(set, spec, request, approver, ct);
    }

    /// <summary>
    /// 两阶段提交：先做五道校验，RequiresApproval 或制度闸升级（weak）的动作挂起等人工，
    /// 返回 Pending；其余动作直接执行并返回终态。挂起后必须由 Approve / Reject 收口。
    /// 审批与副作用解耦：草稿可以「有副作用但免审批」，见 ActionSpec.RequiresApproval。
    /// </summary>
    public async ValueTask<ActionResult> SubmitDeferredAsync(ActionRequest request, CancellationToken ct)
    {
        var (set, rejected) = ResolveOnce(request);
        if (rejected is not null)
            return rejected;

        var blocked = await GateAsync(set!, request, ct);
        if (blocked.Blocked is not null)
            return blocked.Blocked;

        var spec = await set!.Specs.FindAsync(request.ActionKey, ct);
        if (spec is null)
            return ActionResults.Reject(request.RequestId, ActionRejectionCodes.SpecNotFound);

        if (!spec.RequiresApproval && !blocked.PolicyEscalated)
            return await ExecuteAsync(set, spec, request, null, ct);

        await _store.SuspendAsync(
            request.RequestId,
            ActionRunStates.PendingApproval,
            PendingRequestCodec.Encode(request),
            ct);
        await WriteAsync(request, "approval", "pending",
            blocked.PolicyEscalated ? "policy weak; waiting for human approval" : "waiting for human approval",
            null, null, ct);

        return new ActionResult(
            request.RequestId,
            ActionStatuses.Pending,
            ActionRejectionCodes.ApprovalRequired,
            null,
            null,
            ActionResults.Empty);
    }

    /// <summary>
    /// 人工同意后恢复执行。返回 null 表示没有该 request_id 的待审记录。
    ///
    /// 域从待办快照里反查：<see cref="PendingRequestCodec"/> 存了 ActionKey，
    /// 所以跨进程重启、跨配置变更都能认出「这单属于谁」，不需要另存域标识。
    ///
    /// 批后复查（正本 §3.5 第 4 条）：审批通过后、真正提交前，必须重新检查幂等与五道闸。
    /// 挂起期间权限可能撤销、业务条件可能变化、spec 可能下线——原审批不能沿用。
    /// 复查不过就落终态、出队列、执行体零调用、零外部调用。
    /// 与 <see cref="SubmitDeferredAsync"/> 共用同一个 <see cref="GateAsync"/>，判据只有一份。
    /// 制度闸判 weak 时人已在场：这一单的升级归宿就是他此刻的决定，不再二次升级；
    /// no_basis / unavailable 照常拒绝——挂起期间制度改版，原审批不能沿用。
    /// </summary>
    public async ValueTask<ActionResult?> ApproveAsync(string requestId, string approver, CancellationToken ct)
    {
        var request = await LoadPendingAsync(requestId, ct);
        if (request is null)
            return null;

        var (set, rejected) = ResolveOnce(request);
        if (rejected is not null)
        {
            // 挂起期间该域被移出装配（配置改了）：不能假装成功，也不能凭空执行。
            // 与拒绝收口同序——先落终态再出队列，宁可留幽灵待办也不丢结果。
            await WriteAsync(request, "approval", "deny", rejected.Code, approver, null, ct);
            await _store.SaveResultAsync(rejected, ct);
            await _store.ResumeAsync(requestId, ct);
            return rejected;
        }

        // 复查在 Resume 之前，与首次提交共用同一份 GateAsync。复查不过走拒绝收口：
        // 先落终态再出队列（与 RejectAsync 同序），宁可留幽灵待办也不让结果没落就清队。
        var blocked = await GateAsync(set!, request, ct, weakAllowedByHuman: true);
        if (blocked.Blocked is not null)
        {
            await WriteAsync(request, "approval", "deny", blocked.Blocked.Code, approver, null, ct);
            await _store.SaveResultAsync(blocked.Blocked, ct);
            await _store.ResumeAsync(requestId, ct);
            return blocked.Blocked;
        }

        var spec = await set!.Specs.FindAsync(request.ActionKey, ct);
        if (spec is null)
            return ActionResults.Reject(request.RequestId, ActionRejectionCodes.SpecNotFound);

        await _store.ResumeAsync(requestId, ct);
        await WriteAsync(request, "approval", "allow", "approved by human", approver, null, ct);
        return await ExecuteAsync(set, spec, request, approver, ct);
    }

    /// <summary>
    /// 只查证，不执行。供崩溃扫尾使用：写动作已经发出去了，但不知道成没成，
    /// 只能拿 <see cref="IActionSet.QuerySpec"/> 去问对方。
    ///
    /// <para>
    /// 放在这里而不是让扫尾自己调执行体，是为了守住「执行体只有动作闸一个出口」——
    /// 否则「只有动作闸能碰外部系统」这句话就不再成立。
    /// </para>
    /// </summary>
    public async ValueTask<ActionResult> VerifyOnlyAsync(ActionRequest request, CancellationToken ct)
    {
        var set = _resolver.Resolve(request.ActionKey);
        if (set is null)
            return ActionResults.Reject(request.RequestId, ActionRejectionCodes.UnknownAction);

        return await set.Executor.ExecuteAsync(set.QuerySpec, request, ct);
    }

    /// <summary>人工拒绝：零外部调用直接进终态。</summary>
    public async ValueTask<ActionResult?> RejectAsync(string requestId, string reason, CancellationToken ct)
    {
        var request = await LoadPendingAsync(requestId, ct);
        if (request is null)
            return null;

        await WriteAsync(request, "approval", "deny", reason, null, null, ct);
        var result = ActionResults.Reject(requestId, ActionRejectionCodes.ApprovalDenied);
        await _store.SaveResultAsync(result, ct);
        // 收口后离开待办队列。顺序放在落库之后：宁可留一条幽灵待办（再批会被幂等回放挡住），
        // 也不要「队列清了但结果没落」——那才是真的丢单。
        await _store.ResumeAsync(requestId, ct);
        return result;
    }

    public ValueTask<IReadOnlyList<TraceEvent>> AuditTrailAsync(string requestId, CancellationToken ct)
        => _audit is null
            ? ValueTask.FromResult<IReadOnlyList<TraceEvent>>(Array.Empty<TraceEvent>())
            : _audit.AuditTrailAsync(requestId, ct);

    /// <summary>待办详情：只解码已挂起的输入快照，不解读业务字段含义。</summary>
    public ValueTask<ActionRequest?> LoadPendingRequestAsync(string requestId, CancellationToken ct)
        => LoadPendingAsync(requestId, ct);

    private async ValueTask<ActionRequest?> LoadPendingAsync(string requestId, CancellationToken ct)
    {
        var checkpoint = await _store.LoadCheckpointAsync(requestId, ct);
        if (checkpoint is null ||
            !string.Equals(checkpoint.State, ActionRunStates.PendingApproval, StringComparison.Ordinal))
            return null;

        // 解码失败按「不可恢复」处理，不猜参数继续执行。
        return PendingRequestCodec.TryDecode(checkpoint.ProgressBlob);
    }

    /// <summary>
    /// 域解析的唯一入口：一个动作只在这里定归属，之后不再问第二次。
    ///
    /// 解析不到就拒绝，且拒绝发生在任何闸、任何审计、任何外部调用之前——
    /// 因为此时连「该用谁的规则判」都不知道，继续往下走只能靠猜。
    /// </summary>
    private (IActionSet? Set, ActionResult? Rejected) ResolveOnce(ActionRequest request)
    {
        var set = _resolver.Resolve(request.ActionKey);
        return set is null
            ? (null, ActionResults.Reject(request.RequestId, ActionRejectionCodes.UnknownAction))
            : (set, null);
    }

    /// <summary>
    /// 幂等回放 + 五道校验。返回 <paramref name="weakAllowedByHuman"/> 时制度闸的 weak 由在场人定夺
    /// （仅审批复查入口传 true）；返回值第一项非 null 即终态，第二项是制度闸是否要求升级人工。
    /// </summary>
    private async ValueTask<(ActionResult? Blocked, bool PolicyEscalated)> GateAsync(
        IActionSet set,
        ActionRequest request,
        CancellationToken ct,
        bool weakAllowedByHuman = false)
    {
        var prior = await _store.LoadResultAsync(request.RequestId, ct);
        if (prior is not null)
            return (prior with { Code = ActionSuccessCodes.ReplayedFromIdempotency }, false);

        // 每次请求按当次解析到的域建闸，不做缓存：FromActionSet 只捕获六个引用，
        // 构造成本可忽略；而缓存会引入「域换了、缓存没换」这类只在重启后才显形的错。
        var gateway = FailClosedActionGateway.FromActionSet(set, _trace, _policyGate);
        var (result, escalated) = await gateway.SubmitWithPolicyAsync(request, ct, weakAllowedByHuman);
        return (result.Status == ActionStatuses.Validated ? null : result,
            result.Status == ActionStatuses.Validated && escalated);
    }

    private async ValueTask<ActionResult> ExecuteAsync(
        IActionSet set,
        ActionSpec spec,
        ActionRequest request,
        string? approver,
        CancellationToken ct)
    {
        // 幂等领取：同 request_id 只允许一次副作用。
        if (!await _store.TryClaimIdempotencyAsync(request.RequestId, request.IdempotencyKey, ct))
        {
            var existing = await _store.LoadResultAsync(request.RequestId, ct);
            return existing ?? ActionResults.Reject(request.RequestId, ActionRejectionCodes.DuplicateClaim);
        }

        // 执行前留一条 executing 记录：这一单从此刻起「可能已经发出去了」。
        // 进程在之后任何一步崩溃，扫尾（RunRecoveryService）都能靠它发现并按业务键查证——
        // 没有这条记录，「超时只查证不重放」的规则就缺触发者。
        //
        // 顺序铁律：领取 → 写 executing → 执行 → 写结果 → 清 executing。
        // 先写结果再清记录：结果已落但记录未清是可恢复的（扫尾见到终态直接清）；
        // 反过来先清记录再写结果，中间崩溃就丢了「这一单到底成没成」的唯一线索。
        await _store.SuspendAsync(
            request.RequestId,
            ActionRunStates.Executing,
            PendingRequestCodec.Encode(request),
            ct);

        // 执行体抛异常时 checkpoint 故意保留：异常只说明「不知道成没成」，不是「没做」。
        // 扫尾会拿它去查证，绝不重放写动作。
        var result = await set.Executor.ExecuteAsync(spec, request, ct);

        // 超时 / 状态未知 → 只查证，不重放。写动作永远不在这里被调用第二次。
        // 查证规格与执行体取自同一个域：跨域查证问的是另一家的单号，等于没查。
        if (result.Status is ActionStatuses.Unknown or ActionStatuses.Timeout)
        {
            var verified = await set.Executor.ExecuteAsync(set.QuerySpec, request, ct);
            result = verified.Status == ActionStatuses.Succeeded
                ? new ActionResult(
                    request.RequestId,
                    ActionStatuses.Succeeded,
                    ActionSuccessCodes.VerifiedByQuery,
                    verified.ExternalId,
                    null,
                    verified.Data)
                : ActionResults.Fail(request.RequestId, ActionRejectionCodes.Timeout);
        }

        await WriteAsync(request, AuditStages.Execute, result.Status, result.Code, approver, result.ExternalId, ct);
        await _store.SaveResultAsync(result, ct);

        // 终态已落库，才清执行中记录。走到这里说明这一单已经有结论了。
        // 清不掉（例如进程恰好死在这一行）也不丢结论：扫尾见到 executing + 既有终态会直接清。
        await _store.ResumeAsync(request.RequestId, ct);
        return result;
    }

    private async ValueTask WriteAsync(
        ActionRequest request,
        string stage,
        string outcome,
        string? result,
        string? approver,
        string? externalId,
        CancellationToken ct)
    {
        await _trace.WriteAsync(
            TraceEvents.Create(request, stage, outcome, result, approver, externalId), ct);
    }
}
