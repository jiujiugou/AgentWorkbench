using AgentWorkbench.Ports;
using Xunit;
using AgentWorkbench.TestKit;

namespace AgentWorkbench.UnitTests.Core.Actions;

/// <summary>
/// 第五道闸（制度闸）的判据：位置在业务规则之后、审计之前（流程 S06）。
/// 四个出口：answered 放行 / weak 升级人工 / no_basis·unavailable 拒绝 / 未声明跳过。
/// 全部走 <see cref="TestHarness.Create(IActionSet, IPolicyBasisGate?)"/>——
/// 与生产工厂同一份 GateAsync，判据不另起一份。
/// </summary>
public sealed class PolicyGateTests
{
    private static TestActionSet SetWithBasis(bool requiresApproval = false)
    {
        var set = new TestActionSet();
        set.Registry.Spec = new ActionSpec("test.submit", "test.schema", true, ActionPrimitives.Submit)
        {
            DisplayName = "测试提交动作",
            Description = "带制度依据声明的测试规格。",
            RiskLevel = RiskLevels.High,
            RequiresApproval = requiresApproval,
            Version = "1",
            InputSchemaJson = "{}",
            PolicyBasis = new PolicyBasis("提交这张单依据哪条采购审批制度", "测试依据声明"),
        };
        return set;
    }

    private static ActionRequest Submit(string requestId = "req-policy-1")
        => TestRequests.Create(requestId: requestId, actionKey: "test.submit");

    [Fact]
    public async Task P1_未声明依据跳过制度闸且留痕()
    {
        var set = new TestActionSet();
        var policy = new StubPolicyGate();
        var (service, trace, _) = TestHarness.Create(set, policy);

        var result = await service.RunAsync(Submit(), CancellationToken.None);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal(0, policy.CallCount);
        var stage = Assert.Single(await service.AuditTrailAsync("req-policy-1", CancellationToken.None),
            t => t.Stage == AuditStages.Policy);
        Assert.Equal("skip", stage.Outcome);
        Assert.Equal("no basis declared", stage.Result);
    }

    [Fact]
    public async Task P2_有明确依据放行且引用落审计()
    {
        var set = SetWithBasis();
        var policy = new StubPolicyGate { Outcome = PolicyOutcomes.Answered };
        var (service, _, _) = TestHarness.Create(set, policy);

        var result = await service.RunAsync(Submit(), CancellationToken.None);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal(1, policy.CallCount);
        Assert.Equal("提交这张单依据哪条采购审批制度", policy.LastQuery!.Basis.Query);
        var stage = Assert.Single(await service.AuditTrailAsync("req-policy-1", CancellationToken.None),
            t => t.Stage == AuditStages.Policy);
        Assert.Equal("allow", stage.Outcome);
        Assert.Contains("采购管理办法.txt#3", stage.Result);
        Assert.Equal(1, set.ExecutorStub.CallCount);
    }

    [Fact]
    public async Task P3_判定模糊强制升级人工_即使动作免审批()
    {
        // 负控：把网关里 Weak → "escalate" 的映射改回 "allow" → 本条红（直接执行而不是挂起）。
        var set = SetWithBasis(requiresApproval: false);
        var policy = new StubPolicyGate { Outcome = PolicyOutcomes.Weak };
        var (service, _, store) = TestHarness.Create(set, policy);

        var result = await service.SubmitDeferredAsync(Submit(), CancellationToken.None);

        Assert.Equal(ActionStatuses.Pending, result.Status);
        Assert.Equal(0, set.ExecutorStub.CallCount);
        Assert.Equal(1, store.SuspendCount);
    }

    [Fact]
    public async Task P4_库里没有依据拒绝自动执行_执行体零调用()
    {
        var set = SetWithBasis();
        var policy = new StubPolicyGate { Outcome = PolicyOutcomes.NoBasis };
        var (service, _, _) = TestHarness.Create(set, policy);

        var result = await service.RunAsync(Submit(), CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ActionRejectionCodes.PolicyNoBasis, result.Code);
        Assert.Equal(0, set.ExecutorStub.CallCount);
        var stage = Assert.Single(await service.AuditTrailAsync("req-policy-1", CancellationToken.None),
            t => t.Stage == AuditStages.Policy);
        Assert.Equal("deny", stage.Outcome);
        Assert.StartsWith(PolicyOutcomes.NoBasis, stage.Result);
    }

