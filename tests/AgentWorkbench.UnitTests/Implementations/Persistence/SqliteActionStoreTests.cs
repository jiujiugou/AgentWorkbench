using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Persistence;
using AgentWorkbench.Persistence.ActionStore;
using AgentWorkbench.Ports;
using Microsoft.Data.Sqlite;
using Xunit;
using AgentWorkbench.TestKit;

namespace AgentWorkbench.UnitTests.Implementations.Persistence;

/// <summary>
/// 落库后的验收：重启不丢、并发唯一、fail-closed 不变。
/// 每个用例用独立临时库，互不干扰；新实例指向同一文件即模拟「进程重启」。
/// </summary>
public sealed class SqliteActionStoreTests
{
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
        var dir = Path.Combine(Path.GetTempPath(), "aw-action-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var connections = new FileConnections(Path.Combine(dir, "actions.db"));
        return (connections, () =>
        {
            try { Directory.Delete(dir, recursive: true); }
            catch { /* 临时目录清理失败不影响结论 */ }
        });
    }

    private static ActionRunService Service(
        IActionSet set, IDbConnectionFactory connections, out SqliteTraceStore trace)
    {
        trace = new SqliteTraceStore(connections);
        return new ActionRunService(set, trace, new SqliteActionRunStore(connections), trace);
    }

    [Fact]
    public async Task S1_重启后终态与审计轨迹仍在()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var set = new TestActionSet();
            var service = Service(set, connections, out _);
            var result = await service.RunAsync(TestRequests.Create(requestId: "restart-1"), CancellationToken.None);
            Assert.Equal(ActionStatuses.Succeeded, result.Status);

            // 全新实例 = 进程重启，进程内什么都没有。
            var reloadedStore = new SqliteActionRunStore(connections);
            var reloadedTrace = new SqliteTraceStore(connections);
            var reloaded = await reloadedStore.LoadResultAsync("restart-1", CancellationToken.None);
            Assert.NotNull(reloaded);
            Assert.Equal(ActionStatuses.Succeeded, reloaded!.Status);
            Assert.Equal("EXT-0001", reloaded.ExternalId);

