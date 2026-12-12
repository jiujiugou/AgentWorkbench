namespace AgentWorkbench.UnitTests.Host.Action;

using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Ports;
using AgentWorkbench.Tools.Builtin;
using AgentWorkbench.Webapi.Action;
using Microsoft.Extensions.AI;
using Xunit;
using AgentWorkbench.TestKit;

/// <summary>
/// 多域混装判据：一个动作从解析域到执行，六段必须落在同一个域上。
///
/// 为什么这组测试必须存在：单域时「域被绑了七次」永远等于一次，所有单域测试都看不见问题。
/// 只有两个域同时装着，才能证伪「构造时固定一个域」这种写法——
/// 那种写法下第二个域的请求会在第一个域的清单里查不到，连第一道闸都进不去。
///
/// 每条用例都指向一个会红的具体改法，见各用例注释。
/// </summary>
public sealed class MultiDomainRoutingTests
{
    /// <summary>
    /// 装配期冲突必须当场失败。
    /// 会红：把 <see cref="ActionSetRegistry"/> 里的 throw 改成「后到覆盖」——
    /// 断言不到异常，且实际生效的域取决于列表顺序。
    /// </summary>
    [Fact]
    public void 两个域声明同一个动作键时装配失败_并点名两方()
    {
        var a = new TestDomain("A", "same.submit", "a.query");
        var b = new TestDomain("B", "same.submit", "b.query");

        var ex = Assert.Throws<InvalidOperationException>(() => new ActionSetRegistry([a, b]));

        Assert.Contains("same.submit", ex.Message, StringComparison.Ordinal);
        Assert.Contains("A", ex.Message, StringComparison.Ordinal);
        Assert.Contains("B", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// 没有任何域声明的动作键：拒绝码是 unknown_action，且五道闸与执行体零调用。
    /// 会红：把 Resolve 的 null 改成「回退到第一个域」——
    /// 那样拒绝码会变成 spec_not_found，且第一道闸的 CallCount 变成 1。
    /// </summary>
    [Fact]
    public async Task 未知动作键在进入任何闸之前被拒绝_零外部调用()
    {
        var a = new TestDomain("A", "a.submit", "a.query");
        var b = new TestDomain("B", "b.submit", "b.query");
        var (service, _) = NewService(a, b);

        var result = await service.SubmitDeferredAsync(Req("nope.submit"), CancellationToken.None);

        Assert.Equal(ActionRejectionCodes.UnknownAction, result.Code);
        Assert.Equal(0, a.Validator.CallCount + b.Validator.CallCount);
        Assert.Equal(0, a.ExecutorStub.CallCount + b.ExecutorStub.CallCount);
    }

    /// <summary>
    /// 两个域各走各的：写动作、五道闸、权限查询都落在各自域上。
    /// 会红：把 ActionRunService 改回构造时 FromActionSet 固定一个域——
    /// 第二个域那条请求会在第一个域的清单里查不到，状态变成 Rejected。
    /// </summary>
    [Fact]
    public async Task 两个域的请求各自走各自的五道闸与执行体()
    {
        var a = new TestDomain("A", "a.submit", "a.query");
        var b = new TestDomain("B", "b.submit", "b.query");
        var (service, _) = NewService(a, b);

        var ra = await service.SubmitDeferredAsync(Req("a.submit"), CancellationToken.None);
        var rb = await service.SubmitDeferredAsync(Req("b.submit"), CancellationToken.None);

        Assert.Equal(ActionStatuses.Succeeded, ra.Status);
        Assert.Equal(ActionStatuses.Succeeded, rb.Status);
        Assert.Equal(1, a.ExecutorStub.WriteCallCount);
        Assert.Equal(1, b.ExecutorStub.WriteCallCount);

        // 权限闸收到的动作键必须与各自域一致——这条抓的是「闸判了另一家的事」。
        Assert.Equal("a.submit", a.Pdp.LastQuery?.ActionKey);
        Assert.Equal("b.submit", b.Pdp.LastQuery?.ActionKey);
    }

    /// <summary>
    /// 挂起后恢复：域从待办快照里的 ActionKey 反查，不需要另存域标识。
    /// 会红：把 ApproveAsync 里的 ResolveOnce 去掉、改回用构造时固定域——
    /// 批准 B 的动作会落到 A 的执行体上（b 的 WriteCallCount 停在 0）。
    /// </summary>
    [Fact]
    public async Task 挂起恢复按待办里的动作键找回原域()
    {
        var a = new TestDomain("A", "a.submit", "a.query");
        var b = new TestDomain("B", "b.submit", "b.query", requiresApproval: true);
        var (service, _) = NewService(a, b);

        var pending = await service.SubmitDeferredAsync(Req("b.submit", "req-b"), CancellationToken.None);

        Assert.Equal(ActionStatuses.Pending, pending.Status);
        Assert.Equal(0, b.ExecutorStub.CallCount);   // 挂起期间零外部调用
        Assert.Equal(0, a.ExecutorStub.CallCount);

        var approved = await service.ApproveAsync("req-b", "bob", CancellationToken.None);

        Assert.NotNull(approved);
        Assert.Equal(ActionStatuses.Succeeded, approved!.Status);
        Assert.Equal(1, b.ExecutorStub.WriteCallCount);
        Assert.Equal(0, a.ExecutorStub.CallCount);
    }

    /// <summary>
    /// 能力清单必须汇总全部域，否则模型看不见第二个域的动作。
    /// 会红：把 ProposeActionTool 的清单改回只读 Sets[0]——
    /// 描述里就只剩 a.submit，模型不会想到 b.submit（这正是当初「工具在但没人调」的成因）。
    /// </summary>
    [Fact]
    public void 工具描述汇总所有域的能力()
    {
        var a = new TestDomain("A", "a.submit", "a.query");
        var b = new TestDomain("B", "b.submit", "b.query");
        var (service, registry) = NewService(a, b);
        var tool = new ProposeActionTool(registry, new FixedSubject(), service);

        var function = Assert.IsAssignableFrom<AIFunction>(tool.GetTools()[0]);

        Assert.Contains("a.submit", function.Description, StringComparison.Ordinal);
        Assert.Contains("b.submit", function.Description, StringComparison.Ordinal);
    }

    private static (ActionRunService Service, ActionSetRegistry Registry) NewService(params IActionSet[] sets)
    {
        var registry = new ActionSetRegistry(sets);
        var trace = new InMemoryTraceStore();
        var store = new InMemoryActionRunStore();
        return (new ActionRunService(registry, trace, store, trace), registry);
    }

    private static ActionRequest Req(string actionKey, string? requestId = null)
        => new(
            requestId ?? Guid.NewGuid().ToString("N"),
            "alice",
            actionKey,
            JsonSerializer.SerializeToElement(new { document_id = "X-1" }),
            null);

    private sealed class FixedSubject : IActionSubjectProvider
    {
        public string? CurrentSubject => "alice";
    }

    /// <summary>
    /// 可命名的测试域：名字与动作键都由构造参数决定，两个实例之间没有共享状态。
    /// 各桩都带调用计数，让「打到了别的域」变成可断言的数字，而不是靠观察日志。
    /// </summary>
    private sealed class TestDomain : IActionSet
    {
        public TestDomain(string name, string writeKey, string queryKey, bool requiresApproval = false)
        {
            Name = name;
            WriteSpec = new ActionSpec(writeKey, $"{name}.schema", true, ActionPrimitives.Submit)
            {
                DisplayName = $"{name} 写动作",
                Description = $"{name} 的写动作，仅测试用。",
                RiskLevel = RiskLevels.Low,
                RequiresApproval = requiresApproval,
                Version = "1",
                InputSchemaJson = "{}",
            };
            QuerySpec = new ActionSpec(queryKey, $"{name}.schema", false, ActionPrimitives.Query)
            {
                DisplayName = $"{name} 查动作",
                Description = $"{name} 的查动作，仅测试用。",
                RiskLevel = RiskLevels.Low,
                RequiresApproval = false,
                Version = "1",
                InputSchemaJson = "{}",
            };
            Registry.Spec = WriteSpec;
            // 严格按名匹配：这是让「查不到就有差别」成立的前提，
            // 否则桩恒返回同一个 spec，跨域错配会被掩盖成通过。
            Registry.MatchKey = true;
        }

        public string Name { get; }
        public ActionSpec WriteSpec { get; }
        public ActionSpec QuerySpec { get; }

        public StubSpecRegistry Registry { get; } = new();
        public StubSchemaValidator Validator { get; } = new();
        public StubPermissionQuery Pdp { get; } = new();
        public StubBusinessRule Rule { get; } = new();
        public StubApprovalGate Approval { get; } = new();
        public CountingExecutor ExecutorStub { get; } = new();

        public IActionSpecRegistry Specs => Registry;
        public ISchemaValidator Schema => Validator;
        public IPermissionQuery Permissions => Pdp;
        public IBusinessRule Rules => Rule;
        public IActionExecutor Executor => ExecutorStub;
        public IApprovalGate Approvals => Approval;
    }
}
