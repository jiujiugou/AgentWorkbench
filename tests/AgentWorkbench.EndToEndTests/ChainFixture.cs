using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentWorkbench.Ports;
using AgentWorkbench.Runtime.Model;
using AgentWorkbench.TestKit;
using AgentWorkbench.Tools.Builtin;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace AgentWorkbench.EndToEndTests;

/// <summary>
/// 两条链共用的进程内真服务。
///
/// 真到什么程度：真的 HTTP 管线、真的依赖注入、真的 SQLite、真的五道闸、真的审批、真的执行体。
/// 换句话说，除了下面三样，跑的就是生产代码。
///
/// 只换三处：
///   1. 动作域换成实验室预约（进程内执行体）——这样"对方系统被调用了几次"可以直接数，
///      而且每个测试用独立的库，副作用不会串到别的测试里；
///   2. 模型换成按脚本回放的假客户端——一次 run 里按预设轮次发工具调用和正文；
///   3. 数据库路径、关掉 MCP、打开种子账号这类测试配置。
///
/// 为什么不换别的：网关、审批、执行、持久化正是这条链要验的接缝，mock 掉就白测了。
/// </summary>
public class ChainFixture : WebApplicationFactory<Program>, IDisposable
{
    private static int _counter;

    /// <summary>
    /// 脚本模型工厂。测试通过它设置这次 run 的脚本，也通过它读模型收到的请求快照
    /// （模型看到了哪些工具、系统提示是什么、第二轮拿到了什么工具结果）。
    /// </summary>
    public ConfigurableScriptedFactory ModelFactory { get; } = new();

    /// <summary>
    /// 真正放进容器的模型工厂。并发用例覆盖这一个属性换成「按会话标记路由」的工厂；
    /// 默认返回 <see cref="ModelFactory"/>，S 系列的行为一个字节都不变。
    /// </summary>
    protected virtual IChatClientFactory ModelFactoryForContainer => ModelFactory;

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var suffix = Interlocked.Increment(ref _counter);
        // 本机测试进程对系统临时目录没有写权限。除了库文件，SQLite 建 FTS5 虚表时还要在
        // temp store 里落临时文件——那里打不开的表现同样是 error 14，且伪装成「建表 SQL 错」。
        // 所以 TEMP/TMP 与 SQLITE_TMPDIR 一起重定向到可写目录。
        var scratch = Path.Combine(AppContext.BaseDirectory, "aw-tmp");
        Directory.CreateDirectory(scratch);
        Environment.SetEnvironmentVariable("TEMP", scratch);
        Environment.SetEnvironmentVariable("TMP", scratch);
        Environment.SetEnvironmentVariable("SQLITE_TMPDIR", scratch);

        var dbPath = Path.Combine(scratch, $"aw-chain-{Environment.ProcessId}-{suffix}.db");

