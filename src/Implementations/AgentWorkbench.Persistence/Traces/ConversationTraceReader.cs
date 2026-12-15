using System.Text.Json;
using AgentWorkbench.Ports;
using Dapper;

namespace AgentWorkbench.Persistence;

/// <summary>
/// 「一次输入」合并视图的读取实现（Dapper，四张表一次连库取完）。
///
/// <para>
/// 为什么不用 <c>IExecutionTraceReader</c> + <c>IAuditQuery</c> 拼：
/// 那两个口按各自的主体（runId / requestId）取，而这里的主语是「一次输入」——
/// 必须先在库里按关联键找出 runId 集合与 requestId 集合，再回头取明细，等于两跳加一次 N+1。
/// 同库同连接，一条 SQL 直取更短，也没有跨存储一致性问题。
/// </para>
/// <para>
/// 只读：不写 checkpoint、不改状态、不触发查证。缺什么就留空，绝不补默认值——
/// 视图一旦开始「猜」，排障时看到的就是猜的结果。
/// </para>
/// </summary>
public sealed class ConversationTraceReader : IConversationTraceReader
{
    /// <summary>
    /// run 明细。按 <c>id</c> 升序：同一次输入被重放时会留下多条 run，
    /// 先发生的是历史、后发生的是重试，顺序本身就是信息。
    /// </summary>
    private const string RunSql =
        "SELECT id AS RunId, status AS Status, iterations AS Iterations, model AS Model, " +
        "latency_ms AS LatencyMs, error_code AS ErrorCode, error AS Error, " +
        "input_tokens AS InputTokens, output_tokens AS OutputTokens, complete AS Complete, " +
        "stop_kind AS StopKind, stop_observed AS StopObserved, stop_limit AS StopLimit, " +
        "stop_subject AS StopSubject, created_at AS StartedAt, finished_at AS FinishedAt " +
        "FROM agent_runs WHERE session_id = @conversationId AND client_message_id = @clientMessageId " +
        "ORDER BY id";

    /// <summary>步骤按 <c>(run_id, id)</c> 排：同一次 run 内按落库先后，就是模型的动作顺序。</summary>
    private const string StepSql =
        "SELECT s.run_id AS RunId, s.iteration AS Iteration, s.kind AS Kind, s.tool AS Tool, " +
        "s.arguments AS Arguments, s.result AS Result, s.error AS Error, s.truncated AS Truncated " +
        "FROM agent_steps s JOIN agent_runs r ON r.id = s.run_id " +
        "WHERE r.session_id = @conversationId AND r.client_message_id = @clientMessageId " +
        "ORDER BY s.run_id, s.id";

    private const string TraceSql =
        "SELECT request_id AS RequestId, stage AS Stage, outcome AS Outcome, intent AS Intent, " +
        "arguments AS Arguments, approver AS Approver, result AS Result, external_id AS ExternalId, at AS At, " +
        "subject AS Subject, spec_version AS SpecVersion " +
        "FROM action_trace WHERE conversation_id = @conversationId AND client_message_id = @clientMessageId " +
        "ORDER BY seq";

    /// <summary>只取本组动作的结果行：子查询而不是把 requestId 列表拼进 SQL，避免参数个数随动作数增长。</summary>
    private const string ResultSql =
        "SELECT request_id AS RequestId, status AS Status, code AS Code, external_id AS ExternalId, " +
        "error_code AS ErrorCode, data_json AS DataJson, audit_complete AS AuditComplete FROM action_results " +
        "WHERE request_id IN (SELECT DISTINCT request_id FROM action_trace " +
        " WHERE conversation_id = @conversationId AND client_message_id = @clientMessageId)";

    /// <summary>现场：回答「这单现在停在哪」，与结果表的「最后变成什么」互补。</summary>
    private const string CheckpointSql =
        "SELECT request_id AS RequestId, state AS State FROM action_checkpoints " +
        "WHERE request_id IN (SELECT DISTINCT request_id FROM action_trace " +
        " WHERE conversation_id = @conversationId AND client_message_id = @clientMessageId)";

    private readonly IDbConnectionFactory _connections;

    public ConversationTraceReader(IDbConnectionFactory connections) => _connections = connections;

    public async Task<ConversationTraceView> ReadAsync(
        string conversationId, string clientMessageId, CancellationToken cancellationToken = default)
    {
        var parameters = new { conversationId, clientMessageId };

        using var connection = _connections.Create();
        var runs = (await connection.QueryAsync<RunRow>(
            new CommandDefinition(RunSql, parameters, cancellationToken: cancellationToken))).ToList();
        var steps = (await connection.QueryAsync<StepRow>(
            new CommandDefinition(StepSql, parameters, cancellationToken: cancellationToken))).ToList();
        var trace = (await connection.QueryAsync<TraceRow>(
            new CommandDefinition(TraceSql, parameters, cancellationToken: cancellationToken))).ToList();
        var results = (await connection.QueryAsync<ResultRow>(
            new CommandDefinition(ResultSql, parameters, cancellationToken: cancellationToken))).ToList();
        var checkpoints = (await connection.QueryAsync<CheckpointRow>(
            new CommandDefinition(CheckpointSql, parameters, cancellationToken: cancellationToken))).ToList();

        var stepsByRun = steps
            .GroupBy(s => s.RunId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<ConversationStepView>)g.Select(ToStepView).ToList());

