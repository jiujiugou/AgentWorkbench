using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.ActionSettlement;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.ApplicationTests.Orchestration;

/// <summary>
/// P03 链级审计 + P01 收场入口与触发人权限。
///
/// 判据：
/// - 编排终态落一条链级记录，按任一 requestId 能反查它属于哪条链、第几步；
/// - 无权限主体发起收场 → 拒绝且动作提交面零调用；
/// - 有权限主体发起 → 补偿作为独立动作提交、挂起等审批；重复发起同号只一条补偿；
/// - 链级记录只读：它不决定编排下一步，也不决定收场分叉。
///
/// 负控：把 Gate 的 authorizer 改成恒 true → 第一条拒绝用例红；
/// 把编排的 RecordAsync 调用去掉 → P03 用例红。
/// </summary>
public sealed class FlowAuditAndSettlementGateTests
{
    private const string FlowId = "hr.department.provision";
    private const string ChainId = "chain-1";

    [Fact]
    public async Task P03_1_编排终态落链级记录且能按请求号反查()
    {
        var audit = new InMemoryFlowAuditStore();
        var submitter = new SucceedingSubmitter();
        var orchestrator = new ActionOrchestrator(submitter, audit);
        var flow = new ActionFlow(FlowId,
        [
            new FlowStep("hr.dept.create", _ => Json("""{"name":"研发"}""")),
            new FlowStep("buy.order.create", _ => Json("""{"ref":"PO-1"}""")),
        ]);

        var result = await orchestrator.SubmitAsync(flow, "wang", ChainId, i => $"flow-req-{i}", default);

        Assert.Equal(FlowStates.Completed, result.State);
        var recorded = await audit.LoadAsync(ChainId, default);
        Assert.NotNull(recorded);
        Assert.Equal(ChainId, recorded!.ChainId);
        Assert.Equal(FlowId, recorded.FlowId);
        Assert.Equal(2, recorded.Steps.Count);
        Assert.Equal("flow-req-0", recorded.Steps[0].RequestId);
        Assert.Equal("hr.dept.create", recorded.Steps[0].ActionKey);

        var found = await audit.FindByRequestIdAsync("flow-req-1", default);
        Assert.NotNull(found);
        Assert.Equal(ChainId, found!.ChainId);
        Assert.Equal(FlowId, found.FlowId);
        Assert.Equal(1, found.Steps[1].Index);
        Assert.Null(await audit.FindByRequestIdAsync("not-a-step", default));
    }

    [Fact]
    public async Task P01_1_无权限主体发起收场时拒绝且零动作提交()
    {
        var (gate, submitter) = BuildGate(authorizer: (subject, _) => subject == "owner");

        var result = await gate.SettleAsync(ChainId, "stranger", kind => $"settle-{kind}", default);

        Assert.Equal(FlowSettlementGate.Forbidden, result.RejectionCode);
        Assert.Null(result.Settled);
        Assert.Empty(submitter.Submissions);
    }

    [Fact]
    public async Task P01_2_有权限主体发起收场时抵消作为独立动作提交()
    {
        var (gate, submitter) = BuildGate(authorizer: (subject, _) => subject == "owner");

        var result = await gate.SettleAsync(ChainId, "owner", kind => $"settle-{kind}", default);

        Assert.Null(result.RejectionCode);
        Assert.NotNull(result.Settled);
        Assert.Equal(SettlementDecisions.Compensate, result.Settled!.Decision);

        // 已完成清单只有第一步；停止步单独一格。把停止步也算进「已完成」，
        // 补偿就会多抵消一步——所以这两行必须分开断言，不能只数总数。
        Assert.Single(result.Settled.Completed);
        Assert.Equal(0, result.Settled.Completed[0].Index);
        Assert.Equal(1, result.Settled.Stopped!.Index);

        var compensation = Assert.Single(submitter.Submissions);
        Assert.Equal("hr.dept.archive", compensation.ActionKey);
        Assert.Equal(ActionStatuses.Pending, compensation.Result.Status);
    }

    [Fact]
    public async Task P01_3_重复发起同号收场只产生一条补偿动作()
    {
        var (gate, submitter) = BuildGate(authorizer: (subject, _) => subject == "owner");

        await gate.SettleAsync(ChainId, "owner", kind => "settle-compensate", default);
        await gate.SettleAsync(ChainId, "owner", kind => "settle-compensate", default);

        // 捕获面按请求号模拟动作闸的幂等：第二次同号只回放既有终态，不新增动作。
        Assert.Single(submitter.Submissions);
    }

