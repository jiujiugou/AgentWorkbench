namespace AgentWorkbench.UnitTests.Core.Actions;

using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Ports;
using Xunit;
using AgentWorkbench.TestKit;

/// <summary>
/// 声明式读口的门禁：动作自己声明的「回查口」与「前像读口」，必须在本域解析到
/// 一个<b>只读</b>动作；否则不查、不写，直接落托管或拒绝。
///
/// <para>
/// 为什么要这组用例：动作级回查（§4.2）与前像（§4.3）的判定是三个条件的组合——
/// 「找不到 / 有副作用 / 不是 Query 原语」。既有用例只钉住「找不到」与「正常」两态，
/// 于是把 <c>||</c> 改成 <c>&amp;&amp;</c> 也没有任何测试变红。而那正是最坏的一种配置错：
/// 域把一次<b>写</b>声明成读口，底座照着做就等于在不确定处再造一次副作用。
/// </para>
///
/// <para>
/// 负控（改哪里会红）：把 <c>ResolveQuerySpecAsync</c> 里的 <c>declared.SideEffecting</c>
/// 拿掉 → R1 红；把 <c>Primitive != Query</c> 拿掉 → R3 红；
/// 把 <c>ReadBeforeImageAsync</c> 的两处判断改成恒 false → R4/R5 红。
/// </para>
/// </summary>
public sealed class DeclaredReadPortGateTests
{
    private const string WriteKey = "gate.order.validate";
    private const string CancelKey = "gate.order.cancel";
    private const string QueryKey = "gate.order.query";
    private const string ReadOnlySubmitKey = "gate.order.readonly-submit";
    private const string GhostQueryKey = "gate.order.ghost-query";

    /// <summary>
    /// 回查口指向一个有副作用的动作：不许拿它去查。落托管，且一次查证调用都没有。
    /// 会红：删掉 ResolveQuerySpecAsync 的 SideEffecting 判断——那一次写会被执行。
    /// </summary>
    [Fact]
    public async Task R1_回查声明指向有副作用的动作时落托管且不拿写动作查证()
    {
        var write = Spec(WriteKey, sideEffecting: true, ActionPrimitives.Submit,
            queryKey: CancelKey, beforeImageAbsent: true);
        var cancel = Spec(CancelKey, sideEffecting: true, ActionPrimitives.Cancel);
        var (service, _, executor) = Build(write, cancel);
        executor.WriteResultOverride = ActionResults.Fail("x", "timeout") with
        {
            Status = ActionStatuses.Timeout,
        };

        var result = await service.RunAsync(Request(), default);

        Assert.Equal(ActionStatuses.Escrowed, result.Status);
        Assert.Equal(ActionRejectionCodes.VerificationUnavailable, result.Code);
        Assert.Equal(0, executor.QueryCallCount);   // 没有拿写动作当读口
        Assert.Equal(1, executor.WriteCallCount);   // 写只发生过一次，没有重放
    }

    /// <summary>
    /// 回查口声明的键在本域找不到：配置错，落托管，不悄悄回落到域级默认去问另一张单。
    /// 会红：把 null 分支改成「回落 set.QuerySpec」——查证会打到域级读口上。
    /// </summary>
    [Fact]
    public async Task R2_回查声明的键不在本域时落托管且不回落域级默认()
    {
        var write = Spec(WriteKey, sideEffecting: true, ActionPrimitives.Submit,
            queryKey: "gate.order.absent", beforeImageAbsent: true);
        var (service, _, executor) = Build(write, Spec(QueryKey, false, ActionPrimitives.Query));
        executor.WriteResultOverride = ActionResults.Fail("x", "timeout") with
        {
            Status = ActionStatuses.Timeout,
        };

        var result = await service.RunAsync(Request(), default);

        Assert.Equal(ActionStatuses.Escrowed, result.Status);
        Assert.Equal(0, executor.QueryCallCount);
    }

    /// <summary>
    /// 回查口指向的键存在、也没副作用，但原语不是 Query（例如一个只读的 Submit 预览）：
    /// 仍然不许当读口。判据是「声明的是只读查询」，不是「看起来没写库」。
    /// 会红：删掉 Primitive != Query 那一段。
    /// </summary>
    [Fact]
    public async Task R3_回查声明指向非Query原语时落托管()
    {
        var write = Spec(WriteKey, sideEffecting: true, ActionPrimitives.Submit,
            queryKey: ReadOnlySubmitKey, beforeImageAbsent: true);
        var preview = Spec(ReadOnlySubmitKey, sideEffecting: false, ActionPrimitives.Submit);
        var (service, _, executor) = Build(write, preview);
        executor.WriteResultOverride = ActionResults.Fail("x", "timeout") with
        {
            Status = ActionStatuses.Timeout,
        };

        var result = await service.RunAsync(Request(), default);

        Assert.Equal(ActionStatuses.Escrowed, result.Status);
        Assert.Equal(0, executor.QueryCallCount);
    }

