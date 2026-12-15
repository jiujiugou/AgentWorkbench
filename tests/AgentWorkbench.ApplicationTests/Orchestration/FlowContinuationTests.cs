using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.Persistence;
using AgentWorkbench.Persistence.ActionStore;
using AgentWorkbench.Ports;
using AgentWorkbench.TestKit;
using AgentWorkbench.Tools.Builtin;
using AgentWorkbench.Webapi.Action;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentWorkbench.ApplicationTests.Orchestration;

/// <summary>
/// P17 确定性续跑判据（真 SQLite 存储 + 真编排 + 真动作闸 + 真续跑服务）。
/// 审批后由服务端按链级记录里的同一组（主体, 会话号, 输入号）重建请求号并驱动下一步，
/// 不经过模型、不经过自然语言；已成功步骤靠动作闸按同请求号幂等回放。
/// </summary>
public sealed class FlowContinuationTests
{
    private sealed class FileConnections : IDbConnectionFactory
    {
        private readonly string _connectionString;

        public FileConnections(string path)
        {
            _connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path, Cache = SqliteCacheMode.Shared, DefaultTimeout = 30,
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
        var dir = Path.Combine(Path.GetTempPath(), "aw-cont-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return (new FileConnections(Path.Combine(dir, "actions.db")),
            () => { try { Directory.Delete(dir, recursive: true); } catch { } });
    }

    private sealed class FixedCatalog(ActionFlow flow) : IFlowCatalog
    {
        public IReadOnlyList<FlowDescriptor> List() => [new(flow.FlowId, "test", flow.Steps.Count)];

        public bool TryGet(string flowId, out ActionFlow found)
        {
            if (string.Equals(flowId, flow.FlowId, StringComparison.Ordinal))
            {
                found = flow;
                return true;
            }
            found = null!;
            return false;
        }
    }

    private static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    /// <summary>与 RunFlowTool / FlowContinuationService 同一套逐步请求号派生规则。</summary>
    private static string StepId(string conversation, string message, string flowId, int index)
        => ActionRequestId.Derive(
            conversation, message, "flow:" + flowId,
            JsonSerializer.SerializeToElement(new { flow = flowId, step = index }));

    private static ActionFlow TwoStepFlow() => new("flow-cont", [
        new FlowStep("test.submit", _ => Json("""{"n":1}""")),
        new FlowStep("test.submit", _ => Json("""{"n":2}""")),
    ]);

    [Fact]
    public async Task P17_C1_批准一步后自动推进到下一步_请求号仍由同一组输入派生()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var set = new TestActionSet();
            var trace = new SqliteTraceStore(connections);
            var service = new ActionRunService(set, trace, new SqliteActionRunStore(connections), trace);
            var audit = new SqliteFlowAuditStore(connections);
            var orchestrator = new ActionOrchestrator(service, audit);
            var flow = TwoStepFlow();
            var continuation = new FlowContinuationService(audit, new FixedCatalog(flow), orchestrator);

            const string chainId = "chain-cont-1";
            var first = await orchestrator.SubmitAsync(
                flow, "wang", chainId,
                i => StepId("conv-1", "msg-1", flow.FlowId, i), default,
                "conv-1", "msg-1");

            Assert.Equal(FlowStates.Suspended, first.State);
            Assert.Equal(StepId("conv-1", "msg-1", flow.FlowId, 0), first.Stopped!.Result.RequestId);
            Assert.Equal(0, set.ExecutorStub.WriteCallCount);

            // 批准第 0 步（控制器侧触发同一动作；这里直接调服务模拟已批准）。
            var approved0 = await service.ApproveAsync(first.Stopped.Result.RequestId, "王工", default);
            Assert.NotNull(approved0);
            Assert.Equal(ActionStatuses.Succeeded, approved0!.Status);
            Assert.Equal(1, set.ExecutorStub.WriteCallCount);

            // 服务端确定性续跑：不经模型/自然语言，自动推进到第 1 步并挂起等下一次审批。
            var next = await continuation.ContinueAsync(first.Stopped.Result.RequestId, default);
            Assert.NotNull(next);
            Assert.Equal(FlowStates.Suspended, next!.State);
            Assert.Single(next.Completed);
            Assert.Equal(ActionSuccessCodes.ReplayedFromIdempotency, next.Completed[0].Result.Code);
            Assert.Equal(StepId("conv-1", "msg-1", flow.FlowId, 1), next.Stopped!.Result.RequestId);
            Assert.Equal(ActionStatuses.Pending, next.Stopped.Result.Status);

