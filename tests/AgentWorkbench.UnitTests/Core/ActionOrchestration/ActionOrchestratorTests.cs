using System.Text.Json;
using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.ActionOrchestration;

/// <summary>
/// 动作编排执行器的行为判据：测编排「做什么」——顺序、参数交接、挂起传播、终态归并、幂等回放恢复。
/// 与同目录 编排约束Tests.cs 分工：那份测编排依赖的底座契约是否成立，这份测编排本身。
/// <para>
/// 假提交器记录每次收到的 ActionRequest。断言用「收单序列」而非内部状态——
/// 编排不持有台账，唯一可观察的行为就是它按什么顺序、用什么参数、提交了几次。
/// </para>
/// </summary>
public sealed class ActionOrchestratorTests
{
    // ── 边界 1：顺序 + 参数交接 ───────────────────────────────────

    /// <summary>三步全成：按定义顺序提交，前一步的外部单号交给下一步，终态是 flow_completed。</summary>
    [Fact]
    public async Task 三步全成按定义顺序提交且外部单号逐段交接()
    {
        var gate = new RecordingSubmitter(
            Success("r0", "EXT-A"), Success("r1", "EXT-B"), Success("r2", "EXT-C"));
        var orchestrator = new ActionOrchestrator(gate);
        var flow = new ActionFlow("flow-1", [
            new FlowStep("a.start", _ => Json("""{"n":1}""")),
            new FlowStep("a.submit", h => Json($$"""{"from":"{{h.ExternalId}}"}""")),
            new FlowStep("a.finish", h => Json($$"""{"from":"{{h.ExternalId}}"}""")),
        ]);

        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", i => $"r{i}", default);

        Assert.Equal(FlowStates.Completed, result.State);
        Assert.Equal("flow-1", result.FlowId);
        Assert.Null(result.Stopped);
        Assert.Equal(3, result.Completed.Count);
        Assert.Equal(["a.start", "a.submit", "a.finish"], gate.Requests.Select(r => r.ActionKey));
        Assert.Equal(1, gate.Requests[0].Arguments.GetProperty("n").GetInt32()); // 第一步用原始参数
        Assert.Equal("EXT-A", gate.Requests[1].Arguments.GetProperty("from").GetString());
        Assert.Equal("EXT-B", gate.Requests[2].Arguments.GetProperty("from").GetString());
    }

    // ── 文档 §7.2-2：换一个域驱动同一编排 ─────────────────────────

    /// <summary>
    /// 第二个动作域的形态与采购域完全不同：动作名、参数名、单号格式三样都不重合，
    /// 但驱动它的还是同一个 <see cref="ActionOrchestrator"/> 类，一行没改。
    /// <para>
    /// 这条能证明的到此为止：编排只认 ActionKey 与交接物，不认业务字段。
    /// 「源码 diff 为空」比这条更硬，落成了架构门禁（编排项目只引用契约层 + 不含具体域名）。
    /// 两者合起来才是文档 §7.2 第 2 条的可测形式——单靠测试跑通只能说明「能用」，
    /// 不能说明「没为这个域改过」，所以必须配结构断言。
    /// </para>
    /// </summary>
    [Fact]
    public async Task 第二个动作域用同一编排跑通且业务字段不进底座()
    {
        var gate = new RecordingSubmitter(
            Success("c0", "CLM-0001"), Success("c1", "CLM-0001"), Success("c2", "PAY-0009"));
        var orchestrator = new ActionOrchestrator(gate);

        // 差旅报销域：建单 → 审批 → 打款。与采购四环没有字段重合。
        var flow = new ActionFlow("flow-claim", [
            new FlowStep("claim.create", _ => Json("""{"employee":"wang","amount":320}""")),
            new FlowStep("claim.approve", h => Json($$"""{"claim_no":"{{h.ExternalId}}"}""")),
            new FlowStep("claim.pay", h => Json($$"""{"claim_no":"{{h.ExternalId}}","payee":"wang"}""")),
        ]);

        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", i => $"claim-{i}", default);

        Assert.Equal(FlowStates.Completed, result.State);
        Assert.Equal(["claim.create", "claim.approve", "claim.pay"],
            gate.Requests.Select(r => r.ActionKey));
        // 交接物只是「上一步的外部单号」：编排不知道它叫 claim_no。
        Assert.Equal("CLM-0001", gate.Requests[1].Arguments.GetProperty("claim_no").GetString());
        Assert.Equal("CLM-0001", gate.Requests[2].Arguments.GetProperty("claim_no").GetString());
    }

