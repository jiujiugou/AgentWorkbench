using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.Persistence;
using AgentWorkbench.Persistence.ActionStore;
using AgentWorkbench.Ports;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentWorkbench.UnitTests.Implementations.Persistence;

/// <summary>
/// 链级审计的**真 SQLite** 判据（P03）。
///
/// 为什么单独一片：这四条承诺（写得进、读得回、续跑能覆盖、重启还在）只有真读一次库才成立。
/// 此前 P03 的用例全部走 <see cref="InMemoryFlowAuditStore"/>，而内存实现的两行 <c>TryAdd</c>
/// 恰好也是「首次写赢」——两边同一个错，于是测试绿、产品 500 并且记录永久停在挂起态。
///
/// 负控（每条都能改红，改法写在方法上）：
/// - 把 <c>StepRow</c> 从可变类改回 <c>record StepRow(int …)</c> → P03_2 抛
///   InvalidOperationException（SQLite 的 INTEGER 是 long，位置构造器要求精确类型）；
/// - 把 <c>ON CONFLICT … DO UPDATE</c> 改回 <c>INSERT OR IGNORE</c> → P03_3 红；
/// - 把步骤的 upsert 去掉、只在首次插入时写 → P03_3 红（步骤停在 pending）。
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
        => new(
            FlowId,
            state,
            steps.Select(s => new FlowAuditStep(
                s.Index, s.Key, s.Request, s.Status, s.ExternalId,
                $$"""{"step":{{s.Index}},"n":1}""")).ToArray(),
            null,
            "2026-12-10T00:00:00.0000000+00:00");

    [Fact]
    public async Task P03_2_真SQLite写入后能按流程号读回且步骤顺序不变()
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
            var loaded = await new SqliteFlowAuditStore(connections).LoadAsync(FlowId, default);

            Assert.NotNull(loaded);
            Assert.Equal(FlowStates.Failed, loaded!.State);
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

            // 人批准后按同一句话重跑：第 0 步回放成 succeeded，第 1 步被对方拒绝。
            await store.SaveAsync(Record(
                FlowStates.Failed,
                (0, "odoo.hr.department.create", "req-0", ActionStatuses.Succeeded, "12"),
                (1, "dolibarr.supplierorder.create", "req-1", ActionStatuses.Failed, null)), default);

            var loaded = await store.LoadAsync(FlowId, default);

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

            var loaded = await store.LoadAsync(FlowId, default);
            Assert.NotNull(loaded);
            Assert.Single(loaded!.Steps);

            using var connection = connections.Create();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM action_flow_steps WHERE flow_id = @f";
            command.Parameters.AddWithValue("@f", FlowId);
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
                Assert.Equal(FlowId, found!.FlowId);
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

            Assert.True(await store.RecordSettlementAsync(FlowId, "compensate", default));
            // 第二次不覆盖：收场决定一旦落定，不能因为重复点击改口。
            Assert.False(await store.RecordSettlementAsync(FlowId, "hold", default));

            var loaded = await store.LoadAsync(FlowId, default);
            Assert.Equal("compensate", loaded!.SettlementDecision);
            Assert.Equal(FlowStates.Failed, loaded.State);

            Assert.False(await store.RecordSettlementAsync("no-such-flow", "hold", default));
        }
        finally { cleanup(); }
    }
}
