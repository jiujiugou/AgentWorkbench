using System.Collections.Concurrent;
using AgentWorkbench.Ports;

namespace AgentWorkbench.ActionOrchestration;

/// <summary>
/// <see cref="IFlowAuditStore"/> 的进程内实现（无持久化分支用）。
/// 与 SQLite 版同一语义：只记不判，按流程号或请求号只读查询。
/// </summary>
public sealed class InMemoryFlowAuditStore : IFlowAuditStore
{
    private readonly ConcurrentDictionary<string, FlowAuditRecord> _byFlow = new(StringComparer.Ordinal);

    public ValueTask SaveAsync(FlowAuditRecord record, CancellationToken ct)
    {
        _byFlow.TryAdd(record.FlowId, record with
        {
            Steps = record.Steps.ToArray(),
        });
        return ValueTask.CompletedTask;
    }

    public ValueTask<FlowAuditRecord?> LoadAsync(string flowId, CancellationToken ct)
        => ValueTask.FromResult(_byFlow.TryGetValue(flowId, out var r) ? r : null);

    public ValueTask<IReadOnlyList<FlowAuditRecord>> ListAsync(CancellationToken ct)
        => ValueTask.FromResult<IReadOnlyList<FlowAuditRecord>>(
            _byFlow.Values.OrderByDescending(r => r.At, StringComparer.Ordinal).ToArray());

    public ValueTask<FlowAuditRecord?> FindByRequestIdAsync(string requestId, CancellationToken ct)
        => ValueTask.FromResult(_byFlow.Values.FirstOrDefault(
            r => r.Steps.Any(s => string.Equals(s.RequestId, requestId, StringComparison.Ordinal))));

    public ValueTask<bool> RecordSettlementAsync(string flowId, string decision, CancellationToken ct)
    {
        if (!_byFlow.TryGetValue(flowId, out var record) || record.SettlementDecision is not null)
            return ValueTask.FromResult(false);
        _byFlow[flowId] = record with { SettlementDecision = decision };
        return ValueTask.FromResult(true);
    }
}