            var trail = await reloadedTrace.AuditTrailAsync("restart-1", CancellationToken.None);
            Assert.NotEmpty(trail);
            Assert.Contains(trail, e => e.Stage == AuditStages.Execute);
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task S2_并发同请求号只有一次领取成功()
    {
        // 负控：把 INSERT OR IGNORE 换成「先查再插」→ 高并发下本条会红；
        //       把领取与留痕拆回两个事务 → 「executing 记录只有一条」的断言会红。
        var (connections, cleanup) = NewDatabase();
        try
        {
            var store = new SqliteActionRunStore(connections);
            var claims = await Task.WhenAll(Enumerable.Range(0, 8)
                .Select(i => store
                    .TryBeginExecutionAsync("same-id", null, $"{{\"n\":{i}}}", CancellationToken.None)
                    .AsTask()));
            Assert.Equal(1, claims.Count(claimed => claimed));

            // 领取成功的那个必须同时留下现场，且只留一条——这是「同生共死」的一半。
            var executing = await store.ListCheckpointsAsync(ActionRunStates.Executing, CancellationToken.None);
            var only = Assert.Single(executing);
            Assert.Equal("same-id", only.RequestId);
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task S9_写现场失败时领取一并回滚()
    {
        // 这条守的是「领取 + 留痕同一个事务」。分开写就会留下「已领取、无现场」：
        // 去重表挡住重发（不会重复下单），但没人能查清这一单成没成，扫尾也扫不到。
        //
        // 负控：把 TryBeginExecutionAsync 拆回「先插幂等行、再单独插 checkpoint」→
        //       下面的「幂等行必须为 0」变红，同一个请求号永久卡在已领取无终态。
        var (connections, cleanup) = NewDatabase();
        try
        {
            var store = new SqliteActionRunStore(connections);

            // 造「第二条语句必然失败」的现场：把 checkpoint 表拿掉，只留幂等表。
            using (var connection = connections.Create())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "DROP TABLE action_checkpoints";
                command.ExecuteNonQuery();
            }

            await Assert.ThrowsAnyAsync<Exception>(() => store
                .TryBeginExecutionAsync("atomic-1", null, "{}", CancellationToken.None).AsTask());

            using (var connection = connections.Create())
            using (var command = connection.CreateCommand())
            {
                command.CommandText =
                    "SELECT COUNT(*) FROM action_idempotency WHERE request_id = 'atomic-1'";
                Assert.Equal(0L, Convert.ToInt64(command.ExecuteScalar()));
            }

            // 现场恢复后同一个请求号仍能正常领取：回滚没有把它烧成永久不可用。
            _ = new SqliteActionRunStore(connections); // 构造时 Ensure 重建被删的表
            Assert.True(await store.TryBeginExecutionAsync("atomic-1", null, "{}", CancellationToken.None));
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task S10_重复领取不改动已有现场()
    {
        // 后来者被去重表挡住时，绝不能顺手把 executing 记录覆盖掉——
        // 那条记录是扫尾查证的唯一线索，覆盖了就等于拿别人的参数去查这一单。
        //
        // 负控：在 inserted == 0 的分支里加一句写 checkpoint → 本条「现场仍是第一次的参数」变红。
        var (connections, cleanup) = NewDatabase();
        try
        {
            var store = new SqliteActionRunStore(connections);
            Assert.True(await store.TryBeginExecutionAsync(
                "dup-1", null, "{\"first\":1}", CancellationToken.None));
            Assert.False(await store.TryBeginExecutionAsync(
                "dup-1", null, "{\"second\":2}", CancellationToken.None));

            var executing = await store.ListCheckpointsAsync(ActionRunStates.Executing, CancellationToken.None);
            var only = Assert.Single(executing);
            Assert.Equal("{\"first\":1}", only.ProgressBlob);
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task S3_第二次同请求号回放且执行体只跑一次()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var set = new TestActionSet();
            var service = Service(set, connections, out _);
            var first = await service.RunAsync(TestRequests.Create("idem-1"), CancellationToken.None);
            var second = await service.RunAsync(TestRequests.Create("idem-1"), CancellationToken.None);

            Assert.Equal(ActionStatuses.Succeeded, first.Status);
            Assert.Equal(ActionSuccessCodes.ReplayedFromIdempotency, second.Code);
            Assert.Equal(1, set.ExecutorStub.WriteCallCount);
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task S4_轨迹写不进去时网关拒绝且零外部调用()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var set = new TestActionSet();
            var trace = new SqliteTraceStore(connections) { Available = false };
            var service = new ActionRunService(set, trace, new SqliteActionRunStore(connections), trace);

            var result = await service.RunAsync(TestRequests.Create("audit-fail"), CancellationToken.None);

            Assert.Equal(ActionStatuses.Rejected, result.Status);
            Assert.Equal(ActionRejectionCodes.AuditWriteFailed, result.Code);
            Assert.Equal(0, set.ExecutorStub.CallCount);
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task S5_挂起的待审请求跨重启仍能恢复执行()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var set = new TestActionSet();
            var first = Service(set, connections, out _);
            var pending = await first.SubmitDeferredAsync(
                TestRequests.Create("pending-1"), CancellationToken.None);
            Assert.Equal(ActionStatuses.Pending, pending.Status);
            Assert.Equal(0, set.ExecutorStub.CallCount);

            var afterRestart = Service(set, connections, out _);
            var approved = await afterRestart.ApproveAsync("pending-1", "owner-wang", CancellationToken.None);
            Assert.NotNull(approved);
            Assert.Equal(ActionStatuses.Succeeded, approved!.Status);
            Assert.Equal(1, set.ExecutorStub.WriteCallCount);
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task S6_并发提交同一请求号只产生一次外部副作用()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var set = new TestActionSet();
            var service = Service(set, connections, out _);
            await Task.WhenAll(Enumerable.Range(0, 4)
                .Select(_ => service.RunAsync(TestRequests.Create("race-1"), CancellationToken.None).AsTask()));

            Assert.Equal(1, set.ExecutorStub.WriteCallCount);
            // 其余并发拿到的是已落库的既有终态（当前语义不额外打 replayed 标记），
            // 关键是「只有一次外部副作用」。再用全新实例确认去重记录确实落了库、不是进程内状态。
            var afterRestart = new SqliteActionRunStore(connections);
            Assert.False(await afterRestart.TryBeginExecutionAsync(
                "race-1", null, "{}", CancellationToken.None));
        }
        finally { cleanup(); }
    }

    /// <summary>
    /// S7：批准与拒绝都必须让这一单离开待办队列。
    ///
    /// <para>
    /// 负控：把 <c>ResumeAsync</c> 改回「只读不删」→ 本用例红（待办里还能查到）。
    /// 它挡的是审批页的幽灵待办：已办完的单一直挂在列表上，用户看到「我明明批过了，它还在」。
    /// 重复点批准虽然会被幂等回放挡住、不会重复下单，但那不该被拿来当队列行为正确。
    /// </para>
    /// <para>
    /// 后半段验的是「收口后再批不得第二次执行」：待办已被取走，<c>ApproveAsync</c> 必须回 null（not_pending），
    /// 而不是再走一遍执行体。
    /// </para>
    /// </summary>
    [Fact]
    public async Task S7_批准与拒绝后都离开待办队列()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var set = new TestActionSet();
            var service = Service(set, connections, out _);
            var store = new SqliteActionRunStore(connections);

            await service.SubmitDeferredAsync(TestRequests.Create("done-1"), CancellationToken.None);
            await service.SubmitDeferredAsync(TestRequests.Create("done-2"), CancellationToken.None);
            var before = await store.ListCheckpointsAsync(ActionRunStates.PendingApproval, CancellationToken.None);
            Assert.Equal(2, before.Count);

            await service.ApproveAsync("done-1", "owner-wang", CancellationToken.None);
            await service.RejectAsync("done-2", "不需要了", CancellationToken.None);

            var after = await store.ListCheckpointsAsync(ActionRunStates.PendingApproval, CancellationToken.None);
            Assert.Empty(after);

            // 收口后再批：待办已取走 → not_pending，执行体不得再跑一次。
            Assert.Null(await service.ApproveAsync("done-1", "owner-wang", CancellationToken.None));
            Assert.Equal(1, set.ExecutorStub.WriteCallCount);
        }
        finally { cleanup(); }
    }

    /// <summary>
    /// S11：执行后审计失败的结果，落库时自己声明「证据缺一段」。
    ///
    /// <para>
    /// 负控：把 INSERT 的 <c>audit_complete</c> 写死 1 → 本条红。它挡的是「审计没写进去、
    /// 结果看起来却一切正常」——那种情况下事后只能靠猜。
    /// </para>
    /// </summary>
    [Fact]
    public async Task S11_审计完整性标记随结果落库()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var store = new SqliteActionRunStore(connections);
            var result = new ActionResult(
                "audit-1", ActionStatuses.Succeeded, ActionSuccessCodes.Completed, "EXT-1", null,
                ActionResults.Empty);

            await store.SaveResultAsync(result, CancellationToken.None, auditComplete: false);
            await store.SaveResultAsync(result with { RequestId = "audit-2" }, CancellationToken.None);

            using var connection = connections.Create();
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT request_id, audit_complete FROM action_results ORDER BY request_id";
            using var reader = command.ExecuteReader();

            Assert.True(reader.Read());
            Assert.Equal("audit-1", reader.GetString(0));
            Assert.Equal(0L, reader.GetInt64(1));

            Assert.True(reader.Read());
            Assert.Equal("audit-2", reader.GetString(0));
            Assert.Equal(1L, reader.GetInt64(1));
        }
        finally { cleanup(); }
    }

    /// <summary>
    /// P05-1b：前像与结局同一行落库，重启后读得回。
    ///
    /// <para>
    /// 为什么单独立一条：<see cref="BeforeImageTests"/> 走内存库，验的是「有没有读」；
    /// 这里验的是「有没有存下来」——SQL 列漏了、UPSERT 没带这一列，前者全绿而这条红。
    /// 负控：把 <c>SaveResultAsync</c> 的 before_image 列去掉 → 读回 null，本条红。
    /// </para>
    /// </summary>
    [Fact]
    public async Task P05_1b_前像随结果落库_重启后仍读得回()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var before = JsonSerializer.SerializeToElement(new { status = "0", total_ttc = 100 });
            var result = new ActionResult(
                "before-1", ActionStatuses.Succeeded, ActionSuccessCodes.Completed, "PO-1", null,
                ActionResults.Empty, before);

            await new SqliteActionRunStore(connections).SaveResultAsync(result, CancellationToken.None);

            // 新实例指向同一个文件：这就是「进程重启」。
            var loaded = await new SqliteActionRunStore(connections)
                .LoadResultAsync("before-1", CancellationToken.None);

            Assert.NotNull(loaded);
            Assert.NotNull(loaded!.BeforeImage);
            Assert.Equal("0", loaded.BeforeImage!.Value.GetProperty("status").GetString());
            Assert.Equal(100, loaded.BeforeImage!.Value.GetProperty("total_ttc").GetInt32());
        }
        finally { cleanup(); }
    }

    /// <summary>
    /// S12：旧库补列——历史行必须被赋予「当时确实写全了」的语义，而不是默认 0。
    ///
    /// <para>
    /// 负控：把补列的默认值去掉（<c>INTEGER NULL</c>）→ 老行读成 NULL，视图会把历史单全标成「不完整」，本条红。
    /// </para>
    /// </summary>
    [Fact]
    public void S12_旧表补列后历史行按完整处理()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            // 造一张没有 audit_complete 的旧表，模拟升级前的库。
            // 先建出全套表（NewDatabase 只给连接，建表发生在存储构造时），再把它换成旧形状。
            ActionStoreSchema.Ensure(connections);
            Exec(connections,
                "DROP TABLE action_results; " +
                "CREATE TABLE action_results (" +
                " request_id TEXT PRIMARY KEY NOT NULL, status TEXT NOT NULL, code TEXT NOT NULL," +
                " external_id TEXT NULL, error_code TEXT NULL, data_json TEXT NOT NULL); " +
                "INSERT INTO action_results(request_id, status, code, data_json)" +
                " VALUES('legacy-1', 'succeeded', 'completed', '{}')");

            ActionStoreSchema.Ensure(connections);

            using var connection = connections.Create();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT audit_complete FROM action_results WHERE request_id = 'legacy-1'";
            Assert.Equal(1L, Convert.ToInt64(command.ExecuteScalar()));
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task 列表视图从落库轨迹带出发起人_不被审批人顶替()
    {
        // 负控：把 SqliteTraceStore.RecentAsync 聚合投影里的
        //       Subject = g.Max(x => x.Subject) 改成 null → 下面两条断言红。
        // 真库路径：subject 写进 action_trace.subject 后必须能从列表读口取回；
        // 第二单的审批人故意与发起人不同名，杀掉「拿 approver 顶替 subject」的突变。
        var (connections, cleanup) = NewDatabase();
        try
        {
            var trace = new SqliteTraceStore(connections);
            var at = new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);
            await trace.WriteAsync(new TraceEvent(
                "r-subject", "wang", "schema", "allow", "test.submit", "{}",
                null, "stub", null, null, at), CancellationToken.None);
            await trace.WriteAsync(new TraceEvent(
                "r-approver", "li", "approval", "allow", "test.submit", "{}",
                "车间主任·李", "stub", null, null, at.AddMinutes(1)), CancellationToken.None);

            var rows = await trace.RecentAsync(10, CancellationToken.None);
            var byId = rows.ToDictionary(r => r.RequestId);

            Assert.Equal("wang", byId["r-subject"].Subject);
            Assert.Equal("li", byId["r-approver"].Subject);
        }
        finally { cleanup(); }
    }

    private static void Exec(IDbConnectionFactory connections, string sql)
    {
        using var connection = connections.Create();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
