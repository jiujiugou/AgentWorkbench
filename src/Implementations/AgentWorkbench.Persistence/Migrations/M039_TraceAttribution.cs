using System.Data;
using AgentWorkbench.Persistence.ActionStore;
using FluentMigrator;

namespace AgentWorkbench.Persistence.Migrations;

/// <summary>
/// 动作轨迹补「发起人」与「依据版本」两列（W1/W2）。
/// </summary>
/// <remarks>
/// <para>
/// <c>action_trace</c> 原来只有审批人，没有「谁提的」，也没有「按哪一版动作规格判的」。
/// 两列分别是 <c>subject</c>（发起人，取宿主确认的 <c>ActionRequest.Subject</c>）与
/// <c>spec_version</c>（判定时的 <c>ActionSpec.Version</c>）。
/// </para>
/// <para>
/// DDL 与补列逻辑单源在 <see cref="ActionStoreSchema"/>，迁移与存储构造共用同一份，不另写一套。
/// 历史行为 NULL，不回填：旧记录本来就没有这两项，补默认值等于编造。
/// Down 留空：审计记录是证据，回滚版本不顺手删掉证据列。
/// </para>
/// </remarks>
[Migration(202601010039)]
public sealed class M039_TraceAttribution : Migration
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
