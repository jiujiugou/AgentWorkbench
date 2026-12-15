using AgentWorkbench.ActionGateway;
using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.Persistence;
using AgentWorkbench.Persistence.ActionStore;
using AgentWorkbench.Ports;
using AgentWorkbench.Procurement;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using Xunit;

namespace AgentWorkbench.UnitTests.Implementations.Persistence;

/// <summary>
/// 动作编排的跨进程恢复端到端：四环采购流程在挂起后，进程重启、批准、再重启、恢复走到终态。
/// <para>
/// 三层状态的归属在这里被明确区分：
/// - 底座的 checkpoint / 幂等终态 / 审计轨迹 → 落 SQLite，进程重启后从文件读回（我们这边的持久化）；
/// - 对方系统的单据状态 → 在 ledger 里。ledger 代表『对方系统』，它是外部的、本来就不随我们重启，
///   所以多个『进程』共享同一个 ledger 实例，而不是共享我们的 store。
/// 这正是定位：我们不存对方系统的状态，只存自己这边的执行进度与证据。
/// </para>
/// <para>
/// 落点在 ApplicationTests 而非 UnitTests：这里验的是跨部件交接（编排 × 动作闸 × SQLite），
/// 单测里已经验过编排自身的行为与域的语义，不重复。
/// </para>
/// </summary>
public sealed class OrchestrationRestartTests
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
        var dir = Path.Combine(Path.GetTempPath(), "aw-orch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var connections = new FileConnections(Path.Combine(dir, "actions.db"));
        return (connections, () =>
        {
            try { Directory.Delete(dir, recursive: true); }
            catch { /* 临时目录清理失败不影响结论 */ }
        });
    }

    /// <summary>模拟一个全新进程：全新的 store / trace / service / orchestrator，只有 DB 文件与 ledger 共享。</summary>
    private static (ActionOrchestrator, ActionRunService) NewProcess(IDbConnectionFactory connections, IActionSet set)
    {
        var trace = new SqliteTraceStore(connections);
        var service = new ActionRunService(set, trace, new SqliteActionRunStore(connections), trace);
        return (new ActionOrchestrator(service), service);
    }

    private static ActionFlow FourStepFlow() => new("flow-restart", [
        new FlowStep(ProcurementActionSpecs.DraftKey,
            _ => Json("""{"vendor":"ACME","amount":500,"category":"office"}""")),
        new FlowStep(ProcurementActionSpecs.SubmitKey, _ =>
            Json("""{"draft_id":"d1","amount":500}""")),
        new FlowStep(ProcurementActionSpecs.ReceiveKey, h =>
            Json($$"""{"po_no":"{{h.ExternalId}}","quantity":2}""")),
        new FlowStep(ProcurementActionSpecs.ReconcileKey, h =>
            Json($$"""{"po_no":"{{ReadPo(h)}}","receipt_no":"{{h.ExternalId}}"}""")),
    ]);

    private static string ReadPo(Handoff h) =>
        h.Data.ValueKind == JsonValueKind.Object && h.Data.TryGetProperty("po_no", out var n)
            ? n.GetString() ?? string.Empty
            : string.Empty;

    private static System.Text.Json.JsonElement Json(string text)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task 四环流程跨三次进程重启仍能走到终态且只有一张采购单()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            // ledger = 对方系统：跨『进程』共享，不随我们的 store 重建。
            var set = new ProcurementActionSet();
            var flow = FourStepFlow();
            string Id(int i) => $"restart-flow-{i}";

            // 进程 1：跑到 po.submit 挂起。此时草稿与挂起记录都该落了库。
            var (orch1, _) = NewProcess(connections, set);
            var p1 = await orch1.SubmitAsync(flow, "wang", "chain-1", Id, CancellationToken.None);
            Assert.Equal(FlowStates.Suspended, p1.State);
            Assert.Equal(ProcurementActionSpecs.SubmitKey, p1.Stopped!.ActionKey);
            var submitId = p1.Stopped.Result.RequestId;

            // 进程 2：全新实例，从 SQLite 读回挂起记录并批准。
            var (_, admin2) = NewProcess(connections, set);
            var approved = await admin2.ApproveAsync(submitId, "mgr@purchasing", CancellationToken.None);
            Assert.NotNull(approved);
            Assert.Equal(ActionStatuses.Succeeded, approved!.Status);

            // 进程 3：全新实例，从头提交。草稿/提交靠落库的终态回放，收货首次跑，对账又挂起。
            var (orch3, _) = NewProcess(connections, set);
            var p3 = await orch3.SubmitAsync(flow, "wang", "chain-1", Id, CancellationToken.None);
            Assert.Equal(FlowStates.Suspended, p3.State);
            Assert.Equal(ProcurementActionSpecs.ReconcileKey, p3.Stopped!.ActionKey);
            Assert.Equal(1, set.Ledger.OrderCount);         // 采购单只有一张
            Assert.Equal(1, set.Ledger.ReceiveCallCount);   // 收货只跑一次

            // 进程 4：批准对账，再恢复走到终态。
            var (_, admin4) = NewProcess(connections, set);
            Assert.NotNull(await admin4.ApproveAsync(p3.Stopped.Result.RequestId, "fin@finance", CancellationToken.None));
            var (orch4, _) = NewProcess(connections, set);
            var final = await orch4.SubmitAsync(flow, "wang", "chain-1", Id, CancellationToken.None);

            Assert.Equal(FlowStates.Completed, final.State);
            Assert.Equal(4, final.Completed.Count);
            Assert.Equal(1, set.Ledger.OrderCount);
            Assert.Equal(1, set.Ledger.ReconcileCallCount);

            // 审计轨迹跨进程全程在库里，可按请求号反查——每一步都能回答五字段。
            var (_, adminCheck) = NewProcess(connections, set);
            foreach (var step in final.Completed)
            {
                var trail = await adminCheck.AuditTrailAsync(step.Result.RequestId, CancellationToken.None);
                Assert.NotEmpty(trail);
            }
        }
        finally { cleanup(); }
    }
}
