using System.Data;
using AgentWorkbench.Persistence.ActionStore;
using FluentMigrator;

namespace AgentWorkbench.Persistence.Migrations;

/// <summary>
/// 输入级回执表（P17）：主键（认证主体, clientMessageId），同一输入只允许起一次 run。
/// </summary>
/// <remarks>
/// DDL 单源在 <see cref="InputReceiptSchema"/>，迁移与存储构造共用同一份。Down 留空：证据不删。
/// </remarks>
[Migration(202601010038)]
public sealed class M038_InputReceipts : Migration
{
    public override void Up()
    {
        Execute.WithConnection((connection, transaction) =>
            InputReceiptSchema.Ensure(connection, transaction));
    }

    public override void Down()
    {
    }
}