    // ── 边界 2：挂起传播 ──────────────────────────────────────────

    /// <summary>第二步挂起：第三步一次都不提交，终态 flow_suspended，停在那一步。</summary>
    [Fact]
    public async Task 某步挂起时后续步骤零提交()
    {
        var gate = new RecordingSubmitter(
            Success("r0", "EXT-A"), Pending("r1"), Success("r2", "EXT-C"));
        var orchestrator = new ActionOrchestrator(gate);
        var flow = new ActionFlow("flow-2", [
            new FlowStep("a.start", _ => Json("{}")),
            new FlowStep("a.needs-approval", _ => Json("{}")),
            new FlowStep("a.after", _ => Json("{}")),
        ]);

        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", i => $"r{i}", default);

        Assert.Equal(FlowStates.Suspended, result.State);
        Assert.Equal(2, gate.Requests.Count);            // 第三步没提交
        Assert.Equal("a.needs-approval", result.Stopped!.ActionKey);
        Assert.Equal(ActionStatuses.Pending, result.Stopped.Result.Status);
        Assert.Single(result.Completed);                  // 只有第一步算完成
    }

    // ── 边界 4：失败不补偿 ────────────────────────────────────────

    /// <summary>第二步被拒：第三步不提交，终态 flow_failed，已完成证据只含第一步。</summary>
    [Fact]
    public async Task 某步失败时停后续且不自动补偿()
    {
        var gate = new RecordingSubmitter(
            Success("r0", "EXT-A"), Reject("r1"), Success("r2", "EXT-C"));
        var orchestrator = new ActionOrchestrator(gate);
        var flow = new ActionFlow("flow-3", [
            new FlowStep("a.start", _ => Json("{}")),
            new FlowStep("a.denied", _ => Json("{}")),
            new FlowStep("a.compensation-like", _ => Json("{}")), // 名字含补偿意味，编排也不许自动调
        ]);

        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", i => $"r{i}", default);

        Assert.Equal(FlowStates.Failed, result.State);
        Assert.Equal(2, gate.Requests.Count);            // 第三步（类似补偿的动作）没被自动调用
        Assert.Equal("a.denied", result.Stopped!.ActionKey);
        Assert.Single(result.Completed);
        Assert.Equal("EXT-A", result.Completed[0].Result.ExternalId);
    }

    // ── 边界 3 + 8：跨 run 恢复靠幂等回放 ────────────────────────

    /// <summary>
    /// 挂起批准后恢复：同一个 flow 再 Submit 一次，第一步被动作闸幂等回放（不是重做），
    /// 从第二步续到结束。编排自己不记「第一步已完成」——它靠提交同一请求号、看回放终态。
    /// </summary>
    [Fact]
    public async Task 恢复时已完成的步骤靠幂等回放跳过而非重做()
    {
        var gate = new RecordingSubmitter();
        gate.Enqueue(Success("r0", "EXT-A"), Pending("r1"));
        var orchestrator = new ActionOrchestrator(gate);
        var flow = new ActionFlow("flow-4", [
            new FlowStep("a.start", _ => Json("{}")),
            new FlowStep("a.approval", _ => Json("{}")),
            new FlowStep("a.finish", _ => Json("{}")),
        ]);
        string Id(int i) => $"r{i}";

        var first = await orchestrator.SubmitAsync(flow, "wang", "chain-1", Id, default);
        Assert.Equal(FlowStates.Suspended, first.State);

        // 模拟动作闸在恢复时的行为：r0 幂等回放（外部零新增单），r1 批后成功，r2 首次执行。
        gate.Enqueue(Replay("r0", "EXT-A"), Success("r1", "EXT-B"), Success("r2", "EXT-C"));
        var resumed = await orchestrator.SubmitAsync(flow, "wang", "chain-1", Id, default);

        Assert.Equal(FlowStates.Completed, resumed.State);
        Assert.Equal(3, resumed.Completed.Count);
        // 第一次 run 提交 r0、r1 后挂起；恢复时从头求值，r0 被幂等回放、r1 批后成功、r2 首次执行。
        // 编排不记「哪步已完成」——它靠提交同一请求号、看回放终态续跑。
        Assert.Equal(["r0", "r1", "r0", "r1", "r2"], gate.Requests.Select(r => r.RequestId));
        Assert.Equal(ActionSuccessCodes.ReplayedFromIdempotency, resumed.Completed[0].Result.Code);
        Assert.All(resumed.Completed, o => Assert.False(string.IsNullOrEmpty(o.Result.ExternalId)));
    }

