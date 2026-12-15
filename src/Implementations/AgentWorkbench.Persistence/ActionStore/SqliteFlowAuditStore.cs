using AgentWorkbench.Ports;
using Microsoft.EntityFrameworkCore;

namespace AgentWorkbench.Persistence.ActionStore;

/// <summary>
/// <see cref="IFlowAuditStore"/> 的 EF Core 实现（P03）。链级记录落库、重启可查。
///
/// <para><b>只读索引，不是判据。</b>编排与收场都不读这张表来决定做什么——
/// 它只回答「这一次运行走过哪几步、哪步成了、怎么收场的」。执行权仍在动作闸的 checkpoint 与去重表。</para>
///
/// <para>
/// 行按<b>链实例号</b>（<see cref="FlowAuditRecord.ChainId"/>）隔离，<c>flow_id</c> 只是「哪种业务」。
/// 同一个流程跑第二次会得到另一个链实例号：两次开张各留一行，旧请求号仍能反查所属链。
/// 同一个链实例号重复落是覆盖（挂起 → 续跑完成），收场决定只写一次。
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

        var head = await db.Flows.FirstOrDefaultAsync(x => x.ChainId == record.ChainId, ct);
        if (head is null)
        {
            db.Flows.Add(new ActionFlowRow
            {
                ChainId = record.ChainId,
                FlowId = record.FlowId,
                State = record.State,
                SettlementDecision = record.SettlementDecision,
                At = record.At,
                Subject = record.Subject,
                ConversationId = record.ConversationId,
                ClientMessageId = record.ClientMessageId,
            });
        }
        else
        {
            // 收场决定不在这里改：它只由 RecordSettlementAsync 写，重复落终态不该把它清掉。
            head.FlowId = record.FlowId;
            head.State = record.State;
            head.At = record.At;
            // 来源键只补不清：续跑记录没带来源时（旧调用方/测试）不覆盖首次写入的身份。
            head.Subject ??= record.Subject;
            head.ConversationId ??= record.ConversationId;
            head.ClientMessageId ??= record.ClientMessageId;
        }

        foreach (var step in record.Steps)
        {
            var row = await db.FlowSteps.FirstOrDefaultAsync(
                x => x.ChainId == record.ChainId && x.StepIndex == step.Index, ct);
            if (row is null)
            {
                db.FlowSteps.Add(new ActionFlowStepRow
                {
                    ChainId = record.ChainId,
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

    public async ValueTask<FlowAuditRecord?> LoadAsync(string chainId, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var head = await db.Flows.AsNoTracking().FirstOrDefaultAsync(x => x.ChainId == chainId, ct);
        if (head is null) return null;

        var steps = await db.FlowSteps.AsNoTracking()
            .Where(x => x.ChainId == chainId)
            .OrderBy(x => x.StepIndex)
            .ToListAsync(ct);

        return ToRecord(head, steps);
    }

    public async ValueTask<IReadOnlyList<FlowAuditRecord>> ListAsync(CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);

        // 列表只取头部、按写入时间倒序；步骤留给详情接口按需读。
        // 这里若把每一步都查出来，链一多就是 N+1——目录页要的是「有哪几次运行」，不是展开每条。
        var heads = await db.Flows.AsNoTracking()
            .OrderByDescending(x => x.At)
            .ToListAsync(ct);

        return heads.Select(h => new FlowAuditRecord(
            h.ChainId, h.FlowId, h.State, Array.Empty<FlowAuditStep>(), h.SettlementDecision, h.At,
            h.Subject, h.ConversationId, h.ClientMessageId)).ToArray();
    }

    public async ValueTask<FlowAuditRecord?> FindByRequestIdAsync(string requestId, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var chainId = await db.FlowSteps.AsNoTracking()
            .Where(x => x.RequestId == requestId)
            .Select(x => x.ChainId)
            .FirstOrDefaultAsync(ct);
        return chainId is null ? null : await LoadAsync(chainId, ct);
    }

    /// <summary>
    /// 补记收场决定；已有决定时返回 false，不覆盖。
    ///
    /// <para>
    /// <b>只写一次按链实例生效。</b>同一个链实例重复收场不会改口；另一个链实例（同流程第二次运行）
    /// 有自己的决定栏，不受前一次影响。
    /// </para>
    /// </summary>
    public async ValueTask<bool> RecordSettlementAsync(string chainId, string decision, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var changed = await db.Flows
            .Where(x => x.ChainId == chainId && x.SettlementDecision == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettlementDecision, decision), ct);
        return changed == 1;
    }

    private static FlowAuditRecord ToRecord(ActionFlowRow head, List<ActionFlowStepRow> steps)
        => new(
            head.ChainId,
            head.FlowId,
            head.State,
            steps.Select(s => new FlowAuditStep(
                s.StepIndex, s.ActionKey, s.RequestId, s.Status, s.ExternalId, s.ArgumentsJson)).ToArray(),
            head.SettlementDecision,
            head.At,
            head.Subject,
            head.ConversationId,
            head.ClientMessageId);
}
