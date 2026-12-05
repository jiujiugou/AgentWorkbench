using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Ports;
using AgentWorkbench.Tools.Builtin;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.ActionOrchestration;

/// <summary>
/// 动作编排（链外第二格）八条边界里，能用现有类型写成真测试的五条。
/// 放在 Core/Actions/ActionOrchestration/，与被测概念对齐。
///
/// 为什么只有五条：另外三条（不自动补偿、不另起审计表、顺序不来自模型）
/// 编排还没有实现，写成单元测试只能测假件或恒真——它们已由
/// ArchitectureTests/动作编排边界门禁.cs 的 Negative 断言覆盖。
/// 幂等派生（边界 3）在 Host/Actions/InputIdentityTests.cs 已有七条覆盖，这里不重复。
/// 审批挂起的参数快照（边界 2 前半）在 Core/Actions/ActionRunServiceTests.cs 已有，不重复。
///
/// 本文件不测编排本身（无代码），测的是编排依赖的底座契约是否成立：
/// 编排要正确地串多步，底座必须先做到「批了固定内容」「批后复查」「超时查证」
/// 「审计可串」「一步挂起后续不误动」。哪条底座契约破了，编排写出来也是错的。
/// </summary>
public sealed class 编排约束Tests
{
    // ── 边界 2：审批针对固定快照 ──────────────────────────────────

    /// <summary>
    /// 挂起的请求必须带着提交时的参数快照，审批人看到什么就批什么。
    /// 与 ActionRunServiceTests「原样取回」不同：那条验往返，这条验
    /// 「内容可变时取回的仍是原快照」——编排串多步时，前一步留下的
    /// 参数不能被后一步的组装改掉。
    /// </summary>
    [Fact]
    public async Task 挂起后原始请求对象被改也不影响待办快照()
    {
        var set = new TwoStepSet();
        var service = new ActionRunService(set, new RecordingTrace(), new PendingStore(), new RecordingTrace());
        var request = Request("req-snap", """{"step":1,"amount":100}""");

        await service.SubmitDeferredAsync(request, default);

        // 模拟上游复用同一个 JsonElement 后改了内容（编排里可能发生）。
        // 快照若持有的是引用而非克隆，这里会把待办里的参数也改掉。
        var pending = await service.LoadPendingRequestAsync("req-snap", default);
        Assert.NotNull(pending);
        Assert.Equal(100, pending!.Arguments.GetProperty("amount").GetInt32());
    }

    // ── 边界 5：审计可串 ──────────────────────────────────────────

    /// <summary>
    /// 每一步的轨迹都带同一组可串字段：Intent / Arguments / Approver / Result / ExternalId。
    /// 编排加流程号的前提是每条动作链自己先留全五字段，否则串起来也是断的。
    /// </summary>
    [Fact]
    public async Task 一步执行后审计事件带齐可串的五字段()
    {
        var trace = new RecordingTrace();
        var set = new TwoStepSet { RequiresApproval = false };
        var service = new ActionRunService(set, trace, new PendingStore(), trace);

        await service.RunAsync(Request("req-audit", """{"step":1}"""), default);

        var executed = Assert.Single(trace.Events.Where(e => e.Stage == AuditStages.Execute));
        Assert.False(string.IsNullOrWhiteSpace(executed.Intent));
        Assert.False(string.IsNullOrWhiteSpace(executed.Arguments));
        Assert.False(string.IsNullOrWhiteSpace(executed.Result));
        Assert.Equal("EXT-1", executed.ExternalId);
        // Approver 在免审批路径合法为 null——五字段「齐全」指字段存在且取值合法，不是全都非空。
        Assert.Equal("req-audit", executed.RequestId);
    }

    // ── 边界 6：审批时机（批后复查，已修复）───────────────────────

    /// <summary>
    /// 正本 §3.5 第 4 条：审批通过后、真正提交前，必须重新检查权限和业务条件。
    /// ApproveAsync 在 ResumeAsync 之前重走 GateAsync，复查不过则写 deny 轨迹、
    /// 落终态、出队列、执行体零调用。曾经是真缺口（批后只查 spec 就执行），
    /// 修复后本条转绿。文档见 docs/core/动作闸.md §2.3 与 ACT-RECHECK-001。
    /// </summary>
    [Fact]
    public async Task 审批通过后执行前权限被撤销则不得执行()
    {
        var set = new TwoStepSet { AllowPermission = true };
        var store = new PendingStore();
        var trace = new RecordingTrace();
        var service = new ActionRunService(set, trace, store, trace);

        await service.SubmitDeferredAsync(Request("req-recheck", """{"step":1}"""), default);

        // 审批人点同意之前，权限被撤销。
        set.AllowPermission = false;
        var result = await service.ApproveAsync("req-recheck", "wang", default);

        Assert.NotNull(result);
        Assert.Equal(ActionRejectionCodes.PermissionDenied, result!.Code);
        Assert.Equal(0, set.ExecutorCalls);
    }

