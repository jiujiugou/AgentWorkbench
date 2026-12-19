namespace AgentWorkbench.Webapi.Api;

using System.Text.Json;
using AgentWorkbench.ActionSettlement;
using AgentWorkbench.Ports;
using AgentWorkbench.Webapi.Action;
using AgentWorkbench.Webapi.Shared;
using AgentWorkbench.Webapi.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PortsActionResult = AgentWorkbench.Ports.ActionResult;

/// <summary>
/// 提交 → 五道校验 → 挂起等人工 → 同意/拒绝 → 执行 → 终态 + 审计反查。
///
/// 归属只信 Claim：Subject 取当前登录用户，客户端传不了别人的身份（同 CurrentUser 的约定）。
/// 不做前端页面之外的东西：无管理后台、无通用连接器、无第二个真实动作域。
/// </summary>
/// <remarks>
/// 本控制器全是观察口与人工收口，不新起 run、不新开执行路径：审批/拒绝/托管结束只改判定与记录，
/// 真正的外部副作用仍只走动作闸那一条。链级能力（flowAudit / settlements / continuation）是可选依赖，
/// 未装配时对应端点返回空或 404，而不是退化出一个简化实现。
/// </remarks>
[ApiController]
[Route("api/actions")]
public sealed class ActionsController : ControllerBase
{
    /// <summary>动作运行管理：审批、拒绝与审计轨迹。</summary>
    private readonly IActionRunAdmin _service;

    /// <summary>运行状态与检查点存储：读终态、列待审检查点。</summary>
    private readonly IActionRunStore _store;

    /// <summary>当前执行主体来源；收场时主体从登录态取，不信请求体。</summary>
    private readonly IActionSubjectProvider _subjects;

    /// <summary>动作历史读口：追溯页的最近动作列表。</summary>
    private readonly IActionHistoryQuery _history;

    /// <summary>动作集解析器：按动作键找归属域，也是动作目录的数据源。</summary>
    private readonly IActionSetResolver _resolver;

    /// <summary>托管出口：列未处置单、结束托管、读收场结论。</summary>
    private readonly IEscrowExit _escrows;

    /// <summary>可选的链审计读口；未装配时链列表回空、链详情回 404。</summary>
    private readonly IFlowAuditStore? _flowAudit;

    /// <summary>可选的链级收场器；未装配时 settle 回 404。</summary>
    private readonly FlowSettlementGate? _settlements;

    /// <summary>可选的审批后续跑器：审批结果落库后确定性推进挂起流程。</summary>
    private readonly IFlowContinuation? _continuation;

    /// <summary>注入动作闸读写入口与可选的链级能力；后三个依赖允许为 null。</summary>
    /// <param name="service">审批/拒绝/审计的执行口。</param>
    /// <param name="store">运行状态与检查点存储。</param>
    /// <param name="subjects">当前主体来源。</param>
    /// <param name="history">最近动作历史读口。</param>
    /// <param name="resolver">动作集解析器。</param>
    /// <param name="escrows">托管出口。</param>
    /// <param name="flowAudit">可选：链审计读口。</param>
    /// <param name="settlements">可选：链级收场器。</param>
    /// <param name="continuation">可选：审批后确定性续跑器。</param>
    public ActionsController(
        IActionRunAdmin service,
        IActionRunStore store,
        IActionSubjectProvider subjects,
        IActionHistoryQuery history,
        IActionSetResolver resolver,
        IEscrowExit escrows,
        IFlowAuditStore? flowAudit = null,
        FlowSettlementGate? settlements = null,
        IFlowContinuation? continuation = null)
    {
        _service = service;
        _store = store;
        _subjects = subjects;
        _history = history;
        _resolver = resolver;
        _escrows = escrows;
        _flowAudit = flowAudit;
        _settlements = settlements;
        _continuation = continuation;
    }

