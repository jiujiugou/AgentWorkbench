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
[ApiController]
[Route("api/actions")]
public sealed class ActionsController : ControllerBase
{
    private readonly IActionRunAdmin _service;
    private readonly IActionRunStore _store;
    private readonly IActionSubjectProvider _subjects;
    private readonly IActionHistoryQuery _history;
    private readonly IActionSetResolver _resolver;
    private readonly IEscrowExit _escrows;
    private readonly IFlowAuditStore? _flowAudit;
    private readonly FlowSettlementGate? _settlements;

    public ActionsController(
        IActionRunAdmin service,
        IActionRunStore store,
        IActionSubjectProvider subjects,
        IActionHistoryQuery history,
        IActionSetResolver resolver,
        IEscrowExit escrows,
        IFlowAuditStore? flowAudit = null,
        FlowSettlementGate? settlements = null)
    {
        _service = service;
        _store = store;
        _subjects = subjects;
        _history = history;
        _resolver = resolver;
        _escrows = escrows;
        _flowAudit = flowAudit;
        _settlements = settlements;
    }

    /// <summary>
    /// 动作历史（追溯页入口）：最近的动作摘要，按提交时间倒序。
    ///
    /// 只读观察口，与 <c>/api/harness/runs/{id}</c> 同性质——<b>不启动 run、不执行动作、不改任何状态</b>。
    /// 没有它，追溯页只能靠人记住一个 <c>requestId</c> 才能查，等于没有入口。
    /// 细节（五道闸门结论、外部单号、谁批的）走 <c>/{requestId}/audit</c>，不在这里展开。
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Recent(
        [FromQuery] int limit = 50,
        CancellationToken cancellationToken = default)
        => Ok(await _history.RecentAsync(limit, cancellationToken));

    /// <summary>提交一次结构化动作请求。副作用动作返回 202 + Pending，等审批。</summary>
    [HttpPost]
    public async Task<IActionResult> Submit([FromBody] ActionSubmitBody body, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(body.ActionKey))
            return BadRequest(new { code = "action_key_required" });

        // 输入身份必填。以前允许客户端自报 requestId、为空时服务端随机生成，
        // 那等于把判重权交给调用方：换个号重放就成了另一件事。现在由 Host 统一算号。
        if (!InputIdentity.IsPresent(body.ClientMessageId))
            return BadRequest(new { code = InputIdentity.MissingCode });

        // 归属声明必须齐全（中间件已挡一次，这里双保险）。
        var (_, userId) = User.Owner();
        // Subject 走统一身份端口：HTTP 与 Hub 各入口不再各写一遍。
        // 仍用登录名而不是内部 GUID：动作域的权限判据按人/工号走（PDP 白名单是 "wang" 这类名字），
        // GUID 只承担会话与档案的归属隔离。两者混用会让真实请求在第 2 道被判 permission_denied。
        var subject = _subjects.CurrentSubject ?? userId;
        var argumentsJson = body.Arguments is { } args && args.ValueKind != JsonValueKind.Undefined
            ? args.GetRawText()
            : "{}";

        using var document = JsonDocument.Parse(argumentsJson);
        var arguments = document.RootElement.Clone();

        // 无会话入口：用归属 id 当隔离维度（与工具环的 conversationId 同一位置）。
        // 规则仍是 Core 那套 ActionRequestId.Derive，Host 只补「必须先有输入身份」这一格。
        var requestId = InputIdentity.Derive(userId, body.ClientMessageId, body.ActionKey, arguments);
        var request = new ActionRequest(requestId, subject, body.ActionKey, arguments, requestId);

        var result = await _service.SubmitDeferredAsync(request, cancellationToken);

