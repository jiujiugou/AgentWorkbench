namespace AgentWorkbench.ActionGateway;

using AgentWorkbench.Ports;

/// <summary>
/// 审计落库通道的内存实现：只提供结构与落库通道，不产生业务内容（M1 设计 §6）。
/// 同时实现 ITraceSink 与 IAuditQuery，支持按 request_id 反查完整轨迹。
/// Available=false 用于验证「轨迹写不进去必须拒绝」这道 fail-closed 门禁。
/// </summary>
public sealed class InMemoryTraceStore : ITraceSink, IAuditQuery, IActionHistoryQuery
{
    private readonly object _gate = new();
    private readonly List<TraceEvent> _events = [];

    public bool Available { get; set; } = true;

    /// <summary>
    /// 只让某一个阶段的写入失败；<c>null</c> 表示全部成功。
    /// <para>
    /// 用来区分「审计整体不可用」与「某一笔写失败」：前者在审计闸就被拒绝，
    /// 动作根本进不了执行段；而「执行后那一笔失败」必须靠阶段级故障才模拟得出来。
    /// </para>
    /// </summary>
    public string? FailOnStage { get; set; }

    public int WriteAttempts { get; private set; }

    public IReadOnlyList<TraceEvent> Events
    {
        get { lock (_gate) return _events.ToArray(); }
    }

    public ValueTask<AuditWriteResult> WriteAsync(TraceEvent trace, CancellationToken ct)
    {
        lock (_gate)
        {
            WriteAttempts++;
            if (!Available)
                return ValueTask.FromResult(new AuditWriteResult(false, "trace sink unavailable; fail-closed"));
            if (FailOnStage is not null && string.Equals(trace.Stage, FailOnStage, StringComparison.Ordinal))
                return ValueTask.FromResult(new AuditWriteResult(false, $"stage {trace.Stage} write failed"));
            _events.Add(trace);
        }
        return ValueTask.FromResult(new AuditWriteResult(true, "written"));
    }

    public ValueTask<IReadOnlyList<TraceEvent>> AuditTrailAsync(string requestId, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<TraceEvent> result = _events
                .Where(e => string.Equals(e.RequestId, requestId, StringComparison.Ordinal))
                .ToArray();
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    /// 列表视图。内存实现<b>不持有结果表</b>，因此 <c>Status</c> / <c>Code</c> 一律为 null
    /// （只表示「尚未收口」，不代表待审批）——终态以 SQLite 实现为准。
    /// <c>ExternalId</c> 可从轨迹里取到（执行那一格写过），用于本地演练时仍能看到外部单号。
    /// <c>Subject</c> 同样从轨迹取：同一单的每条轨迹都带着同一个发起人，取非空的首个；
    /// 全为 null 时保持 null，不猜、不拿审批人替代。
    /// </summary>
    public ValueTask<IReadOnlyList<ActionSummary>> RecentAsync(int limit, CancellationToken ct)
    {
        var take = limit is > 0 and <= 500 ? limit : 50;
        lock (_gate)
        {
            IReadOnlyList<ActionSummary> rows = _events
                .GroupBy(e => e.RequestId, StringComparer.Ordinal)
                .Select(g => new ActionSummary(
                    g.Key,
                    g.OrderBy(e => e.At).First().Intent,
                    g.Select(e => e.Subject).FirstOrDefault(s => !string.IsNullOrEmpty(s)),
                    g.Min(e => e.At),
                    Status: null,
                    Code: null,
                    g.Select(e => e.ExternalId).LastOrDefault(id => !string.IsNullOrEmpty(id))))
                .OrderByDescending(s => s.At)
                .Take(take)
                .ToArray();
            return ValueTask.FromResult(rows);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _events.Clear();
            WriteAttempts = 0;
            Available = true;
        }
    }
}