    [Fact]
    public async Task P5_判定基础设施不可用拒绝_不放行()
    {
        // 负控：把网关的 default 分支改成放行 → 本条红（返回 Succeeded 而不是 Rejected）。
        var set = SetWithBasis();
        var policy = new StubPolicyGate { Outcome = PolicyOutcomes.Unavailable };
        var (service, _, _) = TestHarness.Create(set, policy);

        var result = await service.RunAsync(Submit(), CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ActionRejectionCodes.PolicyUnavailable, result.Code);
        Assert.Equal(0, set.ExecutorStub.CallCount);
    }

    [Fact]
    public async Task P6_声明了依据但闸未接线_拒绝而非放行()
    {
        // fail-closed 的关键一条：没接制度闸 ≠ 不需要制度。负控：把网关 _policy is null 分支删掉
        // （视为跳过）→ 本条红（返回 Succeeded）。
        var set = SetWithBasis();
        var (service, trace, _) = TestHarness.Create(set, policyGate: null);

        var result = await service.RunAsync(Submit(), CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ActionRejectionCodes.PolicyUnavailable, result.Code);
        var stage = Assert.Single(await service.AuditTrailAsync("req-policy-1", CancellationToken.None),
            t => t.Stage == AuditStages.Policy);
        Assert.Contains("not wired", stage.Result);
    }

    [Fact]
    public async Task P7_审批在场时判定模糊由人定夺()
    {
        // 挂起时闸判 answered；复查时制度库变了（weak）。人已经在批这一单——
        // 升级的归宿就是他此刻的决定，不再二次升级。no_basis / unavailable 仍会拒绝（P8 验）。
        var set = SetWithBasis(requiresApproval: true);
        var policy = new StubPolicyGate { Outcome = PolicyOutcomes.Answered };
        var (service, _, store) = TestHarness.Create(set, policy);

        var submitted = await service.SubmitDeferredAsync(Submit(), CancellationToken.None);
        Assert.Equal(ActionStatuses.Pending, submitted.Status);

        policy.Outcome = PolicyOutcomes.Weak;
        var approved = await service.ApproveAsync("req-policy-1", "审批人", CancellationToken.None);

        Assert.Equal(ActionStatuses.Succeeded, approved!.Status);
        Assert.Equal(1, set.ExecutorStub.CallCount);
        Assert.Equal(1, store.ResumeCount);
    }

    [Fact]
    public async Task P8_复查时制度改版判无依据_批了也拒绝()
    {
        // 原审批不能沿用：挂起期间库里依据没了，复查拒绝收口，执行体零调用。
        var set = SetWithBasis(requiresApproval: true);
        var policy = new StubPolicyGate { Outcome = PolicyOutcomes.Answered };
        var (service, _, store) = TestHarness.Create(set, policy);

        var submitted = await service.SubmitDeferredAsync(Submit(), CancellationToken.None);
        Assert.Equal(ActionStatuses.Pending, submitted.Status);

        policy.Outcome = PolicyOutcomes.NoBasis;
        var approved = await service.ApproveAsync("req-policy-1", "审批人", CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, approved!.Status);
        Assert.Equal(ActionRejectionCodes.PolicyNoBasis, approved.Code);
        Assert.Equal(0, set.ExecutorStub.CallCount);
        Assert.Equal(1, store.ResumeCount);
    }

    [Fact]
    public async Task P9_同步审批入口同样被制度闸升级()
    {
        // RunAsync 走同步审批门：weak 即使动作免审批也要问人（当场问形态）。
        var set = SetWithBasis(requiresApproval: false);
        var policy = new StubPolicyGate { Outcome = PolicyOutcomes.Weak };
        var (service, _, store) = TestHarness.Create(set, policy);

        var result = await service.RunAsync(Submit(), CancellationToken.None);

        // 同步审批门批了 → 继续；闸的升级体现在挂起记录与审批调用上。
        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal(1, set.Approval.CallCount);
        Assert.Equal(1, store.SuspendCount);
    }
}