    /// <summary>
    /// 动作历史（追溯页入口）：最近的动作摘要，按提交时间倒序。
    ///
    /// 只读观察口，与 <c>/api/harness/runs/{id}</c> 同性质——<b>不启动 run、不执行动作、不改任何状态</b>。
    /// 没有它，追溯页只能靠人记住一个 <c>requestId</c> 才能查，等于没有入口。
    /// 细节（五道闸门结论、外部单号、谁批的）走 <c>/{requestId}/audit</c>，不在这里展开。
    /// </summary>
    /// <param name="limit">返回条数，默认 50；由仓储决定是否设上限。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给历史读口。</param>
    /// <returns>200，最近动作摘要数组。</returns>
    [HttpGet]
    public async Task<IActionResult> Recent(
        [FromQuery] int limit = 50,
        CancellationToken cancellationToken = default)
        => Ok(await _history.RecentAsync(limit, cancellationToken));

    /// <summary>
    /// 动作目录：本次装配了哪些域、每个域声明了哪些能力。
    ///
    /// <para>
    /// 只读展示口，<b>不启动 run、不参与判定</b>。字段全是域在 <see cref="ActionSpec"/> 里写好的元数据，
    /// 底座只透传不解读——尤其不把 <c>RiskLevel</c> 当判定依据。
    /// 没有它，动作域这一层就只能靠对话碰运气看到「认不认某个动作」。
    /// </para>
    /// </summary>
    /// <param name="cancellationToken">请求取消令牌，透传给各域的规格列表查询。</param>
    /// <returns>200，域数组，每个域含 name 与 specs（动作元数据）。</returns>
    [HttpGet("catalog")]
    public async Task<IActionResult> Catalog(CancellationToken cancellationToken)
    {
        var sets = new List<object>();
        foreach (var set in _resolver.Sets)
        {
            var specs = await set.Specs.ListAsync(cancellationToken);
            sets.Add(new
            {
                name = set.Name,
                specs = specs.Select(s => new
                {
                    actionKey = s.ActionKey,
                    displayName = s.DisplayName,
                    description = s.Description,
                    primitive = s.Primitive,
                    sideEffecting = s.SideEffecting,
                    requiresApproval = s.RequiresApproval,
                    riskLevel = s.RiskLevel,
                    version = s.Version,
                    recallMode = s.RecallMode,
                    queryKey = s.QueryKey,
                    beforeImageQueryKey = s.BeforeImageQueryKey,
                    beforeImageAbsent = s.BeforeImageAbsent,
                    hasPolicyBasis = s.PolicyBasis is not null,
                }),
            });
        }
        return Ok(sets);
    }

    /// <summary>
    /// 链目录：有哪几次跨系统流程运行、各走到哪一步。只读，细节走 <c>flows/{chainId}</c>。
    /// 与动作历史的区别：这里按一次运行聚合（chainId），flowId 只表示「哪种业务」；
    /// 同一条流程跑两次会列出两行，各自带自己的步骤与收场决定。
    /// </summary>
    /// <param name="cancellationToken">请求取消令牌，透传给链审计读口。</param>
    /// <returns>200，链摘要数组；未装配链审计时为空数组。仅 owner。</returns>
    [HttpGet("flows")]
    [Authorize(Roles = "owner")]
    public async Task<IActionResult> Flows(CancellationToken cancellationToken)
    {
        if (_flowAudit is null) return Ok(Array.Empty<object>());
        var records = await _flowAudit.ListAsync(cancellationToken);
        var rows = new List<object>();
        foreach (var r in records)
        {
            // 列表查询只取头部、不带步骤（避免把每条链的步骤全查出来），
            // 但目录要显示步数：逐条取详情数真实步骤，不能拿空 Steps 的长度冒充 0。
            var detail = await _flowAudit.LoadAsync(r.ChainId, cancellationToken);
            rows.Add(new
            {
                chainId = r.ChainId,
                flowId = r.FlowId,
                state = r.State,
                settlementDecision = r.SettlementDecision,
                at = r.At,
                stepCount = (detail ?? r).Steps.Count,
            });
        }
        return Ok(rows);
    }

