using System.Globalization;
using System.Text.Json;
using AgentWorkbench.Ports;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentWorkbench.Persistence.ActionStore;

/// <summary>
/// <see cref="IActionRunStore"/> 的 EF Core 实现：重启不丢、并发可证。
///
/// 语义与内存实现完全一致，只换存储介质；<c>ActionRunService</c> 的五道顺序、挂起恢复、
/// 超时只查证一概不动。幂等领取靠 <c>action_idempotency</c> 的主键唯一约束：
/// 同一请求号插入第二次必然被库拒，由数据库保证「只领取一次副作用」，
/// 不依赖进程内字典。
///
/// 同时实现 <see cref="IEscrowStore"/>：托管标记与结果行同一张表，没有第二份状态。
/// </summary>
public sealed class SqliteActionRunStore : IActionRunStore, IEscrowStore
{
    private readonly IDbContextFactory<ActionStoreDbContext> _db;

    public SqliteActionRunStore(IDbConnectionFactory connections)
    {
        ActionStoreSchema.Ensure(connections);
        _db = new ActionStoreDbContextFactory(connections);
    }

    public async ValueTask<RunCheckpoint?> LoadCheckpointAsync(string requestId, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var row = await db.Checkpoints.AsNoTracking()
            .FirstOrDefaultAsync(x => x.RequestId == requestId, ct);
        return row is null ? null : ToCheckpoint(row);
    }

    public async ValueTask<IReadOnlyList<RunCheckpoint>> ListCheckpointsAsync(string state, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var rows = await db.Checkpoints.AsNoTracking()
            .Where(x => x.State == state)
            .OrderBy(x => x.At)
            .ToListAsync(ct);
        return rows.Select(ToCheckpoint).ToArray();
    }

    public async ValueTask<RunCheckpoint> SuspendAsync(
        string requestId, string state, string progressBlob, CancellationToken ct)
    {
        var stamp = Stamp(DateTimeOffset.UtcNow);
        await using var db = await _db.CreateDbContextAsync(ct);
        var row = await db.Checkpoints.FirstOrDefaultAsync(x => x.RequestId == requestId, ct);
        if (row is null)
        {
            db.Checkpoints.Add(new ActionCheckpointRow
            {
                RequestId = requestId,
                State = state,
                ProgressBlob = progressBlob,
                At = stamp,
            });
        }
        else
        {
            row.State = state;
            row.ProgressBlob = progressBlob;
            row.At = stamp;
        }

        await db.SaveChangesAsync(ct);
        return new RunCheckpoint(requestId, state, progressBlob, ParseStamp(stamp));
    }

    /// <summary>
    /// 从挂起态恢复：<b>取出即清除</b>。
    ///
    /// <para>
    /// 为什么必须删：<c>action_checkpoints</c> 就是「待办队列」，一条被批准或拒绝后就不再待办。
    /// 早先这里是 <see cref="LoadCheckpointAsync"/> 的别名（只读不删），于是已完成、已失败的动作
    /// 永远留在 <c>GET /api/actions/pending</c> 里——界面出现幽灵待办。
    /// </para>
    /// <para>
    /// 删除与读取在同一个事务里完成：并发两次恢复，第二次读不到行、返回 null，
    /// 调用方据此返回 <c>not_pending</c>，不会出现两个执行体同时认为「这一单归我」。
    /// </para>
    /// </summary>
    public async ValueTask<RunCheckpoint?> ResumeAsync(string requestId, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var row = await db.Checkpoints.FirstOrDefaultAsync(x => x.RequestId == requestId, ct);
        if (row is null)
        {
            await transaction.CommitAsync(ct);
            return null;
        }

        var checkpoint = ToCheckpoint(row);
        db.Checkpoints.Remove(row);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return checkpoint;
    }

