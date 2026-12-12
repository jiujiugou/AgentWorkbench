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