    /// <summary>按 request_id 查终态；仍在待审时返回 202，不存在返回 404。</summary>
    /// <param name="requestId">动作请求号。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给状态与托管读口。</param>
    /// <returns>200 终态 DTO（托管单附 escrowOutcome）；202 仍待审批；404 不存在。</returns>
    [HttpGet("{requestId}")]
    public async Task<IActionResult> Get(string requestId, CancellationToken cancellationToken)
    {
        var result = await _store.LoadResultAsync(requestId, cancellationToken);
        if (result is not null)
        {
            // 托管单的 status 永远是 escrowed——它不因为人收场而变成成/败（见 EscrowOutcomes）。
            // 所以「还需不需要人处理」只能靠 escrowOutcome 回答，不接出来就会让人以为它还挂着。
            var outcome = string.Equals(result.Status, ActionStatuses.Escrowed, StringComparison.Ordinal)
                ? await _escrows.LoadOutcomeAsync(requestId, cancellationToken)
                : null;
            return Ok(ToDto(result, outcome));
        }

        var pending = await _service.LoadPendingRequestAsync(requestId, cancellationToken);
        if (pending is not null)
            return Accepted(new { requestId, status = ActionStatuses.Pending, code = ActionRejectionCodes.ApprovalRequired });

        return NotFound(new { code = "not_found", requestId });
    }

    /// <summary>审计反查：谁 / 何时 / 看到什么 / 依据哪条规则 / 变成什么。</summary>
    /// <param name="requestId">动作请求号。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给审计读口。</param>
    /// <returns>200，审计轨迹；不存在的请求由审计读口决定形状。</returns>
    [HttpGet("{requestId}/audit")]
    public async Task<IActionResult> Audit(string requestId, CancellationToken cancellationToken)
        => Ok(await _service.AuditTrailAsync(requestId, cancellationToken));

    /// <summary>
    /// 待办列表：给审批页用的「决策包」。
    ///
    /// <para>
    /// 早先这里只回 <c>actionKey</c> + 参数 JSON，审批页于是只能显示
    /// <c>issue.create</c> 和一段 <c>{"title": ...}</c>——那是给工程师看的，
    /// 要签字的人看不懂。动作域本来就在 <see cref="ActionSpec"/> 里写了
    /// <c>DisplayName</c>（「创建议题」）、<c>RiskLevel</c>（中风险）、<c>SideEffecting</c>，
    /// 只是没有接出来。这里只是把域已经写好的话搬到界面上，**不替审批人做判断**。
    /// </para>
    /// <para>
    /// <c>RiskLevel</c> 只用于展示与排序，禁止参与放行/拒绝（见 <see cref="RiskLevels"/> 注释）。
    /// </para>
    /// </summary>
    /// <param name="cancellationToken">请求取消令牌，透传给检查点与规格查询。</param>
    /// <returns>200，待审决策包数组；规格缺失不阻断列表，displayName 回退为 actionKey。</returns>
    [HttpGet("pending")]
    public async Task<IActionResult> Pending(CancellationToken cancellationToken)
    {
        var checkpoints = await _store.ListCheckpointsAsync(ActionRunStates.PendingApproval, cancellationToken);
        var rows = new List<object>();
        foreach (var checkpoint in checkpoints)
        {
            var request = await _service.LoadPendingRequestAsync(checkpoint.RequestId, cancellationToken);
            if (request is null)
                continue;

            // 规格缺失不阻断列表：动作名照原样显示，但补一个 null 让人看得出「这单没有说明」。
            // 域按动作键解析：多域下「这单属于哪一家」是逐单不同的，不是全局常量。
            var owner = _resolver.Resolve(request.ActionKey);
            var spec = owner is null ? null : await owner.Specs.FindAsync(request.ActionKey, cancellationToken);

            rows.Add(new
            {
                requestId = checkpoint.RequestId,
                actionKey = request.ActionKey,
                displayName = spec?.DisplayName ?? request.ActionKey,
                description = spec?.Description,
                riskLevel = spec?.RiskLevel,
                sideEffecting = spec?.SideEffecting ?? true,
                primitive = spec?.Primitive,
                subject = request.Subject,
                arguments = request.Arguments,
                at = checkpoint.At,
                actionSet = owner?.Name ?? "unknown",
            });
        }

        return Ok(rows);
    }

