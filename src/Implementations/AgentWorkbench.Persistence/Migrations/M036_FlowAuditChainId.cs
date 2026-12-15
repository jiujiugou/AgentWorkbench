using System.Data;
using AgentWorkbench.Persistence.ActionStore;
using FluentMigrator;

namespace AgentWorkbench.Persistence.Migrations;

/// <summary>
/// 链级审计从「按流程名」改为「按链实例号隔离」（P16）。
/// </summary>
/// <remarks>
/// <para>
/// 旧表 <c>action_flows</c> 主键是 <c>flow_id</c>（流程模板名），
/// <c>action_flow_steps</c> 主键是 <c>(flow_id, step_index)</c>：
/// 同一条流程跑第二次会覆盖第一次的步骤与收场决定，旧请求号也无法反查所属链。
/// </para>
/// <para>
/// SQLite 不支持改主键，只能重建表；DDL 与升级逻辑复用
/// <see cref="ActionStoreSchema.Ensure(IDbConnection, IDbTransaction)"/>，与存储构造函数走同一份，
/// 不另写一套建表语句。旧数据不删：链实例号记为 <c>legacy:&lt;flow_id&gt;</c>，如实表明「旧格式、无运行身份」。
/// </para>
/// <para>
/// Down 留空：审计记录是「办错了能追回」的证据，回滚版本不顺手把证据删掉。
/// </para>
/// </remarks>
[Migration(202601010036)]
public sealed class M036_FlowAuditChainId : Migration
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
