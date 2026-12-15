using AgentWorkbench.Ports;
using Microsoft.EntityFrameworkCore;

namespace AgentWorkbench.Persistence.ActionStore;

/// <summary>
/// <see cref="IFlowAuditStore"/> 的 EF Core 实现（P03）。链级记录落库、重启可查。
///
/// <para><b>只读索引，不是判据。</b>编排与收场都不读这张表来决定做什么——
/// 它只回答「这条链走过哪几步、哪步成了、怎么收场的」。执行权仍在动作闸的 checkpoint 与去重表。</para>
///
/// <para>
/// 写路径是**覆盖**而不是首次赢：同一条链重复落库写的是同一个 state（幂等），
/// 而 state 只在链真的又跑了一遍时才变。早先写成「只保留第一次」，结果是
/// 挂起等审批时先落了 suspended，人批准后续跑完成，这条记录永远停在 suspended，
/// 而 P01 的收场入口正是从这条记录重建现场——于是它对一条已经走完的链答「还在等审批」。
/// </para>
/// </summary>
public sealed class SqliteFlowAuditStore : IFlowAuditStore
{
    private readonly IDbContextFactory<ActionStoreDbContext> _db;

    public SqliteFlowAuditStore(IDbConnectionFactory connections)
    {
        ActionStoreSchema.Ensure(connections);
        _db = new ActionStoreDbContextFactory(connections);
    }

    public async ValueTask SaveAsync(FlowAuditRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);

        await using var db = await _db.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var head = await db.Flows.FirstOrDefaultAsync(x => x.FlowId == record.FlowId, ct);
        if (head is null)
        {
            db.Flows.Add(new ActionFlowRow
            {
                FlowId = record.FlowId,
                State = record.State,
                SettlementDecision = record.SettlementDecision,
                At = record.At,
            });
        }
        else
        {
            // 收场决定不在这里改：它只由 RecordSettlementAsync 写，重复落终态不该把它清掉。
            head.State = record.State;
            head.At = record.At;
        }

        foreach (var step in record.Steps)
        {
            var row = await db.FlowSteps.FirstOrDefaultAsync(
                x => x.FlowId == record.FlowId && x.StepIndex == step.Index, ct);
            if (row is null)
            {
                db.FlowSteps.Add(new ActionFlowStepRow
                {
                    FlowId = record.FlowId,
                    StepIndex = step.Index,
                    ActionKey = step.ActionKey,
                    RequestId = step.RequestId,
                    Status = step.Status,
                    ExternalId = step.ExternalId,
                    ArgumentsJson = step.ArgumentsJson,
                });
            }
            else
            {
                // 续跑之后同一个序号可能从 pending 变成 succeeded——
                // 「哪步成了」这一句就靠这几列回答，只写第一次等于永远答挂起那一刻的样子。
                row.ActionKey = step.ActionKey;
                row.RequestId = step.RequestId;
                row.Status = step.Status;
                row.ExternalId = step.ExternalId;
                row.ArgumentsJson = step.ArgumentsJson;
            }
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async ValueTask<FlowAuditRecord?> LoadAsync(string flowId, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var head = await db.Flows.AsNoTracking().FirstOrDefaultAsync(x => x.FlowId == flowId, ct);
        if (head is null) return null;

        var steps = await db.FlowSteps.AsNoTracking()
            .Where(x => x.FlowId == flowId)
            .OrderBy(x => x.StepIndex)
            .ToListAsync(ct);

        return ToRecord(head, steps);
    }

    public async ValueTask<IReadOnlyList<FlowAuditRecord>> ListAsync(CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);

        // 列表只取头部、按写入时间倒序；步骤留给详情接口按需读。
        // 这里若把每一步都查出来，链一多就是 N+1——目录页要的是「有哪几条链」，不是展开每条。
        var heads = await db.Flows.AsNoTracking()
            .OrderByDescending(x => x.At)
            .ToListAsync(ct);

        return heads.Select(h => new FlowAuditRecord(
            h.FlowId, h.State, Array.Empty<FlowAuditStep>(), h.SettlementDecision, h.At)).ToArray();
    }

    public async ValueTask<FlowAuditRecord?> FindByRequestIdAsync(string requestId, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var flowId = await db.FlowSteps.AsNoTracking()
            .Where(x => x.RequestId == requestId)
            .Select(x => x.FlowId)
            .FirstOrDefaultAsync(ct);
        return flowId is null ? null : await LoadAsync(flowId, ct);
    }

    /// <summary>
    /// 补记收场决定；已有决定时返回 false，不覆盖。
    ///
    /// <para>
    /// <b>已知缺口：这个「只写一次」会锁住一个基于过期状态的决定。</b>
    /// 链还停在挂起时就点了收场，会先写进 <c>wait_approval</c>；之后真收场成 <c>compensate</c>
    /// 也改不掉。修法不是放宽这里（那会让重复点击改口），而是别把「还没决定」当成决定写进来。
    /// </para>
    /// </summary>
    public async ValueTask<bool> RecordSettlementAsync(string flowId, string decision, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var changed = await db.Flows
            .Where(x => x.FlowId == flowId && x.SettlementDecision == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettlementDecision, decision), ct);
        return changed == 1;
    }

    private static FlowAuditRecord ToRecord(ActionFlowRow head, List<ActionFlowStepRow> steps)
        => new(
            head.FlowId,
            head.State,
            steps.Select(s => new FlowAuditStep(
                s.StepIndex, s.ActionKey, s.RequestId, s.Status, s.ExternalId, s.ArgumentsJson)).ToArray(),
            head.SettlementDecision,
            head.At);
}