    // ── 边界 6：请求号来自宿主 ───────────────────────────────────

    /// <summary>每步的请求号原样采用宿主工厂给的值，编排不自己造、不读工具参数。</summary>
    [Fact]
    public async Task 请求号由宿主工厂给出且编排原样采用()
    {
        var gate = new RecordingSubmitter(Success("host-7-0", "E0"), Success("host-7-1", "E1"));
        var orchestrator = new ActionOrchestrator(gate);
        var flow = new ActionFlow("flow-5", [
            new FlowStep("a.one", _ => Json("{}")),
            new FlowStep("a.two", _ => Json("{}")),
        ]);

        await orchestrator.SubmitAsync(flow, "wang", "chain-1", i => $"host-7-{i}", default);

        Assert.Equal(["host-7-0", "host-7-1"], gate.Requests.Select(r => r.RequestId));
        // 幂等键与请求号同源——交给动作闸判重，不是随机数。
        Assert.All(gate.Requests, r => Assert.Equal(r.RequestId, r.IdempotencyKey));
    }

    // ── 边界 7：顺序不来自模型 ───────────────────────────────────

    /// <summary>流程步骤固定来自定义，提交器没有第二入口可让调用方插入「下一步」。</summary>
    [Fact]
    public void 流程定义的步骤顺序不可由外部调用改写()
    {
        var steps = new List<FlowStep> { new("a.one", _ => Json("{}")), new("a.two", _ => Json("{}")) };
        var flow = new ActionFlow("flow-6", steps);

        // 构造时做了防御性拷贝：调用方改自己那份 List，流程定义里的顺序不变。
        Assert.Equal(2, flow.Steps.Count);
        steps[0] = new FlowStep("injected", _ => Json("{}"));
        Assert.Equal("a.one", flow.Steps[0].ActionKey);
    }

    // ── 文档 §5.1：不认识的状态不许当成功 ─────────────────────────

    /// <summary>
    /// 编排的出口只有三个：待审、失败（含拒绝）、成功。前两个之外的一切都曾落到「成功」。
    /// 但动作闸还有通过态、进行中态、超时态、未知态——它们都不是终态成功，
    /// 一旦被当成成功，编排会拿着可能为空的单号去构造下一步参数。
    /// <para>
    /// 这条钉死：只有 succeeded 才往下走，其余一律停链。停链时 Stopped 保留原状态与 code，
    /// 调用方看得见「是哪个状态不认识」，编排自己不解读它的业务含义。
    /// </para>
    /// </summary>
    [Theory]
    [InlineData(ActionStatuses.Validated)]
    [InlineData(ActionStatuses.InProgress)]
    [InlineData(ActionStatuses.Timeout)]
    [InlineData(ActionStatuses.Unknown)]
    public async Task 不认识的状态让流程失败而不是当成功往下走(string status)
    {
        var gate = new RecordingSubmitter(
            Success("r0", "EXT-A"), Unrecognized("r1", status), Success("r2", "EXT-C"));
        var orchestrator = new ActionOrchestrator(gate);
        var flow = new ActionFlow("flow-unknown", [
            new FlowStep("a.start", _ => Json("{}")),
            new FlowStep("a.unknown", _ => Json("{}")),
            new FlowStep("a.after", _ => Json("{}")),
        ]);

        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", i => $"r{i}", default);

        Assert.Equal(FlowStates.Failed, result.State);
        Assert.Equal(2, gate.Requests.Count);                 // 第三步没提交
        Assert.Equal("a.unknown", result.Stopped!.ActionKey);
        Assert.Equal(status, result.Stopped.Result.Status);   // 原状态原样带回
        Assert.Single(result.Completed);                      // 只有第一步算完成
    }

