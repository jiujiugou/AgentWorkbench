using System.Data;
using AgentWorkbench.Persistence;
using Dapper;

namespace AgentWorkbench.Persistence.ActionStore;

/// <summary>
/// 动作 run / 审计六张表的 DDL。<b>单一事实源</b>：M030 迁移与 SQLite 存储构造都读这一份，
/// 避免「迁移建一套、代码里另写一套」漂移。全部 IF NOT EXISTS，重复执行幂等。
/// 链级两张表的主键用<b>链实例号</b>（<c>chain_id</c>，一次运行一个）；<c>flow_id</c> 只表示流程类型。
/// </summary>
public static class ActionStoreSchema
{
    public static readonly IReadOnlyList<string> Statements =
    [
        """
        CREATE TABLE IF NOT EXISTS action_checkpoints (
            request_id    TEXT PRIMARY KEY NOT NULL,
            state         TEXT NOT NULL,
            progress_blob TEXT NOT NULL,
            at            TEXT NOT NULL
        )
        """,
        "CREATE INDEX IF NOT EXISTS ix_action_checkpoints_state ON action_checkpoints(state)",
        """
        CREATE TABLE IF NOT EXISTS action_results (
            request_id      TEXT PRIMARY KEY NOT NULL,
            status          TEXT NOT NULL,
            code            TEXT NOT NULL,
            external_id     TEXT NULL,
            error_code      TEXT NULL,
            data_json       TEXT NOT NULL,
            audit_complete  INTEGER NOT NULL DEFAULT 1,
            escrow_outcome  TEXT NULL,
            before_image    TEXT NULL
        )
        """,
        // request_id 上的主键就是并发唯一约束：INSERT OR IGNORE 只有一次能生效。
        """
        CREATE TABLE IF NOT EXISTS action_idempotency (
            request_id      TEXT PRIMARY KEY NOT NULL,
            idempotency_key TEXT NULL,
            claimed_at      TEXT NOT NULL
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS action_trace (
            seq               INTEGER PRIMARY KEY AUTOINCREMENT,
            request_id        TEXT NOT NULL,
            stage             TEXT NOT NULL,
            outcome           TEXT NOT NULL,
            intent            TEXT NOT NULL,
            arguments         TEXT NOT NULL,
            approver          TEXT NULL,
            result            TEXT NULL,
            external_id       TEXT NULL,
            subject           TEXT NULL,
            spec_version      TEXT NULL,
            at                TEXT NOT NULL,
            conversation_id   TEXT NULL,
            client_message_id TEXT NULL
        )
        """,
        "CREATE INDEX IF NOT EXISTS ix_action_trace_request ON action_trace(request_id)",
        // 链级审计（P03/P16）：一次运行一行（chain_id）+ 每步一行。只读索引，不进执行状态机。
        // flow_id 是流程模板名，不是运行身份——同一流程跑第二次会得到新的 chain_id，各留一行。
        """
        CREATE TABLE IF NOT EXISTS action_flows (
            chain_id            TEXT PRIMARY KEY NOT NULL,
            flow_id             TEXT NOT NULL,
            state               TEXT NOT NULL,
            settlement_decision TEXT NULL,
            at                  TEXT NOT NULL,
            subject             TEXT NULL,
            conversation_id     TEXT NULL,
            client_message_id   TEXT NULL
        )
        """,
        "CREATE INDEX IF NOT EXISTS ix_action_flows_flow ON action_flows(flow_id)",
        """
        CREATE TABLE IF NOT EXISTS action_flow_steps (
            chain_id    TEXT NOT NULL,
            step_index  INTEGER NOT NULL,
            action_key  TEXT NOT NULL,
            request_id     TEXT NOT NULL,
            status         TEXT NOT NULL,
            external_id    TEXT NULL,
            arguments_json TEXT NOT NULL DEFAULT '{}',
            PRIMARY KEY (chain_id, step_index)
        )
        """,
        "CREATE INDEX IF NOT EXISTS ix_action_flow_steps_request ON action_flow_steps(request_id)",
    ];