            // 第 0 步没有再次外呼；第 1 步待审也没外呼。
            Assert.Equal(1, set.ExecutorStub.WriteCallCount);

            var afterFirst = await audit.LoadAsync(chainId, default);
            Assert.NotNull(afterFirst);
            Assert.Equal(FlowStates.Suspended, afterFirst!.State);
            Assert.Equal(2, afterFirst.Steps.Count);
            Assert.Equal(ActionStatuses.Succeeded, afterFirst.Steps[0].Status);
            Assert.Equal(ActionStatuses.Pending, afterFirst.Steps[1].Status);
            Assert.Equal("wang", afterFirst.Subject);
            Assert.Equal("conv-1", afterFirst.ConversationId);
            Assert.Equal("msg-1", afterFirst.ClientMessageId);

            // 再批准第 1 步 → 自动续跑走到终态。
            var approved1 = await service.ApproveAsync(next.Stopped.Result.RequestId, "王工", default);
            Assert.NotNull(approved1);
            Assert.Equal(ActionStatuses.Succeeded, approved1!.Status);
            var done = await continuation.ContinueAsync(next.Stopped.Result.RequestId, default);
            Assert.NotNull(done);
            Assert.Equal(FlowStates.Completed, done!.State);
            Assert.Equal(2, done.Completed.Count);
            Assert.Equal(2, set.ExecutorStub.WriteCallCount);

            var finalRecord = await audit.LoadAsync(chainId, default);
            Assert.Equal(FlowStates.Completed, finalRecord!.State);
            Assert.All(finalRecord.Steps, s => Assert.Equal(ActionStatuses.Succeeded, s.Status));
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task P17_C2_拒绝待审步骤后链归failed而不是永远悬着()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var set = new TestActionSet();
            var trace = new SqliteTraceStore(connections);
            var service = new ActionRunService(set, trace, new SqliteActionRunStore(connections), trace);
            var audit = new SqliteFlowAuditStore(connections);
            var orchestrator = new ActionOrchestrator(service, audit);
            var flow = TwoStepFlow();
            var continuation = new FlowContinuationService(audit, new FixedCatalog(flow), orchestrator);

            const string chainId = "chain-cont-2";
            var first = await orchestrator.SubmitAsync(
                flow, "wang", chainId,
                i => StepId("conv-1", "msg-2", flow.FlowId, i), default,
                "conv-1", "msg-2");
            Assert.Equal(FlowStates.Suspended, first.State);

            var rejected = await service.RejectAsync(first.Stopped!.Result.RequestId, "不同意", default);
            Assert.NotNull(rejected);
            Assert.Equal(ActionStatuses.Rejected, rejected!.Status);

            var after = await continuation.ContinueAsync(first.Stopped.Result.RequestId, default);
            Assert.NotNull(after);
            Assert.Equal(FlowStates.Failed, after!.State);
            Assert.Equal(0, set.ExecutorStub.WriteCallCount);

            var record = await audit.LoadAsync(chainId, default);
            Assert.Equal(FlowStates.Failed, record!.State);
            Assert.Equal(ActionStatuses.Rejected, record.Steps[0].Status);
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task P17_C3_旧记录缺来源键时不猜不换号_不续跑()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var set = new TestActionSet();
            var trace = new SqliteTraceStore(connections);
            var service = new ActionRunService(set, trace, new SqliteActionRunStore(connections), trace);
            var audit = new SqliteFlowAuditStore(connections);
            var orchestrator = new ActionOrchestrator(service, audit);
            var flow = TwoStepFlow();
            var continuation = new FlowContinuationService(audit, new FixedCatalog(flow), orchestrator);

            await audit.SaveAsync(new FlowAuditRecord(
                "chain-legacy", flow.FlowId, FlowStates.Suspended,
                [new FlowAuditStep(0, "test.submit", "legacy-req-0", ActionStatuses.Pending, null, "{}")],
                null, "2026-12-15T00:00:00Z"), default);

            var result = await continuation.ContinueAsync("legacy-req-0", default);

            Assert.Null(result);
            Assert.Equal(0, set.ExecutorStub.WriteCallCount);
            var record = await audit.LoadAsync("chain-legacy", default);
            Assert.Equal(FlowStates.Suspended, record!.State);
        }
        finally { cleanup(); }
    }
}
