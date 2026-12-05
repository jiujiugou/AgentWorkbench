using FluentMigrator;

namespace AgentWorkbench.Persistence.Migrations;

/// <summary>
/// run 记录补上「哪一次输入」的关联键。
/// </summary>
/// <remarks>
/// <para>
/// <c>agent_runs</c> 只有 <c>session_id</c>，<c>action_trace</c> 只有 <c>request_id</c>，
/// 于是「这单是哪一轮提的」和「这一轮提了哪些单」都答不了。键取
/// <c>(conversation_id, client_message_id)</c>，不新造 <c>trace_id</c>：
/// 这两个值本来就是「一次输入」的稳定标识（<c>conversationId</c> 同时就是 harness 的
/// <c>sessionId</c>，<c>clientMessageId</c> 由入口生成、作用域内必非空）。
/// </para>
/// <para>
/// <b>本迁移只碰 <c>agent_runs</c>。</b> <c>action_trace</c> 的两列由
/// <see cref="ActionStore.ActionStoreSchema"/> 负责——那张表的 DDL 源头在那里
/// （M030 只是回放它）。一张表只让一处加列，否则两处 ALTER 会撞「duplicate column」。
/// </para>
/// <para>
/// 历史行为 NULL，不回填：回填要猜，猜错的关联比没有关联更糟——它会让人以为查到了。
/// HTTP 递单入口（<c>POST /api/actions</c>）不建作用域，那条路径同样为 NULL，属预期。
/// </para>
/// <para>
/// <b>编号为什么是 35：</b>34 曾被一个已删除的迁移（<c>M034_DropLegacyVectorCollection</c>）占用，
/// 它留下的版本行还在老库里。复用同一个编号会让 FluentMigrator 认为「已执行过」而整条跳过——
/// 表现为「版本表里有、列却没有」。**删过的迁移号不能回收。**
/// </para>
/// </remarks>
[Migration(202601010035)]
public sealed class M035_TraceCorrelation : Migration
{
    public override void Up()
    {
        Alter.Table("agent_runs")
            .AddColumn("client_message_id").AsString(64).Nullable();

        // 按一次输入取整轮 run 的方向。
        Create.Index("ix_agent_runs_correlation")
            .OnTable("agent_runs")
            .OnColumn("session_id").Ascending()
            .OnColumn("client_message_id").Ascending();
    }

    public override void Down()
    {
        Delete.Index("ix_agent_runs_correlation").OnTable("agent_runs");
        Delete.Column("client_message_id").FromTable("agent_runs");
    }
}