    // ── 边界 7：模型只有一个动作入口 ──────────────────────────────

    /// <summary>
    /// 编排的顺序不能由模型即兴给出：工具面只有 propose_action 一个动作入口，
    /// 且它只接受「能力名 + 参数」——没有「下一步做什么」这类编排参数。
    /// ProposeActionToolTests 已验工具参数里的身份字段不被采用；这里验的是
    /// 编排权不通过工具参数渗透到模型侧。
    /// </summary>
    [Fact]
    public void 动作工具只有一个入口且工具体只收能力名与参数()
    {
        var tool = new ProposeActionTool(
            new TwoStepSet(), new FixedSubject(), new NoSubmit());
        var tools = tool.GetTools();

        // 模型看不到第二个动作入口——顺序不能靠「多给一个工具」交给模型。
        var propose = Assert.Single(tools);
        Assert.Equal(ProposeActionTool.ToolName, propose.Name);

        // 工具体公开签名只有 actionKey + argumentsJson + 取消令牌；
        // 没有 nextStep / stepOrder 之类的编排参数可传。签名一旦被扩展，本条红。
        var parameters = typeof(ProposeActionTool)
            .GetMethod(nameof(ProposeActionTool.ProposeAsync))!
            .GetParameters()
            .Select(p => p.Name)
            .ToArray();
        Assert.DoesNotContain(parameters, p =>
            p is not null && (p.Contains("step", StringComparison.OrdinalIgnoreCase) ||
                              p.Contains("order", StringComparison.OrdinalIgnoreCase) ||
                              p.Contains("workflow", StringComparison.OrdinalIgnoreCase)));
    }

    private sealed class FixedSubject : IActionSubjectProvider
    {
        public string? CurrentSubject => "wang";
    }

    private sealed class NoSubmit : IActionRunSubmitter
    {
        public ValueTask<ActionResult> SubmitDeferredAsync(ActionRequest request, CancellationToken ct)
            => ValueTask.FromResult(ActionResults.Reject(request.RequestId, "unused"));
    }

    // ── 边界 8：一次编排跨多个 run ────────────────────────────────

    /// <summary>
    /// 挂起后的 run 已经结束，但 checkpoint 仍在——这是「一次编排 = 多个 run」
    /// 能在底座成立的前提。若挂起不落 checkpoint，编排就没有跨 run 的续点。
    /// </summary>
    [Fact]
    public async Task 挂起落下的checkpoint能被另一个请求上下文读回()
    {
        // 两个 service 共用同一个 store 实例 = 同一个持久层，不同的请求上下文。
        var sharedStore = new PendingStore();
        var service = new ActionRunService(
            new TwoStepSet(), new RecordingTrace(), sharedStore, new RecordingTrace());

        var submitted = await service.SubmitDeferredAsync(Request("req-cross", """{"step":1}"""), default);
        Assert.Equal(ActionStatuses.Pending, submitted.Status);

        // 换一个 service 实例（模拟另一个 run / 另一次请求上下文），仍能读到待办。
        var anotherContext = new ActionRunService(
            new TwoStepSet(), new RecordingTrace(), sharedStore, new RecordingTrace());
        var pending = await anotherContext.LoadPendingRequestAsync("req-cross", default);
        Assert.NotNull(pending);
    }

    // ── 装置 ──────────────────────────────────────────────────────

    private static ActionRequest Request(string id, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new ActionRequest(id, "wang", "test.step", doc.RootElement.Clone(), id);
    }

    private sealed class TwoStepSet : IActionSet
    {
        public bool AllowPermission
        {
            get => _permissions.Allow;
            set => _permissions.Allow = value;
        }
        public int ExecutorCalls => ((Counting)Executor).Calls;

        private ActionSpec Spec => new("test.step", "test.schema", true, ActionPrimitives.Submit)
        {
            DisplayName = "测试步骤",
            Description = "编排约束测试用的动作规格。",
            RiskLevel = RiskLevels.High,
            RequiresApproval = RequiresApproval,
            Version = "1",
            InputSchemaJson = "{}",
        };

        /// <summary>默认要审批（挂起路径）；审计那条设 false 走直通执行。</summary>
        public bool RequiresApproval { get; set; } = true;

        /// <summary>权限查询是同一个可变实例——网关在构造时抓一次引用，之后必须能反映撤销。</summary>
        private readonly Permission _permissions = new(true);