        var resultById = results.ToDictionary(r => r.RequestId, StringComparer.Ordinal);
        var stateById = checkpoints.ToDictionary(c => c.RequestId, c => c.State, StringComparer.Ordinal);

        var actions = new List<ConversationActionView>();
        // GroupBy 保持首次出现顺序，而 trace 已按 seq 排序 —— 于是 actions 的顺序就是提交顺序。
        foreach (var group in trace.GroupBy(t => t.RequestId, StringComparer.Ordinal))
        {
            var events = group.Select(ToEventView).ToList();
            resultById.TryGetValue(group.Key, out var result);
            stateById.TryGetValue(group.Key, out var state);

            actions.Add(new ConversationActionView(
                group.Key,
                // 动作键取第一行：同一单的每行 intent 相同，取首个即可，不做「取众数」这种猜测。
                events[0].Intent,
                state,
                result?.Status,
                result?.Code,
                result?.ExternalId,
                result?.ErrorCode,
                ParseData(result?.DataJson, out var raw),
                raw,
                // 没有结果行时也算「完整」：这一单还没收口，没有审计可缺。
                // 只有明确落了 0 才是「执行了但证据缺一段」。
                result is null || result.AuditComplete != 0,
                events[0].At,
                events));
        }

        return new ConversationTraceView(
            conversationId,
            clientMessageId,
            DateTimeOffset.UtcNow,
            runs.Select(r => ToRunView(r, stepsByRun)).ToList(),
            actions);
    }

    private static ConversationRunView ToRunView(
        RunRow row, IReadOnlyDictionary<long, IReadOnlyList<ConversationStepView>> stepsByRun)
        => new(
            row.RunId,
            row.Status,
            row.Iterations,
            row.Model,
            row.LatencyMs ?? 0,
            row.InputTokens,
            row.OutputTokens,
            row.Complete != 0,
            row.ErrorCode,
            row.Error,
            // 没有类别就没有依据：不拿 0 充数，0 会被读成「观测到 0 次」（与回放端点同一口径）。
            row.StopKind is null
                ? null
                : new ConversationRunStopView(row.StopKind, row.StopObserved ?? 0, row.StopLimit ?? 0, row.StopSubject),
            row.StartedAt,
            row.FinishedAt,
            stepsByRun.TryGetValue(row.RunId, out var steps) ? steps : []);

    private static ConversationStepView ToStepView(StepRow row)
        => new(row.Iteration, row.Kind, row.Tool, row.Arguments, row.Result, row.Error, row.Truncated != 0);

    private static ConversationAuditEventView ToEventView(TraceRow row)
        => new(row.Stage, row.Outcome, row.Intent, row.Arguments, row.Approver, row.Result, row.ExternalId, row.At,
            row.Subject, row.SpecVersion);

    /// <summary>
    /// 解析结果数据。坏数据不抛：整份视图不该因为一行 JSON 而 500，
    /// 但也不能悄悄当成「没有数据」——<paramref name="raw"/> 会带回原文。
    /// </summary>
    private static JsonElement? ParseData(string? json, out string? raw)
    {
        raw = null;
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            raw = json;
            return null;
        }
    }

    private sealed class RunRow
    {
        public long RunId { get; set; }
        public string Status { get; set; } = string.Empty;
        public int Iterations { get; set; }
        public string? Model { get; set; }
        public long? LatencyMs { get; set; }
        public string? ErrorCode { get; set; }
        public string? Error { get; set; }
        public long? InputTokens { get; set; }
        public long? OutputTokens { get; set; }
        public long Complete { get; set; }
        public string? StopKind { get; set; }
        public long? StopObserved { get; set; }
        public long? StopLimit { get; set; }
        public string? StopSubject { get; set; }
        public string? StartedAt { get; set; }
        public string? FinishedAt { get; set; }
    }

    private sealed class StepRow
    {
        public long RunId { get; set; }
        public int Iteration { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string? Tool { get; set; }
        public string? Arguments { get; set; }
        public string? Result { get; set; }
        public string? Error { get; set; }
        public long Truncated { get; set; }
    }

    private sealed class TraceRow
    {
        public string RequestId { get; set; } = string.Empty;
        public string Stage { get; set; } = string.Empty;
        public string Outcome { get; set; } = string.Empty;
        public string Intent { get; set; } = string.Empty;
        public string Arguments { get; set; } = string.Empty;
        public string? Approver { get; set; }
        public string? Result { get; set; }
        public string? ExternalId { get; set; }
        public string? Subject { get; set; }
        public string? SpecVersion { get; set; }
        public string At { get; set; } = string.Empty;
    }

    private sealed class ResultRow
    {
        public string RequestId { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
        public string? ExternalId { get; set; }
        public string? ErrorCode { get; set; }
        public string DataJson { get; set; } = string.Empty;
        public long AuditComplete { get; set; } = 1;
    }

    private sealed class CheckpointRow
    {
        public string RequestId { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
    }
}