        return result.Status switch
        {
            ActionStatuses.Pending => Accepted(ToDto(result)),
            ActionStatuses.Rejected => UnprocessableEntity(ToDto(result)),
            _ => Ok(ToDto(result)),
        };
    }

    /// <summary>按 request_id 查终态；仍在待审时返回 202，不存在返回 404。</summary>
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

    /// <summary>人工同意。审批人取当前登录用户的显示名，不信请求体；仅 owner 角色可批。</summary>
    [HttpPost("{requestId}/approve")]
    [Authorize(Roles = "owner")]
    public async Task<IActionResult> Approve(string requestId, CancellationToken cancellationToken)
    {
        var approver = User.DisplayName() ?? User.UserId() ?? "unknown";
        var result = await _service.ApproveAsync(requestId, approver, cancellationToken);
        return result is null
            ? NotFound(new { code = "not_pending", requestId })
            : Ok(ToDto(result));
    }

    /// <summary>人工拒绝：零外部调用，直接进终态；仅 owner 角色可拒。</summary>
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
        return result is null
            ? NotFound(new { code = "not_pending", requestId })
            : Ok(ToDto(result));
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
    /// 链级审计（P03）：按流程号取回一条跨系统链走过的步骤与终态。
    /// <para>只读索引——不启动 run、不执行动作、也不作为任何执行判据；每一步的五字段仍按 requestId 走 /{requestId}/audit。</para>
    /// </summary>
    [HttpGet("flows/{flowId}")]
    [Authorize(Roles = "owner")]
    public async Task<IActionResult> Flow(string flowId, CancellationToken cancellationToken)
    {
        var record = _flowAudit is null ? null : await _flowAudit.LoadAsync(flowId, cancellationToken);
        return record is null
            ? NotFound(new { code = FlowSettlementGate.FlowNotFound, flowId })
            : Ok(new
            {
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
    /// 重复发起以 (flowId, 收场类型) 派生稳定请求号，动作闸的幂等保证只一条补偿。
    /// </summary>
    [HttpPost("flows/{flowId}/settle")]
    [Authorize(Roles = "owner")]
    public async Task<IActionResult> SettleFlow(string flowId, CancellationToken cancellationToken)
    {
        if (_settlements is null)
            return NotFound(new { code = FlowSettlementGate.FlowNotFound, flowId });
        var (_, userId) = User.Owner();
        var subject = _subjects.CurrentSubject ?? userId;
        var result = await _settlements.SettleAsync(
            flowId, subject, kind => $"settle::{flowId}::{kind}", cancellationToken);

        return result.RejectionCode switch
        {
            FlowSettlementGate.FlowNotFound => NotFound(new { code = result.RejectionCode, flowId }),
            FlowSettlementGate.Forbidden => Forbid(),
            _ => Ok(new
            {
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

    private static ActionResultDto ToDto(PortsActionResult result, string? escrowOutcome = null)
        => new(result.RequestId, result.Status, result.Code, result.ExternalId, result.ErrorCode,
            result.Data, escrowOutcome);
}

/// <summary>
/// 提交体。Arguments 对底座不透明，这里只做透传。
/// <c>ClientMessageId</c> = 「这是哪一次输入」，由调用方在发起时生成、重放同一提交体时复用；
/// 请求号由服务端派生，<b>不接受客户端自报 requestId</b>（那会把判重权交出去）。
/// 此处「重放」仅指动作判重（<c>action_idempotency</c> 按 requestId 收敛，H4 已验），
/// 不代表对话 run 幂等——Hub 与 <c>/api/harness/run</c> 都没有输入级去重。
/// </summary>
public sealed record ActionSubmitBody(
    string ActionKey,
    JsonElement? Arguments,
    string ClientMessageId);

public sealed record ActionRejectBody(string? Reason);

/// <summary>
/// 结束一条托管。<c>Outcome</c> 取值见 <see cref="EscrowOutcomes"/>；
/// <c>Reason</c> 会原样进审计，是「依据什么」那一格——写给下一个接手的人看。
/// </summary>
public sealed record EscrowCloseBody(string? Outcome, string? Reason);

/// <summary>
/// 结果 DTO。<c>EscrowOutcome</c> 只在托管单上有意义：
/// 空 = 仍待处置；有值 = 已由人结束，但<b>状态仍是 escrowed</b>——人的结论不改写业务成没成。
/// </summary>
public sealed record ActionResultDto(
    string RequestId,
    string Status,
    string Code,
    string? ExternalId,
    string? ErrorCode,
    JsonElement Data,
    string? EscrowOutcome = null);