    /// <summary>启动时/构造存储时确保表存在。DDL 幂等，重复调用无副作用。</summary>
    /// <remarks>
    /// 建表之后还要补两列关联键（<c>conversation_id</c> / <c>client_message_id</c>）：
    /// <c>CREATE TABLE IF NOT EXISTS</c> 对已存在的旧表是空操作，不会补列。
    /// 这两列由本类负责而不是迁移 M034——<c>action_trace</c> 的 DDL 源头本来就这里
    /// （M030 只是回放本列表）。**一张表只让一处加列**，否则两边抢着 ALTER 会撞车。
    /// </remarks>
    public static void Ensure(IDbConnectionFactory connections)
    {
        using var connection = connections.Create();
        Ensure(connection, null);
    }

    /// <summary>
    /// 同一个 Ensure 的连接版：M036 迁移通过 <c>Execute.WithConnection</c> 调它，
    /// 迁移与存储构造走同一份 DDL/升级逻辑，不会出现「迁移建一套、代码里另写一套」。
    /// </summary>
    public static void Ensure(IDbConnection connection, IDbTransaction? transaction = null)
    {
        foreach (var statement in Statements)
            connection.Execute(statement, transaction: transaction);

        EnsureColumn(connection, transaction, "action_trace", "conversation_id");
        EnsureColumn(connection, transaction, "action_trace", "client_message_id");
        // 发起人与依据版本（动作规格版本）：老行没有这两项，补列为 NULL——不回填、不猜。
        EnsureColumn(connection, transaction, "action_trace", "subject");
        EnsureColumn(connection, transaction, "action_trace", "spec_version");

        // 执行后审计写失败时落 0：副作用已经发生、不能回滚，但这条结果必须能自己声明
        // 「证据缺一段」。默认 1 让历史行与新行语义一致——老数据当时确实是写全的。
        EnsureColumn(connection, transaction, "action_results", "audit_complete", "INTEGER NOT NULL DEFAULT 1");

        // 托管收场标记。空 = 仍待处置（若 status 是 escrowed）；有值 = 已由人结束。
        // 注意它只在 status='escrowed' 时有意义：别的终态永远为 NULL，不参与任何判定。
        EnsureColumn(connection, transaction, "action_results", "escrow_outcome");

        // 前像：写之前对方是什么。原文 JSON，底座不解析字段。
        // 与 data_json 同一条证据的两端，所以放同一行，不放 trace——
        // 分开存就得靠人拿 request_id 去拼，而事后能拼的成本远高于存一列。
        EnsureColumn(connection, transaction, "action_results", "before_image");

        // 链级审计的步骤参数原文（P03/P01）：老库缺列时补，默认 {} 让历史行可读。
        EnsureColumn(connection, transaction, "action_flow_steps", "arguments_json", "TEXT NOT NULL DEFAULT '{}'");

        // 旧格式链表（主键是 flow_id）在这里重建为按链实例号存的形状；
        // 历史行不删，链实例号标成 legacy:<flow_id>（旧数据没有运行身份可还原）。
        if (!HasColumn(connection, transaction, "action_flows", "chain_id"))
            UpgradeLegacyFlows(connection, transaction);
        if (!HasColumn(connection, transaction, "action_flow_steps", "chain_id"))
            UpgradeLegacyFlowSteps(connection, transaction);

        // 链来源键（P17）：确定性续跑靠它从链级记录重建同一组步骤请求号。
        // 放在旧表重建之后：重建的新表已带三列，这里只给「有 chain_id 但缺来源列」的库补列。
        EnsureColumn(connection, transaction, "action_flows", "subject");
        EnsureColumn(connection, transaction, "action_flows", "conversation_id");
        EnsureColumn(connection, transaction, "action_flows", "client_message_id");

        // 索引依赖上面两列，只能放在补列之后。
        connection.Execute(
            "CREATE INDEX IF NOT EXISTS ix_action_trace_correlation " +
            "ON action_trace(conversation_id, client_message_id)", transaction: transaction);
        connection.Execute(
            "CREATE INDEX IF NOT EXISTS ix_action_results_escrow " +
            "ON action_results(status, escrow_outcome)", transaction: transaction);
    }

