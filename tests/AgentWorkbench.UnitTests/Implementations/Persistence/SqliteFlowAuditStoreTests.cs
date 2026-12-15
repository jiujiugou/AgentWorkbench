using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.Persistence;
using AgentWorkbench.Persistence.ActionStore;
using AgentWorkbench.Ports;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentWorkbench.UnitTests.Implementations.Persistence;

/// <summary>
/// 链级审计的**真 SQLite** 判据（P03 / P16）。
///
/// 为什么单独一片：这些承诺（写得进、读得回、续跑能覆盖、不同运行互不覆盖、重启还在）
/// 只有真读一次库才成立。
/// 此前 P03 的用例全部走 <see cref="InMemoryFlowAuditStore"/>，而内存实现的两行 <c>TryAdd</c>
/// 恰好也是「首次写赢」——两边同一个错，于是测试绿、产品 500 并且记录永久停在挂起态。
///
/// P16 补的是另一个方向：链级表按<b>链实例号</b>（一次运行）隔离，同一流程跑第二次不能再覆盖第一轮；
/// 旧格式表（主键 flow_id）在 Ensure 时重建，历史行标为 <c>legacy:&lt;flow_id&gt;</c> 不删。
///
/// 负控（每条都能改红，改法写在方法上）：
/// - 把 <c>SaveAsync</c> 的查询键改回 FlowId / 把主键改回 flow_id → P16_1 红（第二轮覆盖第一轮）；
/// - 把 <c>SaveAsync</c> 改回只插入不更新 → P03_3 红（状态停在首次写入）；
/// - 去掉 Ensure 里的旧表重建 → P16_3 红（chain_id 列不存在 / 旧数据丢失）。
/// </summary>
public sealed class SqliteFlowAuditStoreTests
{
    private const string FlowId = "hr.department.provision";

    private sealed class FileConnections : IDbConnectionFactory
    {
        private readonly string _connectionString;

        public FileConnections(string path)
        {
            _connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Cache = SqliteCacheMode.Shared,
                DefaultTimeout = 30,
            }.ToString();
        }

