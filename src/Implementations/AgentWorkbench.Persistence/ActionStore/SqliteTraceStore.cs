using System.Globalization;
using AgentWorkbench.Ports;
using Microsoft.EntityFrameworkCore;

namespace AgentWorkbench.Persistence.ActionStore;

/// <summary>
/// <see cref="ITraceSink"/> / <see cref="IAuditQuery"/> / <see cref="IActionHistoryQuery"/> 的 EF Core 实现：
/// 重启后审计轨迹仍在。
///
/// 写不进去必须返回 false（fail-closed）：审计校验依赖这个结论拒绝动作，
/// 数据库异常绝不能被当成「留痕成功」而放行。
/// <c>Available=false</c> 保留下来，用来验证这条门禁在落库实现上同样生效。
/// </summary>
public sealed class SqliteTraceStore : ITraceSink, IAuditQuery, IActionHistoryQuery
{
    private readonly IDbContextFactory<ActionStoreDbContext> _db;
    private readonly IActionOriginProvider? _origin;
    private int _writeAttempts;

    /// <param name="origin">
    /// 输入来源端口，可选：用来把「哪一次输入」写进 <c>conversation_id</c> / <c>client_message_id</c>。
    /// 关联元数据在落库边界补齐，<see cref="TraceEvent"/> 的形状不动——
    /// 审计事件本身只回答「这一单发生了什么」，不负责标识它属于哪次输入。
    /// </param>
    public SqliteTraceStore(IDbConnectionFactory connections, IActionOriginProvider? origin = null)
    {
        ActionStoreSchema.Ensure(connections);
        _db = new ActionStoreDbContextFactory(connections);
        _origin = origin;
    }

    /// <summary>false 用于验证「轨迹写不进去必须拒绝」这道门禁，不改变已落库数据。</summary>
    public bool Available { get; set; } = true;

    public int WriteAttempts => Volatile.Read(ref _writeAttempts);

    public async ValueTask<AuditWriteResult> WriteAsync(TraceEvent trace, CancellationToken ct)
    {
        Interlocked.Increment(ref _writeAttempts);
        if (!Available)
            return new AuditWriteResult(false, "trace sink unavailable; fail-closed");

        try
        {
            await using var db = await _db.CreateDbContextAsync(ct);
            db.Traces.Add(new ActionTraceRow
            {
                RequestId = trace.RequestId,
                Stage = trace.Stage,
                Outcome = trace.Outcome,
                Intent = trace.Intent,
                Arguments = trace.Arguments,
                Approver = trace.Approver,
                Result = trace.Result,
                ExternalId = trace.ExternalId,
                Subject = trace.Subject,
                SpecVersion = trace.SpecVersion,
                At = trace.At.ToString("o", CultureInfo.InvariantCulture),
                // 关联键取自作用域：写入端补齐，事件本身不携带。取不到为 NULL。
                ConversationId = _origin?.ConversationId,
                ClientMessageId = _origin?.ClientMessageId,
            });
            await db.SaveChangesAsync(ct);
            return new AuditWriteResult(true, "written");
        }
        catch (Exception ex)
        {
            // 不抛给调用方：抛异常会让网关变成「未处理错误」，而不是明确的拒绝。
            return new AuditWriteResult(false, $"trace write failed ({ex.GetType().Name}); fail-closed");
        }
    }

    public async ValueTask<IReadOnlyList<TraceEvent>> AuditTrailAsync(string requestId, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var rows = await db.Traces.AsNoTracking()
            .Where(x => x.RequestId == requestId)
            .OrderBy(x => x.Seq)
            .ToListAsync(ct);

        return rows.Select(row => new TraceEvent(
            requestId,
            row.Subject,
            row.Stage,
            row.Outcome,
            row.Intent,
            row.Arguments,
            row.Approver,
            row.Result,
            row.ExternalId,
            row.SpecVersion,
            DateTimeOffset.Parse(row.At, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)))
            .ToArray();
    }

    /// <summary>
    /// 列表视图：按「有轨迹即有动作」聚合，取终态。
    /// <c>MIN(at)</c> 是这一单第一次落痕的时间（提交时刻）；<c>at</c> 存的是
    /// ISO-8601 round-trip 字符串，字典序即时间序，所以排序可直接用它。
    /// 未收口的动作没有结果行，<c>status</c> 为 NULL —— 不在这里补 pending 判断，
    /// 待办队列由 <c>action_checkpoints</c> 单独提供，两件事不混。
    /// </summary>
    public async ValueTask<IReadOnlyList<ActionSummary>> RecentAsync(int limit, CancellationToken ct)
    {
        // 上限兜底：调用方传 0/负数时给一个有限值，避免一次拉全表。
        var take = limit is > 0 and <= 500 ? limit : 50;

        await using var db = await _db.CreateDbContextAsync(ct);

        // 先按 (请求号, 动作键) 聚合出提交时刻与发起人——这一步在库里做，不拉全表。
        // subject 在同一单的每条轨迹上都来自同一个 ActionRequest.Subject，取 MAX 只为拿到
        // 组内那个非空值（SQLite 的 MAX 忽略 NULL）；历史行整组没有该列时为 null，不猜、不回填。
        var groups = await db.Traces.AsNoTracking()
            .GroupBy(x => new { x.RequestId, x.Intent })
            .Select(g => new
            {
                g.Key.RequestId,
                g.Key.Intent,
                At = g.Min(x => x.At),
                Subject = g.Max(x => x.Subject)
            })
            .OrderByDescending(x => x.At)
            .Take(take)
            .ToListAsync(ct);

        if (groups.Count == 0)
            return [];

        // 再取这些请求号的终态。结果表按 request_id 唯一，所以是一对一，不会放大行数。
        var ids = groups.Select(g => g.RequestId).ToList();
        var settled = await db.Results.AsNoTracking()
            .Where(x => ids.Contains(x.RequestId))
            .Select(x => new { x.RequestId, x.Status, x.Code, x.ExternalId })
            .ToListAsync(ct);
        var byId = settled.ToDictionary(x => x.RequestId, StringComparer.Ordinal);

        return groups.Select(g =>
        {
            byId.TryGetValue(g.RequestId, out var result);
            return new ActionSummary(
                g.RequestId,
                g.Intent,
                g.Subject,
                DateTimeOffset.Parse(g.At, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                result?.Status,
                result?.Code,
                result?.ExternalId);
        }).ToArray();
    }
}
