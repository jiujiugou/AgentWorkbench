namespace AgentWorkbench.ApplicationTests.Orchestration;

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
        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", StepId, default);

        Assert.Equal(FlowStates.Failed, result.State);

        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Compensate, settle.Decision);
        Assert.NotNull(settle.Compensation);
        Assert.Equal(ArchiveKey, settle.Compensation!.ActionKey);
        // 抵消一次已发生的外部副作用，动作闸不会自己点头：补偿先停在等审批，零外部调用。
        Assert.Equal(ActionStatuses.Pending, settle.Compensation.Result.Status);
        // 补偿不是流程里的某一步：下标必须是 -1，否则会被当成「第 N 步又执行了一次」。
        Assert.Equal(-1, settle.Compensation.Index);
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
        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", StepId, default);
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
        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", StepId, default);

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
        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", StepId, default);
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
        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", StepId, default);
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
        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", StepId, default);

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
        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", StepId, default);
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
        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", StepId, default);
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

        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", StepId, default);
        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Hold, settle.Decision);
        Assert.Null(settle.Verification);
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));
    }

    /// <summary>
    /// 收场分叉的四个入口本身：走完 / 等审批 / 停下但没有停止步 / 确定失败但一步没做成。
    ///
    /// 这四条都不会走到「补偿」或「查证」，正因为它们是<b>什么都不做</b>的分支，
    /// 最容易写成「顺手补一下」——而补一下就抹掉了本不该碰的东西。
    /// </summary>
    [Fact]
    public async Task S10_流程已走完时不收场只交现状()
    {
        var (settlement, _, _, hr, buy) = NewService();
        var flow = TwoStep(CompensateFirstStep);
        var result = FlowResultOf(FlowStates.Completed,
            [Outcome(0, CreateKey, ActionStatuses.Succeeded, externalId: "42"),
             Outcome(1, DraftKey, ActionStatuses.Succeeded, externalId: "43")],
            stopped: null);

        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.None, settle.Decision);
        Assert.Null(settle.Compensation);
        Assert.Null(settle.Verification);
        Assert.Equal(2, settle.Completed.Count);      // 现状照交，供结案回答「两边现在什么状态」
        Assert.Empty(hr.Executed);
        Assert.Empty(buy.Executed);
        // 结案一行要能看出是哪条链、什么结论——这是日志与工具回话唯一带得走的东西。
        Assert.Contains(flow.FlowId, settle.Summary());
        Assert.Contains(SettlementDecisions.None, settle.Summary());
    }

    /// <summary>
    /// 停在等审批：那一步一次外部调用都没有（pending 的语义），所以既没有要抵的，也没有要问的。
    /// 关键在两处：拒绝补偿，且<b>停止步为空时不要凭空造一个</b>。
    /// </summary>
    [Fact]
    public async Task S11_停在等审批时既不补偿也不查证()
    {
        var (settlement, _, _, hr, _) = NewService();
        var flow = TwoStep(CompensateFirstStep);
        var done = Outcome(0, CreateKey, ActionStatuses.Succeeded, externalId: "42");

        // 分支一：没有人停在半路（整条链挂在「下一步要审批」上）。
        var nothingStopped = await settlement.SettleAsync(
            flow, FlowResultOf(FlowStates.Suspended, [done], stopped: null), "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.WaitApproval, nothingStopped.Decision);
        Assert.Null(nothingStopped.Stopped);
        Assert.Null(nothingStopped.Compensation);

        // 分支二：确实有一步停在 pending，现状要照交（审批人得知道停在哪）。
        var pending = Outcome(1, DraftKey, ActionStatuses.Pending, "approval");
        var stoppedAtPending = await settlement.SettleAsync(
            flow, FlowResultOf(FlowStates.Suspended, [done], pending), "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.WaitApproval, stoppedAtPending.Decision);
        Assert.NotNull(stoppedAtPending.Stopped);
        Assert.Equal(1, stoppedAtPending.Stopped!.Index);

        // 两条分支都不该产生任何外部调用。
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));
    }

    /// <summary>
    /// 失败态却没有停止步：说不出「该问还是该抵」，只能交人。
    /// 会红：把 Stopped 为空的默认动作猜成补偿——那会抵消一个不知道是否存在的前序步骤。
    /// </summary>
    [Fact]
    public async Task S12_失败态但没有停止步时交人不猜()
    {
        var (settlement, _, _, hr, _) = NewService();
        var flow = TwoStep(CompensateFirstStep);
        var result = FlowResultOf(FlowStates.Failed,
            [Outcome(0, CreateKey, ActionStatuses.Succeeded, externalId: "42")], stopped: null);

        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Hold, settle.Decision);
        Assert.Contains("没有停止步", settle.Reason);
        Assert.Null(settle.Compensation);
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));
    }

    /// <summary>
    /// 对方明确拒绝，但整条链一步都没做成（第一步就失败）：没有东西可抵消，不提交补偿动作。
    /// 会红：去掉 <c>Completed.Count == 0</c> 那条提前返回——补偿动作会被提交，
    /// 而它构造参数时会去取一个不存在的「已完成步骤」。
    /// </summary>
    [Fact]
    public async Task S13_确定失败但一步没做成时不提交补偿()
    {
        var (settlement, _, _, hr, _) = NewService();
        var flow = TwoStep(CompensateFirstStep);
        var result = FlowResultOf(FlowStates.Failed, [],
            Outcome(0, CreateKey, ActionStatuses.Failed, "upstream_rejected"));

        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Hold, settle.Decision);
        Assert.Contains("什么都没碰", settle.Reason);
        Assert.Null(settle.Compensation);
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));
    }

    /// <summary>
    /// 没声明怎么查证、而停止步是写动作 → 交人。
    ///
    /// <para>
    /// 这条断言的是<b>依据</b>而不是结论：把「有副作用」这一支去掉之后，代码会退到
    /// 「拿它自己去查证」，随后在下一关被「查证目标有副作用」拦下——结论同样是 Hold，
    /// 只有拒绝理由不同。所以这里必须钉住理由，否则两次拒绝看起来一模一样。
    /// </para>
    ///
    /// 会红：把 <c>spec is null || spec.SideEffecting</c> 改成 <c>&amp;&amp;</c>。
    /// </summary>
    [Fact]
    public async Task S14_未声明查证且停止步是写动作时按未声明交人()
    {
        var (settlement, _, _, hr, _) = NewService();
        var flow = TwoStep(CompensateFirstStep);
        var result = FlowResultOf(FlowStates.Escrowed,
            [Outcome(0, CreateKey, ActionStatuses.Succeeded, externalId: "42")],
            Outcome(1, DraftKey, ActionStatuses.Escrowed, "escrowed"));

        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Hold, settle.Decision);
        Assert.Contains("未声明怎么查证", settle.Reason);
        Assert.DoesNotContain("查证目标", settle.Reason);   // 不是「查证目标有副作用」那一支
        Assert.Null(settle.Verification);
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));
    }

    /// <summary>
    /// 声明了查证动作，但那个键在本域解析不到：不猜、不问，交人。
    /// 会红：把「解析不到」当成「原样再问一次」。
    /// </summary>
    [Fact]
    public async Task S15_声明的查证目标不在本域时交人()
    {
        var (settlement, orchestrator, _, hr, buy) = NewService();
        hr.Script[CreateKey] = r => Ok(r, externalId: "42");
        buy.Script[DraftKey] = r => Escrowed(r);

        var flow = new ActionFlow(
            "flow.two",
            [
                new FlowStep(CreateKey, _ => Args(("name", "B4-Dept"))),
                new FlowStep(
                    DraftKey,
                    h => Args(("ref", h.ExternalId ?? "")),
                    new FlowVerification("buy.order.absent", _ => Args(("ref", "PO-1")))),
            ],
            CompensateFirstStep);

        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", StepId, default);
        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Hold, settle.Decision);
        Assert.Contains("不在任何已装配的动作域", settle.Reason);
        Assert.Null(settle.Verification);
        Assert.Empty(buy.Executed.Where(e => e.Key == "buy.order.absent"));
    }

    /// <summary>
    /// 查证本身也问不出（查询超时）：托管保留，不许重试原动作、也不许转成补偿。
    /// 会红：把「其余状态」那支写回 Hold 之外的分支（例如当成 Failed 去抵消）。
    /// </summary>
    [Fact]
    public async Task S16_查证自己也问不出时保留托管不补偿()
    {
        var (settlement, orchestrator, _, hr, buy) = NewService();
        hr.Script[CreateKey] = r => Ok(r, externalId: "42");
        buy.Script[DraftKey] = r => Escrowed(r);
        buy.Script[BuyQueryKey] = r => Timeout(r);

        var flow = TwoStepWithVerification(CompensateFirstStep);
        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", StepId, default);
        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Hold, settle.Decision);
        Assert.Contains("查证未给出可判断的结论", settle.Reason);
        Assert.NotNull(settle.Verification);
        Assert.Equal(BuyQueryKey, settle.Verification!.ActionKey);
        Assert.Null(settle.Compensation);
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));
    }

    /// <summary>
    /// 停止步的下标落在流程定义之外（记录与定义对不上）：不按下标去取步骤，不崩。
    /// 会红：把下标检查改成直接 <c>flow.Steps[stopped.Index]</c> —— 越界抛异常。
    /// </summary>
    [Fact]
    public async Task S17_停止步下标越界时按未声明查证处理()
    {
        var (settlement, _, _, hr, _) = NewService();
        var flow = TwoStep(CompensateFirstStep);
        var result = FlowResultOf(FlowStates.Escrowed,
            [Outcome(0, CreateKey, ActionStatuses.Succeeded, externalId: "42")],
            Outcome(9, DraftKey, ActionStatuses.Escrowed, "escrowed"));

        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Hold, settle.Decision);
        Assert.Null(settle.Compensation);
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));
    }

    /// <summary>
    /// 停止步正好是第 0 步：仍要按定义取它的查证声明，不能因为下标是 0 就当成「没有这一步」。
    /// 会红：把 <c>stopped.Index &gt;= 0</c> 写成 <c>&gt; 0</c>——第一步的声明会被丢掉，
    /// 退化成「没声明查证」直接交人。
    /// </summary>
    [Fact]
    public async Task S18_停止步是第一步时仍按定义取查证声明()
    {
        var (settlement, _, _, hr, _) = NewService();
        hr.Script[QueryKey] = r => Ok(r, externalId: "42");

        var flow = new ActionFlow(
            "flow.two",
            [
                new FlowStep(CreateKey, _ => Args(("name", "B4-Dept")),
                    new FlowVerification(QueryKey, _ => Args(("name", "B4-Dept")))),
                new FlowStep(DraftKey, _ => Args(("ref", ""))),
            ],
            CompensateFirstStep);

        var result = FlowResultOf(FlowStates.Escrowed, [],
            Outcome(0, CreateKey, ActionStatuses.Escrowed, "escrowed"));
        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Resume, settle.Decision);
        Assert.Equal(QueryKey, settle.Verification!.ActionKey);
    }

    /// <summary>
    /// 停止步的动作键不在任何已装配的域里：拿不到规格，也就判不了它是读还是写 → 交人。
    /// 会红：把 <c>owner is null ? null : …</c> 改成直接取 <c>owner.Specs</c>——空引用。
    /// </summary>
    [Fact]
    public async Task S19_停止步的动作不在任何域时交人()
    {
        var (settlement, _, _, hr, _) = NewService();
        var flow = TwoStep(CompensateFirstStep);
        var result = FlowResultOf(FlowStates.Escrowed,
            [Outcome(0, CreateKey, ActionStatuses.Succeeded, externalId: "42")],
            Outcome(1, DraftKey, ActionStatuses.Escrowed, "escrowed") with { ActionKey = "buy.unknown" });

        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Hold, settle.Decision);
        Assert.Contains("未声明怎么查证", settle.Reason);
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));
    }

    /// <summary>
    /// 停止步下标恰好等于步骤数（差一格也是越界）：按下标取会抛，必须当成「没有这一步」。
    /// 会红：把 <c>stopped.Index &lt; flow.Steps.Count</c> 写成 <c>&lt;=</c>。
    /// </summary>
    [Fact]
    public async Task S20_停止步下标等于步骤数时按越界处理()
    {
        var (settlement, _, _, hr, _) = NewService();
        var flow = TwoStep(CompensateFirstStep);
        var result = FlowResultOf(FlowStates.Escrowed,
            [Outcome(0, CreateKey, ActionStatuses.Succeeded, externalId: "42")],
            Outcome(2, DraftKey, ActionStatuses.Escrowed, "escrowed"));   // Steps.Count == 2

        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Hold, settle.Decision);
        Assert.Empty(hr.Executed.Where(e => e.Key == ArchiveKey));
    }

    /// <summary>
    /// 查证说「其实成了」但对方没给单号：结论里要写「无」，不能是空串。
    /// 空串会让人以为「单号字段缺失」，而「对方确实没有单号」是一个可判断的事实。
    /// 会红：把 <c>?? "无"</c> 改成 <c>?? ""</c>。
    /// </summary>
    [Fact]
    public async Task S21_查证成立但没有单号时结论写明无()
    {
        var (settlement, orchestrator, _, hr, buy) = NewService();
        hr.Script[CreateKey] = r => Ok(r, externalId: "42");
        buy.Script[DraftKey] = r => Escrowed(r);
        buy.Script[BuyQueryKey] = r => new ActionResult(
            r.RequestId, ActionStatuses.Succeeded, "ok", null, null, default);

        var flow = TwoStepWithVerification(CompensateFirstStep);
        var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", StepId, default);
        var settle = await settlement.SettleAsync(flow, result, "wang", CaseId, default);

        Assert.Equal(SettlementDecisions.Resume, settle.Decision);
        Assert.Contains("无", settle.Reason);
        Assert.DoesNotContain("外部单号 ）", settle.Reason);
    }

    /// <summary>
    /// 收场是外部动作入口：流程与结案结论都是必填，传空要当场抛，不能走到一半再空引用。
    /// 会红：删掉 SettleAsync 顶部两条 ArgumentNullException 守卫。
    /// </summary>
    [Fact]
    public async Task S22_流程或结论为空时当场抛出()
    {
        var (settlement, _, _, _, _) = NewService();
        var flow = TwoStep(CompensateFirstStep);
        var result = FlowResultOf(FlowStates.Failed, [], null);

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => settlement.SettleAsync(null!, result, "wang", CaseId, default).AsTask());
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => settlement.SettleAsync(flow, null!, "wang", CaseId, default).AsTask());
    }

    // ---------- 装置 ----------

    private static FlowResult FlowResultOf(
        string state, IReadOnlyList<FlowStepOutcome> completed, FlowStepOutcome? stopped)
        => new("flow.two", state, completed, stopped);

    private static FlowStepOutcome Outcome(
        int index, string actionKey, string status, string? code = null, string? externalId = null)
        => new(index, actionKey,
            new ActionRequest($"flow-req-{index}", "wang", actionKey, Args(("k", index)), $"flow-req-{index}"),
            new ActionResult($"flow-req-{index}", status, code ?? status, externalId, code, default));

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
