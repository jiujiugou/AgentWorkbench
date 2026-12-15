using AgentWorkbench.ActionGateway;
using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.Gitea;
using AgentWorkbench.Persistence;
using AgentWorkbench.Persistence.ActionStore;
using AgentWorkbench.Ports;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using Xunit;

namespace AgentWorkbench.ApplicationTests.Live;

/// <summary>
/// 动作编排对真实 Gitea 的验收。与假件测试的区别：这里的每一步都真的打到 gitea.com，
/// 外部单号与状态由对方系统产生，不由我们编造。
/// <para>
/// 凭据只从环境变量读，绝不写进代码或配置：AW_GITEA_RUN_LIVE=1 + AW_GITEA_TOKEN，
/// 另有可选的 AW_GITEA_OWNER / AW_GITEA_REPO。默认不开，缺开关时直接返回——
/// 这是「没跑」，不是「通过」；它不进默认验收口径，只有显式开启才算数。
/// </para>
/// <para>
/// 本文件只放只读链路（repo.query）。写链路（issue.create / issue.close 会真改远端数据）
/// 单独在 GiteaLiveWriteTests 里，需显式开关才跑。
/// </para>
/// </summary>
public sealed class GiteaLiveOrchestrationTests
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
        var dir = Path.Combine(Path.GetTempPath(), "aw-gitea-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var connections = new FileConnections(Path.Combine(dir, "actions.db"));
        return (connections, () =>
        {
            try { Directory.Delete(dir, recursive: true); }
            catch { /* 临时目录清理失败不影响结论 */ }
        });
    }

    private static (ActionOrchestrator, ActionRunService) NewProcess(IDbConnectionFactory connections, IActionSet set)
    {
        var trace = new SqliteTraceStore(connections);
        var service = new ActionRunService(set, trace, new SqliteActionRunStore(connections), trace);
        return (new ActionOrchestrator(service), service);
    }

    /// <summary>
    /// 真连测试需要显式开关：AW_GITEA_RUN_LIVE=1 且 AW_GITEA_TOKEN 非空。
    /// 没开时直接返回——这是「没跑」，不是「通过」，故测试名带 Live 标记且不进默认验收口径。
    /// 显式开启后若端点/凭据错，下面的断言会真失败，不会假绿。
    /// </summary>
    private static GiteaOptions? LiveOptions()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("AW_GITEA_RUN_LIVE"), "1", StringComparison.Ordinal))
            return null;
        var token = Environment.GetEnvironmentVariable("AW_GITEA_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
            return null;
        var owner = Environment.GetEnvironmentVariable("AW_GITEA_OWNER") ?? "jiujiugou";
        var repo = Environment.GetEnvironmentVariable("AW_GITEA_REPO") ?? "test";
        return new GiteaOptions("https://gitea.com", token, owner, repo, TimeoutSeconds: 15, AllowWrites: false);
    }

    private static System.Text.Json.JsonElement Json(string text)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task 真Gitea只读编排_两步仓库查询走到终态且每步都有审计()
    {
        var options = LiveOptions();
        if (options is null)
            return; // 没开显式开关：本次没跑，不是通过。测试名带 Live 标记，不计入默认验收口径。

        var (connections, cleanup) = NewDatabase();
        try
        {
            using var transport = new HttpGiteaTransport(options);
            var set = new GiteaActionSet(options, transport);

            // 两步只读查询。交接物为空是正常的（repo.query 不产生外部单号），
            // 这里验的是：编排能按定义把两条动作闸链串起来、顺序固定、终态归并正确。
            var flow = new ActionFlow("live-readonly", [
                new FlowStep(GiteaActionSpecs.RepoQueryKey, _ => Json("{}")),
                new FlowStep(GiteaActionSpecs.RepoQueryKey, _ => Json("{}")),
            ]);

            string Id(int i) => $"live-readonly-{Guid.NewGuid():N}-{i}";
            var (orch, _) = NewProcess(connections, set);
            var result = await orch.SubmitAsync(flow, "wang", "chain-1", Id, CancellationToken.None);

            Assert.Equal(FlowStates.Completed, result.State);
            Assert.Equal(2, result.Completed.Count);
            Assert.Null(result.Stopped);
            Assert.All(result.Completed, s => Assert.Equal(ActionStatuses.Succeeded, s.Result.Status));

            // 真 Gitea 返回的字段：full_name 必须是我们要查的仓库。
            // 若 token 失效或网络不通，Adapter 会给 Failed，上面已经断言过，这里再验外部事实。
            foreach (var step in result.Completed)
            {
                Assert.Equal(JsonValueKind.Object, step.Result.Data.ValueKind);
                Assert.True(step.Result.Data.TryGetProperty("full_name", out var fullName));
                Assert.Equal($"{options.DefaultOwner}/{options.DefaultRepo}", fullName.GetString());
            }

            // 五字段审计：每一步都能按 request_id 反查到轨迹。
            var (_, admin) = NewProcess(connections, set);
            foreach (var step in result.Completed)
            {
                var trail = await admin.AuditTrailAsync(step.Result.RequestId, CancellationToken.None);
                Assert.NotEmpty(trail);
            }
        }
        finally { cleanup(); }
    }
}