    /// <summary>
    /// 人工同意。审批人取当前登录用户的显示名，不信请求体；仅 owner 角色可批。
    /// <para>
    /// 若这一单是某条挂起流程的待审步骤，批准后由服务端确定性续跑：用链级记录的同一组
    /// 输入标识重建请求号并驱动编排推进下一步，不需要前端点按钮、也不需要模型再说话（P17）。
    /// 续跑在审批结果落库之后，返回体仍是这一单的终态。
    /// </para>
    /// </summary>
    /// <param name="requestId">待审批的请求号。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给审批与续跑。</param>
    /// <returns>200 终态 DTO；不是待审状态时 404 not_pending。仅 owner。</returns>
    [HttpPost("{requestId}/approve")]
    [Authorize(Roles = "owner")]
    public async Task<IActionResult> Approve(string requestId, CancellationToken cancellationToken)
    {
        var approver = User.DisplayName() ?? User.UserId() ?? "unknown";
        var result = await _service.ApproveAsync(requestId, approver, cancellationToken);
        if (result is null)
            return NotFound(new { code = "not_pending", requestId });

        if (_continuation is not null)
            await _continuation.ContinueAsync(requestId, cancellationToken);

        return Ok(ToDto(result));
    }

    /// <summary>
    /// 人工拒绝：零外部调用，直接进终态；仅 owner 角色可拒。
    /// 若是流程步骤，续跑把这条拒绝态回放给编排，链级记录随之落到 failed（不是一直挂在 suspended）。
    /// </summary>
    /// <param name="requestId">待审批的请求号。</param>
    /// <param name="body">可选的请求体，Reason 为拒绝理由；留空用 "rejected by human"。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给拒绝与续跑。</param>
    /// <returns>200 终态 DTO；不是待审状态时 404 not_pending。仅 owner。</returns>
    [HttpPost("{requestId}/reject")]
    [Authorize(Roles = "owner")]
    public async Task<IActionResult> Reject(
        string requestId,
        [FromBody] ActionRejectBody? body,
        CancellationToken cancellationToken)
    {
        var result = await _service.RejectAsync(
            requestId,
            string.IsNullOrWhiteSpace(body?.Reason) ? "rejected by human" : body!.Reason!,
            cancellationToken);
        if (result is null)
            return NotFound(new { code = "not_pending", requestId });

        if (_continuation is not null)
            await _continuation.ContinueAsync(requestId, cancellationToken);

        return Ok(ToDto(result));
    }

    /// <summary>
    /// 待处置的托管：已经碰过（或可能碰过）对方系统、但系统判不出成没成的那批。
    ///
    /// <para>
    /// 与 <c>/pending</c> 的区别必须一眼可见，所以字段不合并：那边是「还没碰，等你批」，
    /// 这边是「已经碰了，等你收场」。<c>outcomes</c> 由 <see cref="EscrowOutcomes.AllowedFor"/> 给出，
    /// 界面不必自己判断「这个动作撤不撤得回来」。
    /// </para>
    /// <para>
    /// 只读视图，<b>不是待办后台</b>：不分派、不通知、不设超时升级。
    /// </para>
    /// </summary>
    /// <param name="cancellationToken">请求取消令牌，透传给托管读口。</param>
    /// <returns>200，未处置托管数组，含允许的 outcomes。仅 owner。</returns>
    [HttpGet("escrowed")]
    [Authorize(Roles = "owner")]
    public async Task<IActionResult> Escrowed(CancellationToken cancellationToken)
    {
        var rows = await _escrows.ListOpenAsync(cancellationToken);
        return Ok(rows.Select(row => new
        {
            requestId = row.RequestId,
            actionKey = row.ActionKey,
            displayName = row.DisplayName ?? row.ActionKey,
            subject = row.Subject,
            code = row.Code,
            externalId = row.ExternalId,
            recallMode = row.RecallMode,
            actionSet = row.ActionSet,
            arguments = row.Arguments,
            at = row.At,
            // 允许的结束动作：单点来自底座规则，不在前端复制一份。
            outcomes = EscrowOutcomes.AllowedFor(row.RecallMode),
        }));
    }

