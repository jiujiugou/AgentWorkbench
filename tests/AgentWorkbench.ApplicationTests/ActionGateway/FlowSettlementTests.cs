namespace AgentWorkbench.ApplicationTests.ActionGateway;

using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.ActionSettlement;
using AgentWorkbench.Ports;
using AgentWorkbench.Webapi.Action;
using Xunit;

/// <summary>
/// 跨系统流程的收场判据：一条链停下来之后，「先问还是先抵」不能靠感觉。
///
/// 四条判据，每条都对应一个会让真实业务留下坏中间态的写法：
/// <list type="number">
/// <item><b>确定失败才补偿</b>：对方明确说没做成，才许抵消已完成步骤；
///       抵消本身是一条独立动作，过五道闸、可能等审批。</item>
/// <item><b>不确定先查证</b>：超时/托管时先问对方做没做；问清楚之前补偿会造成「一半抹掉」。</item>
/// <item><b>补偿幂等</b>：同一份流程结论反复收场，只产生一条补偿动作。</item>
/// <item><b>结案答两边状态</b>：结果里能回答「第一段在对方系统变成什么、第二段是什么、抵消到哪一步」。</item>
/// </list>
///
/// 这里的域是脚本化的：每个动作键挂一个返回值的函数，用来精确制造
/// 「成功 / 明确拒绝 / 超时 / 查证说没有 / 查证说其实成了」五种现场。
/// 五道闸、审批、幂等、审计用的是真的 <see cref="ActionRunService"/>，
/// 所以「补偿过闸」这句话不是靠断言编排器内部，而是靠观察真实闸门的运行结果。
/// </summary>
public sealed class FlowSettlementTests
{
    private const string CreateKey = "hr.dept.create";
    private const string ArchiveKey = "hr.dept.archive";
    private const string QueryKey = "hr.dept.query";
    private const string DraftKey = "buy.order.create";
    private const string BuyQueryKey = "buy.order.query";

