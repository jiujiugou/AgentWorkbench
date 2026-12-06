using System.Security.Claims;
using AgentWorkbench.Domain;
using AgentWorkbench.Persistence;
using AgentWorkbench.Persistence.Migrations;
using AgentWorkbench.Ports;
using AgentWorkbench.Webapi.Shared;
using AgentWorkbench.Webapi.Identity;
using AgentWorkbench.Webapi.Api;
using FluentMigrator.Runner;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentWorkbench.ApplicationTests.Traces;

/// <summary>
/// 「一次输入」合并视图：组装正确、不串、不伪造、越权 404。
///
/// <para>
/// 这一格解决的是<b>入口</b>问题：关联键落库之后，人手里只有一个
/// <c>(conversationId, clientMessageId)</c>，却要回答「这轮跑了什么、提了哪几单、卡在哪」。
/// 判据分两段——组装器对着真库查一遍（V1–V3），控制器对着假仓储判归属（V4–V6）。
/// </para>
/// <para>
/// 每条负控都写明「改哪里会红」并实跑过：把 WHERE 里的 <c>client_message_id</c> 去掉 → V2 红；
/// 把未收口的 status 补成 "pending" → V1 红；控制器把归属校验挪到取数之后 → V4 红。
/// </para>
/// </summary>
public sealed class ConversationTraceViewTests
{
    private const string Conversation = "conv-1";
    private const string Message = "msg-1";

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