    /// <summary>
    /// 链级审计（P03/P16）：按链实例号取回一次跨系统运行走过的步骤与终态。
    /// <para>只读索引——不启动 run、不执行动作、也不作为任何执行判据；每一步的五字段仍按 requestId 走 /{requestId}/audit。</para>
    /// </summary>
    /// <param name="chainId">链实例号。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给链审计读口。</param>
    /// <returns>200 链详情（含步骤摘要）；未装配或不存在 404 flow_not_found。仅 owner。</returns>
    [HttpGet("flows/{chainId}")]
    [Authorize(Roles = "owner")]
    public async Task<IActionResult> Flow(string chainId, CancellationToken cancellationToken)
    {
        var record = _flowAudit is null ? null : await _flowAudit.LoadAsync(chainId, cancellationToken);
        return record is null
            ? NotFound(new { code = FlowSettlementGate.FlowNotFound, chainId })
            : Ok(new
            {
                chainId = record.ChainId,
                flowId = record.FlowId,
                state = record.State,
                settlementDecision = record.SettlementDecision,
                at = record.At,
                steps = record.Steps.Select(s => new
                {
                    index = s.Index,
                    actionKey = s.ActionKey,
                    requestId = s.RequestId,
                    status = s.Status,
                    externalId = s.ExternalId,
                }),
            });
    }

    /// <summary>
    /// 发起一次收场（P01）。仅 owner；主体来自登录态，不接受请求体提供的名字。
    /// 补偿仍作为独立动作走五道闸，可能挂起等审批——这里只是发起，不替人点头。
    /// 重复发起以 (chainId, 收场类型) 派生稳定请求号，动作闸的幂等保证只一条补偿。
    /// </summary>
    /// <param name="chainId">要收场的链实例号。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给收场器。</param>
    /// <returns>200 收场决定（含补偿请求号）；链不存在 404；无权 403；未装配收场器 404。仅 owner。</returns>
    [HttpPost("flows/{chainId}/settle")]
    [Authorize(Roles = "owner")]
    public async Task<IActionResult> SettleFlow(string chainId, CancellationToken cancellationToken)
    {
        if (_settlements is null)
            return NotFound(new { code = FlowSettlementGate.FlowNotFound, chainId });
        var (_, userId) = User.Owner();
        var subject = _subjects.CurrentSubject ?? userId;
        var result = await _settlements.SettleAsync(
            chainId, subject, kind => $"settle::{chainId}::{kind}", cancellationToken);

        return result.RejectionCode switch
        {
            FlowSettlementGate.FlowNotFound => NotFound(new { code = result.RejectionCode, chainId }),
            FlowSettlementGate.Forbidden => Forbid(),
            _ => Ok(new
            {
                chainId,
                flowId = result.Settled!.FlowId,
                decision = result.Settled.Decision,
                reason = result.Settled.Reason,
                compensationRequestId = result.Settled.Compensation?.Result.RequestId,
            }),
        };
    }

