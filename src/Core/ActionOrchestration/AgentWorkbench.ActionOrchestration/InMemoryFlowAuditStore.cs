using System.Collections.Concurrent;
using AgentWorkbench.Ports;

namespace AgentWorkbench.ActionOrchestration;

/// <summary>
/// <see cref="IFlowAuditStore"/> 的进程内实现（无持久化分支用）。
/// 与 SQLite 版同一语义：只记不判，按链实例号或请求号只读查询；
/// 同一链实例重复落覆盖状态（同一次运行的续跑），不同链实例各自保留。
/// </summary>
public sealed class InMemoryFlowAuditStore : IFlowAuditStore
{
    private readonly ConcurrentDictionary<string, FlowAuditRecord> _byChain = new(StringComparer.Ordinal);

    public ValueTask SaveAsync(FlowAuditRecord record, CancellationToken ct)
    {
        _byChain.AddOrUpdate(
            record.ChainId,
            _ => record with { Steps = record.Steps.ToArray() },
            (_, existing) => record with
            {
                Steps = record.Steps.ToArray(),
                // 收场决定只由 RecordSettlementAsync 写，重复落终态不该把它清掉（与 SQLite 版一致）。
                SettlementDecision = existing.SettlementDecision,
                // 来源关联键同 SQLite 版：后写的空值不覆盖已有值，续跑不丢来源。
                Subject = record.Subject ?? existing.Subject,
                ConversationId = record.ConversationId ?? existing.ConversationId,
                ClientMessageId = record.ClientMessageId ?? existing.ClientMessageId,
            });
        return ValueTask.CompletedTask;
    }

    public ValueTask<FlowAuditRecord?> LoadAsync(string chainId, CancellationToken ct)
        => ValueTask.FromResult(_byChain.TryGetValue(chainId, out var r) ? r : null);

    public ValueTask<IReadOnlyList<FlowAuditRecord>> ListAsync(CancellationToken ct)
        => ValueTask.FromResult<IReadOnlyList<FlowAuditRecord>>(
            _byChain.Values.OrderByDescending(r => r.At, StringComparer.Ordinal).ToArray());

    public ValueTask<FlowAuditRecord?> FindByRequestIdAsync(string requestId, CancellationToken ct)
        => ValueTask.FromResult(_byChain.Values.FirstOrDefault(
            r => r.Steps.Any(s => string.Equals(s.RequestId, requestId, StringComparison.Ordinal))));

    public ValueTask<bool> RecordSettlementAsync(string chainId, string decision, CancellationToken ct)
    {
        if (!_byChain.TryGetValue(chainId, out var record) || record.SettlementDecision is not null)
            return ValueTask.FromResult(false);
        _byChain[chainId] = record with { SettlementDecision = decision };
        return ValueTask.FromResult(true);
    }
}
