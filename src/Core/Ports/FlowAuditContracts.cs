namespace AgentWorkbench.Ports;

/// <summary>
/// 链级审计的一步：记序号、能力名、请求号、终态、外部单号，**外加原请求参数原文**。
/// 参数原文是唯一一份业务内容，它进这一行不是为了检索，而是收场要靠它重建查证参数——
/// 链级记录比动作审计活得久（动作审计可能被清理），重建时就只剩这一份。
/// 底座不解析它，也不在它上面做任何判断；链级表仍然只是索引与顺序。
/// </summary>
/// <param name="Index">在流程里的次序，从 0 起。</param>
/// <param name="ActionKey">能力名，底座只当字符串。</param>
/// <param name="RequestId">这一条的动作请求号，用它去 action_trace 反查五字段。</param>
/// <param name="Status">动作终态字符串。</param>
/// <param name="ExternalId">对方系统单号；没有就是 null，不补默认值。</param>
public sealed record FlowAuditStep(
    int Index,
    string ActionKey,
    string RequestId,
    string Status,
    string? ExternalId,

    /// <summary>原动作请求的 JSON 原文。底座不解析，只原样留着——收场时要靠它重建查证参数。</summary>
    string ArgumentsJson);

/// <summary>
/// 一次跨系统流程的链级记录。回答「这条链走过哪几步、哪步成了、怎么收场的」。
/// <b>只读、不参与执行</b>：编排与收场都不能读它来决定下一步——
/// 判据始终在动作闸的 checkpoint 与审计里，这份记录只是事后索引。
/// </summary>
/// <param name="FlowId">流程号。</param>
/// <param name="State">流程终态（FlowStates）。</param>
/// <param name="Steps">已完成与停止步，按流程顺序。</param>
/// <param name="SettlementDecision">收场决定；未收场为 null。</param>
/// <param name="At">写入时间（ISO-8601）。</param>
public sealed record FlowAuditRecord(
    string FlowId,
    string State,
    IReadOnlyList<FlowAuditStep> Steps,
    string? SettlementDecision,
    string At);

/// <summary>
/// 链级审计端口（P03）。写入由编排在终态时调用；读取只给只读追溯入口用。
/// 与 <c>IActionRunStore</c> 分开：链级记录不进执行状态机，不能被当成「谁该执行」的判据。
/// </summary>
public interface IFlowAuditStore
{
    /// <summary>
    /// 落一条链级记录。同一流程号 + 同一组步骤请求号重复落只保留一条（幂等），
    /// 收场决定可以后补 <see cref="UpdateDecisionAsync"/>。
    /// </summary>
    ValueTask SaveAsync(FlowAuditRecord record, CancellationToken ct);

    ValueTask<FlowAuditRecord?> LoadAsync(string flowId, CancellationToken ct);

    /// <summary>
    /// 列出全部链，按写入时间倒序。给链目录页当入口——
    /// 没有它，查一条链必须先知道 flowId，等于没有入口。
    /// <b>只读索引，不参与执行</b>：编排与收场都不读这里决定下一步。
    /// </summary>
    ValueTask<IReadOnlyList<FlowAuditRecord>> ListAsync(CancellationToken ct);

    /// <summary>按任一动作请求号反查它属于哪条链、是第几步。</summary>
    ValueTask<FlowAuditRecord?> FindByRequestIdAsync(string requestId, CancellationToken ct);

    /// <summary>补记收场决定；不存在时返回 false，不新建记录。</summary>
    ValueTask<bool> RecordSettlementAsync(string flowId, string decision, CancellationToken ct);
}
