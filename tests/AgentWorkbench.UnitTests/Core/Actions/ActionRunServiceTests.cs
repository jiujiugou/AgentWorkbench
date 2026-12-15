using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Actions;

/// <summary>
/// ActionRunService：一次动作 run 的编排（五道校验 → 审批 → 幂等领取 → 执行 → 查证 → 收口）。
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
        var (service, _, _, _) = Create();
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
        var (service, trace, _, _) = Create();
        var request = Request();

        await service.SubmitDeferredAsync(request, default);

        var pending = Assert.Single(
            trace.Events.Where(e => string.Equals(e.Stage, "approval", StringComparison.Ordinal)));

        Assert.Equal("pending", pending.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(pending.Result));
    }

    // 负控：让 GateAsync 不做五道校验直通 → 本条红（未通过校验的请求也会被挂起）。
    [Fact]
    public async Task 校验未通过的请求不会被挂起()
    {
        var (service, _, store, _) = Create(allowRule: false);

        var result = await service.SubmitDeferredAsync(Request(), default);

        Assert.Equal(ActionRejectionCodes.BusinessRuleDenied, result.Code);
        Assert.Equal(0, store.SuspendCount);
    }

    /// <summary>
    /// 非法转移：checkpoint 存在、但状态不是「待批」（这里是执行中崩溃残留）时，
    /// 审批口必须当作没有待办——返回 null、执行体零调用、不动那条 checkpoint。
    /// </summary>
    /// <remarks>
    /// 为什么不用「批完再批一次」来测：那一条在 <c>checkpoint is null</c> 就返回了，
    /// 删掉状态检查也不会红（恒真）。必须是「有 checkpoint、状态不对」才命中那行判断。
    /// 这正是崩溃恢复留下的形态：执行中记了 checkpoint、进程死了，
    /// 若有人拿这个 request_id 来审批，绝不能把执行重放一遍。
    /// </remarks>
    // 负控：把 LoadPendingAsync 里 `state == PendingApproval` 的检查去掉 →
    //      请求被当成待办解码、批后复查通过、执行体被调用一次 → 本条红。
    [Fact]
    public async Task 非待批状态的checkpoint不能被审批执行()
    {
        var (service, _, store, set) = Create();
        var request = Request();
        await store.SuspendAsync(
            request.RequestId,
            ActionRunStates.Executing,
            PendingRequestCodec.Encode(request),
            default);

        var approved = await service.ApproveAsync(request.RequestId, "王工", default);

        Assert.Null(approved);
        Assert.Equal(0, set.ExecutorCalls);
        Assert.Equal(0, store.ResumeCount); // 没把别人的 checkpoint 当待办取走
        Assert.Single(await store.ListCheckpointsAsync(ActionRunStates.Executing, default));
    }

    /// <summary>
    /// 五道校验里任何一道不给过，执行体一次都不许被调用。
    /// </summary>
    /// <remarks>
    /// 这条为什么放在这里、而不是放在 <see cref="FailClosedActionGatewayTests"/>：
    /// 网关本身不持有 <see cref="IActionExecutor"/>（它只给校验结论，执行由编排层发起），
    /// 在网关那里断言「零调用」是结构上恒真的空话。执行体真正挂在
    /// <see cref="ActionRunService"/> 上，所以「校验不过就不执行」只在编排层才可能被证伪。
    ///
    /// 四个用例覆盖 Schema / Permission / BusinessRule / Audit 各自拒绝的那一支（制度闸的拒绝分支由 PolicyGateTests 的 P4–P6 覆盖），外加一道审计写不进去的 fail-closed 分支——
    /// 那一支最容易出问题：把写入失败当成写成功继续往下走，执行体就会被调起来。
    /// </remarks>
    // 负控：把 GateAsync 里 `return gate;` 改成 `return null;` → 四条全红（拒绝后照旧执行）。
    // 负控：把 AuditWriteFailed 那条 `if (write.Written)` 判断去掉 → "audit" 一条红。
    [Theory]
    [InlineData("schema", ActionRejectionCodes.SchemaInvalid)]
    [InlineData("permission", ActionRejectionCodes.PermissionDenied)]
    [InlineData("rule", ActionRejectionCodes.BusinessRuleDenied)]
    [InlineData("audit", ActionRejectionCodes.AuditWriteFailed)]
    public async Task 五道校验任一拒绝时执行体零调用(string gate, string expectedCode)
    {
        var (service, trace, _, set) = Create(
            allowRule: gate != "rule",
            allowSchema: gate != "schema",
            allowPermission: gate != "permission");
        if (gate == "audit")
            trace.Available = false;

        var result = await service.RunAsync(Request(), default);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(expectedCode, result.Code);
        Assert.Equal(0, set.ExecutorCalls);
    }

    private static (
        ActionRunService Service,
        InMemoryTraceStore Trace,
        InMemoryActionRunStore Store,
        FixedActionSet Set) Create(
        bool allowRule = true,
        bool allowSchema = true,
        bool allowPermission = true)
    {
        var trace = new InMemoryTraceStore();
        var store = new InMemoryActionRunStore();
        var set = new FixedActionSet(allowRule, allowSchema, allowPermission);
        return (new ActionRunService(set, trace, store, trace), trace, store, set);
    }

    private static ActionRequest Request()
    {
        using var doc = JsonDocument.Parse("""{"document_id":"PO-2026-1108","amount":48000}""");
        return new ActionRequest("req-1", "wang", "test.submit", doc.RootElement.Clone(), "req-1");
    }

    /// <summary>只服务本文件几条判据的最小动作集：五道校验各自可配，执行体只数调用次数。</summary>
    private sealed class FixedActionSet : IActionSet
    {
        public FixedActionSet(bool allowRule, bool allowSchema = true, bool allowPermission = true)
        {
            Specs = new FixedRegistry(Spec);
            Rules = new AllowRule(allowRule);
            Schema = new AllowSchema(allowSchema);
            Permissions = new AllowPermission(allowPermission);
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

        public ISchemaValidator Schema { get; }

        public IPermissionQuery Permissions { get; }

        public IBusinessRule Rules { get; }

        public IActionExecutor Executor { get; } = new CountingExecutor();

        /// <summary>执行体被调用了几次。五道校验拒绝、或走挂起路径时，这个数必须是 0。</summary>
        public int ExecutorCalls => ((CountingExecutor)Executor).Calls;

        public IApprovalGate Approvals { get; } = new NoApproval();

        private sealed class FixedRegistry(ActionSpec spec) : IActionSpecRegistry
        {
            public ValueTask<ActionSpec?> FindAsync(string actionKey, CancellationToken ct)
                => ValueTask.FromResult<ActionSpec?>(spec);

            public ValueTask<IReadOnlyList<ActionSpec>> ListAsync(CancellationToken ct)
                => ValueTask.FromResult<IReadOnlyList<ActionSpec>>([spec]);
        }

        private sealed class AllowSchema(bool allow) : ISchemaValidator
        {
            public ValueTask<SchemaDecision> ValidateAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
                => ValueTask.FromResult(new SchemaDecision(allow, allow ? "stub allow" : "stub deny"));
        }

        private sealed class AllowPermission(bool allow) : IPermissionQuery
        {
            public ValueTask<PermissionDecision> QueryAsync(PermissionQuery query, CancellationToken ct)
                => ValueTask.FromResult(new PermissionDecision(allow, allow ? "stub allow" : "stub deny"));
        }

        private sealed class AllowRule(bool allow) : IBusinessRule
        {
            public ValueTask<RuleDecision> EvaluateAsync(ActionRequest request, CancellationToken ct)
                => ValueTask.FromResult(new RuleDecision(allow, allow ? "stub allow" : "stub deny", null));
        }

        /// <summary>
        /// 数调用次数的执行体。用它而不是「被调用就抛」：
        /// 断言 <c>Calls == 0</c> 失败时能直接看到「真被执行了」，而异常只会变成一条堆栈，
        /// 分不清是执行体被调用还是别处炸了。
        /// </summary>
        private sealed class CountingExecutor : IActionExecutor
        {
            public int Calls { get; private set; }

            public ValueTask<ActionResult> ExecuteAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
            {
                Calls++;
                return ValueTask.FromResult(new ActionResult(
                    request.RequestId,
                    ActionStatuses.Succeeded,
                    "executed",
                    "EXT-1",
                    null,
                    ActionResults.Empty));
            }
        }

        private sealed class NoApproval : IApprovalGate
        {
            public ValueTask<ApprovalDecision> RequestAsync(ActionRequest request, CancellationToken ct)
                => ValueTask.FromResult(new ApprovalDecision(false, null, "deferred 路径不走同步审批"));
        }
    }
}
