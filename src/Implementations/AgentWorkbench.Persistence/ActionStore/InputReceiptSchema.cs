using System.Data;
using Dapper;

namespace AgentWorkbench.Persistence.ActionStore;

/// <summary>
/// 输入级回执表的 DDL（P17）。<b>单一事实源</b>：迁移 M038 与存储构造函数读同一份。
/// 主键是 <c>(subject, client_message_id)</c>——并发唯一约束由主键保证，
/// <c>INSERT OR IGNORE</c> 只有一个调用者能插进去。
/// </summary>
public static class InputReceiptSchema
{
    public static readonly IReadOnlyList<string> Statements =
    [
        """
        CREATE TABLE IF NOT EXISTS input_receipts (
            subject           TEXT NOT NULL,
            client_message_id TEXT NOT NULL,
            at                TEXT NOT NULL,
            PRIMARY KEY (subject, client_message_id)
        )
        """,
    ];

    public static void Ensure(IDbConnectionFactory connections)
    {
        using var connection = connections.Create();
        Ensure(connection, null);
    }

    public static void Ensure(IDbConnection connection, IDbTransaction? transaction = null)
    {
        foreach (var statement in Statements)
            connection.Execute(statement, transaction: transaction);
    }
}
