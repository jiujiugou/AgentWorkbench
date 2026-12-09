namespace AgentWorkbench.Ports;

/// <summary>
/// 一次动作 run 的状态取值（M1 设计 §2.4）。这里只定义状态字符串，
/// 状态迁移规则在底座侧实现；Rejected / PendingApproval / Unknown 三个状态不得产生外部副作用。
/// </summary>
public static class ActionRunStates
{
    public const string Received = "received";
    public const string Intent = "intent";
    public const string Validated = "validated";
    public const string PendingApproval = "pending_approval";
    public const string Approved = "approved";
    public const string Executing = "executing";
    public const string Unknown = "unknown";
    public const string Completed = "completed";
    public const string Rejected = "rejected";
    public const string Failed = "failed";

    /// <summary>
    /// 托管中的待处置项也占一条 checkpoint，状态值就是结果状态
    /// <see cref="ActionStatuses.Escrowed"/>——两处故意取同一个字符串。
    ///
    /// <para>
    /// 为什么不另起一个值：托管项的队列项与结果行必须能一眼对上，两个不同的字符串
    /// （比如 <c>escrow_pending</c>）只会多一处要维护的映射，而它们的生命周期完全同步。
    /// </para>
    /// </summary>
    public const string Escrowed = ActionStatuses.Escrowed;
}

/// <summary>
/// Checkpoint 只存框架内部执行进度字节，不存业务状态（ADR 0017 §四）。
/// ProgressBlob 对底座同样不透明；业务单据状态属于业务库。
/// </summary>
public sealed record RunCheckpoint(
    string RequestId,
    string State,
    string ProgressBlob,
    DateTimeOffset At);

/// <summary>审批结论。Approver 为空时不得伪造；审批人 / 层级 / 时长由动作域注入的策略决定。</summary>
public sealed record ApprovalDecision(bool Approved, string? Approver, string Reason);

/// <summary>审批闸：注入口，底座只拿 approved / approver，不理解审批规则内容。</summary>
public interface IApprovalGate
{
    ValueTask<ApprovalDecision> RequestAsync(ActionRequest request, CancellationToken ct);
}

/// <summary>
/// run 状态与幂等存储（底座侧）。Suspend / Resume 只处理执行进度；
/// TryBeginExecutionAsync 保证同一 request_id 只领取一次副作用，去重表在底座不在动作域。
/// </summary>
public interface IActionRunStore
{
    ValueTask<RunCheckpoint?> LoadCheckpointAsync(string requestId, CancellationToken ct);

    /// <summary>按状态列待办（宿主审批页用）。只返回 Checkpoint，不含业务单据内容。</summary>
    ValueTask<IReadOnlyList<RunCheckpoint>> ListCheckpointsAsync(string state, CancellationToken ct);

    ValueTask<RunCheckpoint> SuspendAsync(string requestId, string state, string progressBlob, CancellationToken ct);
    /// <summary>
    /// 从挂起态恢复一条待办，<b>取出即从待办队列移除</b>（不是只读）。
    /// 批准与拒绝收口后都必须调用它，否则这条单会永远挂在宿主审批页上。
    /// 已被取走时返回 <c>null</c>，调用方应回 <c>not_pending</c> 而不是再执行一次。
    /// </summary>
    ValueTask<RunCheckpoint?> ResumeAsync(string requestId, CancellationToken ct);

    /// <summary>
    /// 领取并进入执行态：<b>原子地</b>占住请求号 + 留下可查证的现场（<c>executing</c> 记录，含请求快照）。
    ///
    /// <para>
    /// 两件事必须同生共死。只占号不留现场，一旦崩溃、超时取消或写库失败，这一单就永久停在
    /// 「已领取、无终态」：重发被去重表挡住并回报一个语义错误的「重复领取」，扫尾也找不到它
    /// （扫尾按 <c>executing</c> 列记录）。分开写就有这个窗口，合成一个事务才没有。
    /// </para>
    /// <para>返回 <c>false</c> 表示请求号已被领取过，调用方应回退查既有终态，不得再执行一次。</para>
    /// </summary>
    ValueTask<bool> TryBeginExecutionAsync(
        string requestId, string? idempotencyKey, string progressBlob, CancellationToken ct);

    ValueTask<ActionResult?> LoadResultAsync(string requestId, CancellationToken ct);

    /// <summary>
    /// 落终态。
    /// </summary>
    /// <param name="auditComplete">
    /// 这条结果对应的审计链是否完整。<b>执行之后</b>写审计失败时为 <c>false</c>——
    /// 副作用已经发生，不能因为「没记上账」就否认它，但这条结果必须自己声明「证据缺一段」。
    /// 默认 <c>true</c>：调用方不关心这个维度时（拒绝收口、扫尾补终态）行为不变。
    /// <para>
    /// 为什么不塞进 <see cref="ActionResult"/>：那是动作的结论（成没成、为什么），
    /// 而审计完整性是<b>记录本身的元数据</b>。混进结论会让每个构造点都被迫回答一个
    /// 与业务无关的问题，也会让「结果」这个词同时指两件事。
    /// </para>
    /// </param>
    ValueTask SaveResultAsync(ActionResult result, CancellationToken ct, bool auditComplete = true);
}

/// <summary>审计反查：按 request_id 取回完整轨迹，供「谁 / 何时 / 看到什么 / 依据哪条规则 / 变成什么」复核。</summary>
public interface IAuditQuery
{
    ValueTask<IReadOnlyList<TraceEvent>> AuditTrailAsync(string requestId, CancellationToken ct);
}

/// <summary>
/// 动作集组合契约：组合根只替换这一个实例即可换域（AC-01）。
/// 业务语义全部由动作域提供，Core 下任何项目不得引用 Domains。
/// </summary>
public interface IActionSet
{
    string Name { get; }
    IActionSpecRegistry Specs { get; }
    ISchemaValidator Schema { get; }
    IPermissionQuery Permissions { get; }
    IBusinessRule Rules { get; }
    IActionExecutor Executor { get; }
    IApprovalGate Approvals { get; }
    // 超时后只用它发起查证，绝不重放写动作（M1 设计 §2.2 步骤 5 / §5.2）。
    ActionSpec QuerySpec { get; }
}
