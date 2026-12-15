namespace AgentWorkbench.ActionGateway;

using AgentWorkbench.Ports;

/// <summary>
/// 五道校验网关（M1 设计 §4，2026-12 增第五道）：Schema → Permission → BusinessRule → Policy → Audit，严格按序。
/// 任一不过返回 Rejected，并且不触碰任何执行体；轨迹写不进去同样拒绝（fail-closed）。
/// 本类只做「校验结论」，不调用 IActionExecutor —— 执行在审批通过之后由编排层发起，
/// 这样「闸不过时 executor 零调用」是可被测试证伪的真实行为，而不是结构上恒真。
/// </summary>
/// <remarks>
/// 制度闸（注入口 4）的三个出口：<c>answered</c> 放行；<c>weak</c> 不放行也不拒绝，
/// 报给服务层升级人工（<see cref="SubmitWithPolicyAsync"/> 的 <c>PolicyEscalated</c>）；
/// <c>no_basis / unavailable</c> 直接拒绝终态。判定口缺位时声明了依据的动作一律拒绝——
/// 「没接制度闸」不是「不需要制度」，fail-closed 与其它四道同构。
/// </remarks>
public sealed class FailClosedActionGateway : IActionGateway
{
    private readonly IActionSpecRegistry _specs;
    private readonly ISchemaValidator _schema;
    private readonly IPermissionQuery _permissions;
    private readonly IBusinessRule _rules;
    private readonly IPolicyBasisGate? _policy;
    private readonly ITraceSink _trace;

    public FailClosedActionGateway(
        IActionSpecRegistry specs,
        ISchemaValidator schema,
        IPermissionQuery permissions,
        IBusinessRule rules,
        ITraceSink trace,
        IPolicyBasisGate? policy = null)
    {
        _specs = specs;
        _schema = schema;
        _permissions = permissions;
        _rules = rules;
        _policy = policy;
        _trace = trace;
    }

    public static FailClosedActionGateway FromActionSet(IActionSet actionSet, ITraceSink trace, IPolicyBasisGate? policy = null)
        => new(actionSet.Specs, actionSet.Schema, actionSet.Permissions, actionSet.Rules, trace, policy);

    /// <summary>通过全部校验的结论：Status=Validated（非终态），Code=validated。</summary>
    public async ValueTask<ActionResult> SubmitAsync(ActionRequest request, CancellationToken ct)
        => (await SubmitWithPolicyAsync(request, ct)).Result;

