using System.Data;
using AgentWorkbench.Persistence.ActionStore;
using FluentMigrator;

namespace AgentWorkbench.Persistence.Migrations;

/// <summary>
/// 链级审计补来源键（P17）：<c>subject</c> / <c>conversation_id</c> / <c>client_message_id</c>。
/// 审批后的确定性续跑要靠它们从链级记录重建同一组步骤请求号，不经模型、不换号。
/// </summary>
/// <remarks>
/// DDL/升级逻辑复用 <see cref="ActionStoreSchema.Ensure(IDbConnection, IDbTransaction)"/>，
/// 与存储构造走同一份，不另写一套建表语句。Down 留空：证据不删。
/// </remarks>
[Migration(202601010037)]
public sealed class M037_FlowAuditSource : Migration
{
    public override void Up()
    {
        Execute.WithConnection((connection, transaction) =>
            ActionStoreSchema.Ensure(connection, transaction));
    }

    public override void Down()
    {
    }
}