    // ── 边界：构造守卫与取消 ─────────────────────────────────────

    [Fact]
    public void 流程号为空或空白时拒绝构造()
    {
        var steps = new List<FlowStep> { new("a.one", _ => Json("{}")) };
        Assert.Throws<ArgumentException>(() => new ActionFlow("", steps));
        Assert.Throws<ArgumentException>(() => new ActionFlow("   ", steps));
    }

    [Fact]
    public void 步骤为null时拒绝构造()
    {
        Assert.Throws<ArgumentException>(() => new ActionFlow("flow-x", null!));
    }

    [Fact]
    public void 步骤为空集合时拒绝构造()
    {
        Assert.Throws<ArgumentException>(() => new ActionFlow("flow-y", []));
    }

    /// <summary>已取消的令牌必须在提交任何一步之前抛出——取消后不应产生外部副作用。</summary>
    [Fact]
    public async Task 令牌已取消时一步都不提交()
    {
        var gate = new RecordingSubmitter(Success("r0", "EXT-A"));
        var orchestrator = new ActionOrchestrator(gate);
        var flow = new ActionFlow("flow-cancel", [new FlowStep("a.one", _ => Json("{}"))]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await orchestrator.SubmitAsync(flow, "wang", "chain-1", i => $"r{i}", cts.Token));

        Assert.Empty(gate.Requests);
    }

    // ── 装置 ──────────────────────────────────────────────────────

    private static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private static ActionResult Success(string id, string externalId) =>
        new(id, ActionStatuses.Succeeded, "ok", externalId, null, Json("{}"));
    private static ActionResult Pending(string id) =>
        new(id, ActionStatuses.Pending, ActionRejectionCodes.ApprovalRequired, null, null, Json("{}"));
    private static ActionResult Reject(string id) =>
        new(id, ActionStatuses.Rejected, ActionRejectionCodes.PermissionDenied, null, null, Json("{}"));
    private static ActionResult Replay(string id, string externalId) =>
        new(id, ActionStatuses.Succeeded, ActionSuccessCodes.ReplayedFromIdempotency, externalId, null, Json("{}"));

    /// <summary>动作闸会返回、但编排不认识的态：通过态 / 进行中 / 超时 / 未知。外部单号一律为空。</summary>
    private static ActionResult Unrecognized(string id, string status) =>
        new(id, status, "not-a-terminal-success", null, null, Json("{}"));

    /// <summary>按入队顺序返回结果；记录每次提交的整张请求。返回数用尽时抛，暴露「多提交了一步」。</summary>
    private sealed class RecordingSubmitter : IActionRunSubmitter
    {
        private readonly Queue<ActionResult> _queue = new();
        public List<ActionRequest> Requests { get; } = [];

        public RecordingSubmitter(params ActionResult[] results)
        {
            foreach (var r in results)
                _queue.Enqueue(r);
        }

        public void Enqueue(params ActionResult[] results)
        {
            foreach (var r in results)
                _queue.Enqueue(r);
        }

        public ValueTask<ActionResult> SubmitDeferredAsync(ActionRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            if (_queue.Count == 0)
                throw new InvalidOperationException($"意外的第 {Requests.Count} 次提交：{request.ActionKey}。多提交了一步。");
            return ValueTask.FromResult(_queue.Dequeue());
        }
    }
}