    /// <summary>
    /// 带制度闸升级信号的提交。<paramref name="weakAllowedByHuman"/> 供审批复查入口用：
    /// 人已经在场批这一单，「weak」的归宿就是他此刻的决定，不再二次升级；
    /// no_basis / unavailable 在复查时照常拒绝——挂起期间制度改版，原审批不能沿用。
    /// </summary>
    public async ValueTask<(ActionResult Result, bool PolicyEscalated)> SubmitWithPolicyAsync(
        ActionRequest request, CancellationToken ct, bool weakAllowedByHuman = false)
    {
        var spec = await _specs.FindAsync(request.ActionKey, ct);
        if (spec is null)
        {
            await TraceAsync(request, AuditStages.Schema, "deny", ActionRejectionCodes.SpecNotFound, null, null, ct);
            return (ActionResults.Reject(request.RequestId, ActionRejectionCodes.SpecNotFound), false);
        }

        // 道 1：Schema
        var schema = await _schema.ValidateAsync(spec, request, ct);
        if (!await TraceAsync(request, AuditStages.Schema, schema.Valid ? "allow" : "deny", schema.Reason, null, spec.Version, ct))
            return (ActionResults.Reject(request.RequestId, ActionRejectionCodes.AuditWriteFailed), false);
        if (!schema.Valid)
            return (ActionResults.Reject(request.RequestId, ActionRejectionCodes.SchemaInvalid), false);

        // 道 2：唯一 PDP
        var permission = await _permissions.QueryAsync(
            new PermissionQuery(request.Subject, request.ActionKey, spec.ActionKey), ct);
        if (!await TraceAsync(request, AuditStages.Permission, permission.Allow ? "allow" : "deny", permission.Reason, null, spec.Version, ct))
            return (ActionResults.Reject(request.RequestId, ActionRejectionCodes.AuditWriteFailed), false);
        if (!permission.Allow)
            return (ActionResults.Reject(request.RequestId, ActionRejectionCodes.PermissionDenied), false);

        // 道 3：动作域注入的业务判据
        var rule = await _rules.EvaluateAsync(request, ct);
        if (!await TraceAsync(request, AuditStages.BusinessRule, rule.Allow ? "allow" : "deny", rule.Reason, null, spec.Version, ct))
            return (ActionResults.Reject(request.RequestId, ActionRejectionCodes.AuditWriteFailed), false);
        if (!rule.Allow)
            return (ActionResults.Reject(request.RequestId, ActionRejectionCodes.BusinessRuleDenied), false);

        // 道 4：制度依据。域在 Spec 里声明了依据才进闸；未声明跳过并留痕——
        // 审计必须能区分「查过且有据」「查过升级」「库里没有」「没接闸」「不需要」。
        var escalated = false;
        if (spec.PolicyBasis is { } basis)
        {
            if (_policy is null)
            {
                if (!await TraceAsync(request, AuditStages.Policy, "deny",
                        $"{PolicyOutcomes.Unavailable}: policy gate not wired", null, spec.Version, ct))
                    return (ActionResults.Reject(request.RequestId, ActionRejectionCodes.AuditWriteFailed), false);
                return (ActionResults.Reject(request.RequestId, ActionRejectionCodes.PolicyUnavailable), false);
            }

            var policy = await _policy.EvaluateAsync(new PolicyBasisQuery(request.Subject, request.ActionKey, basis), ct);
            var outcome = policy.Outcome switch
            {
                PolicyOutcomes.Answered => "allow",
                PolicyOutcomes.Weak when weakAllowedByHuman => "allow",
                PolicyOutcomes.Weak => "escalate",
                _ => "deny",
            };
            // 引用不只是「文件#序号」：文档有内容哈希时一并带上（@sha256），
            // 否则制度改版后无法说明这一单当时引的是哪一版。
            var detail = policy.Citations is { Count: > 0 }
                ? $"{policy.Outcome};{policy.Reason};{string.Join("|", policy.Citations.Select(Cite))}"
                : $"{policy.Outcome};{policy.Reason}";
            if (!await TraceAsync(request, AuditStages.Policy, outcome, detail, null, spec.Version, ct))
                return (ActionResults.Reject(request.RequestId, ActionRejectionCodes.AuditWriteFailed), false);

            switch (policy.Outcome)
            {
                case PolicyOutcomes.Answered:
                    break;
                case PolicyOutcomes.Weak when weakAllowedByHuman:
                    break;
                case PolicyOutcomes.Weak:
                    escalated = true;
                    break;
                case PolicyOutcomes.NoBasis:
                    return (ActionResults.Reject(request.RequestId, ActionRejectionCodes.PolicyNoBasis), false);
                default:
                    return (ActionResults.Reject(request.RequestId, ActionRejectionCodes.PolicyUnavailable), false);
            }
        }
        else
        {
            if (!await TraceAsync(request, AuditStages.Policy, "skip", "no basis declared", null, spec.Version, ct))
                return (ActionResults.Reject(request.RequestId, ActionRejectionCodes.AuditWriteFailed), false);
        }

        // 道 5：审计落痕本身必须成功
        if (!await TraceAsync(request, AuditStages.Audit, "written", "gateway passed", null, spec.Version, ct))
            return (ActionResults.Reject(request.RequestId, ActionRejectionCodes.AuditWriteFailed), false);

        return (new ActionResult(
            request.RequestId,
            ActionStatuses.Validated,
            "validated",
            null,
            null,
            ActionResults.Empty), escalated);
    }

    /// <summary>
    /// 引用串：文件名#片段序号；有内容版本（文档 sha256）时追加 <c>@hash</c>。
    /// 没有版本的不补占位符——旧域手写引用本来就没有版本，空就是不知道。
    /// </summary>
    private static string Cite(EvidenceRef citation)
        => string.IsNullOrEmpty(citation.DocumentSha256)
            ? $"{citation.FileName}#{citation.Ordinal}"
            : $"{citation.FileName}#{citation.Ordinal}@{citation.DocumentSha256}";

    /// <summary>写一条阶段轨迹；写入失败返回 false，调用方必须据此拒绝，不得静默放行。</summary>
    private async ValueTask<bool> TraceAsync(
        ActionRequest request,
        string stage,
        string outcome,
        string? result,
        string? approver,
        string? specVersion,
        CancellationToken ct)
    {
        var trace = TraceEvents.Create(request, stage, outcome, result, approver, null, specVersion);
        var write = await _trace.WriteAsync(trace, ct);
        return write.Written;
    }
}