        public SqliteConnection Create()
        {
            var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=30000; PRAGMA foreign_keys=ON;";
            command.ExecuteNonQuery();
            return connection;
        }
    }

    private static (IDbConnectionFactory Connections, Action Cleanup) NewDatabase()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aw-flow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var connections = new FileConnections(Path.Combine(dir, "flows.db"));
        return (connections, () =>
        {
            try { Directory.Delete(dir, recursive: true); }
            catch { /* 临时目录清理失败不影响结论 */ }
        });
    }

    private static FlowAuditRecord Record(
        string state,
        params (int Index, string Key, string Request, string Status, string? ExternalId)[] steps)
        => Record("chain-1", state, steps);

    private static FlowAuditRecord Record(
        string chainId,
        string state,
        params (int Index, string Key, string Request, string Status, string? ExternalId)[] steps)
        => new(
            chainId,
            FlowId,
            state,
            steps.Select(s => new FlowAuditStep(
                s.Index, s.Key, s.Request, s.Status, s.ExternalId,
                $$"""{"step":{{s.Index}},"n":1}""")).ToArray(),
            null,
            "2026-12-10T00:00:00.0000000+00:00");

    [Fact]
    public async Task P03_2_真SQLite写入后能按链号读回且步骤顺序不变()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var store = new SqliteFlowAuditStore(connections);
            await store.SaveAsync(Record(
                FlowStates.Failed,
                (0, "odoo.hr.department.create", "req-0", ActionStatuses.Succeeded, "12"),
                (1, "dolibarr.supplierorder.create", "req-1", ActionStatuses.Failed, null)), default);

            // 新实例读回：既是「读得回」，也是「映射没炸」——500 就是在这条路径上。
            var loaded = await new SqliteFlowAuditStore(connections).LoadAsync("chain-1", default);

            Assert.NotNull(loaded);
            Assert.Equal("chain-1", loaded!.ChainId);
            Assert.Equal(FlowId, loaded.FlowId);
            Assert.Equal(FlowStates.Failed, loaded.State);
            Assert.Equal(2, loaded.Steps.Count);
            Assert.Equal(0, loaded.Steps[0].Index);
            Assert.Equal("odoo.hr.department.create", loaded.Steps[0].ActionKey);
            Assert.Equal("req-0", loaded.Steps[0].RequestId);
            Assert.Equal("12", loaded.Steps[0].ExternalId);
            Assert.Equal(1, loaded.Steps[1].Index);
            Assert.Equal(ActionStatuses.Failed, loaded.Steps[1].Status);
            Assert.Null(loaded.Steps[1].ExternalId);
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task P03_3_续跑之后终态与步骤状态被覆盖而不是停在首次()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var store = new SqliteFlowAuditStore(connections);

            // 第一趟：第 0 步挂起等审批。
            await store.SaveAsync(Record(
                FlowStates.Suspended,
                (0, "odoo.hr.department.create", "req-0", ActionStatuses.Pending, null)), default);

            // 人批准后按同一句话重跑：同一条链（同一 chainId），第 0 步回放成 succeeded，第 1 步被对方拒绝。
            await store.SaveAsync(Record(
                FlowStates.Failed,
                (0, "odoo.hr.department.create", "req-0", ActionStatuses.Succeeded, "12"),
                (1, "dolibarr.supplierorder.create", "req-1", ActionStatuses.Failed, null)), default);

            var loaded = await store.LoadAsync("chain-1", default);

            Assert.NotNull(loaded);
            Assert.Equal(FlowStates.Failed, loaded!.State);          // 不是 flow_suspended
            Assert.Equal(2, loaded.Steps.Count);                      // 第 1 步进了表
            Assert.Equal(ActionStatuses.Succeeded, loaded.Steps[0].Status); // 不再是 pending
            Assert.Equal("12", loaded.Steps[0].ExternalId);
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task P03_4_同一份记录重复写入结果不变()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var store = new SqliteFlowAuditStore(connections);
            var record = Record(
                FlowStates.Completed,
                (0, "odoo.hr.department.create", "req-0", ActionStatuses.Succeeded, "12"));

            await store.SaveAsync(record, default);
            await store.SaveAsync(record, default);
            await store.SaveAsync(record, default);

            var loaded = await store.LoadAsync("chain-1", default);
            Assert.NotNull(loaded);
            Assert.Single(loaded!.Steps);

            using var connection = connections.Create();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM action_flow_steps WHERE chain_id = @c";
            command.Parameters.AddWithValue("@c", "chain-1");
            Assert.Equal(1L, (long)command.ExecuteScalar()!);
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task P03_5_按任一请求号反查得到同一条链()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var store = new SqliteFlowAuditStore(connections);
            await store.SaveAsync(Record(
                FlowStates.Completed,
                (0, "odoo.hr.department.create", "req-0", ActionStatuses.Succeeded, "12"),
                (1, "dolibarr.supplierorder.create", "req-1", ActionStatuses.Succeeded, "16")), default);

            foreach (var requestId in new[] { "req-0", "req-1" })
            {
                var found = await store.FindByRequestIdAsync(requestId, default);
                Assert.NotNull(found);
                Assert.Equal("chain-1", found!.ChainId);
                Assert.Equal(FlowId, found.FlowId);
                Assert.Equal(2, found.Steps.Count);
            }

            Assert.Null(await store.FindByRequestIdAsync("not-a-step", default));
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task P03_6_收场决定只写一次且不改终态()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var store = new SqliteFlowAuditStore(connections);
            await store.SaveAsync(Record(
                FlowStates.Failed,
                (0, "odoo.hr.department.create", "req-0", ActionStatuses.Succeeded, "12")), default);

            Assert.True(await store.RecordSettlementAsync("chain-1", "compensate", default));
            // 第二次不覆盖：收场决定一旦落定，不能因为重复点击改口。
            Assert.False(await store.RecordSettlementAsync("chain-1", "hold", default));

            var loaded = await store.LoadAsync("chain-1", default);
            Assert.Equal("compensate", loaded!.SettlementDecision);
            Assert.Equal(FlowStates.Failed, loaded.State);

            Assert.False(await store.RecordSettlementAsync("no-such-flow", "hold", default));
        }
        finally { cleanup(); }
    }

    /// <summary>
    /// P16 主判据：同一条流程跑第二次（另一个链实例号）——两次运行各自保留一行，
    /// 步骤、外部单号与旧请求号反查都不被覆盖。
    /// 负控：把 SaveAsync 里的查询键改回 FlowId，或把表主键改回 flow_id → 第二次覆盖第一次，本条红。
    /// </summary>
    [Fact]
    public async Task P16_1_同一条流程两次运行各自保留且旧请求号仍可反查()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var store = new SqliteFlowAuditStore(connections);
            await store.SaveAsync(Record(
                "chain-a", FlowStates.Completed,
                (0, "odoo.hr.department.create", "req-a0", ActionStatuses.Succeeded, "16"),
                (1, "dolibarr.supplierorder.create", "req-a1", ActionStatuses.Succeeded, "5")), default);
            await store.SaveAsync(Record(
                "chain-b", FlowStates.Completed,
                (0, "odoo.hr.department.create", "req-b0", ActionStatuses.Succeeded, "17"),
                (1, "dolibarr.supplierorder.create", "req-b1", ActionStatuses.Succeeded, "6")), default);

            var first = await store.LoadAsync("chain-a", default);
            var second = await store.LoadAsync("chain-b", default);
            Assert.NotNull(first);
            Assert.NotNull(second);
            Assert.Equal(FlowId, first!.FlowId);
            Assert.Equal(FlowId, second!.FlowId);
            Assert.Equal("16", first.Steps[0].ExternalId);
            Assert.Equal("5", first.Steps[1].ExternalId);
            Assert.Equal("17", second.Steps[0].ExternalId);
            Assert.Equal("6", second.Steps[1].ExternalId);

            var list = await store.ListAsync(default);
            Assert.Equal(2, list.Count);
            Assert.Contains(list, r => r.ChainId == "chain-a");
            Assert.Contains(list, r => r.ChainId == "chain-b");

            var foundOld = await store.FindByRequestIdAsync("req-a0", default);
            Assert.NotNull(foundOld);
            Assert.Equal("chain-a", foundOld!.ChainId);
            Assert.Equal("16", foundOld.Steps[0].ExternalId);
        }
        finally { cleanup(); }
    }

    /// <summary>
    /// P16：收场决定只写一次是「按链实例」的——第一轮写过决定，第二轮仍能写自己的决定。
    /// 负控：RecordSettlementAsync 按 FlowId（流程名）更新 → 第二轮更新 0 行、返回 false，本条红。
    /// </summary>
    [Fact]
    public async Task P16_2_两条链的收场决定互不影响()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var store = new SqliteFlowAuditStore(connections);
            await store.SaveAsync(Record("chain-a", FlowStates.Failed,
                (0, "odoo.hr.department.create", "req-a0", ActionStatuses.Succeeded, "16")), default);
            await store.SaveAsync(Record("chain-b", FlowStates.Failed,
                (0, "odoo.hr.department.create", "req-b0", ActionStatuses.Succeeded, "17")), default);

            Assert.True(await store.RecordSettlementAsync("chain-a", "compensate", default));
            Assert.True(await store.RecordSettlementAsync("chain-b", "none", default));
            Assert.Equal("compensate", (await store.LoadAsync("chain-a", default))!.SettlementDecision);
            Assert.Equal("none", (await store.LoadAsync("chain-b", default))!.SettlementDecision);
        }
        finally { cleanup(); }
    }

    /// <summary>
    /// P17：链级记录带来源键（主体 / 会话号 / 输入号）落库并读回；
    /// 续跑时记录不带来源也不覆盖首次写入的身份。
    /// 负控：删掉 SaveAsync 的字段赋值或 ToRecord 的三列 → 本条红。
    /// </summary>
    [Fact]
    public async Task P17_1_链来源键落库读回且续跑不丢()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var store = new SqliteFlowAuditStore(connections);
            await store.SaveAsync(new FlowAuditRecord(
                "chain-src", FlowId, FlowStates.Suspended,
                [
                    new FlowAuditStep(0, "odoo.hr.department.create", "req-src-0",
                        ActionStatuses.Pending, null, """{"name":"新部门"}"""),
                ],
                null, "2026-12-15T00:00:00Z", "wang", "conv-1", "msg-1"), default);

            var loaded = await store.LoadAsync("chain-src", default);
            Assert.NotNull(loaded);
            Assert.Equal("wang", loaded!.Subject);
            Assert.Equal("conv-1", loaded.ConversationId);
            Assert.Equal("msg-1", loaded.ClientMessageId);

            // 列表也只取头部，但来源键必须跟着头部一起回来（新输入号判重要用主体）。
            var head = Assert.Single(await store.ListAsync(default));
            Assert.Equal("wang", head.Subject);
            Assert.Equal("conv-1", head.ConversationId);
            Assert.Equal("msg-1", head.ClientMessageId);

            // 续跑记录没带来源（旧调用方）：保留已存的身份，不清空。
            await store.SaveAsync(new FlowAuditRecord(
                "chain-src", FlowId, FlowStates.Completed,
                [
                    new FlowAuditStep(0, "odoo.hr.department.create", "req-src-0",
                        ActionStatuses.Succeeded, "42", """{"name":"新部门"}"""),
                ],
                null, "2026-12-15T00:01:00Z"), default);

            var after = await store.LoadAsync("chain-src", default);
            Assert.Equal(FlowStates.Completed, after!.State);
            Assert.Equal("wang", after.Subject);
            Assert.Equal("conv-1", after.ConversationId);
            Assert.Equal("msg-1", after.ClientMessageId);
        }
        finally { cleanup(); }
    }

    /// <summary>
    /// P16 旧数据：库里已有按 flow_id 存的旧链表时，构造存储（Ensure）要重建为新形状，
    /// 历史行不删，标成 legacy:&lt;flow_id&gt;；重复构造幂等。
    /// 负控：删掉 Ensure 里的旧表重建 → 查询 chain_id 列不存在，本条红。
    /// </summary>
    [Fact]
    public async Task P16_3_旧格式链级表在Ensure时重建且历史行保留为legacy链()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            using (var connection = connections.Create())
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE action_flows (
                        flow_id             TEXT PRIMARY KEY NOT NULL,
                        state               TEXT NOT NULL,
                        settlement_decision TEXT NULL,
                        at                  TEXT NOT NULL
                    );
                    CREATE TABLE action_flow_steps (
                        flow_id        TEXT NOT NULL,
                        step_index     INTEGER NOT NULL,
                        action_key     TEXT NOT NULL,
                        request_id     TEXT NOT NULL,
                        status         TEXT NOT NULL,
                        external_id    TEXT NULL,
                        arguments_json TEXT NOT NULL DEFAULT '{}',
                        PRIMARY KEY (flow_id, step_index)
                    );
                    INSERT INTO action_flows (flow_id, state, settlement_decision, at)
                        VALUES ('hr.department.provision', 'flow_completed', NULL, '2026-12-15T05:07:48Z');
                    INSERT INTO action_flow_steps
                        (flow_id, step_index, action_key, request_id, status, external_id, arguments_json)
                        VALUES
                        ('hr.department.provision', 0, 'odoo.hr.department.create', 'req-old-0', 'succeeded', '17', '{"name":"x"}'),
                        ('hr.department.provision', 1, 'dolibarr.supplierorder.create', 'req-old-1', 'succeeded', '6', '{}');
                    """;
                cmd.ExecuteNonQuery();
            }

            var store = new SqliteFlowAuditStore(connections);
            // 再构造一次验证幂等（Ensure 重复执行不重建第二次）。
            var again = new SqliteFlowAuditStore(connections);

            var loaded = await again.LoadAsync("legacy:" + FlowId, default);
            Assert.NotNull(loaded);
            Assert.Equal("legacy:" + FlowId, loaded!.ChainId);
            Assert.Equal(FlowId, loaded.FlowId);
            Assert.Equal(FlowStates.Completed, loaded.State);
            Assert.Equal(2, loaded.Steps.Count);
            Assert.Equal("17", loaded.Steps[0].ExternalId);
            Assert.Equal("6", loaded.Steps[1].ExternalId);

            var found = await store.FindByRequestIdAsync("req-old-0", default);
            Assert.NotNull(found);
            Assert.Equal("legacy:" + FlowId, found!.ChainId);

            // 升级后的表能正常接新运行（新链实例号不被 legacy 行干扰）。
            await store.SaveAsync(Record("chain-new", FlowStates.Completed,
                (0, "odoo.hr.department.create", "req-new-0", ActionStatuses.Succeeded, "18")), default);
            Assert.Equal(2, (await store.ListAsync(default)).Count);
        }
        finally { cleanup(); }
    }
}
