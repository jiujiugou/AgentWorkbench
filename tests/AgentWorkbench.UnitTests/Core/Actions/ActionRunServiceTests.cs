using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Actions;

/// <summary>
/// ActionRunService：一次动作 run 的编排（四道校验 → 审批 → 幂等领取 → 执行 → 查证 → 收口）。
/// 本文件只覆盖「挂起 / 待办」这一格，即 <c>SubmitDeferredAsync</c> 写进 store 的东西
/// 能不能被人再取回来、以及这一格在审计里说不说得清。
/// </summary>
/// <remarks>
/// 为什么单独补这一格：2026-11-26 第二轮变异测试里，<c>ActionRunService</c> 55 个变异存活 2 个，
/// 都是字符串。这里补的是「挂起 → 取回」这个往返的<b>行为</b>断言，而不是去对那两个字符串：
/// <list type="bullet">
/// <item><c>L97</c>（待审轨迹的结论串）不是文案——空了之后审计里只剩一条没有结论的待办，
/// 复核时看不出这一格在等谁；本文件第二格用「结论非空」把它按住。</item>
/// <item><c>L57</c>（同步路径 <c>RunAsync</c> 挂起时写的 <c>gate=validated;stage=awaiting-approval</c>）
/// 经负控实测<b>是等价变异</b>：那条挂起写完立刻被 <c>ResumeAsync</c> 取走，blob 从不解码也无人读取，
/// 换成空串不影响任何判定。真正要解码的是 <c>SubmitDeferredAsync</c> 写的
/// <see cref="PendingRequestCodec"/> 编码体——本文件第一格守的是它。</item>
/// </list>
/// </remarks>
public sealed class ActionRunServiceTests
{
    // 负控：把 SuspendAsync 的 progressBlob 参数改成 "" 或任意串 → 本条红（LoadPendingRequestAsync 返回 null）。
    [Fact]
    public async Task 挂起后的待办能把提交时的请求原样取回()
    {
        var (service, _, _) = Create();
        var request = Request();

        var submitted = await service.SubmitDeferredAsync(request, default);
        var pending = await service.LoadPendingRequestAsync(request.RequestId, default);

        Assert.Equal(ActionStatuses.Pending, submitted.Status);
        Assert.NotNull(pending);
        Assert.Equal(request.RequestId, pending.RequestId);
        Assert.Equal(request.Subject, pending.Subject);
        Assert.Equal(request.ActionKey, pending.ActionKey);
        Assert.Equal(request.IdempotencyKey, pending.IdempotencyKey);
        Assert.Equal(request.Arguments.GetRawText(), pending.Arguments.GetRawText());
    }

    /// <summary>
    /// 挂起这一格必须留下能读懂的一条轨迹：阶段是 approval、结论是 pending、
    /// 并且「结论」字段非空（说明在等谁 / 等什么），否则事后复核只能看到一个空转的待办。
    /// </summary>
    // 负控：把 WriteAsync 的 result 参数改成 null 或 "" → 本条红。
    [Fact]
    public async Task 挂起时审计记下待审结论而不是空轨迹()
    {
        var (service, trace, _) = Create();
        var request = Request();

        await service.SubmitDeferredAsync(request, default);

        var pending = Assert.Single(
            trace.Events.Where(e => string.Equals(e.Stage, "approval", StringComparison.Ordinal)));

        Assert.Equal("pending", pending.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(pending.Result));
    }

    // 负控：让 GateAsync 不做四道校验直通 → 本条红（未通过校验的请求也会被挂起）。
    [Fact]
    public async Task 校验未通过的请求不会被挂起()
    {
        var (service, _, store) = Create(allowRule: false);

        var result = await service.SubmitDeferredAsync(Request(), default);

        Assert.Equal(ActionRejectionCodes.BusinessRuleDenied, result.Code);
        Assert.Equal(0, store.SuspendCount);
    }

    private static (ActionRunService Service, InMemoryTraceStore Trace, InMemoryActionRunStore Store) Create(
        bool allowRule = true)
    {
        var trace = new InMemoryTraceStore();
        var store = new InMemoryActionRunStore();
        var set = new FixedActionSet(allowRule);
        return (new ActionRunService(set, trace, store, trace), trace, store);
    }

    private static ActionRequest Request()
    {
        using var doc = JsonDocument.Parse("""{"document_id":"PO-2026-1108","amount":48000}""");
        return new ActionRequest("req-1", "wang", "test.submit", doc.RootElement.Clone(), "req-1");
    }

    /// <summary>只服务本文件三条判据的最小动作集：四道校验可配，执行体永不被调用。</summary>
    private sealed class FixedActionSet : IActionSet
    {
        public FixedActionSet(bool allowRule)
        {
            Specs = new FixedRegistry(Spec);
            Rules = new AllowRule(allowRule);
        }

        public ActionSpec Spec { get; } = new("test.submit", "test.schema", true, ActionPrimitives.Submit)
        {
            DisplayName = "测试提交动作",
            Description = "测试用动作规格，仅用于验证挂起与取回。",
            RiskLevel = RiskLevels.High,
            RequiresApproval = true,
            Version = "1",
            InputSchemaJson = "{}",
        };

        public ActionSpec QuerySpec { get; } = new("test.query", "test.schema", false, ActionPrimitives.Query)
        {
            DisplayName = "测试查询动作",
            Description = "测试用只读规格。",
            RiskLevel = RiskLevels.Low,
            RequiresApproval = false,
            Version = "1",
            InputSchemaJson = "{}",
        };

        public string Name => "FixedActionSet";

        public IActionSpecRegistry Specs { get; }

        public ISchemaValidator Schema { get; } = new AllowSchema();

        public IPermissionQuery Permissions { get; } = new AllowPermission();

        public IBusinessRule Rules { get; }

        public IActionExecutor Executor { get; } = new UnexpectedExecutor();

        public IApprovalGate Approvals { get; } = new NoApproval();

        private sealed class FixedRegistry(ActionSpec spec) : IActionSpecRegistry
        {
            public ValueTask<ActionSpec?> FindAsync(string actionKey, CancellationToken ct)
                => ValueTask.FromResult<ActionSpec?>(spec);

            public ValueTask<IReadOnlyList<ActionSpec>> ListAsync(CancellationToken ct)
                => ValueTask.FromResult<IReadOnlyList<ActionSpec>>([spec]);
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

        private sealed class AllowRule(bool allow) : IBusinessRule
        {
            public ValueTask<RuleDecision> EvaluateAsync(ActionRequest request, CancellationToken ct)
                => ValueTask.FromResult(new RuleDecision(allow, allow ? "stub allow" : "stub deny", null));
        }

        /// <summary>挂起路径不应触碰执行体；真被调用说明判据已经坏了，直接抛。</summary>
        private sealed class UnexpectedExecutor : IActionExecutor
        {
            public ValueTask<ActionResult> ExecuteAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
                => throw new InvalidOperationException("挂起路径不应调用执行体");
        }

        private sealed class NoApproval : IApprovalGate
        {
            public ValueTask<ApprovalDecision> RequestAsync(ActionRequest request, CancellationToken ct)
                => ValueTask.FromResult(new ApprovalDecision(false, null, "deferred 路径不走同步审批"));
        }
    }
}