    /// <summary>
    /// 判据一：第二步被对方明确拒绝 → 抵消第一步，且抵消走完整闸门后真的执行了。
    /// 会红：把 CompensateAsync 改成直接调用域执行体（绕过 submitter）——
    /// 补偿的 Status 不再是动作闸给的值，且审批门一次都不会被请求。
    /// </summary>
    [Fact]
    public async Task S1_第二步明确失败时补偿作为独立动作过闸并抵消第一步()
    {
        var (settlement, orchestrator, run, hr, buy) = NewService();
        hr.Script[CreateKey] = r => Ok(r, externalId: "42");
        buy.Script[DraftKey] = r => Failed(r, "upstream_rejected");

        var flow = TwoStep(CompensateFirstStep);
        var result = await orchestrator.SubmitAsync(flow, "wang", StepId, default);

        Assert.Equal(FlowStates.Failed, result.State);

        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Compensate, settle.Decision);
        Assert.NotNull(settle.Compensation);
        Assert.Equal(ArchiveKey, settle.Compensation!.ActionKey);
        // 抵消一次已发生的外部副作用，动作闸不会自己点头：补偿先停在等审批，零外部调用。
        Assert.Equal(ActionStatuses.Pending, settle.Compensation.Result.Status);
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));

        // 批准之后才真的抵消，且带的是第一步留下的外部单号（不是配置名、不是猜的 id）。
        var approved = await run.ApproveAsync(settle.Compensation.Result.RequestId, "boss", default);
        Assert.Equal(ActionStatuses.Succeeded, approved!.Status);

        var archived = Assert.Single(hr.Executed, e => e.Key == ArchiveKey);
        Assert.Equal(42, archived.Request.Arguments.GetProperty("department_id").GetInt32());

        // 人工批准这条路不经过域的审批门——人本身就是审批人；
        // 域审批门只在「提交时自动判定」，而补偿必须先挂起。
        Assert.Equal(0, hr.Approval.RequestCount);
    }

    /// <summary>
    /// 判据一的另一半：补偿动作自己也要等人点头，不会因为它是「收场」就免掉。
    /// 被驳回时零外部调用——收场没有绕开「谁点头」这一步。
    /// 会红：把补偿直接当成一条成功记录写进结果（不看动作闸返回的 status）。
    /// </summary>
    [Fact]
    public async Task S2_补偿必须人工点头_驳回时零外部调用()
    {
        var (settlement, orchestrator, run, hr, buy) = NewService();
        hr.Script[CreateKey] = r => Ok(r, externalId: "42");
        buy.Script[DraftKey] = r => Failed(r, "upstream_rejected");

        var flow = TwoStep(CompensateFirstStep);
        var result = await orchestrator.SubmitAsync(flow, "wang", StepId, default);
        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Compensate, settle.Decision);
        Assert.Equal(ActionStatuses.Pending, settle.Compensation!.Result.Status);
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));   // 等审批 = 零外部调用

        // 人驳回时零外部调用——收场没有绕开「谁点头」这一步。
        var rejected = await run.RejectAsync(settle.Compensation.Result.RequestId, "不同意归档", default);
        Assert.Equal(ActionStatuses.Rejected, rejected!.Status);
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));
    }

    /// <summary>
    /// 判据二：第二步没拿到结论（托管）→ 先查证，绝不补偿。
    /// 会红：把 SettleAsync 的「非 Failed 就走查证」改成「非 Succeeded 就补偿」——
    /// 那么这一步会被当成没做成，第一步被抵消，而对方系统里其实已经存在那张单。
    /// </summary>
    [Fact]
    public async Task S3_第二步不确定时先查证且不补偿()
    {
        var (settlement, orchestrator, run, hr, buy) = NewService();
        hr.Script[CreateKey] = r => Ok(r, externalId: "42");
        buy.Script[DraftKey] = r => Escrowed(r);

        var flow = TwoStep(CompensateFirstStep);
        var result = await orchestrator.SubmitAsync(flow, "wang", StepId, default);

        Assert.Equal(FlowStates.Escrowed, result.State);

        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        // 第二步是写动作且没有声明怎么查证 → 不能猜参数，交人。
        Assert.Equal(SettlementDecisions.Hold, settle.Decision);
        Assert.Null(settle.Verification);
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));   // 没有抵消
    }

    /// <summary>
    /// 判据二的正面分支：声明了查证定义时，真的提交了一次只读查询。
    /// 会红：把 VerifyFirstAsync 里的 submitter 换成域执行体，或不再校验查证目标只读——
    /// 前者绕过了闸门（审批/审计都看不到），后者会让写入被当成查证。
    /// </summary>
    [Fact]
    public async Task S4_声明了查证定义时提交一次只读查询()
    {
        var (settlement, orchestrator, run, hr, buy) = NewService();
        hr.Script[CreateKey] = r => Ok(r, externalId: "42");
        buy.Script[DraftKey] = r => Escrowed(r);
        buy.Script[BuyQueryKey] = r => Ok(r, externalId: "77");

        var flow = TwoStepWithVerification(CompensateFirstStep);
        var result = await orchestrator.SubmitAsync(flow, "wang", StepId, default);
        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        // 查证说「其实已经建出来了」→ 不该补偿，应按同一句话重跑从未完成的步骤继续。
        Assert.Equal(SettlementDecisions.Resume, settle.Decision);
        Assert.NotNull(settle.Verification);
        Assert.Equal(BuyQueryKey, settle.Verification!.ActionKey);
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));
    }

    /// <summary>
    /// 判据二的另一半：查证明确说「没有」→ 此刻才变成确定失败，才许补偿。
    /// 会红：把查证结论只当成参考（查证完仍按不确定处理）——Decision 会停在 Hold 而不是 Compensate。
    /// </summary>
    [Fact]
    public async Task S5_查证明确说没有时才转为补偿()
    {
        var (settlement, orchestrator, run, hr, buy) = NewService();
        hr.Script[CreateKey] = r => Ok(r, externalId: "42");
        buy.Script[DraftKey] = r => Escrowed(r);
        buy.Script[BuyQueryKey] = r => Failed(r, "not_found");

        var flow = TwoStepWithVerification(CompensateFirstStep);
        var result = await orchestrator.SubmitAsync(flow, "wang", StepId, default);
        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Compensate, settle.Decision);
        Assert.NotNull(settle.Verification);
        Assert.Equal(ActionStatuses.Pending, settle.Compensation!.Result.Status);

        await run.ApproveAsync(settle.Compensation.Result.RequestId, "boss", default);
        Assert.Single(hr.Executed, e => e.Key == ArchiveKey);
    }

    /// <summary>
    /// 判据三：同一份流程结论反复收场，只产生一条补偿动作、一次外部写。
    /// 会红：让 requestIdFor 每次随机（例如内部 new Guid）——
    /// 第二次收场会变成一张新的补偿请求，抵消被执行两次（归档两次在 Odoo 上是可重入的，
    /// 但在「撤销」类动作上就是两次副作用）。
    /// </summary>
    [Fact]
    public async Task S6_同一流程重复收场只产生一条补偿动作()
    {
        var (settlement, orchestrator, run, hr, buy) = NewService();
        hr.Script[CreateKey] = r => Ok(r, externalId: "42");
        buy.Script[DraftKey] = r => Failed(r, "upstream_rejected");

        var flow = TwoStep(CompensateFirstStep);
        var result = await orchestrator.SubmitAsync(flow, "wang", StepId, default);

        var first = await settlement.SettleAsync(flow, result, "wang", CaseId, default);
        var second = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Compensate, first.Decision);
        Assert.Equal(SettlementDecisions.Compensate, second.Decision);
        // 第二次是同号回放：返回同一个 requestId，且外部只被写了一次。
        Assert.Equal(first.Compensation!.Result.RequestId, second.Compensation!.Result.RequestId);
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));

        // 只批一次：批准的仍是同一张补偿单，外部只被写一次。
        await run.ApproveAsync(first.Compensation.Result.RequestId, "boss", default);
        Assert.Single(hr.Executed, e => e.Key == ArchiveKey);
    }

    /// <summary>
    /// 判据四：结案结果能回答三句话——第一段变成了什么、第二段是什么、抵消到哪一步。
    /// 会红：把 SettledStep 的 ExternalId 去掉或改填状态字符串——
    /// 「在对方系统里变成什么」就答不出来了，只剩「成功/失败」这种我们自己编的结论。
    /// </summary>
    [Fact]
    public async Task S7_结案答得出两边各是什么状态()
    {
        var (settlement, orchestrator, run, hr, buy) = NewService();
        hr.Script[CreateKey] = r => Ok(r, externalId: "42");
        buy.Script[DraftKey] = r => Failed(r, "upstream_rejected");

        var flow = TwoStep(CompensateFirstStep);
        var result = await orchestrator.SubmitAsync(flow, "wang", StepId, default);
        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        var first = Assert.Single(settle.Completed);
        Assert.Equal(CreateKey, first.ActionKey);            // 哪一段
        Assert.Equal("42", first.ExternalId);                // 在对方系统里变成了什么（对方给的号）
        Assert.Equal(ActionStatuses.Succeeded, first.Status);

        Assert.NotNull(settle.Stopped);
        Assert.Equal(DraftKey, settle.Stopped!.ActionKey);
        Assert.Equal(ActionStatuses.Failed, settle.Stopped.Status);
        Assert.Equal("upstream_rejected", settle.Stopped.Code);  // 对方为什么拒

        // 抵消到哪一步：停在等审批也是「到哪一步」的答案，不粉饰成已完成。
        Assert.Equal(ActionStatuses.Pending, settle.Compensation!.Result.Status);
    }

    /// <summary>
    /// 没有声明补偿 → 确定失败也不猜一个动作去抵。
    /// 会红：把「没有补偿定义」回落到「用域里的某个逆动作」——
    /// 底座就变成了业务判断者，而且它猜的那个动作很可能抵消错对象。
    /// </summary>
    [Fact]
    public async Task S8_没有声明补偿时确定失败也不猜动作()
    {
        var (settlement, orchestrator, run, hr, buy) = NewService();
        hr.Script[CreateKey] = r => Ok(r, externalId: "42");
        buy.Script[DraftKey] = r => Failed(r, "upstream_rejected");

        var flow = TwoStep(compensation: null);
        var result = await orchestrator.SubmitAsync(flow, "wang", StepId, default);
        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Hold, settle.Decision);
        Assert.Null(settle.Compensation);
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));
    }

    /// <summary>
    /// 查证目标不是只读 → 拒绝查证。用写动作去查证等于在不确定处再造一次副作用。
    /// 会红：去掉 VerifyFirstAsync 里的 SideEffecting 检查——那条写入会被执行。
    /// </summary>
    [Fact]
    public async Task S9_查证目标有副作用时拒绝查证()
    {
        var (settlement, orchestrator, run, hr, buy) = NewService();
        hr.Script[CreateKey] = r => Ok(r, externalId: "42");
        buy.Script[DraftKey] = r => Escrowed(r);

        // 故意把「查证」指向一个写动作。
        var flow = new ActionFlow(
            "flow.two",
            [
                new FlowStep(CreateKey, _ => Args(("name", "B4-Dept"))),
                new FlowStep(
                    DraftKey,
                    h => Args(("ref", h.ExternalId ?? "")),
                    new FlowVerification(ArchiveKey, _ => Args(("department_id", 42)))),
            ],
            CompensateFirstStep);

        var result = await orchestrator.SubmitAsync(flow, "wang", StepId, default);
        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Hold, settle.Decision);
        Assert.Null(settle.Verification);
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));
    }

    // ---------- 装置 ----------

    private static readonly FlowCompensation CompensateFirstStep = new(
        ArchiveKey,
        done => Args(("department_id", int.Parse(done[0].Result.ExternalId!, System.Globalization.CultureInfo.InvariantCulture))));

    private static ActionFlow TwoStep(FlowCompensation? compensation)
        => new(
            "flow.two",
            [
                new FlowStep(CreateKey, _ => Args(("name", "B4-Dept"))),
                new FlowStep(DraftKey, h => Args(("ref", h.ExternalId ?? ""))),
            ],
            compensation);

    private static ActionFlow TwoStepWithVerification(FlowCompensation? compensation)
        => new(
            "flow.two",
            [
                new FlowStep(CreateKey, _ => Args(("name", "B4-Dept"))),
                new FlowStep(
                    DraftKey,
                    h => Args(("ref", h.ExternalId ?? "")),
                    new FlowVerification(BuyQueryKey, r => Args(("ref", Str(r.Arguments, "ref") ?? "")))),
            ],
            compensation);

    private static (FlowSettlementService Settlement, ActionOrchestrator Orchestrator,
        ActionRunService Run, ScriptedDomain Hr, ScriptedDomain Buy) NewService()
    {
        var hr = new ScriptedDomain("Hr", [CreateKey, ArchiveKey, QueryKey]);
        var buy = new ScriptedDomain("Buy", [DraftKey, BuyQueryKey]);
        var registry = new ActionSetRegistry([hr, buy]);
        var trace = new InMemoryTraceStore();
        var store = new InMemoryActionRunStore();
        var run = new ActionRunService(registry, trace, store, trace);
        return (new FlowSettlementService(run, registry), new ActionOrchestrator(run), run, hr, buy);
    }

    private static string StepId(int index) => $"flow-step-{index}";
    private static string CaseId(string kind) => $"flow-settle-{kind}";

    private static ActionResult Ok(ActionRequest r, string externalId)
        => new(r.RequestId, ActionStatuses.Succeeded, "ok", externalId, null, default);

    private static ActionResult Failed(ActionRequest r, string code)
        => new(r.RequestId, ActionStatuses.Failed, code, null, code, default);

    private static ActionResult Escrowed(ActionRequest r)
        => new(r.RequestId, ActionStatuses.Escrowed, "escrowed", null, null, default);

    private static ActionResult Timeout(ActionRequest r)
        => new(r.RequestId, ActionStatuses.Timeout, "timeout", null, null, default);

    private static JsonElement Args(params (string Key, object Value)[] fields)
    {
        var dict = fields.ToDictionary(f => f.Key, f => f.Value);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(dict));
        return doc.RootElement.Clone();
    }

    private static string? Str(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// 脚本化动作域：按动作键挂返回值函数。
    /// 五道闸用真的，所以这里只需要能「放行」的四件套与一个记录调用的执行体。
    /// </summary>
    private sealed class ScriptedDomain : IActionSet
    {
        private readonly Dictionary<string, ActionSpec> _specs;

        public ScriptedDomain(string name, IReadOnlyList<string> keys)
        {
            Name = name;
            _specs = keys.ToDictionary(
                k => k,
                k => new ActionSpec(
                    k, $"{name}.{k}.schema",
                    SideEffecting: !k.EndsWith("query", StringComparison.Ordinal),
                    k.EndsWith("query", StringComparison.Ordinal) ? ActionPrimitives.Query : ActionPrimitives.Submit)
                {
                    DisplayName = k,
                    Description = $"{name} 的 {k}，测试用。",
                    RiskLevel = RiskLevels.Low,
                    // 归档必须审批：判据二要证明补偿不会自己点头。
                    RequiresApproval = k.EndsWith("archive", StringComparison.Ordinal),
                    Version = "1",
                    InputSchemaJson = "{}",
                },
                StringComparer.Ordinal);

            QuerySpec = _specs.Values.First(s => s.Primitive == ActionPrimitives.Query);
            Registry = new RegistryView(_specs.Values.ToArray());
        }

        public string Name { get; }
        public Dictionary<string, Func<ActionRequest, ActionResult>> Script { get; } =
            new(StringComparer.Ordinal);

        public List<(string Key, ActionRequest Request)> Executed { get; } = [];
        public CountingApproval Approval { get; } = new();

        public IActionSpecRegistry Registry { get; }
        public IActionSpecRegistry Specs => Registry;
        public ISchemaValidator Schema { get; } = new AllowAll();
        public IPermissionQuery Permissions { get; } = new AllowAllPdp();
        public IBusinessRule Rules { get; } = new AllowAllRule();
        public IApprovalGate Approvals => Approval;
        public IActionExecutor Executor => new ScriptedExecutor(this);
        public ActionSpec QuerySpec { get; }

        private sealed class RegistryView(ActionSpec[] specs) : IActionSpecRegistry
        {
            public ValueTask<IReadOnlyList<ActionSpec>> ListAsync(CancellationToken ct)
                => ValueTask.FromResult<IReadOnlyList<ActionSpec>>(specs);

            public ValueTask<ActionSpec?> FindAsync(string actionKey, CancellationToken ct)
                => ValueTask.FromResult(specs.FirstOrDefault(
                    s => string.Equals(s.ActionKey, actionKey, StringComparison.Ordinal)));
        }
    }

    private sealed class ScriptedExecutor(ScriptedDomain domain) : IActionExecutor
    {
        public ValueTask<ActionResult> ExecuteAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
        {
            domain.Executed.Add((spec.ActionKey, request));
            return ValueTask.FromResult(domain.Script.TryGetValue(spec.ActionKey, out var script)
                ? script(request)
                : new ActionResult(request.RequestId, ActionStatuses.Succeeded, "ok", "1", null, default));
        }
    }

    /// <summary>审批闸：默认通过，可切成拒绝；记请求次数，用来证明「补偿也过审批」。</summary>
    private sealed class CountingApproval : IApprovalGate
    {
        public bool Approved { get; set; } = true;
        public int RequestCount { get; private set; }

        public ValueTask<ApprovalDecision> RequestAsync(ActionRequest request, CancellationToken ct)
        {
            RequestCount++;
            return ValueTask.FromResult(new ApprovalDecision(Approved, Approved ? "测试审批人" : null, "测试"));
        }
    }

    private sealed class AllowAll : ISchemaValidator
    {
        public ValueTask<SchemaDecision> ValidateAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
            => ValueTask.FromResult(new SchemaDecision(true, "ok"));
    }

    private sealed class AllowAllPdp : IPermissionQuery
    {
        public ValueTask<PermissionDecision> QueryAsync(PermissionQuery query, CancellationToken ct)
            => ValueTask.FromResult(new PermissionDecision(true, "ok"));
    }

    private sealed class AllowAllRule : IBusinessRule
    {
        public ValueTask<RuleDecision> EvaluateAsync(ActionRequest request, CancellationToken ct)
            => ValueTask.FromResult(new RuleDecision(true, "ok", []));
    }
}
