namespace AgentWorkbench.ActionGateway;

using AgentWorkbench.Ports;

/// <summary>
/// run 状态、幂等去重表与终态缓存的内存实现（底座侧，M1 设计 §6）。
/// Checkpoint 只存执行进度字节，不存业务单据状态；去重按 request_id。
///
/// 同时实现 <see cref="IEscrowStore"/>：托管标记跟着结果行走，语义与 SQLite 实现一致。
/// </summary>
public sealed class InMemoryActionRunStore : IActionRunStore, IEscrowStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, RunCheckpoint> _checkpoints = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ActionResult> _results = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _auditComplete = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _escrowOutcomes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _claims = new(StringComparer.Ordinal);

    public int ClaimAttempts { get; private set; }
    public int SuspendCount { get; private set; }
    public int ResumeCount { get; private set; }

    public ValueTask<RunCheckpoint?> LoadCheckpointAsync(string requestId, CancellationToken ct)
    {
        lock (_gate)
            return ValueTask.FromResult(_checkpoints.TryGetValue(requestId, out var cp) ? cp : null);
    }

    public ValueTask<IReadOnlyList<RunCheckpoint>> ListCheckpointsAsync(string state, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<RunCheckpoint> list = _checkpoints.Values
                .Where(cp => string.Equals(cp.State, state, StringComparison.Ordinal))
                .OrderBy(cp => cp.At)
                .ToArray();
            return ValueTask.FromResult(list);
        }
    }

    public ValueTask<RunCheckpoint> SuspendAsync(string requestId, string state, string progressBlob, CancellationToken ct)
    {
        lock (_gate)
        {
            // 计数器语义：挂起 = 等人批。executing 是执行中标记，不是挂起，
            // 不计入——否则「挂起一次」在数字上会变成两次，审批用例的断言失去意义。
            if (!string.Equals(state, ActionRunStates.Executing, StringComparison.Ordinal))
                SuspendCount++;
            var cp = new RunCheckpoint(requestId, state, progressBlob, DateTimeOffset.UtcNow);
            _checkpoints[requestId] = cp;
            return ValueTask.FromResult(cp);
        }
    }

    /// <summary>从挂起态恢复：取出即清除。语义与 SQLite 实现一致，见那边的注释。</summary>
    public ValueTask<RunCheckpoint?> ResumeAsync(string requestId, CancellationToken ct)
    {
        lock (_gate)
        {
            // 计数器语义：ResumeCount 统计「对待办的恢复尝试」——
            // 取到 pending_approval 算一次，取不到也算一次（T5 用它证明「取出即删」）；
            // 只有「清除 executing 标记」不算，那不是恢复待办。
            if (!_checkpoints.TryGetValue(requestId, out var existing)
                || !string.Equals(existing.State, ActionRunStates.Executing, StringComparison.Ordinal))
                ResumeCount++;
            return ValueTask.FromResult(
                _checkpoints.Remove(requestId, out var checkpoint) ? checkpoint : null);
        }
    }

    public ValueTask<bool> TryBeginExecutionAsync(
        string requestId, string? idempotencyKey, string progressBlob, CancellationToken ct)
    {
        lock (_gate)
        {
            ClaimAttempts++;
            // 占号与留痕在同一把锁里完成：中途不存在「已领取但没有现场」的状态。
            if (!_claims.Add(requestId))
                return ValueTask.FromResult(false);

            // 直接写，不走 SuspendAsync：executing 不是「挂起等人批」，不该计进 SuspendCount。
            _checkpoints[requestId] = new RunCheckpoint(
                requestId, ActionRunStates.Executing, progressBlob, DateTimeOffset.UtcNow);
            return ValueTask.FromResult(true);
        }
    }

    public ValueTask<ActionResult?> LoadResultAsync(string requestId, CancellationToken ct)
    {
        lock (_gate)
            return ValueTask.FromResult(_results.TryGetValue(requestId, out var r) ? r : null);
    }

    public ValueTask SaveResultAsync(ActionResult result, CancellationToken ct, bool auditComplete = true)
    {
        lock (_gate)
        {
            _results[result.RequestId] = result;
            _auditComplete[result.RequestId] = auditComplete;
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>条件写：只有仍开着（托管且未结束过）才写入，语义与 SQLite 实现一致。</summary>
    public ValueTask<bool> TryCloseEscrowAsync(string requestId, string outcome, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_results.TryGetValue(requestId, out var result)
                || !string.Equals(result.Status, ActionStatuses.Escrowed, StringComparison.Ordinal)
                || _escrowOutcomes.ContainsKey(requestId))
                return ValueTask.FromResult(false);

            _escrowOutcomes[requestId] = outcome;
            return ValueTask.FromResult(true);
        }
    }

    public ValueTask<string?> LoadEscrowOutcomeAsync(string requestId, CancellationToken ct)
    {
        lock (_gate)
            return ValueTask.FromResult(
                _escrowOutcomes.TryGetValue(requestId, out var outcome) ? outcome : null);
    }

    /// <summary>
    /// 某条结果的审计链是否完整；没有这条结果时返回 <c>null</c>。
    /// 内存实现也留这个读口，否则「执行后审计失败要留标记」在测试里只能靠 SQLite 验，
    /// 而那会让所有网关用例都被迫起一个临时库。
    /// </summary>
    public bool? AuditComplete(string requestId)
    {
        lock (_gate)
            return _auditComplete.TryGetValue(requestId, out var complete) ? complete : null;
    }

    /// <summary>
    /// 只清终态缓存、保留幂等领取表。用于验证「进程重启后终态丢了、但去重表还在」时，
    /// 第二次写动作仍会被幂等领取挡住 —— 这条路径不会被 LoadResultAsync 的终态回放掩盖。
    /// </summary>
    public void ClearResults()
    {
        lock (_gate)
        {
            _results.Clear();
            // 收场标记跟着结果行走：结果没了，标记也不可能再有意义。
            _escrowOutcomes.Clear();
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _checkpoints.Clear();
            _results.Clear();
            _claims.Clear();
            _escrowOutcomes.Clear();
            ClaimAttempts = 0;
            SuspendCount = 0;
            ResumeCount = 0;
        }
    }
}