    /// <summary>
    /// 领取 + 写 executing 记录，<b>同一个事务</b>。
    ///
    /// <para>
    /// 为什么必须是一个事务：这两步分开写，中间断掉就留下「已领取、无现场」——
    /// 去重表挡住了重发（不会重复下单），但没有人能查清这一单成没成，扫尾也扫不到
    /// （它按 <c>state=executing</c> 列记录）。
    /// </para>
    /// <para>
    /// 领取为什么靠「插入撞主键」而不是「先查再插」：先查再插在并发下有一个窗口，
    /// 两次请求都会查到「没有」然后都去插；插入撞主键是单条原子语句，
    /// 第二次必然失败。失败被翻译成 <c>false</c>，不往上抛——
    /// 「已被别人领取」是一个正常结论，不是异常。
    /// </para>
    /// <para>
    /// 取消发生在事务中途时，上下文释放会让事务回滚——领取一并撤销，
    /// 调用方稍后重试还能正常领取。这正是「要么都成、要么都不成」的意思。
    /// </para>
    /// </summary>
    public async ValueTask<bool> TryBeginExecutionAsync(
        string requestId, string? idempotencyKey, string progressBlob, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        db.Idempotency.Add(new ActionIdempotencyRow
        {
            RequestId = requestId,
            IdempotencyKey = idempotencyKey,
            ClaimedAt = Stamp(DateTimeOffset.UtcNow),
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteErrorCode: 19 })
        {
            // 主键冲突 = 已被领取。不碰现场（那一单的 executing 记录可能正被扫尾查证）。
            // 事务随上下文释放而回滚，不会留下半截状态。
            //
            // 只接 SQLite 的 19（constraint）：磁盘满、库损坏这些也是 SaveChanges 抛异常，
            // 若一并吞成 false，调用方会把它当成「别人已领取」返回 duplicate_claim——
            // 那是一个错误结论，而且是最坏的一种：它把基础设施故障伪装成了正常的并发保护。
            return false;
        }

        var stamp = Stamp(DateTimeOffset.UtcNow);
        var checkpoint = await db.Checkpoints.FirstOrDefaultAsync(x => x.RequestId == requestId, ct);
        if (checkpoint is null)
        {
            db.Checkpoints.Add(new ActionCheckpointRow
            {
                RequestId = requestId,
                State = ActionRunStates.Executing,
                ProgressBlob = progressBlob,
                At = stamp,
            });
        }
        else
        {
            checkpoint.State = ActionRunStates.Executing;
            checkpoint.ProgressBlob = progressBlob;
            checkpoint.At = stamp;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async ValueTask<ActionResult?> LoadResultAsync(string requestId, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var row = await db.Results.AsNoTracking()
            .FirstOrDefaultAsync(x => x.RequestId == requestId, ct);
        return row is null ? null : ToResult(row);
    }

    /// <summary>
    /// 写终态。**只覆盖本次写入的列**：<c>escrow_outcome</c> 不在其中，
    /// 否则一条已收场的托管只要被重存一次就会重新变成待处置。
    /// </summary>
    public async ValueTask SaveResultAsync(ActionResult result, CancellationToken ct, bool auditComplete = true)
    {
        var dataJson = result.Data.ValueKind == JsonValueKind.Undefined
            ? "{}"
            : result.Data.GetRawText();
        var beforeImage = result.BeforeImage?.GetRawText();

        await using var db = await _db.CreateDbContextAsync(ct);
        var row = await db.Results.FirstOrDefaultAsync(x => x.RequestId == result.RequestId, ct);
        if (row is null)
        {
            db.Results.Add(new ActionRunResultRow
            {
                RequestId = result.RequestId,
                Status = result.Status,
                Code = result.Code,
                ExternalId = result.ExternalId,
                ErrorCode = result.ErrorCode,
                DataJson = dataJson,
                AuditComplete = auditComplete ? 1 : 0,
                BeforeImage = beforeImage,
            });
        }
        else
        {
            row.Status = result.Status;
            row.Code = result.Code;
            row.ExternalId = result.ExternalId;
            row.ErrorCode = result.ErrorCode;
            row.DataJson = dataJson;
            row.AuditComplete = auditComplete ? 1 : 0;
            // 前像原文照存，不解析：底座不理解对方字段，理解了就换不了域。
            // 查证分支会换 Data，但「改之前」仍取执行前读到的那一份，不被覆盖成 null。
            if (beforeImage is not null)
                row.BeforeImage = beforeImage;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// 条件写：只有「仍是托管且没被结束过」的行才会被更新。
    /// 两个有权限的人同时点结束，第二个必然拿到 0 行——托管最怕的就是被结束两次
    /// （第一次说「已收回」，第二次说「接受现状」，审计里两个互相矛盾的结论）。
    /// </summary>
    public async ValueTask<bool> TryCloseEscrowAsync(string requestId, string outcome, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var affected = await db.Results
            .Where(x => x.RequestId == requestId
                        && x.Status == ActionStatuses.Escrowed
                        && x.EscrowOutcome == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.EscrowOutcome, outcome), ct);
        return affected == 1;
    }

    public async ValueTask<string?> LoadEscrowOutcomeAsync(string requestId, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        return await db.Results.AsNoTracking()
            .Where(x => x.RequestId == requestId)
            .Select(x => x.EscrowOutcome)
            .FirstOrDefaultAsync(ct);
    }

    private static RunCheckpoint ToCheckpoint(ActionCheckpointRow row)
        => new(row.RequestId, row.State, row.ProgressBlob, ParseStamp(row.At));

    private static ActionResult ToResult(ActionRunResultRow row)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(row.DataJson) ? "{}" : row.DataJson);
        return new ActionResult(
            row.RequestId,
            row.Status,
            row.Code,
            row.ExternalId,
            row.ErrorCode,
            document.RootElement.Clone(),
            string.IsNullOrWhiteSpace(row.BeforeImage)
                ? null
                : JsonDocument.Parse(row.BeforeImage).RootElement.Clone());
    }

    private static string Stamp(DateTimeOffset value) => value.ToString("o", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseStamp(string value)
        => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
