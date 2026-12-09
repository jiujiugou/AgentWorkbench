namespace AgentWorkbench.Ports;

/// <summary>
/// 动作运行<b>提交面</b>：把一张已构造好的请求交给收单入口，五道校验、挂起、幂等、审计的顺序全在实现里。
/// <para>
/// 只有这一个方法，是刻意的：模型侧的 <c>propose_action</c> 工具只该拿到提交能力。
/// 合并成一个「什么都能干」的接口，等于让工具顺手就能调到 <see cref="IActionRunAdmin.ApproveAsync"/> ——
/// 审批的全部意义是「人点头」，模型能批准自己提的动作，这道闸就没有了。
/// 拆开之后「工具批不了自己」是<b>编译期事实</b>，不靠代码审查。
/// </para>
/// </summary>
public interface IActionRunSubmitter
{
    /// <summary>
    /// 提交一次动作。<b>需要审批的动作在这里挂起并返回待审结论，此刻外部一次都没被调用</b>；
    /// 不需要审批的当场走完五道并执行。
    /// </summary>
    ValueTask<ActionResult> SubmitDeferredAsync(ActionRequest request, CancellationToken ct);
}

/// <summary>
/// 动作运行<b>处置面</b>：宿主审批页用的「看待办 / 批 / 驳 / 查审计」。
/// <para>
/// 继承 <see cref="IActionRunSubmitter"/> 是因为宿主同时提供手动提交端点（<c>POST /api/actions</c>），
/// 而处置本身不隐含提交能力 —— 只是因为两者由同一个实现提供、服务于同一个页面。
/// </para>
/// <para>
/// 与实现分离的理由：这四个能力原本只存在于具体类上，宿主直接依赖具体类。
/// 换宿主（CLI、运维脚本、审批机器人）或加第二个消费方时，写路径有契约、处置路径没有，
/// 「能不能只换入口」就有两种答案。端口两侧对称，这句话才有一个答案。
/// </para>
/// </summary>
public interface IActionRunAdmin : IActionRunSubmitter
{
    /// <summary>取回一条挂起请求的原始参数，用于审批页展示「要批的是什么」。不存在返回 <c>null</c>。</summary>
    ValueTask<ActionRequest?> LoadPendingRequestAsync(string requestId, CancellationToken ct);

    /// <summary>
    /// 人工批准：领取并执行这一次动作。<b>只应执行一次</b>；重复批准返回 <c>null</c> 或既有终态，
    /// 不得再产生一次外部副作用。
    /// </summary>
    ValueTask<ActionResult?> ApproveAsync(string requestId, string approver, CancellationToken ct);

    /// <summary>
    /// 人工拒绝：产生可查回的终态，<b>零外部调用</b>。重复拒绝同批准，不得再动外部系统。
    /// </summary>
    ValueTask<ActionResult?> RejectAsync(string requestId, string reason, CancellationToken ct);

    /// <summary>
    /// 审计反查：这一单从提交到收口的全部轨迹，按发生顺序。<b>只读，不启动任何东西</b>。
    /// 与 <see cref="IActionHistoryQuery"/>（列表）的分工：这里给单条的细节，那里给多条的摘要。
    /// </summary>
    ValueTask<IReadOnlyList<TraceEvent>> AuditTrailAsync(string requestId, CancellationToken ct);
}