    /// <summary>
    /// 用真迁移建库，不用手写 DDL：视图读的是「迁移建出来的列名」，
    /// 手抄一份 DDL 就等于把漂移藏进测试里。
    /// </summary>
    private static (IDbConnectionFactory Connections, Action Cleanup) NewDatabase()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aw-traceview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "trace.db");

        var services = new ServiceCollection();
        services.AddFluentMigratorCore()
            .ConfigureRunner(runner => runner
                .AddSQLite()
                .WithGlobalConnectionString($"Data Source={dbPath}")
                .ScanIn(typeof(M035_TraceCorrelation).Assembly)
                .For.Migrations());

        using (var provider = services.BuildServiceProvider())
        using (var scope = provider.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();
        }

        return (new FileConnections(dbPath), () =>
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { /* 临时目录清不掉不影响结论 */ }
        });
    }

    private static void Exec(IDbConnectionFactory connections, string sql)
    {
        using var connection = connections.Create();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// 插一轮 run；只给必填列，其余留默认值，逼近真实写入路径。
    /// <para>
    /// <c>RETURNING id</c> 而不是 <c>SELECT last_insert_rowid()</c>：后者是<b>连接级</b>状态，
    /// 换一条连接查会拿到 0（或别的连接最后插入的号），并发跑测试时表现为外键约束随机失败。
    /// </para>
    /// </summary>
    private static long InsertRun(
        IDbConnectionFactory connections, string conversation, string? message,
        string status = "succeeded", int iterations = 2, long latencyMs = 120, bool complete = true)
    {
        using var connection = connections.Create();
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO agent_runs(session_id, client_message_id, status, iterations, model, latency_ms, " +
            "input_tokens, output_tokens, complete, created_at, finished_at) VALUES(" +
            $"'{conversation}', {(message is null ? "NULL" : $"'{message}'")}, '{status}', {iterations}, " +
            $"'test-model', {latencyMs}, 10, 5, {(complete ? 1 : 0)}, '2026-12-05T12:00:00.0000000+00:00', " +
            "'2026-12-05T12:00:01.0000000+00:00') RETURNING id";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void InsertStep(
        IDbConnectionFactory connections, long runId, int iteration, string kind,
        string? tool, string? arguments, string? result, bool truncated = false)
    {
        Exec(connections,
            "INSERT INTO agent_steps(run_id, iteration, kind, tool, arguments, result, truncated, created_at) " +
            $"VALUES({runId}, {iteration}, '{kind}', {(tool is null ? "NULL" : $"'{tool}'")}, " +
            $"{(arguments is null ? "NULL" : $"'{arguments}'")}, " +
            $"{(result is null ? "NULL" : $"'{result}'")}, {(truncated ? 1 : 0)}, '2026-12-05T12:00:00.0000000+00:00')");
    }

    private static void InsertTrace(
        IDbConnectionFactory connections, string requestId, string stage, string outcome, string intent,
        string? conversation, string? message, string at = "2026-12-05T12:00:00.0000000+00:00")
    {
        Exec(connections,
            "INSERT INTO action_trace(request_id, stage, outcome, intent, arguments, at, " +
            "conversation_id, client_message_id) VALUES(" +
            $"'{requestId}', '{stage}', '{outcome}', '{intent}', '{{\"qty\":1}}', '{at}', " +
            $"{(conversation is null ? "NULL" : $"'{conversation}'")}, " +
            $"{(message is null ? "NULL" : $"'{message}'")})");
    }

    private static void InsertResult(
        IDbConnectionFactory connections, string requestId, string status, string code,
        string? externalId, string dataJson, bool auditComplete = true)
    {
        Exec(connections,
            "INSERT INTO action_results(request_id, status, code, external_id, data_json, audit_complete) VALUES(" +
            $"'{requestId}', '{status}', '{code}', {(externalId is null ? "NULL" : $"'{externalId}'")}, " +
            $"'{dataJson}', {(auditComplete ? 1 : 0)})");
    }

    private static void InsertCheckpoint(IDbConnectionFactory connections, string requestId, string state)
        => Exec(connections,
            "INSERT INTO action_checkpoints(request_id, state, progress_blob, at) VALUES(" +
            $"'{requestId}', '{state}', '{{}}', '2026-12-05T12:00:00.0000000+00:00')");

    [Fact]
    public async Task V1_一份视图里同时给出run步骤动作与现场()
    {
        // 负控：把 action_results 的关联子查询改成「全表」→ V2 红；
        // 把未收口动作的 status 补成 "pending" → 本条的 actions[1].Status 断言红。
        var (connections, cleanup) = NewDatabase();
        try
        {
            var runId = InsertRun(connections, Conversation, Message);
            InsertStep(connections, runId, 1, "tool", "propose_action", "{\"qty\":1}", "{\"state\":\"pending\"}");
            InsertStep(connections, runId, 2, "assistant", null, null, "已提交，等待审批");

            InsertTrace(connections, "req-a", "submit", "pending", "supplierorder.create", Conversation, Message);
            InsertTrace(connections, "req-a", "approve", "allow", "supplierorder.create", Conversation, Message,
                "2026-12-05T12:00:05.0000000+00:00");
            InsertResult(connections, "req-a", "succeeded", "ok", "PO-1", "{\"id\":1,\"no\":\"PO-1\"}");

            // 第二单停在待审批：只有现场，没有终态。
            InsertTrace(connections, "req-b", "submit", "pending", "supplierorder.create", Conversation, Message,
                "2026-12-05T12:00:09.0000000+00:00");
            InsertCheckpoint(connections, "req-b", "pending_approval");

            var view = await new ConversationTraceReader(connections).ReadAsync(Conversation, Message);

            Assert.Equal(Conversation, view.ConversationId);
            Assert.Equal(Message, view.ClientMessageId);

            var run = Assert.Single(view.Runs);
            Assert.Equal(runId, run.RunId);
            Assert.Equal("succeeded", run.Status);
            Assert.Equal(2, run.Iterations);
            Assert.True(run.Complete);
            Assert.Null(run.Stop);
            Assert.Equal(2, run.Steps.Count);
            Assert.Equal("propose_action", run.Steps[0].Tool);
            Assert.Equal("assistant", run.Steps[1].Kind);

            Assert.Equal(2, view.Actions.Count);
            // 提交顺序 = trace 的 seq 顺序，不按 requestId 字典序重排。
            Assert.Equal("req-a", view.Actions[0].RequestId);
            Assert.Equal("supplierorder.create", view.Actions[0].ActionKey);
            Assert.Equal("succeeded", view.Actions[0].Status);
            Assert.Equal("PO-1", view.Actions[0].ExternalId);
            Assert.Equal(2, view.Actions[0].Events.Count);
            Assert.Equal("approve", view.Actions[0].Events[1].Stage);
            Assert.NotNull(view.Actions[0].Data);
            Assert.Equal("PO-1", view.Actions[0].Data!.Value.GetProperty("no").GetString());

            // 未收口：没有终态就是 null，现场单独回答「卡在哪」。
            Assert.Equal("req-b", view.Actions[1].RequestId);
            Assert.Null(view.Actions[1].Status);
            Assert.Null(view.Actions[1].Code);
            Assert.Null(view.Actions[1].Data);
            Assert.Equal("pending_approval", view.Actions[1].State);
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task V2_同一会话里别的输入不会串进来()
    {
        // 负控：RunSql / StepSql / TraceSql 去掉 client_message_id 条件 → 本条的计数断言红。
        // 这正是「会话 id 相同、消息不同」的日常情形：一轮问答一行，串了就看不出是哪句提的。
        var (connections, cleanup) = NewDatabase();
        try
        {
            var mine = InsertRun(connections, Conversation, Message);
            InsertStep(connections, mine, 1, "assistant", null, null, "我的");
            InsertTrace(connections, "req-mine", "submit", "allow", "a.b", Conversation, Message);

            var other = InsertRun(connections, Conversation, "msg-2");
            InsertStep(connections, other, 1, "assistant", null, null, "别人的");
            InsertTrace(connections, "req-other", "submit", "allow", "a.b", Conversation, "msg-2");

            // 无关联键的历史行（HTTP 递单入口）也不能被算进来。
            InsertTrace(connections, "req-orphan", "submit", "allow", "a.b", null, null);

            var view = await new ConversationTraceReader(connections).ReadAsync(Conversation, Message);

            Assert.Single(view.Runs);
            Assert.Equal(mine, view.Runs[0].RunId);
            Assert.Single(view.Runs[0].Steps);
            Assert.Equal("我的", view.Runs[0].Steps[0].Result);
            Assert.Single(view.Actions);
            Assert.Equal("req-mine", view.Actions[0].RequestId);
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task V3_结果数据坏掉时保留原文而不是当成没有()
    {
        // 负控：ParseData 的 catch 改成吞掉并返回 null 且不回填 raw → DataRaw 断言红；
        // 改成直接抛 → 本用例红（整份视图会因为一行坏数据 500）。
        var (connections, cleanup) = NewDatabase();
        try
        {
            InsertRun(connections, Conversation, Message);
            InsertTrace(connections, "req-bad", "submit", "allow", "a.b", Conversation, Message);
            InsertResult(connections, "req-bad", "succeeded", "ok", null, "{not-json");

            var view = await new ConversationTraceReader(connections).ReadAsync(Conversation, Message);

            var action = Assert.Single(view.Actions);
            Assert.Null(action.Data);
            Assert.Equal("{not-json", action.DataRaw);
            Assert.Equal("succeeded", action.Status);
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task V4_查不到痕迹时是空视图而不是错误()
    {
        // 「会话存在但这次输入没提动作」是正常结果（模型直接拒答就是这种）。
        var (connections, cleanup) = NewDatabase();
        try
        {
            var view = await new ConversationTraceReader(connections).ReadAsync(Conversation, Message);
            Assert.Empty(view.Runs);
            Assert.Empty(view.Actions);
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task V8_审计不完整的结果在视图里能看出来()
    {
        // 负控：视图固定给 true（或 SQL 不取 audit_complete 列）→ 本条红。
        // 这一格的意义：结果看起来一切正常，但「谁批的、变成什么」那一段没记上——
        // 排障时最怕的就是这种「表面完整」。
        var (connections, cleanup) = NewDatabase();
        try
        {
            InsertRun(connections, Conversation, Message);
            InsertTrace(connections, "req-gap", "submit", "allow", "a.b", Conversation, Message);
            InsertResult(connections, "req-gap", "succeeded", "ok", "PO-9", "{}", auditComplete: false);

            var view = await new ConversationTraceReader(connections).ReadAsync(Conversation, Message);

            var action = Assert.Single(view.Actions);
            Assert.Equal("succeeded", action.Status);
            Assert.False(action.AuditComplete);
        }
        finally { cleanup(); }
    }

    private sealed class StubConversations(bool exists) : IConversationRepository
    {
        public Task<ConversationRecord?> GetAsync(string id, string tenantId, string userId)
            => Task.FromResult(exists
                ? new ConversationRecord { Id = id, TenantId = tenantId, UserId = userId }
                : null);

        public Task<ConversationRecord> CreateAsync(string tenantId, string userId, string? title = null)
            => throw new NotSupportedException();
        public Task<ConversationRecord> GetOrCreateAsync(string? id, string tenantId, string userId)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<ConversationRecord>> ListAsync(string tenantId, string userId)
            => throw new NotSupportedException();
        public Task<bool> DeleteAsync(string id, string tenantId, string userId)
            => throw new NotSupportedException();
        public Task AddMessageAsync(string conversationId, string role, string content, long? runId = null)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<MessageRecord>> GetMessagesAsync(string conversationId)
            => throw new NotSupportedException();
        public Task<int> CountMessagesAsync(string conversationId)
            => throw new NotSupportedException();
    }

    private sealed class CountingReader : IConversationTraceReader
    {
        public int Calls { get; private set; }

        public Task<ConversationTraceView> ReadAsync(
            string conversationId, string clientMessageId, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ConversationTraceView(
                conversationId, clientMessageId, DateTimeOffset.UnixEpoch, [], []));
        }
    }

    private static TracesController Controller(IConversationTraceReader reader, bool conversationExists)
    {
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "user-1"),
            new Claim(CurrentUser.TenantIdClaim, "tenant-1"),
        ], "test");

        var http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
        return new TracesController(reader, new StubConversations(conversationExists))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    [Fact]
    public async Task V5_会话不属于当前身份时返回404且不取数()
    {
        // 负控：把归属校验挪到 ReadAsync 之后（或删掉）→ Calls 断言红；
        // 改成返回 403 → 结果类型断言红（403 会泄露「这个 id 存在」）。
        var reader = new CountingReader();
        var result = await Controller(reader, conversationExists: false)
            .Get(Conversation, Message, download: null, CancellationToken.None);

        Assert.IsType<NotFoundObjectResult>(result);
        Assert.Equal(0, reader.Calls);
    }

    [Fact]
    public async Task V6_导出是附件且文件名只用安全字符()
    {
        // 负控：去掉 Slug 直接拼 clientMessageId → 文件名断言红（`..` 与空格会原样进 Content-Disposition）。
        var reader = new CountingReader();
        var result = await Controller(reader, conversationExists: true)
            .Get("conv/1", "../a b", download: "1", CancellationToken.None);

        var file = Assert.IsType<FileContentResult>(result);
        // `..` `/` 空格全部不在安全字符集内，逐字替换成 `_`：`../a b` → `___a_b`。
        Assert.Equal("trace-conv_1-___a_b.json", file.FileDownloadName);
        Assert.Contains("application/json", file.ContentType);
        Assert.Equal(1, reader.Calls);
    }

    [Fact]
    public async Task V7_不导出时按JSON返回而不是附件()
    {
        var reader = new CountingReader();
        var result = await Controller(reader, conversationExists: true)
            .Get(Conversation, Message, download: null, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var view = Assert.IsType<ConversationTraceView>(ok.Value);
        Assert.Equal(Message, view.ClientMessageId);
    }
}
