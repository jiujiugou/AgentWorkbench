namespace AgentWorkbench.Ports;

/// <summary>
/// 托管的三个结束动作。<b>是「人做了什么」，不是「业务成没成」</b>——
/// 所以它不改变 <see cref="ActionResult"/> 的状态值：托管结束后状态仍是
/// <see cref="ActionStatuses.Escrowed"/>，只是多了一个「已收场」的标记。
///
/// <para>
/// 为什么不把结束映射成 <c>succeeded</c> / <c>failed</c>：只有 <see cref="RolledBack"/>
/// 能诚实地判成「没成」。<see cref="Accepted"/> 与 <see cref="HandedOver"/> 都无法二值化——
/// 人接受的是「现状」，现状可能成、可能没成；转交意味着这件事不再由我们判断。
/// 硬塞进二值里就是替人编一个结论，而审计的价值恰好在于不编。
/// </para>
/// </summary>
public static class EscrowOutcomes
{
    /// <summary>人工确认已收回（在对方系统里撤掉了）。只有声明有逆动作的动作才允许这一项。</summary>
    public const string RolledBack = "rolled_back";

    /// <summary>接受现状，不再动。人核过对方系统，认为当前状态可接受。</summary>
    public const string Accepted = "accepted";

    /// <summary>转交别的流程处理，本产品不再跟进。</summary>
    public const string HandedOver = "handed_over";

    public static readonly IReadOnlyList<string> All = [RolledBack, Accepted, HandedOver];

    public static bool IsKnown(string? value)
        => value is not null && All.Contains(value, StringComparer.Ordinal);

    /// <summary>
    /// 某个可回收性声明允许哪些结束动作。<b>单点定义</b>：服务端校验与界面展示都从这里取，
    /// 各写一遍就会出现「界面给了按钮、后端拒绝」或更糟的「后端放过、界面没入口」。
    ///
    /// <para>声明 <see cref="RecallModes.Unavailable"/> 时没有 <see cref="RolledBack"/>——
    /// 人不能撤掉一个不存在的逆动作。</para>
    /// </summary>
    public static IReadOnlyList<string> AllowedFor(string? recallMode)
        => string.Equals(recallMode, RecallModes.Unavailable, StringComparison.Ordinal)
            ? [Accepted, HandedOver]
            : All;
}

/// <summary>
/// 一条待处置的托管。给「人能看见」用的<b>只读视图</b>，不是待办系统：
/// 不分派、不通知、不设 SLA。它存在的唯一理由是让
/// <see cref="ActionStatuses.Escrowed"/> 那条「必须有出口」的不变量有落点。
/// </summary>
/// <param name="ActionKey">
/// 快照不可读时为 <c>null</c>。故意留着这一条而不是跳过：跳过等于把一条已经产生过
/// 外部副作用的单子从人眼前抹掉，比显示得难看危险得多。
/// </param>
/// <param name="RecallMode">域声明，决定能不能出现 <see cref="EscrowOutcomes.RolledBack"/>。</param>
public sealed record EscrowRecord(
    string RequestId,
    string? ActionKey,
    string? DisplayName,
    string Subject,
    string Code,
    string? ExternalId,
    string RecallMode,
    string ActionSet,
    JsonElement Arguments,
    DateTimeOffset At);

/// <summary>
/// 托管出口。两个能力：<b>看得见</b>（列待处置）与<b>关得掉</b>（三个结束动作）。
///
/// <para>
/// 与 <see cref="IActionRunAdmin"/> 的分工：那边管「事前准不准做」（审批），
/// 这边管「事后怎么收场」。两者都锚在 <c>request_id</c> 上，但风险方向相反——
/// 审批时零外部副作用，托管时副作用已经存在。
/// </para>
/// </summary>
public interface IEscrowExit
{
    /// <summary>列出仍待处置的托管（已收场的不在其中）。只读，不启动任何东西。</summary>
    ValueTask<IReadOnlyList<EscrowRecord>> ListOpenAsync(CancellationToken ct);

    /// <summary>这条已收场的托管被怎么结束的；没结束过返回 <c>null</c>。结果不存在时也返回 <c>null</c>。</summary>
    ValueTask<string?> LoadOutcomeAsync(string requestId, CancellationToken ct);

    /// <summary>
    /// 结束一条托管。<b>只应发生一次</b>：重复结束返回 <c>null</c>，不得覆盖第一次的结论。
    /// </summary>
    /// <returns>
    /// <c>null</c> = 不存在、不是托管、或已被别的调用结束；
    /// <see cref="ActionStatuses.Rejected"/> = 结论本身不合法（未知取值 / 该动作没有逆动作），
    /// 此时<b>不写任何状态</b>；其余为结束后的结果（状态仍是 <c>escrowed</c>）。
    /// </returns>
    ValueTask<ActionResult?> CloseAsync(
        string requestId, string outcome, string approver, string reason, CancellationToken ct);
}

/// <summary>
/// 托管标记的存储半边。与 <see cref="IActionRunStore"/> 分开成两个接口，
/// 是因为前者已被多个测试替身实现——把「关托管」塞进去会让所有替身被迫实现一个
/// 与它们无关的能力。同一个存储实例可以同时实现两个接口，不需要第二份状态。
/// </summary>
public interface IEscrowStore
{
    /// <summary>
    /// 原子地把一条<b>仍开着</b>的托管标成已收场，返回是否由本次调用真正写入。
    /// 条件写（<c>WHERE status='escrowed' AND escrow_outcome IS NULL</c>）而不是先查后写：
    /// 两个有权限的人同时点结束，只能有一个生效，另一个必须看到 0 行。
    /// </summary>
    ValueTask<bool> TryCloseEscrowAsync(string requestId, string outcome, CancellationToken ct);

    /// <summary>已收场的结束动作；没结束过、或结果行不存在时返回 <c>null</c>。</summary>
    ValueTask<string?> LoadEscrowOutcomeAsync(string requestId, CancellationToken ct);
}
