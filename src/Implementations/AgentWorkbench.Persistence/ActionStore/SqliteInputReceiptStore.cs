using AgentWorkbench.Ports;
using Dapper;

namespace AgentWorkbench.Persistence.ActionStore;

/// <summary>
/// <see cref="IInputReceiptStore"/> 的 SQLite 实现（P17）。
/// 原子占位靠主键唯一约束 + <c>INSERT OR IGNORE</c>：
/// 行数为 1 才是首次，0 即重复；存储异常不吞，交给入口 fail-closed 拒绝。
/// </summary>
public sealed class SqliteInputReceiptStore : IInputReceiptStore
{
    private readonly IDbConnectionFactory _connections;

    public SqliteInputReceiptStore(IDbConnectionFactory connections)
    {
        _connections = connections;
        InputReceiptSchema.Ensure(connections);
    }

    public async ValueTask<bool> TryAcceptAsync(string subject, string clientMessageId, CancellationToken ct)
    {
        await using var connection = _connections.Create();
        var rows = await connection.ExecuteAsync(new CommandDefinition(
            "INSERT OR IGNORE INTO input_receipts (subject, client_message_id, at) " +
            "VALUES (@subject, @clientMessageId, @at)",
            new
            {
                subject,
                clientMessageId,
                at = DateTimeOffset.UtcNow.ToString("O"),
            },
            cancellationToken: ct));
        return rows == 1;
    }
}

/// <summary>无持久化分支（<c>Actions:Store=InMemory</c>）的输入级回执：与 SQLite 版同一语义。</summary>
public sealed class InMemoryInputReceiptStore : IInputReceiptStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string, string), byte> _seen = new();

    public ValueTask<bool> TryAcceptAsync(string subject, string clientMessageId, CancellationToken ct)
        => ValueTask.FromResult(_seen.TryAdd((subject, clientMessageId), 0));
}
