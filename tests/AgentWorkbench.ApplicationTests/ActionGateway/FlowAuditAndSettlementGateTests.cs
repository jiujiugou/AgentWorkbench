using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.ActionSettlement;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.ApplicationTests.ActionGateway;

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

        var result = await orchestrator.SubmitAsync(flow, "wang", i => $"flow-req-{i}", default);

        Assert.Equal(FlowStates.Completed, result.State);
        var recorded = await audit.LoadAsync(FlowId, default);
        Assert.NotNull(recorded);
        Assert.Equal(2, recorded!.Steps.Count);
        Assert.Equal("flow-req-0", recorded.Steps[0].RequestId);
        Assert.Equal("hr.dept.create", recorded.Steps[0].ActionKey);

        var found = await audit.FindByRequestIdAsync("flow-req-1", default);
        Assert.NotNull(found);
        Assert.Equal(FlowId, found!.FlowId);
        Assert.Equal(1, found.Steps[1].Index);
        Assert.Null(await audit.FindByRequestIdAsync("not-a-step", default));
    }

    [Fact]
    public async Task P01_1_无权限主体发起收场时拒绝且零动作提交()
    {
        var (gate, submitter) = BuildGate(authorizer: (subject, _) => subject == "owner");

        var result = await gate.SettleAsync(FlowId, "stranger", kind => $"settle-{kind}", default);

        Assert.Equal(FlowSettlementGate.Forbidden, result.RejectionCode);
        Assert.Null(result.Settled);
        Assert.Empty(submitter.Submissions);
    }

    [Fact]
    public async Task P01_2_有权限主体发起收场时抵消作为独立动作提交()
    {
        var (gate, submitter) = BuildGate(authorizer: (subject, _) => subject == "owner");

        var result = await gate.SettleAsync(FlowId, "owner", kind => $"settle-{kind}", default);

        Assert.Null(result.RejectionCode);
        Assert.NotNull(result.Settled);
        Assert.Equal(SettlementDecisions.Compensate, result.Settled!.Decision);
        var compensation = Assert.Single(submitter.Submissions);
        Assert.Equal("hr.dept.archive", compensation.ActionKey);
        Assert.Equal(ActionStatuses.Pending, compensation.Result.Status);
    }

    [Fact]
    public async Task P01_3_重复发起同号收场只产生一条补偿动作()
    {
        var (gate, submitter) = BuildGate(authorizer: (subject, _) => subject == "owner");

        await gate.SettleAsync(FlowId, "owner", kind => "settle-compensate", default);
        await gate.SettleAsync(FlowId, "owner", kind => "settle-compensate", default);

        // 捕获面按请求号模拟动作闸的幂等：第二次同号只回放既有终态，不新增动作。
        Assert.Single(submitter.Submissions);
    }

    private static (FlowSettlementGate Gate, CapturingSubmitter Submitter) BuildGate(
        Func<string, FlowAuditRecord, bool> authorizer)
    {
        var audit = new InMemoryFlowAuditStore();
        var steps = new[]
        {
            new FlowAuditStep(0, "hr.dept.create", "chain-0", ActionStatuses.Succeeded, "42",
                """{"name":"研发"}"""),
            new FlowAuditStep(1, "buy.order.create", "chain-1", ActionStatuses.Failed, null,
                """{"ref":"PO-1"}"""),
        };
        audit.SaveAsync(new FlowAuditRecord(FlowId, FlowStates.Failed, steps, null, "2026-12-09T00:00:00Z"),
            default).GetAwaiter().GetResult();

        var submitter = new CapturingSubmitter();
        var service = new FlowSettlementService(submitter, new EmptyResolver());
        var flow = new ActionFlow(FlowId,
        [
            new FlowStep("hr.dept.create", _ => Json("""{"name":"研发"}""")),
            new FlowStep("buy.order.create", _ => Json("""{"ref":"PO-1"}""")),
        ],
        new FlowCompensation("hr.dept.archive",
            completed => Json($$"""{"department_id":{{completed[0].Result.ExternalId}}}""")));
        var gate = new FlowSettlementGate(audit, service, (_, id) =>
            string.Equals(id, FlowId, StringComparison.Ordinal) ? flow : throw new KeyNotFoundException(id),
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
