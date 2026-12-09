using AgentWorkbench.Ports;
using Dapper;

namespace AgentWorkbench.Persistence.ActionStore;

/// <summary>
/// <see cref="IFlowAuditStore"/> 的 SQLite 实现（P03）。链级记录落库、重启可查。
///
/// <para><b>只读索引，不是判据。</b>编排与收场都不读这张表来决定做什么——
/// 它只回答「这条链走过哪几步、哪步成了、怎么收场的」。执行权仍在动作闸的 checkpoint 与去重表。</para>
/// </summary>
public sealed class SqliteFlowAuditStore : IFlowAuditStore
{
    private readonly IDbConnectionFactory _connections;

    public SqliteFlowAuditStore(IDbConnectionFactory connections)
    {
        _connections = connections;
        ActionStoreSchema.Ensure(connections);
    }

    public async ValueTask SaveAsync(FlowAuditRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        using var connection = _connections.Create();
        using var transaction = connection.BeginTransaction();

        // 同一条链重复落只保留第一次的终态；步骤也只第一次写。收场决定另走 RecordSettlementAsync。
        var inserted = await connection.ExecuteAsync(new CommandDefinition(
            "INSERT OR IGNORE INTO action_flows(flow_id, state, settlement_decision, at) " +
            "VALUES (@flowId, @state, @decision, @at)",
            new
            {
                flowId = record.FlowId,
                state = record.State,
                decision = record.SettlementDecision,
                at = record.At,
            }, transaction, cancellationToken: ct));

        if (inserted == 1)
        {
            foreach (var step in record.Steps)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT OR IGNORE INTO action_flow_steps(flow_id, step_index, action_key, request_id, status, external_id, arguments_json) " +
                    "VALUES (@flowId, @index, @actionKey, @requestId, @status, @externalId, @argumentsJson)",
                    new
                    {
                        flowId = record.FlowId,
                        index = step.Index,
                        actionKey = step.ActionKey,
                        requestId = step.RequestId,
                        status = step.Status,
                        externalId = step.ExternalId,
                        argumentsJson = step.ArgumentsJson,
                    }, transaction, cancellationToken: ct));
            }
        }

        transaction.Commit();
    }

    public async ValueTask<FlowAuditRecord?> LoadAsync(string flowId, CancellationToken ct)
    {
        using var connection = _connections.Create();
        var head = await connection.QuerySingleOrDefaultAsync<FlowRow>(new CommandDefinition(
            "SELECT flow_id AS FlowId, state AS State, settlement_decision AS Decision, at AS At " +
            "FROM action_flows WHERE flow_id = @flowId", new { flowId }, cancellationToken: ct));
        if (head is null) return null;
        return await HydrateAsync(connection, head, ct);
    }

    public async ValueTask<FlowAuditRecord?> FindByRequestIdAsync(string requestId, CancellationToken ct)
    {
        using var connection = _connections.Create();
        var head = await connection.QuerySingleOrDefaultAsync<FlowRow>(new CommandDefinition(
            "SELECT f.flow_id AS FlowId, f.state AS State, f.settlement_decision AS Decision, f.at AS At " +
            "FROM action_flows f JOIN action_flow_steps s ON s.flow_id = f.flow_id " +
            "WHERE s.request_id = @requestId LIMIT 1", new { requestId }, cancellationToken: ct));
        if (head is null) return null;
        return await HydrateAsync(connection, head, ct);
    }

    public async ValueTask<bool> RecordSettlementAsync(string flowId, string decision, CancellationToken ct)
    {
        using var connection = _connections.Create();
        var changed = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE action_flows SET settlement_decision = @decision " +
            "WHERE flow_id = @flowId AND settlement_decision IS NULL",
            new { flowId, decision }, cancellationToken: ct));
        return changed == 1;
    }

    private static async ValueTask<FlowAuditRecord> HydrateAsync(
        System.Data.IDbConnection connection, FlowRow head, CancellationToken ct)
    {
        var steps = await connection.QueryAsync<StepRow>(new CommandDefinition(
            "SELECT step_index AS StepIndex, action_key AS ActionKey, request_id AS RequestId, " +
            "status AS Status, external_id AS ExternalId, arguments_json AS ArgumentsJson " +
            "FROM action_flow_steps WHERE flow_id = @flowId ORDER BY step_index",
            new { flowId = head.FlowId }, cancellationToken: ct));
        return new FlowAuditRecord(
            head.FlowId,
            head.State,
            steps.Select(s => new FlowAuditStep(
                s.StepIndex, s.ActionKey, s.RequestId, s.Status, s.ExternalId, s.ArgumentsJson)).ToArray(),
            head.Decision,
            head.At);
    }

    private sealed record FlowRow(string FlowId, string State, string? Decision, string At);
    private sealed record StepRow(int StepIndex, string ActionKey, string RequestId, string Status, string? ExternalId, string ArgumentsJson);
}