    /// <summary>
    /// 链级记录的参数栏：没有参数时落空对象，有参数时落原文。
    ///
    /// 为什么不是文案问题：收场要从这一栏重建查证请求。写成空串，重建时解析失败；
    /// 写成原样，空参数那一步会在取原文时抛异常。两条分支各是一条真实路径。
    /// 会红：把三元表达式固定成任一侧。
    /// </summary>
    [Fact]
    public async Task P03_2_链级记录里空参数落空对象_有参数落原文()
    {
        var audit = new InMemoryFlowAuditStore();
        var orchestrator = new ActionOrchestrator(new SucceedingSubmitter(), audit);
        var flow = new ActionFlow(FlowId,
        [
            new FlowStep("hr.dept.create", _ => default),                    // ValueKind == Undefined
            new FlowStep("buy.order.create", _ => Json("""{"ref":"PO-1"}""")),
        ]);

        await orchestrator.SubmitAsync(flow, "wang", ChainId, i => $"flow-req-{i}", default);

        var recorded = await audit.LoadAsync(ChainId, default);
        Assert.NotNull(recorded);
        Assert.Equal("{}", recorded!.Steps[0].ArgumentsJson);
        Assert.Equal("""{"ref":"PO-1"}""", recorded.Steps[1].ArgumentsJson);
    }

    /// <summary>
    /// 停止步之后还有记录：顺序不可信，不猜哪一步才是真正的停止点，拒绝收场。
    ///
    /// 会红：去掉 Reconstruct 里那句 <c>outcomes.Any(o => o.Index &gt; stop.Index)</c>——
    /// 它会按「最后一条非成功记录」去收场，而真正的停止点可能在前一条。
    /// </summary>
    [Fact]
    public async Task P01_4_停止步之后还有记录时拒绝收场()
    {
        var (gate, submitter) = BuildGate(
            authorizer: (_, _) => true,
            steps:
            [
                new FlowAuditStep(0, "hr.dept.create", "chain-0", ActionStatuses.Succeeded, "42",
                    """{"name":"研发"}"""),
                new FlowAuditStep(1, "buy.order.create", "chain-1", ActionStatuses.Failed, null,
                    """{"ref":"PO-1"}"""),
                new FlowAuditStep(2, "hr.dept.create", "chain-2", ActionStatuses.Succeeded, "43",
                    """{"name":"运维"}"""),
            ]);

        var result = await gate.SettleAsync(ChainId, "owner", kind => $"settle-{kind}", default);

        Assert.Equal(FlowSettlementGate.FlowNotFound, result.RejectionCode);
        Assert.Null(result.Settled);
        Assert.Empty(submitter.Submissions);
    }

    /// <summary>
    /// 收场决定写进链级记录，但只是审计事实：同一条链只认第一次，之后不再覆盖。
    /// 会红：把 RecordSettlementAsync 里的「已收场」判断去掉——第二次会改写决定。
    /// </summary>
    [Fact]
    public async Task P01_5_收场决定只写第一次且不覆盖()
    {
        var audit = new InMemoryFlowAuditStore();
        var submitter = new CapturingSubmitter();
        var gate = BuildGateWith(audit, submitter, authorizer: (_, _) => true);

        await gate.SettleAsync(ChainId, "owner", kind => $"settle-{kind}", default);

        var recorded = await audit.LoadAsync(ChainId, default);
        Assert.Equal(SettlementDecisions.Compensate, recorded!.SettlementDecision);

        // 首次写入必须返回 true——调用方靠这个返回值判断「这次是不是我写的」。
        var fresh = new InMemoryFlowAuditStore();
        await fresh.SaveAsync(recorded with { SettlementDecision = null }, default);
        Assert.True(await fresh.RecordSettlementAsync(ChainId, SettlementDecisions.None, default));
        Assert.False(await audit.RecordSettlementAsync(ChainId, SettlementDecisions.Hold, default));
        Assert.False(await audit.RecordSettlementAsync("no-such-flow", SettlementDecisions.Hold, default));

        var after = await audit.LoadAsync(ChainId, default);
        Assert.Equal(SettlementDecisions.Compensate, after!.SettlementDecision);
    }

    /// <summary>
    /// 没有注入鉴权规则时默认放行（宿主可注入更细的规则，但「不注入」不等于「一律拒绝」）。
    /// 会红：把 <c>authorizer?.Invoke(...) ?? true</c> 的默认值改成 false。
    /// </summary>
    [Fact]
    public async Task P01_6_没有鉴权规则时默认放行()
    {
        var (gate, submitter) = BuildGate(authorizer: null);

        var result = await gate.SettleAsync(ChainId, "anyone", kind => $"settle-{kind}", default);

        Assert.Null(result.RejectionCode);
        Assert.NotNull(result.Settled);
        Assert.Single(submitter.Submissions);
    }

