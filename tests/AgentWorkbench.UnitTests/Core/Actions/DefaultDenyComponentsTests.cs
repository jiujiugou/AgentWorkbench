using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Actions;

/// <summary>
/// DefaultDenyComponents：零配置组装时使用的「默认全拒绝」组件。
/// </summary>
/// <remarks>
/// 这一组是产品最后一根底线——<b>不注入动作域，系统也必须拒绝</b>。
/// 任何一个 <c>false</c> 被误改成 <c>true</c>，就会变成「零配置放行」，
/// 而这条路径上没有任何业务校验，等于门户大开。
///
/// 2026-11-26 变异测试前，这一格 18 个有效变异只被杀掉 2 个：
/// 三条 <c>DenyAll*</c> 的 <c>false</c> 改成 <c>true</c> 全部存活——没有任何测试在调用它们。
/// 本文件就是补这个洞。
///
/// 仍然存活的三条（<see cref="AnyActionSpecRegistry"/> 的 InputSchemaJson 与两条文案）经负控实测
/// <b>是等价变异</b>：占位规格永远交给 <see cref="DenyAllSchemaValidator"/>，没有任何代码读它自带的
/// schema 或描述，改成空串不产生行为差异。这三条不去凑断言，也不该为了分数把它写成「字符串等于某值」。
/// </remarks>
public sealed class DefaultDenyComponentsTests
{
    // 负控：把 ActionSpec 的 SideEffecting 改 false → 第一条断言红（未注册动作会被当成无副作用，无需幂等键）。
    // 负控：把 RequiresApproval 改 false → 第二条断言红。
    [Fact]
    public async Task 未注册动作的默认规格声明为有副作用且必须审批()
    {
        var spec = await new AnyActionSpecRegistry().FindAsync("whatever", default);

        Assert.NotNull(spec);
        Assert.True(spec.SideEffecting);
        Assert.True(spec.RequiresApproval);
        Assert.Equal(RiskLevels.Critical, spec.RiskLevel);
        Assert.Equal("default", spec.SchemaId);
        Assert.Equal("0", spec.Version);
    }

    // 负控：让 ListAsync 返回一份占位规格 → 本条红（模型会在清单里看到不存在的动作）。
    [Fact]
    public async Task 未注册动作不进入清单()
    {
        var list = await new AnyActionSpecRegistry().ListAsync(default);

        Assert.Empty(list);
    }

    // 负控：把 DenyAllSchemaValidator 的 false 改成 true → 本条红。
    [Fact]
    public async Task 默认校验器一律拒绝()
    {
        var decision = await new DenyAllSchemaValidator().ValidateAsync(
            await SpecAsync(), Request(), default);

        Assert.False(decision.Valid);
        Assert.Contains("fail-closed", decision.Reason);
    }

    // 负控：把 DenyAllPermissionQuery 的 false 改成 true → 本条红。
    [Fact]
    public async Task 默认权限查询一律拒绝()
    {
        var decision = await new DenyAllPermissionQuery().QueryAsync(
            new PermissionQuery("wang", "anything", "anything"), default);

        Assert.False(decision.Allow);
        Assert.Contains("fail-closed", decision.Reason);
    }

    // 负控：把 DenyAllBusinessRule 的 false 改成 true → 本条红。
    [Fact]
    public async Task 默认业务规则一律拒绝()
    {
        var decision = await new DenyAllBusinessRule().EvaluateAsync(Request(), default);

        Assert.False(decision.Allow);
        Assert.Contains("fail-closed", decision.Reason);
        Assert.Null(decision.Evidence);
    }

    // 负控：把 UnavailableTraceSink 的 false 改成 true → 本条红（审计不可用会被当成写成功）。
    [Fact]
    public async Task 轨迹通道不可用时报告写入失败()
    {
        var result = await new UnavailableTraceSink().WriteAsync(Trace(), default);

        Assert.False(result.Written);
        Assert.Contains("fail-closed", result.Reason);
    }

    /// <summary>
    /// 零配置装配（<see cref="FailClosedDefaults.Create"/>）下提交一个动作：
    /// 审计通道默认不可用，判定结果本身写不进去，所以在第一道之前就被拒——归因为审计写失败。
    /// </summary>
    // 负控：把 FailClosedDefaults.Create 的 trace 默认值换成「总是成功」的假通道 → 本条红（会变成 schema_invalid）。
    [Fact]
    public async Task 零配置装配下提交被拒且先被审计通道挡住()
    {
        var result = await FailClosedDefaults.Create().SubmitAsync(Request(), default);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ActionRejectionCodes.AuditWriteFailed, result.Code);
    }

    /// <summary>
    /// 换一个能写成功的轨迹通道后，零配置仍然拒绝——这一次拒的是 Schema 那道，
    /// 说明「零配置全拒」不是靠审计通道缺失蒙出来的，五道校验本身也全是拒绝。
    /// </summary>
    // 负控：把 DenyAllSchemaValidator 的 false 改成 true → 本条红（会一路放行到 validated）。
    [Fact]
    public async Task 零配置装配在审计可用时仍被schema拒绝()
    {
        var result = await FailClosedDefaults.Create(new StubTraceSink()).SubmitAsync(Request(), default);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ActionRejectionCodes.SchemaInvalid, result.Code);
    }

    private static async Task<ActionSpec> SpecAsync()
        => (await new AnyActionSpecRegistry().FindAsync("anything", default))!;

    private static ActionRequest Request()
    {
        using var doc = JsonDocument.Parse("{}");
        return new ActionRequest("r-1", "wang", "anything", doc.RootElement.Clone(), null);
    }

    private static TraceEvent Trace()
        => TraceEvents.Create(Request(), AuditStages.Schema, "deny", null, null, null, null);

    private sealed class StubTraceSink : ITraceSink
    {
        public ValueTask<AuditWriteResult> WriteAsync(TraceEvent trace, CancellationToken ct)
            => ValueTask.FromResult(new AuditWriteResult(true, "ok"));
    }
}