    private static void UpgradeLegacyFlows(IDbConnection connection, IDbTransaction? transaction)
    {
        connection.Execute("DROP TABLE IF EXISTS action_flows_new", transaction: transaction);
        connection.Execute(
            """
            CREATE TABLE action_flows_new (
                chain_id            TEXT PRIMARY KEY NOT NULL,
                flow_id             TEXT NOT NULL,
                state               TEXT NOT NULL,
                settlement_decision TEXT NULL,
                at                  TEXT NOT NULL,
                subject             TEXT NULL,
                conversation_id     TEXT NULL,
                client_message_id   TEXT NULL
            )
            """, transaction: transaction);
        connection.Execute(
            """
            INSERT INTO action_flows_new
                (chain_id, flow_id, state, settlement_decision, at, subject, conversation_id, client_message_id)
            SELECT 'legacy:' || flow_id, flow_id, state, settlement_decision, at, NULL, NULL, NULL
            FROM action_flows
            """, transaction: transaction);
        connection.Execute("DROP TABLE action_flows", transaction: transaction);
        connection.Execute("ALTER TABLE action_flows_new RENAME TO action_flows", transaction: transaction);
        connection.Execute(
            "CREATE INDEX IF NOT EXISTS ix_action_flows_flow ON action_flows(flow_id)", transaction: transaction);
    }

    private static void UpgradeLegacyFlowSteps(IDbConnection connection, IDbTransaction? transaction)
    {
        connection.Execute("DROP TABLE IF EXISTS action_flow_steps_new", transaction: transaction);
        connection.Execute(
            """
            CREATE TABLE action_flow_steps_new (
                chain_id       TEXT NOT NULL,
                step_index     INTEGER NOT NULL,
                action_key     TEXT NOT NULL,
                request_id     TEXT NOT NULL,
                status         TEXT NOT NULL,
                external_id    TEXT NULL,
                arguments_json TEXT NOT NULL DEFAULT '{}',
                PRIMARY KEY (chain_id, step_index)
            )
            """, transaction: transaction);
        connection.Execute(
            """
            INSERT INTO action_flow_steps_new
                (chain_id, step_index, action_key, request_id, status, external_id, arguments_json)
            SELECT 'legacy:' || flow_id, step_index, action_key, request_id, status, external_id, arguments_json
            FROM action_flow_steps
            """, transaction: transaction);
        connection.Execute("DROP TABLE action_flow_steps", transaction: transaction);
        connection.Execute("ALTER TABLE action_flow_steps_new RENAME TO action_flow_steps", transaction: transaction);
        connection.Execute(
            "CREATE INDEX IF NOT EXISTS ix_action_flow_steps_request ON action_flow_steps(request_id)",
            transaction: transaction);
    }

    private static bool HasColumn(
        IDbConnection connection, IDbTransaction? transaction, string table, string column)
    {
        var exists = connection.ExecuteScalar<long>(
            $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = @name",
            new { name = column }, transaction);
        return exists > 0;
    }

    /// <summary>
    /// 列不存在才加。SQLite 没有 ADD COLUMN IF NOT EXISTS，只能先查 pragma。
    /// <paramref name="definition"/> 默认「可空 TEXT」；需要默认值或 NOT NULL 时由调用方给完整定义
    /// ——SQLite 的 ADD COLUMN 对 NOT NULL 列必须带默认值，否则老行无法满足约束。
    /// </summary>
    private static void EnsureColumn(
        IDbConnection connection, IDbTransaction? transaction, string table, string column,
        string definition = "TEXT NULL")
    {
        if (!HasColumn(connection, transaction, table, column))
            connection.Execute($"ALTER TABLE {table} ADD COLUMN {column} {definition}", transaction: transaction);
    }
}