    /// <summary>
    /// 前像读口指向有副作用的动作：读不到前像就不写。零外部写是唯一可观察证据。
    /// 会红：删掉 ReadBeforeImageAsync 的 SideEffecting 判断——那次写会照发。
    /// </summary>
    [Fact]
    public async Task R4_前像读口指向有副作用的动作时拒绝且零外部写()
    {
        var write = Spec(WriteKey, sideEffecting: true, ActionPrimitives.Submit,
            beforeImageKey: CancelKey);
        var cancel = Spec(CancelKey, sideEffecting: true, ActionPrimitives.Cancel);
        var (service, _, executor) = Build(write, cancel);

        var result = await service.RunAsync(Request(), default);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ActionRejectionCodes.BeforeImageUnavailable, result.Code);
        Assert.Equal(0, executor.WriteCallCount);
        Assert.Equal(0, executor.QueryCallCount);
        Assert.Null(result.BeforeImage);
    }

    /// <summary>
    /// 前像读口存在、无副作用、但原语不是 Query：同样拒绝。
    /// 会红：只删 Primitive 判断而保留 SideEffecting 判断 → 这条变绿。
    /// </summary>
    [Fact]
    public async Task R5_前像读口指向非Query原语时拒绝()
    {
        var write = Spec(WriteKey, sideEffecting: true, ActionPrimitives.Submit,
            beforeImageKey: ReadOnlySubmitKey);
        var preview = Spec(ReadOnlySubmitKey, sideEffecting: false, ActionPrimitives.Submit);
        var (service, _, executor) = Build(write, preview);

        var result = await service.RunAsync(Request(), default);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ActionRejectionCodes.BeforeImageUnavailable, result.Code);
        Assert.Equal(0, executor.WriteCallCount);
    }

    /// <summary>
    /// 声明的读口「原语是 Query，但自己承认有副作用」：仍然不许当读口。
    ///
    /// <para>
    /// 这条针对的是两个判断的独立性。<c>Primitive</c> 与 <c>SideEffecting</c> 是两列，
    /// 只按原语判断会漏掉「查询里有写」（计配额、登记访问记录这类）。没有这条用例，
    /// 删掉 <c>SideEffecting</c> 判断也没有任何测试变红——因为另一条(非 Query 原语)会兜住。
    /// </para>
    ///
    /// 会红：把 <c>declared.SideEffecting</c> 从 <c>ReadBeforeImageAsync</c> 拿掉。
    /// </summary>
    [Fact]
    public async Task R6_前像读口原语是Query但声明有副作用时拒绝()
    {
        var write = Spec(WriteKey, sideEffecting: true, ActionPrimitives.Submit,
            beforeImageKey: GhostQueryKey);
        var ghost = Spec(GhostQueryKey, sideEffecting: true, ActionPrimitives.Query);
        var (service, _, executor) = Build(write, ghost);

        var result = await service.RunAsync(Request(), default);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ActionRejectionCodes.BeforeImageUnavailable, result.Code);
        Assert.Equal(0, executor.QueryCallCount);
        Assert.Equal(0, executor.WriteCallCount);
    }

    /// <summary>
    /// 同一件事在回查口那一侧：原语是 Query、但声明有副作用 → 不许拿它查证，落托管。
    /// 会红：把 <c>ResolveQuerySpecAsync</c> 的 <c>declared.SideEffecting</c> 拿掉。
    /// </summary>
    [Fact]
    public async Task R7_回查口原语是Query但声明有副作用时落托管()
    {
        var write = Spec(WriteKey, sideEffecting: true, ActionPrimitives.Submit,
            queryKey: GhostQueryKey, beforeImageAbsent: true);
        var ghost = Spec(GhostQueryKey, sideEffecting: true, ActionPrimitives.Query);
        var (service, _, executor) = Build(write, ghost);
        executor.WriteResultOverride = ActionResults.Fail("x", "timeout") with
        {
            Status = ActionStatuses.Timeout,
        };

        var result = await service.RunAsync(Request(), default);

        Assert.Equal(ActionStatuses.Escrowed, result.Status);
        Assert.Equal(0, executor.QueryCallCount);
    }

    // ---------- 装置 ----------

    private static (ActionRunService Service, TestActionSet Set, CountingExecutor Executor) Build(
        ActionSpec write, params ActionSpec[] catalog)
    {
        var set = new TestActionSet();
        set.Registry.ByKey[write.ActionKey] = write;
        foreach (var spec in catalog)
            set.Registry.ByKey[spec.ActionKey] = spec;
        var (service, _, _) = TestHarness.Create(set);
        return (service, set, set.ExecutorStub);
    }

    private static ActionSpec Spec(
        string key,
        bool sideEffecting,
        string primitive,
        string? queryKey = null,
        string? beforeImageKey = null,
        bool beforeImageAbsent = false)
        => new(key, $"{key}.schema", sideEffecting, primitive)
        {
            DisplayName = key,
            Description = key,
            RiskLevel = RiskLevels.Low,
            RequiresApproval = false,
            Version = "1",
            InputSchemaJson = "{}",
            QueryKey = queryKey,
            BeforeImageQueryKey = beforeImageKey,
            BeforeImageAbsent = beforeImageAbsent,
        };

    private static ActionRequest Request()
    {
        using var doc = JsonDocument.Parse("""{"order_id":1}""");
        return new ActionRequest("gate-read-port-1", "wang", WriteKey, doc.RootElement.Clone(),
            "gate-read-port-1");
    }
}