    /// <summary>
    /// 收场是外部动作的入口，参数为空必须当场抛，而不是走到一半再空引用。
    /// 会红：删掉两行 ArgumentException 守卫。
    /// </summary>
    [Fact]
    public async Task P01_7_流程号或主体为空时当场拒绝()
    {
        var (gate, submitter) = BuildGate(authorizer: (_, _) => true);

        await Assert.ThrowsAsync<ArgumentException>(
            () => gate.SettleAsync("", "owner", k => k, default).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(
            () => gate.SettleAsync(ChainId, "  ", k => k, default).AsTask());

        Assert.Empty(submitter.Submissions);
    }

    /// <summary>
    /// 链级记录不存在 / 流程定义不存在：都是「无从收场」，同一个码，零提交。
    /// </summary>
    [Fact]
    public async Task P01_8_记录或定义不存在时拒绝收场()
    {
        // 记录不存在：门面拿到的是一条空链。
        var audit = new InMemoryFlowAuditStore();
        var submitter = new CapturingSubmitter();
        var missingRecord = BuildGateWith(audit, submitter, authorizer: (_, _) => true);

        var noRecord = await missingRecord.SettleAsync("flow.absent", "owner", k => k, default);
        Assert.Equal(FlowSettlementGate.FlowNotFound, noRecord.RejectionCode);

        // 记录在、定义不在：组合根找不到这条流程。
        var (missingFlow, submitter2) = BuildGate(
            authorizer: (_, _) => true,
            flowFor: (_, _) => throw new KeyNotFoundException("flow"));

        var noFlow = await missingFlow.SettleAsync(ChainId, "owner", k => k, default);
        Assert.Equal(FlowSettlementGate.FlowNotFound, noFlow.RejectionCode);
        Assert.Empty(submitter.Submissions);
        Assert.Empty(submitter2.Submissions);
    }

    /// <summary>
    /// 一条全部成功的链：没有停止步，收场结论是「无需收场」，把每一步现状交回。
    /// 会红：Reconstruct 里把 <c>stop is null</c> 那一侧写死成 Where 分支——停止步为空时取
    /// <c>stop.Index</c> 会抛空引用，这条用例直接红。
    /// </summary>
    [Fact]
    public async Task P01_9_全部成功的链收场返回无需收场()
    {
        var audit = new InMemoryFlowAuditStore();
        var gate = BuildGateWith(audit, new CapturingSubmitter(), authorizer: (_, _) => true,
            state: FlowStates.Completed,
            steps:
            [
                new FlowAuditStep(0, "hr.dept.create", "chain-0", ActionStatuses.Succeeded, "42",
                    """{"name":"研发"}"""),
                new FlowAuditStep(1, "buy.order.create", "chain-1", ActionStatuses.Succeeded, "43",
                    """{"ref":"PO-1"}"""),
            ]);

        var result = await gate.SettleAsync(ChainId, "owner", kind => $"settle-{kind}", default);

        Assert.Null(result.RejectionCode);
        Assert.NotNull(result.Settled);
        Assert.Equal(SettlementDecisions.None, result.Settled!.Decision);
        Assert.Null(result.Settled.Stopped);
        Assert.Equal(2, result.Settled.Completed.Count);
    }

    /// <summary>
    /// 停在等审批的链发起收场，结论是 wait_approval（外部零调用、无需补偿）：
    /// 这不是收场决定，不能写进只认第一次的 SettlementDecision——批准后链会续跑并完成，
    /// 写进去会让页面一直显示「收场决定 wait_approval」。
    /// 负控：去掉 Gate 里对 WaitApproval 的跳过，断言 SettlementDecision 为 null 失败。
    /// </summary>
    [Fact]
    public async Task P01_10_等审批不是收场决定_不写入链级记录()
    {
        var audit = new InMemoryFlowAuditStore();
        var submitter = new CapturingSubmitter();
        var gate = BuildGateWith(audit, submitter, authorizer: (_, _) => true,
            state: FlowStates.Suspended,
            steps:
            [
                new FlowAuditStep(0, "hr.dept.create", "chain-0", ActionStatuses.Succeeded, "42",
                    """{"name":"研发"}"""),
                new FlowAuditStep(1, "buy.order.create", "chain-1", ActionStatuses.Pending, null,
                    """{"ref":"PO-1"}"""),
            ]);

        var result = await gate.SettleAsync(ChainId, "owner", kind => $"settle-{kind}", default);

        Assert.Null(result.RejectionCode);
        Assert.Equal(SettlementDecisions.WaitApproval, result.Settled!.Decision);
        Assert.Empty(submitter.Submissions);
        var recorded = await audit.LoadAsync(ChainId, default);
        Assert.Null(recorded!.SettlementDecision);
    }

    private static FlowSettlementGate BuildGateWith(
        InMemoryFlowAuditStore audit,
        IActionRunSubmitter submitter,
        Func<string, FlowAuditRecord, bool>? authorizer,
        string flowId = FlowId,
        IReadOnlyList<FlowAuditStep>? steps = null,
        string state = FlowStates.Failed)
    {
        steps ??=
        [
            new FlowAuditStep(0, "hr.dept.create", "chain-0", ActionStatuses.Succeeded, "42",
                """{"name":"研发"}"""),
            new FlowAuditStep(1, "buy.order.create", "chain-1", ActionStatuses.Failed, null,
                """{"ref":"PO-1"}"""),
        ];
        audit.SaveAsync(new FlowAuditRecord(ChainId, flowId, state, steps, null, "2026-12-09T00:00:00Z"),
            default).GetAwaiter().GetResult();

        var service = new FlowSettlementService(submitter, new EmptyResolver());
        var flow = new ActionFlow(flowId,
        [
            new FlowStep("hr.dept.create", _ => Json("""{"name":"研发"}""")),
            new FlowStep("buy.order.create", _ => Json("""{"ref":"PO-1"}""")),
        ],
        new FlowCompensation("hr.dept.archive",
            completed => Json($$"""{"department_id":{{completed[0].Result.ExternalId}}}""")));
        return new FlowSettlementGate(audit, service, (_, id) =>
            string.Equals(id, flowId, StringComparison.Ordinal) ? flow : throw new KeyNotFoundException(id),
            authorizer);
    }

    private static (FlowSettlementGate Gate, CapturingSubmitter Submitter) BuildGate(
        Func<string, FlowAuditRecord, bool>? authorizer = null,
        IReadOnlyList<FlowAuditStep>? steps = null,
        Func<string, string, ActionFlow>? flowFor = null,
        string flowId = FlowId)
    {
        var audit = new InMemoryFlowAuditStore();
        steps ??=
        [
            new FlowAuditStep(0, "hr.dept.create", "chain-0", ActionStatuses.Succeeded, "42",
                """{"name":"研发"}"""),
            new FlowAuditStep(1, "buy.order.create", "chain-1", ActionStatuses.Failed, null,
                """{"ref":"PO-1"}"""),
        ];
        audit.SaveAsync(new FlowAuditRecord(ChainId, flowId, FlowStates.Failed, steps, null, "2026-12-09T00:00:00Z"),
            default).GetAwaiter().GetResult();

        var submitter = new CapturingSubmitter();
        var service = new FlowSettlementService(submitter, new EmptyResolver());
        var flow = new ActionFlow(flowId,
        [
            new FlowStep("hr.dept.create", _ => Json("""{"name":"研发"}""")),
            new FlowStep("buy.order.create", _ => Json("""{"ref":"PO-1"}""")),
        ],
        new FlowCompensation("hr.dept.archive",
            completed => Json($$"""{"department_id":{{completed[0].Result.ExternalId}}}""")));
        var gate = new FlowSettlementGate(audit, service, flowFor ?? ((_, id) =>
            string.Equals(id, flowId, StringComparison.Ordinal) ? flow : throw new KeyNotFoundException(id)),
            authorizer);
        return (gate, submitter);
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private sealed class EmptyResolver : IActionSetResolver
    {
        public IReadOnlyList<IActionSet> Sets => [];
        public IActionSet? Resolve(string actionKey) => null;
    }

    private sealed class SucceedingSubmitter : IActionRunSubmitter
    {
        public ValueTask<ActionResult> SubmitDeferredAsync(ActionRequest request, CancellationToken ct)
        {
            var result = new ActionResult(request.RequestId, ActionStatuses.Succeeded, "ok", "ext-1", null,
                Json("{}"));
            return ValueTask.FromResult(result);
        }
    }

    private sealed class CapturingSubmitter : IActionRunSubmitter
    {
        private readonly Dictionary<string, ActionResult> _byId = new(StringComparer.Ordinal);

        public List<(string ActionKey, ActionResult Result)> Submissions { get; } = [];

        public ValueTask<ActionResult> SubmitDeferredAsync(ActionRequest request, CancellationToken ct)
        {
            if (_byId.TryGetValue(request.RequestId, out var existing))
                return ValueTask.FromResult(existing);
            var result = new ActionResult(request.RequestId, ActionStatuses.Pending, "pending", null, null,
                Json("{}"));
            _byId[request.RequestId] = result;
            Submissions.Add((request.ActionKey, result));
            return ValueTask.FromResult(result);
        }
    }
}