        // 库路径必须走 HostConfiguration：ConfigureAppConfiguration 的源要到 builder.Build() 才生效，
        // 而 AddNitroPersistence 在 Program 正文里就把它读走了——于是覆盖不生效，测试全写进开发库。
        // 表现是两条链并行时抢同一个文件（偶发红），且开发库里堆满测试数据。
        builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Storage:DbPath"] = dbPath }));

        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                // 每个 fixture 一个独立临时库，测试之间不串数据。
                ["Storage:DbPath"] = dbPath,
                // 两条都写：ChainFixture 要的是单域假件。appsettings.json 的默认值已是多域
                // （Dolibarr + OdooHr），而 ActionSets 非空时优先于 ActionSet ——
                // 只写 ActionSet 会让 FakeActionSet 被静默忽略，动作键全成 unknown_action。
                ["Actions:ActionSet"] = "FakeActionSet",
                ["Actions:ActionSets"] = "",
                ["Mcp:Enabled"] = "false",
                ["Identity:SeedDemo"] = "true",
                ["Harness:ExecutionControl:TimeoutSeconds"] = "60",
            });
        });
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IChatClientFactory>();
            services.AddSingleton<IChatClientFactory>(ModelFactoryForContainer);
        });
        return base.CreateHost(builder);
    }

    // ── 入口：登录与连接 ──────────────────────────────────────────

    /// <summary>用种子账号登录，返回可以直接塞进请求头的 cookie 串。</summary>
    public async Task<string> LoginAsync()
    {
        var http = CreateClient();
        var login = await http.PostAsJsonAsync("/api/auth/login",
            new { userName = "wang", password = "Demo1234" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return login.Headers.GetValues("Set-Cookie")
            .Select(x => x.Split(';')[0])
            .First(x => x.StartsWith("aw.auth=", StringComparison.Ordinal));
    }

    /// <summary>
    /// 带上 cookie 建一条真连接，并把服务端会推的九类事件全部收进交接物。
    /// 段断言大多从这份事件流里取证，所以这里宁可多收不漏收。
    /// </summary>
    public async Task<HubConnection> ConnectAsync(string cookie, ChainState chain,
        Action<HubConnection, ChainState>? extraHandlers = null)
    {
        var handler = Server.CreateHandler();
        var conn = new HubConnectionBuilder()
            .WithUrl("http://localhost/hubs/agent", HttpTransportType.LongPolling, options =>
            {
                options.HttpMessageHandlerFactory = _ => new CookieInjectingHandler(handler, cookie);
            })
            .Build();

        foreach (var name in new[] { "ReceiveConversation", "ReceiveDelta", "ReceiveTool", "ReceiveSources",
                     "ReceiveCitations", "ReceiveDone", "ReceiveStopped", "ReceiveRefusal", "Error" })
        {
            conn.On<JsonElement>(name, payload => chain.Events.Add((name, payload.GetRawText())));
        }
        extraHandlers?.Invoke(conn, chain);
        await conn.StartAsync();
        return conn;
    }

    // ── 观察：读真库 ──────────────────────────────────────────────

    private Microsoft.Data.Sqlite.SqliteConnection OpenDb()
    {
        var paths = Services.GetRequiredService<AgentWorkbench.Persistence.StoragePaths>();
        var connection = new Microsoft.Data.Sqlite.SqliteConnection(paths.ConnectionString);
        connection.Open();
        return connection;
    }

    /// <summary>执行一句查询，返回第一行第一列。各格查计数、查状态用。</summary>
    public string Scalar(string sql)
    {
        using var connection = OpenDb();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
    }

    /// <summary>取出这个请求号走过的闸门阶段名列表，按发生顺序。</summary>
    public List<string> QueryTrace(string requestId)
        => QueryTraceRows(requestId).Select(r => r.Stage).ToList();

    /// <summary>
    /// 取出这个请求号在动作流水里的全部记录，按发生顺序。
    /// 每一行是"谁在哪个阶段做了什么判断、结论是什么、谁批的、对方单号是什么"。
    /// </summary>
    public List<TraceRow> QueryTraceRows(string requestId)
    {
        using var connection = OpenDb();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            select seq, stage, outcome, intent, arguments, approver, result, external_id
            from action_trace where request_id=@id order by seq
            """;
        cmd.Parameters.AddWithValue("@id", requestId);
        var rows = new List<TraceRow>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new TraceRow(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        }
        return rows;
    }

    /// <summary>
    /// 读一条会话的归属列。用来证明身份来自登录凭据——客户端请求体里根本没有这两列的值。
    /// </summary>
    public (string TenantId, string UserId) QueryConversationOwner(string conversationId)
    {
        using var connection = OpenDb();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "select tenant_id, user_id from conversations where id=@id";
        cmd.Parameters.AddWithValue("@id", conversationId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return (string.Empty, string.Empty);
        return (reader.GetString(0), reader.GetString(1));
    }

    // ── 观察：动作域与审批台 ──────────────────────────────────────

    /// <summary>当前生效的动作域。换域时这里跟着换，段断言不认识具体域。</summary>
    public IActionSet ActionSet => Services.GetRequiredService<IActionSet>();

    /// <summary>
    /// 审批台入口。模型只能提交待批单，真正批准必须从这里走——
    /// 这条分隔正是"模型不能自己给自己批"的保证。
    /// </summary>
    public IActionRunAdmin Admin => Services.GetRequiredService<IActionRunAdmin>();

    void IDisposable.Dispose() => base.Dispose();
}

/// <summary>动作流水的一行，字段与表一一对应。</summary>
public sealed record TraceRow(
    long Seq, string Stage, string Outcome, string? Intent,
    string? Arguments, string? Approver, string? Result, string? ExternalId);

/// <summary>
/// 把内嵌服务器的处理器包一层，只在这条连接的请求上加登录 cookie。
/// 这是测试的传输适配，不是业务行为——生产里的 cookie 由浏览器带。
/// </summary>
internal sealed class CookieInjectingHandler(HttpMessageHandler inner, string cookie) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Add("Cookie", cookie);
        return await base.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// 按脚本回放的假模型工厂。
///
/// 脚本固定两轮：第一轮发一次动作提交调用，第二轮给一段正文收尾。
/// 每次 run 之前调 <see cref="Configure"/> 换脚本；<see cref="Client"/> 留给段断言读快照。
///
/// 为什么用假模型而不是真模型：真模型的输出不稳定，用它做端到端等于在测运气。
/// 这条链要验的是"接缝通不通"，不是"模型答得好不好"——后者是另一个问题，不在这条路上。
/// </summary>
public sealed class ConfigurableScriptedFactory : IChatClientFactory
{
    private static readonly ChatEndpoint Endpoint =
        new(null, "http://localhost/scripted", "local-e2e", "scripted-e2e");

    private readonly object _gate = new();
    private ScriptedChatClient _client = new();

    /// <summary>当前脚本客户端。段断言通过它读模型收到的请求和选项。</summary>
    public ScriptedChatClient Client
    {
        get { lock (_gate) return _client; }
    }

    /// <summary>设置这次 run 的两轮脚本：先调这个动作，再给这段答复。</summary>
    public void Configure(string actionKey, string argumentsJson, string reply)
    {
        lock (_gate)
        {
            _client = new ScriptedChatClient()
                .ToolCall(ProposeActionTool.ToolName, new Dictionary<string, object?>
                {
                    ["actionKey"] = actionKey,
                    ["argumentsJson"] = argumentsJson,
                })
                .Reply(reply);
        }
    }

    public Task<ChatEndpoint?> ResolveAsync(string? modelOverride, CancellationToken cancellationToken)
        => Task.FromResult<ChatEndpoint?>(Endpoint);

    public IChatClient GetClient(ChatEndpoint endpoint)
    {
        lock (_gate) return _client;
    }
}
