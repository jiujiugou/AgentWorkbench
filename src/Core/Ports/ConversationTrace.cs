namespace AgentWorkbench.Ports;

/// <summary>
/// 「一次输入」的合并视图：同一份 JSON 里同时给出 run 轨迹、动作审计与动作现场。
///
/// <para>
/// 存在的理由是<b>关联键已经落库，但没人能一次看全</b>：
/// <c>agent_runs</c> 按 run 可查、<c>action_trace</c> 按 requestId 可查，
/// 而「这次输入到底跑了什么、提了哪几单、卡在哪」需要三次查询加一次人工拼装。
/// 本视图只做拼装，不产生新事实——每一段都是库里已有行的原样搬运，
/// 缺什么就留空，<b>不补默认值、不猜</b>。
/// </para>
/// <para>
/// 归属不在这里判定：本接口只按 <c>(ConversationId, ClientMessageId)</c> 取数据，
/// 调用方必须先确认该会话属于当前身份，否则等于把隔离交给字符串。
/// </para>
/// </summary>
/// <param name="GeneratedAt">视图生成时刻。它是「这份快照什么时候取的」，不是业务时间。</param>
public sealed record ConversationTraceView(
    string ConversationId,
    string ClientMessageId,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<ConversationRunView> Runs,
    IReadOnlyList<ConversationActionView> Actions);

/// <summary>一次 run 的可观测记录；字段与 <c>agent_runs</c> / <c>agent_steps</c> 一一对应。</summary>
/// <param name="LatencyMs">库中为空时取 0（历史行没记耗时），与既有回放端点的口径一致。</param>
/// <param name="StartedAt">原样透传库中的 ISO-8601 字符串，不做时区归一——归一就是改写证据。</param>
public sealed record ConversationRunView(
    long RunId,
    string Status,
    int Iterations,
    string? Model,
    long LatencyMs,
    long? InputTokens,
    long? OutputTokens,
    bool Complete,
    string? ErrorCode,
    string? Error,
    ConversationRunStopView? Stop,
    string? StartedAt,
    string? FinishedAt,
    IReadOnlyList<ConversationStepView> Steps);

/// <summary>停因的结构化依据：类别 + 观测值 + 阈值 + 对象。</summary>
public sealed record ConversationRunStopView(string Kind, long Observed, long Limit, string? Subject);

/// <summary>run 中的单步；<see cref="Truncated"/> 区分「模型只看到这么多」与「本来就这么短」。</summary>
public sealed record ConversationStepView(
    int Iteration,
    string Kind,
    string? Tool,
    string? Arguments,
    string? Result,
    string? Error,
    bool Truncated);

/// <summary>
/// 一次动作的合并记录：审计事件按 <c>seq</c> 顺序 + 终态结果 + 当前现场。
/// </summary>
/// <param name="State">
/// 当前现场（<c>action_checkpoints.state</c>）：<c>pending_approval</c> / <c>executing</c> 等；
/// 已收口或从未落现场时为 null。它回答「卡在哪」，<see cref="Status"/> 回答「最后变成什么」，两件事不混。
/// </param>
/// <param name="Status">终态；尚未收口时为 null——<b>不写 pending</b>，null 本身就是「没有终态」。</param>
/// <param name="Data">
/// 结果数据（<c>action_results.data_json</c>）解析后的 JSON。解析失败时为 null 且 <see cref="DataRaw"/> 保留原文，
/// 让「数据坏了」与「没有数据」分得开。
/// </param>
/// <param name="AuditComplete">
/// 这条结果的审计链是否完整。执行后写审计失败时为 <c>false</c>——副作用已经发生，
/// 但「谁批的、变成什么」这一段没记上。<b>看到 false 就该去查日志，而不是把它当成正常终态。</b>
/// 未收口（没有结果行）时为 <c>true</c>：还没有审计可缺。
/// </param>
public sealed record ConversationActionView(
    string RequestId,
    string ActionKey,
    string? State,
    string? Status,
    string? Code,
    string? ExternalId,
    string? ErrorCode,
    JsonElement? Data,
    string? DataRaw,
    bool AuditComplete,
    string? SubmittedAt,
    IReadOnlyList<ConversationAuditEventView> Events);

/// <summary>
/// 审计事件；五字段原样，不在这里做解释。
/// 末尾两项是归属：发起人 <see cref="Subject"/> 与判定时的依据版本 <see cref="SpecVersion"/>；
/// 旧历史行没有这两项，为 null。<b>原样搬运，不补默认值</b>。
/// </summary>
public sealed record ConversationAuditEventView(
    string Stage,
    string Outcome,
    string Intent,
    string Arguments,
    string? Approver,
    string? Result,
    string? ExternalId,
    string At,
    string? Subject,
    string? SpecVersion);

/// <summary>
/// 按「哪一次输入」取合并视图的读口。
///
/// <para>
/// 与 <see cref="IActionHistoryQuery"/> 的分工：那个按时间倒序给「最近发生了哪些动作」，
/// 用于追溯页入口；本接口按关联键给「这一次输入的全部痕迹」，用于排障与回放。
/// 两者都不写、都不启动 run。
/// </para>
/// <para>
/// 查不到时返回空视图（<c>Runs</c> 与 <c>Actions</c> 均为空列表），不返回 <c>null</c>——
/// 「这次输入没提动作」与「存储不可用」是两回事，前者是正常结果。
/// </para>
/// </summary>
public interface IConversationTraceReader
{
    Task<ConversationTraceView> ReadAsync(
        string conversationId, string clientMessageId, CancellationToken cancellationToken = default);
}