    /// <summary>
    /// 结束一条托管。三个动作：已收回 / 接受现状 / 转交别的流程。
    ///
    /// <para>
    /// <b>不发起任何外部调用</b>：收回是人在对方系统里做的，这里只记录「谁、何时、依据什么」。
    /// 若这里真去调对方系统，它就成了第二条执行路径——而执行必须只有一条（动作闸）。
    /// </para>
    /// <para>仅 owner：托管的收场是承担后果，不是日常操作。重复结束返回 404 <c>not_escrow</c>。</para>
    /// </summary>
    /// <param name="requestId">托管单的请求号。</param>
    /// <param name="body">Outcome（取值见 EscrowOutcomes）与 Reason；Outcome 必填，Reason 原样进审计。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给托管出口。</param>
    /// <returns>200 终态 DTO；Outcome 缺失 400；不是托管单 404；无逆向动作 422。仅 owner。</returns>
    [HttpPost("{requestId}/escrow")]
    [Authorize(Roles = "owner")]
    public async Task<IActionResult> CloseEscrow(
        string requestId,
        [FromBody] EscrowCloseBody? body,
        CancellationToken cancellationToken)
    {
        if (body is null || string.IsNullOrWhiteSpace(body.Outcome))
            return BadRequest(new { code = ActionRejectionCodes.EscrowOutcomeInvalid, requestId });

        var approver = User.DisplayName() ?? User.UserId() ?? "unknown";
        var result = await _escrows.CloseAsync(
            requestId,
            body.Outcome,
            approver,
            string.IsNullOrWhiteSpace(body.Reason) ? "closed without reason" : body.Reason!,
            cancellationToken);

        if (result is null)
            return NotFound(new { code = "not_escrow", requestId });

        if (string.Equals(result.Status, ActionStatuses.Rejected, StringComparison.Ordinal))
        {
            return string.Equals(result.Code, ActionRejectionCodes.EscrowNoInverseAction, StringComparison.Ordinal)
                ? UnprocessableEntity(ToDto(result))
                : BadRequest(ToDto(result));
        }

        return Ok(ToDto(result, await _escrows.LoadOutcomeAsync(requestId, cancellationToken)));
    }

    /// <summary>把 Ports 的执行结果裁成对外 DTO；托管单额外带人给出的 escrowOutcome。</summary>
    /// <param name="result">动作闸返回的执行结果。</param>
    /// <param name="escrowOutcome">托管收场结论；只有 escrowed 单才传。</param>
    /// <returns>统一的 <see cref="ActionResultDto"/>。</returns>
    private static ActionResultDto ToDto(PortsActionResult result, string? escrowOutcome = null)
        => new(result.RequestId, result.Status, result.Code, result.ExternalId, result.ErrorCode,
            result.Data, escrowOutcome);
}

/// <summary>拒绝请求体：只有可选的理由。</summary>
/// <param name="Reason">拒绝理由；留空时服务端写 "rejected by human"。</param>
public sealed record ActionRejectBody(string? Reason);

/// <summary>
/// 结束一条托管。<c>Outcome</c> 取值见 <see cref="EscrowOutcomes"/>；
/// <c>Reason</c> 会原样进审计，是「依据什么」那一格——写给下一个接手的人看。
/// </summary>
/// <param name="Outcome">收场方式，必填；由底座规则决定哪些值合法。</param>
/// <param name="Reason">人类可读的依据；留空时服务端写 "closed without reason"。</param>
public sealed record EscrowCloseBody(string? Outcome, string? Reason);

/// <summary>
/// 结果 DTO。<c>EscrowOutcome</c> 只在托管单上有意义：
/// 空 = 仍待处置；有值 = 已由人结束，但<b>状态仍是 escrowed</b>——人的结论不改写业务成没成。
/// </summary>
/// <param name="RequestId">动作请求号。</param>
/// <param name="Status">执行状态；托管单恒为 escrowed。</param>
/// <param name="Code">判定码（如拒绝/审批原因）。</param>
/// <param name="ExternalId">对方系统里的业务键；可能没有。</param>
/// <param name="ErrorCode">失败分类码；成功时为 null。</param>
/// <param name="Data">执行返回的原始 JSON 数据。</param>
/// <param name="EscrowOutcome">托管收场结论；非托管单为 null。</param>
public sealed record ActionResultDto(
    string RequestId,
    string Status,
    string Code,
    string? ExternalId,
    string? ErrorCode,
    JsonElement Data,
    string? EscrowOutcome = null);
