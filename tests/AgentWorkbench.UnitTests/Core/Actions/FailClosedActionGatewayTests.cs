using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Actions;

/// <summary>
/// FailClosedActionGateway：五道校验（Schema → Permission → BusinessRule → Policy → Audit）严格按序、逐道落痕。
/// </summary>
/// <remarks>
/// 本文件补的是「每一道都要在审计里说得清」这一格：阶段、结论（allow / deny / written）与理由
/// 三个字段都不许留空。2026-11-26 第二轮变异测试里有四个字符串变异存活，都属于这一类——
/// 把 <c>"deny"</c> 或理由串换成 <c>""</c> 之后，判定结果照旧（还是 Rejected），
/// 但事后复核只能看到一条「没有结论」的空轨迹，等于审计五字段里的「依据哪条规则」丢了。
/// 分数低只是症状，这里是补真判据。
/// </remarks>
public sealed class FailClosedActionGatewayTests
{
    // 负控：把 SubmitAsync 里规格缺失那条轨迹的 outcome 从 "deny" 改成 "" → 本条红。
    [Fact]
    public async Task 规格未注册时审计记为拒绝并带上拒绝码()
    {
        var trace = new InMemoryTraceStore();
        var gateway = Build(trace, spec: null);

        var result = await gateway.SubmitAsync(Request(), default);

        Assert.Equal(ActionRejectionCodes.SpecNotFound, result.Code);
        var only = Assert.Single(trace.Events);
        Assert.Equal(AuditStages.Schema, only.Stage);
        Assert.Equal("deny", only.Outcome);
        Assert.Equal(ActionRejectionCodes.SpecNotFound, only.Result);
    }

    /// <summary>
    /// 业务规则那道拒绝时，理由必须落到轨迹的「结论」字段里，而且要能看出是「没注册规则」而不是别的。
    /// 理由是拒绝的唯一归因，空字符串等于事后无法解释为什么被挡。
    /// </summary>
    // 负控：把 DenyAllBusinessRule 的 reason 改成 "" → 本条红（Result 为空）。
    [Fact]
    public async Task 业务规则拒绝时理由落进审计轨迹()
    {
        var trace = new InMemoryTraceStore();
        var gateway = Build(trace, Spec(), new DenyAllBusinessRule());

        var result = await gateway.SubmitAsync(Request(), default);

        Assert.Equal(ActionRejectionCodes.BusinessRuleDenied, result.Code);
        var ruleEvent = Assert.Single(
            trace.Events.Where(e => string.Equals(e.Stage, AuditStages.BusinessRule, StringComparison.Ordinal)));
        Assert.Equal("deny", ruleEvent.Outcome);
        Assert.Contains("fail-closed", ruleEvent.Result);
    }

    /// <summary>五道全过：五条轨迹按序落痕，最后一格自己也要写成功，否则整单不算通过。
    /// 本用例的规格未声明制度依据，制度闸留 skip 轨迹——审计必须能区分「查过」与「不需要」。</summary>
    // 负控：把 Audit 那道的结果串改成 "" → 本条红（第五条轨迹结论为空）。
    [Fact]
    public async Task 五道全过时五条轨迹按序齐全且结论非空()
    {
        var trace = new InMemoryTraceStore();
        var gateway = Build(trace, Spec());

        var result = await gateway.SubmitAsync(Request(), default);

        Assert.Equal(ActionStatuses.Validated, result.Status);
        Assert.Equal(
            [AuditStages.Schema, AuditStages.Permission, AuditStages.BusinessRule, AuditStages.Policy, AuditStages.Audit],
            trace.Events.Select(e => e.Stage).ToArray());
        Assert.Equal(["allow", "allow", "allow", "skip", "written"], trace.Events.Select(e => e.Outcome).ToArray());
        Assert.All(trace.Events, e => Assert.False(string.IsNullOrWhiteSpace(e.Result)));
    }

    /// <param name="spec">动作规格；传 null 表示清单里没有这个动作（规格未注册）。</param>
    private static FailClosedActionGateway Build(ITraceSink trace, ActionSpec? spec, IBusinessRule? rule = null)
        => new(new SingleSpecRegistry(spec), new AllowSchema(), new AllowPermission(), rule ?? new AllowRule(), trace);

    private static ActionSpec Spec()
        => new("test.submit", "test.schema", true, ActionPrimitives.Submit)
        {
            DisplayName = "测试提交动作",
            Description = "测试用动作规格，仅用于验证网关逐道落痕。",
            RiskLevel = RiskLevels.High,
            RequiresApproval = true,
            Version = "1",
            InputSchemaJson = "{}",
        };

    private static ActionRequest Request()
    {
        using var doc = JsonDocument.Parse("""{"document_id":"PO-2026-1108","amount":48000}""");
        return new ActionRequest("req-1", "wang", "test.submit", doc.RootElement.Clone(), "req-1");
    }

    private sealed class SingleSpecRegistry(ActionSpec? spec) : IActionSpecRegistry
    {
        public ValueTask<ActionSpec?> FindAsync(string actionKey, CancellationToken ct)
            => ValueTask.FromResult(spec);

        public ValueTask<IReadOnlyList<ActionSpec>> ListAsync(CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<ActionSpec>>(spec is null ? [] : [spec]);
    }

    private sealed class AllowSchema : ISchemaValidator
    {
        public ValueTask<SchemaDecision> ValidateAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
            => ValueTask.FromResult(new SchemaDecision(true, "stub allow"));
    }

    private sealed class AllowPermission : IPermissionQuery
    {
        public ValueTask<PermissionDecision> QueryAsync(PermissionQuery query, CancellationToken ct)
            => ValueTask.FromResult(new PermissionDecision(true, "stub allow"));
    }

    private sealed class AllowRule : IBusinessRule
    {
        public ValueTask<RuleDecision> EvaluateAsync(ActionRequest request, CancellationToken ct)
            => ValueTask.FromResult(new RuleDecision(true, "stub allow", null));
    }
}
