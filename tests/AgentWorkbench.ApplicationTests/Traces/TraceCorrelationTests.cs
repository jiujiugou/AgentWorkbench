using AgentWorkbench.Domain;
using FluentMigrator.Runner;
using Microsoft.Extensions.DependencyInjection;
using AgentWorkbench.Observability;
using AgentWorkbench.Persistence;
using AgentWorkbench.Persistence.ActionStore;
using AgentWorkbench.Ports;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentWorkbench.ApplicationTests.Traces;

/// <summary>
/// 关联键落库（M034）：<c>agent_runs.client_message_id</c> 与
/// <c>action_trace.conversation_id / client_message_id</c>。
///
/// <para>
/// 这一格解决的是「查不到」而不是「记不全」：两条记录本来各按自己的主体可查，
/// 但没有共同键，于是「这单是哪一轮提的」「这一轮提了哪些单」都答不了。
/// 键取 <c>(conversation_id, client_message_id)</c>——不新造 trace 号，
/// 因为这两个值本来就是「一次输入」的稳定标识。
/// </para>
/// <para>
/// 两条都用「取不到来源端口」做负控：那正是 HTTP 递单入口的真实状态，必须落 NULL 而不是编一个值。
/// </para>
/// </summary>
public sealed class TraceCorrelationTests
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
            command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=30000;";
            command.ExecuteNonQuery();
            return connection;
        }
    }

    private sealed class FixedOrigin(string? conversationId, string? clientMessageId)
        : IActionOriginProvider
    {
        public string? ConversationId { get; } = conversationId;
        public string? ClientMessageId { get; } = clientMessageId;
    }

    private sealed class CapturingRepository : IAgentRunRepository
    {
        public AgentRunRecord? Last { get; private set; }

        public Task<long> InsertRunAsync(AgentRunRecord run)
        {
            Last = run;
            return Task.FromResult(1L);
        }

        public Task InsertStepsAsync(long runId, IReadOnlyList<AgentStepRecord> steps)
            => Task.CompletedTask;

        public Task<AgentRunRecord?> GetRunAsync(long id) => Task.FromResult<AgentRunRecord?>(null);

        public Task<IReadOnlyList<AgentStepRecord>> GetStepsAsync(long runId)
            => Task.FromResult<IReadOnlyList<AgentStepRecord>>([]);

        public Task<IReadOnlyList<AgentRunRecord>> QueryRunsAsync(string? sessionId, string? status, int limit)
            => Task.FromResult<IReadOnlyList<AgentRunRecord>>([]);
    }

    private static (IDbConnectionFactory Connections, Action Cleanup) NewDatabase()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aw-trace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var connections = new FileConnections(Path.Combine(dir, "trace.db"));
        return (connections, () =>
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { /* 临时目录清不掉不影响结论 */ }
        });
    }

    private static TraceEvent Event(string requestId)
        => new(requestId, AuditStages.Execute, "succeeded", "supplierorder.create",
            "{\"qty\":1}", null, "ok", "PO-1", DateTimeOffset.UtcNow);

    [Fact]
    public async Task T1_动作审计落库时带上一次输入的关联键()
    {
        // 负控：构造 SqliteTraceStore 时不传来源端口（或把 INSERT 里两列删掉）→ 两列为 NULL，本条红。
        var (connections, cleanup) = NewDatabase();
        try
        {
            var sink = new SqliteTraceStore(connections, new FixedOrigin("conv-1", "msg-1"));
            var written = await sink.WriteAsync(Event("req-1"), CancellationToken.None);
            Assert.True(written.Written);

            using var connection = connections.Create();
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT conversation_id, client_message_id FROM action_trace WHERE request_id = 'req-1'";
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal("conv-1", reader.GetString(0));
            Assert.Equal("msg-1", reader.GetString(1));
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task T2_没有来源端口时关联键留空而不是编一个()
    {
        // HTTP 递单入口不建作用域：这一格必须是 NULL。编一个默认值会让两批数据看起来属于同一次输入。
        var (connections, cleanup) = NewDatabase();
        try
        {
            var sink = new SqliteTraceStore(connections);
            await sink.WriteAsync(Event("req-2"), CancellationToken.None);

            using var connection = connections.Create();
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT conversation_id IS NULL, client_message_id IS NULL FROM action_trace WHERE request_id = 'req-2'";
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Equal(1L, reader.GetInt64(1));
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task T3_run记录落库时带上客户端消息标识()
    {
        // 负控：ExecutionTraceStore 不读来源端口 → ClientMessageId 为 null，本条红。
        var repository = new CapturingRepository();
        var store = new ExecutionTraceStore(
            repository, NullLogger<ExecutionTraceStore>.Instance, new FixedOrigin("conv-1", "msg-9"));

        await store.SaveAsync(ExecutionTrace.Success("conv-1", 1, "test-model", 12, []));

        Assert.NotNull(repository.Last);
        Assert.Equal("conv-1", repository.Last!.SessionId);
        Assert.Equal("msg-9", repository.Last.ClientMessageId);
    }

    [Fact]
    public void T4_迁移把关联列补到agent_runs上()
    {
        // 负控：把 M034 从迁移列表删掉（或改错 Migration 编号）→ 本条红。
        // 这条同时守住「EF 实体加了字段、库没加列」这种只在运行期炸的错位。
        var dir = Path.Combine(Path.GetTempPath(), "aw-mig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "mig.db");
        try
        {
            var services = new ServiceCollection();
            services.AddFluentMigratorCore()
                .ConfigureRunner(runner => runner
                    .AddSQLite()
                    .WithGlobalConnectionString($"Data Source={dbPath}")
                    .ScanIn(typeof(AgentWorkbench.Persistence.Migrations.M035_TraceCorrelation).Assembly)
                    .For.Migrations());

            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();

            using var connection = new SqliteConnection($"Data Source={dbPath}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT COUNT(*) FROM pragma_table_info('agent_runs') WHERE name = 'client_message_id'";
            Assert.Equal(1L, Convert.ToInt64(command.ExecuteScalar()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
