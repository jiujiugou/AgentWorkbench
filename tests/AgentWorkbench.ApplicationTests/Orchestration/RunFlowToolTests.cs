using AgentWorkbench.ActionGateway;
using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.ApplicationTests.Support;
using AgentWorkbench.TestKit;
using AgentWorkbench.Gitea;
using AgentWorkbench.Persistence;
using AgentWorkbench.Persistence.ActionStore;
using AgentWorkbench.Ports;
using AgentWorkbench.Webapi.Action;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using Xunit;

namespace AgentWorkbench.ApplicationTests.Orchestration;

/// <summary>
/// 编排宿主接入的验收：工具把编排器接进 run，而模型只能按名字选预定义流程。
/// <para>
/// 这里用 StubGiteaTransport——验的是「接入形状」（流程名可选、顺序不可改、每步走动作闸），
/// 真 HTTP 链路由 GiteaLiveOrchestrationTests 单独验。两者不互相替代。
/// </para>
/// </summary>
public sealed class RunFlowToolTests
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

    private static (IDbConnectionFactory, Action) NewDatabase()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aw-flowtool-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return (new FileConnections(Path.Combine(dir, "actions.db")),
            () => { try { Directory.Delete(dir, recursive: true); } catch { } });
    }

    private static (RunFlowTool Tool, ActionRunService Admin) Build(FileConnections connections)
    {
        var options = new GiteaOptions("https://gitea.example", "t", "owner", "repo");
        var set = new GiteaActionSet(options, new StubGiteaTransport
        {
            DefaultResponse = new GiteaResponse(200, GiteaTestData.RepoBody),
        });
        var trace = new SqliteTraceStore(connections);
        var service = new ActionRunService(set, trace, new SqliteActionRunStore(connections), trace);
        var orchestrator = new ActionOrchestrator(service);
        var catalog = new FlowCatalog(set, "owner", "repo");
        var tool = new RunFlowTool(orchestrator, catalog,
            new FixedSubject("wang"), new FixedOrigin("conv-1", "msg-1"));
        return (tool, service);
    }

    [Fact]
    public async Task 选预定义流程_两步按目录顺序执行并走到终态()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var (tool, _) = Build((FileConnections)connections);
            var reply = JsonDocument.Parse(await tool.RunAsync("gitea.repo.read"));
            var root = reply.RootElement;

            Assert.Equal("completed", root.GetProperty("state").GetString());
            Assert.Equal("gitea.repo.read", root.GetProperty("flowId").GetString());
            var steps = root.GetProperty("steps");
            Assert.Equal(2, steps.GetArrayLength());
            Assert.All(steps.EnumerateArray(), s =>
                Assert.Equal(ActionStatuses.Succeeded, s.GetProperty("Status").GetString()));
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task 未知流程名被拒_零外部调用()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var (tool, _) = Build((FileConnections)connections);
            var reply = JsonDocument.Parse(await tool.RunAsync("model.invented.flow"));
            Assert.Equal("rejected", reply.RootElement.GetProperty("state").GetString());
            Assert.Equal("flow_not_found", reply.RootElement.GetProperty("code").GetString());
            Assert.Equal(0, reply.RootElement.GetProperty("steps").GetArrayLength());
        }
        finally { cleanup(); }
    }

    /// <summary>
    /// P16 宿主入口：链实例号从（会话号 + 输入号 + 流程名）派生。
    /// 同一句话重放落同一条链（一行）；换一个输入号是另一次运行（第二行），不覆盖第一条。
    /// 负控：把 DeriveFlowChainId 改成返回 flowId 常量 → 第二次运行覆盖第一次，List 只有 1 行，本条红。
    /// </summary>
    [Fact]
    public async Task 同一次输入重放同一条链_新输入号落另一条链()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var options = new GiteaOptions("https://gitea.example", "t", "owner", "repo");
            var set = new GiteaActionSet(options, new StubGiteaTransport
            {
                DefaultResponse = new GiteaResponse(200, GiteaTestData.RepoBody),
            });
            var trace = new SqliteTraceStore(connections);
            var service = new ActionRunService(set, trace, new SqliteActionRunStore(connections), trace);
            var audit = new SqliteFlowAuditStore(connections);
            var orchestrator = new ActionOrchestrator(service, audit);
            var catalog = new FlowCatalog(set, "owner", "repo");

            var firstInput = new RunFlowTool(orchestrator, catalog,
                new FixedSubject("wang"), new FixedOrigin("conv-1", "msg-1"));
            var secondInput = new RunFlowTool(orchestrator, catalog,
                new FixedSubject("wang"), new FixedOrigin("conv-1", "msg-2"));

            await firstInput.RunAsync("gitea.repo.read");
            await firstInput.RunAsync("gitea.repo.read"); // 同一次输入重放：仍是同一条链
            var afterReplay = await audit.ListAsync(default);
            Assert.Single(afterReplay);

            await secondInput.RunAsync("gitea.repo.read"); // 另一次输入：另一条链
            var rows = await audit.ListAsync(default);
            Assert.Equal(2, rows.Count);
            Assert.All(rows, r => Assert.Equal("gitea.repo.read", r.FlowId));
            Assert.Equal(2, rows.Select(r => r.ChainId).Distinct().Count());
        }
        finally { cleanup(); }
    }

    /// <summary>
    /// P17 新输入号规则：同主体 + 同流程 + 同首步参数已有一条未完成链（挂起等审批）时，
    /// 用户另发「继续」带来的新 clientMessageId 不能新建第二条链、不能从第一步重来。
    /// 同一次输入重放（同 chainId）仍放行；不同主体互不影响。
    /// 负控：删掉 FindUnfinishedDuplicateAsync 的拒绝 → 第二次会建出第二条链，本条红。
    /// </summary>
    [Fact]
    public async Task P17_新输入号遇到未完成同流程链_拒绝并给出可读原因()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var set = new TestActionSet();
            var trace = new SqliteTraceStore(connections);
            var service = new ActionRunService(set, trace, new SqliteActionRunStore(connections), trace);
            var audit = new SqliteFlowAuditStore(connections);
            var orchestrator = new ActionOrchestrator(service, audit);
            using var args = JsonDocument.Parse("""{"n":1}""");
            var flow = new ActionFlow("flow-guard", [
                new FlowStep("test.submit", _ => args.RootElement.Clone()),
            ]);
            var catalog = new FixedCatalog(flow);

            var first = new RunFlowTool(orchestrator, catalog,
                new FixedSubject("wang"), new FixedOrigin("conv-1", "msg-1"), audit);
            var replay = new RunFlowTool(orchestrator, catalog,
                new FixedSubject("wang"), new FixedOrigin("conv-1", "msg-1"), audit);
            var second = new RunFlowTool(orchestrator, catalog,
                new FixedSubject("wang"), new FixedOrigin("conv-1", "msg-2"), audit);
            var other = new RunFlowTool(orchestrator, catalog,
                new FixedSubject("li"), new FixedOrigin("conv-2", "msg-3"), audit);

            var r1 = JsonDocument.Parse(await first.RunAsync("flow-guard")).RootElement;
            Assert.Equal("suspended", r1.GetProperty("state").GetString());
            Assert.Single(await audit.ListAsync(default));

            // 同一次输入重放：同一 chainId，幂等回放，不新建第二条链。
            var same = JsonDocument.Parse(await replay.RunAsync("flow-guard")).RootElement;
            Assert.Equal("suspended", same.GetProperty("state").GetString());
            Assert.Single(await audit.ListAsync(default));

            // 新输入号（用户打字「继续」）：拒绝并给出可读原因，不新建链、零执行。
            var r2 = JsonDocument.Parse(await second.RunAsync("flow-guard")).RootElement;
            Assert.Equal("rejected", r2.GetProperty("state").GetString());
            Assert.Equal(RunFlowTool.FlowInProgressCode, r2.GetProperty("code").GetString());
            Assert.Contains("已有未完成", r2.GetProperty("message").GetString());
            Assert.Single(await audit.ListAsync(default));
            Assert.Equal(0, set.ExecutorStub.WriteCallCount);

            // 不同主体：不是同一次意图归属，允许自己的链。
            var r3 = JsonDocument.Parse(await other.RunAsync("flow-guard")).RootElement;
            Assert.Equal("suspended", r3.GetProperty("state").GetString());
            Assert.Equal(2, (await audit.ListAsync(default)).Count);
        }
        finally { cleanup(); }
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

    [Fact]
    public void 流程目录只暴露预定义流程_且步数固定()
    {
        var options = new GiteaOptions("https://gitea.example", "t", "owner", "repo");
        var set = new GiteaActionSet(options, new StubGiteaTransport());
        var catalog = new FlowCatalog(set, "owner", "repo");

        var flows = catalog.List();
        Assert.Contains(flows, f => f.FlowId == "gitea.repo.read" && f.StepCount == 2);
        Assert.DoesNotContain(flows, f => f.FlowId.Contains("invented", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 身份取不到时拒绝_不发起任何步骤()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var options = new GiteaOptions("https://gitea.example", "t", "owner", "repo");
            var set = new GiteaActionSet(options, new StubGiteaTransport());
            var trace = new SqliteTraceStore(connections);
            var service = new ActionRunService(set, trace, new SqliteActionRunStore(connections), trace);
            var tool = new RunFlowTool(new ActionOrchestrator(service),
                new FlowCatalog(set, "owner", "repo"),
                new FixedSubject(null), new FixedOrigin("conv-1", "msg-1"));

            var reply = JsonDocument.Parse(await tool.RunAsync("gitea.repo.read"));
            Assert.Equal("rejected", reply.RootElement.GetProperty("state").GetString());
            Assert.Equal("subject_unavailable", reply.RootElement.GetProperty("code").GetString());
        }
        finally { cleanup(); }
    }

    private sealed class FixedSubject(string? name) : IActionSubjectProvider
    {
        public string? CurrentSubject => name;
    }

    private sealed class FixedOrigin(string? conversation, string? message) : IActionOriginProvider
    {
        public string? ConversationId => conversation;
        public string? ClientMessageId => message;
    }
}