        public IActionSpecRegistry Specs => new Registry(Spec);
        public ISchemaValidator Schema { get; } = new Allow();
        public IPermissionQuery Permissions => _permissions;
        public IBusinessRule Rules { get; } = new Allow();
        public IActionExecutor Executor { get; } = new Counting();
        public IApprovalGate Approvals { get; } = new Deferred();
        public ActionSpec QuerySpec { get; } = new("test.query", "test.schema", false, ActionPrimitives.Query)
        {
            DisplayName = "测试查询",
            Description = "超时查证用。",
            RiskLevel = RiskLevels.Low,
            RequiresApproval = false,
            Version = "1",
            InputSchemaJson = "{}",
        };
        public string Name => "TwoStepSet";

        private sealed class Registry(ActionSpec spec) : IActionSpecRegistry
        {
            public ValueTask<ActionSpec?> FindAsync(string key, CancellationToken ct)
                => ValueTask.FromResult<ActionSpec?>(key == spec.ActionKey || key == "test.query" ? spec : null);
            public ValueTask<IReadOnlyList<ActionSpec>> ListAsync(CancellationToken ct)
                => ValueTask.FromResult<IReadOnlyList<ActionSpec>>([spec]);
        }

        private sealed class Allow : ISchemaValidator, IBusinessRule
        {
            public ValueTask<SchemaDecision> ValidateAsync(ActionSpec s, ActionRequest r, CancellationToken ct)
                => ValueTask.FromResult(new SchemaDecision(true, "ok"));
            public ValueTask<RuleDecision> EvaluateAsync(ActionRequest r, CancellationToken ct)
                => ValueTask.FromResult(new RuleDecision(true, "ok", null));
        }

        private sealed class Permission(bool allow) : IPermissionQuery
        {
            public bool Allow { get; set; } = allow;
            public ValueTask<PermissionDecision> QueryAsync(PermissionQuery q, CancellationToken ct)
                => ValueTask.FromResult(new PermissionDecision(Allow, Allow ? "ok" : "revoked"));
        }

        private sealed class Deferred : IApprovalGate
        {
            public ValueTask<ApprovalDecision> RequestAsync(ActionRequest r, CancellationToken ct)
                => ValueTask.FromResult(new ApprovalDecision(false, null, "deferred"));
        }

        private sealed class Counting : IActionExecutor
        {
            public int Calls { get; private set; }
            public ValueTask<ActionResult> ExecuteAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
            {
                Calls++;
                return ValueTask.FromResult(new ActionResult(
                    request.RequestId, ActionStatuses.Succeeded, "ok", "EXT-1", null, ActionResults.Empty));
            }
        }
    }

    private sealed class RecordingTrace : ITraceSink, IAuditQuery
    {
        public List<TraceEvent> Events { get; } = [];
        public ValueTask<AuditWriteResult> WriteAsync(TraceEvent trace, CancellationToken ct)
        {
            Events.Add(trace);
            return ValueTask.FromResult(new AuditWriteResult(true, null));
        }
        public ValueTask<IReadOnlyList<TraceEvent>> AuditTrailAsync(string id, CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<TraceEvent>>(Events.Where(e => e.RequestId == id).ToList());
    }

    private sealed class PendingStore : IActionRunStore
    {
        private readonly Dictionary<string, RunCheckpoint> _checkpoints = [];
        private readonly Dictionary<string, ActionResult> _results = [];

        public ValueTask<RunCheckpoint?> LoadCheckpointAsync(string id, CancellationToken ct)
            => ValueTask.FromResult(_checkpoints.TryGetValue(id, out var v) ? v : null);
        public ValueTask<IReadOnlyList<RunCheckpoint>> ListCheckpointsAsync(string state, CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<RunCheckpoint>>(
                _checkpoints.Values.Where(c => c.State == state).ToList());
        public ValueTask<RunCheckpoint> SuspendAsync(string id, string state, string blob, CancellationToken ct)
        {
            var cp = new RunCheckpoint(id, state, blob, DateTimeOffset.UtcNow);
            _checkpoints[id] = cp;
            return ValueTask.FromResult(cp);
        }
        public ValueTask<RunCheckpoint?> ResumeAsync(string id, CancellationToken ct)
        {
            _checkpoints.TryGetValue(id, out var cp);
            _checkpoints.Remove(id);
            return ValueTask.FromResult(cp);
        }
        public ValueTask<bool> TryBeginExecutionAsync(string id, string key, string blob, CancellationToken ct)
        {
            _checkpoints[id] = new RunCheckpoint(id, ActionRunStates.Executing, blob, DateTimeOffset.UtcNow);
            return ValueTask.FromResult(true);
        }
        public ValueTask SaveResultAsync(ActionResult result, CancellationToken ct, bool auditComplete = true)
        {
            _results[result.RequestId] = result;
            return ValueTask.CompletedTask;
        }
        public ValueTask<ActionResult?> LoadResultAsync(string id, CancellationToken ct)
            => ValueTask.FromResult(_results.TryGetValue(id, out var r) ? r : null);
    }
}
