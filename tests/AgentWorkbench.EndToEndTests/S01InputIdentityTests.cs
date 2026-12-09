using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
/// 第一格的独立验证：用户点发送，那个编号能不能事后从库里查回来。
///
/// 只做一件事——把"这次输入叫什么"这个编号，从浏览器一路追到数据库。
/// 追到了，就证明"谁在什么时候说了什么"这件事是可查的；追不到，就等于事后没法归因。
///
/// <b>和贯通链的分工</b>：
/// 这里是一格单独跑，用自己的装置，动作故意停在形状检查这一步（不碰任何真实业务系统），
/// 只为了看编号有没有落地。
/// RuntimeFlowChainTests 的两条链是十格连起来跑，真的跑到底。
/// 两套装置故意不共用——验的东西不一样，混在一起反而说不清是哪边红的。
///
/// <b>这一格管不到的分支</b>：缺编号被拒、空文本被拒、失败后连接释放、同编号跨连接再发一次。
/// 这些都是正常路径之外的事，归 Flow/S01ContractTests.cs 逐条验。
///
/// 命名约定：类型和方法用英文，注释用中文。
/// </summary>
public sealed class S01InputIdentityTests : IClassFixture<S01InputIdentityTests.StandaloneFixture>
{
    private readonly StandaloneFixture _fixture;

    public S01InputIdentityTests(StandaloneFixture fixture) => _fixture = fixture;

    /// <summary>
    /// 完整跑一次：生成编号 → 发出去 → 等服务端跑完 → 拿编号去库里反查。
    ///
    /// 断言的顺序就是服务端处理的顺序，所以读起来像一条流水线。
    /// 最后那条反查是这一格的重点，前面几条是它的前提。
    /// </summary>
    [Fact]
    public async Task S01_MessageIdGeneratedThenFoundInTrace()
    {
        var events = new List<(string Name, string Payload)>();

        // ── 准备：登录，然后带 cookie 建一条真连接 ──────────────────────────
        var http = _fixture.CreateClient();
        var login = await http.PostAsJsonAsync("/api/auth/login",
            new { userName = "wang", password = "Demo1234" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var cookie = login.Headers.GetValues("Set-Cookie")
            .Select(x => x.Split(';')[0])
            .First(x => x.StartsWith("aw.auth=", StringComparison.Ordinal));

        var handler = _fixture.Server.CreateHandler();
        var conn = new HubConnectionBuilder()
            .WithUrl("http://localhost/hubs/agent", HttpTransportType.LongPolling, options =>
            {
                options.HttpMessageHandlerFactory = _ => new CookieInjectingHandler(handler, cookie);
            })
            .Build();

        // 事件必须用 JsonElement 接。服务端发的是 JSON 对象，
        // 用 string 接会反序列化失败、回调被静默丢掉——表现是"等了半天没反应"。
        foreach (var name in new[] { "ReceiveConversation", "ReceiveDelta", "ReceiveTool", "ReceiveSources",
                     "ReceiveCitations", "ReceiveDone", "ReceiveStopped", "ReceiveRefusal", "Error" })
        {
            conn.On<JsonElement>(name, payload => events.Add((name, payload.GetRawText())));
        }

        await conn.StartAsync();
        try
        {
            // ── 编号由客户端生成 ──────────────────────────────────────────
            // 模拟浏览器点下发送那一刻拿到的号。界面要用它把"这条答复"和"我那次点击"对上。
            var clientMessageId = Guid.NewGuid().ToString();

            // ── 组装请求 ────────────────────────────────────────────────
            const string text = "你好，这是 C# 真端到端的一句话";

            var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var error = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            conn.On<JsonElement>("ReceiveDone", p => done.TrySetResult(p.GetRawText()));
            conn.On<JsonElement>("Error", p => error.TrySetResult(p.GetRawText()));

            // ── 发出去 ──────────────────────────────────────────────────
            await conn.InvokeAsync("Send",
                new { ConversationId = (string?)null, Text = text, ClientMessageId = clientMessageId });

            // ── 等服务端处理完 ───────────────────────────────────────────
            // 先到的若是"出错"就说明这次没跑起来，直接判失败。
            var finished = await Task.WhenAny(done.Task, error.Task).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Same(done.Task, finished);

            var donePayload = await done.Task;
            using var doc = JsonDocument.Parse(donePayload);
            var root = doc.RootElement;
            var conversationId = root.GetProperty("conversationId").GetString();
            var run = root.GetProperty("run");
            // 服务端给了会话号、run 成功、模型名对得上、至少跑过一轮。
            Assert.False(string.IsNullOrWhiteSpace(conversationId));
            Assert.Equal("succeeded", run.GetProperty("status").GetString());
            Assert.Equal("scripted-e2e", run.GetProperty("model").GetString());
            Assert.True(run.GetProperty("iterations").GetInt32() >= 1);

            // 事件流该有的都来了，最后一条是"完成"，中间没有"出错"。
            var names = events.Select(e => e.Name).ToList();
            Assert.Contains("ReceiveConversation", names);
            Assert.Contains("ReceiveDelta", names);
            Assert.Contains("ReceiveDone", names);
            Assert.DoesNotContain("Error", names);
            Assert.Equal("ReceiveDone", names[^1]);

            // ── 存下来的东西对不对 ────────────────────────────────────────
            // 会话、用户那句话、助手答复、run 摘要四样都在，且流式内容与库里正文一致。
            _fixture.AssertPersisted(conversationId!, text, events);

            // ── 编号能不能事后查回来（这一格的重点）──────────────────────────
            // 用同一个算法，拿"会话号 + 编号 + 动作名 + 参数"算出请求号，
            // 再去动作流水里查。查得到 = 编号真的从内存流到了磁盘。
            // 动作参数故意给空，这样形状检查就会拦下它——不会碰到任何真实业务系统，
            // 但"编号已落库"这一步已经发生了，够本格用了。
            var expectedRequestId = ActionRequestId.Derive(
                conversationId,
                clientMessageId,
                "erp.query",
                JsonDocument.Parse("{}").RootElement);
            var traceRows = _fixture.QueryTrace(expectedRequestId);
            Assert.NotEmpty(traceRows);
            Assert.Contains(traceRows, stage => stage == "schema");
        }
        finally
        {
            await conn.StopAsync();
            await conn.DisposeAsync();
        }
    }

    /// <summary>
    /// 只给这条连接加上登录 cookie。这是测试的传输适配——生产环境里 cookie 由浏览器带。
    /// </summary>
    private sealed class CookieInjectingHandler(HttpMessageHandler inner, string cookie) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Add("Cookie", cookie);
            return await base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>
    /// 这一格专用的装置。
    ///
    /// 和贯通链的装置有两点不同：动作域保持默认的 ERP（不换成实验室预约），
    /// 脚本发出的动作带空参数，所以停在形状检查就结束——不碰任何真实系统。
    /// 这样才能只验"编号落没落地"，不受别的环节干扰。
    /// </summary>
    public sealed class StandaloneFixture : WebApplicationFactory<Program>, IDisposable
    {
        private static int _counter;

        protected override IHost CreateHost(IHostBuilder builder)
        {
            var suffix = Interlocked.Increment(ref _counter);
            var dbPath = Path.Combine(Path.GetTempPath(), $"aw-s01-{Environment.ProcessId}-{suffix}.db");

            // 库路径走 HostConfiguration：ConfigureAppConfiguration 的源要到 Build() 才生效，
            // 而 Program 正文里 AddNitroPersistence 已经把配置读走了——用那条路覆盖不生效，测试会写进开发库。
            builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Storage:DbPath"] = dbPath }));

            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    // 每个 fixture 一个独立临时库，不碰开发库。
                    ["Storage:DbPath"] = dbPath,
                    // 这一格要的是「默认 ERP」这个具体域（它发出的动作键是 erp.query），
                    // 所以显式钉住，而不是依赖 appsettings 的默认值——默认域随产品演进会变
                    // （2026-12-09 起默认已是 Dolibarr + OdooHr 两个业务体系），
                    // 依赖默认值的装置会在换默认时静默变成 unknown_action。
                    ["Actions:ActionSet"] = "ErpActionSet",
                    ["Actions:ActionSets"] = "",
                    ["Mcp:Enabled"] = "false",
                    ["Identity:SeedDemo"] = "true",
                    ["Harness:ExecutionControl:TimeoutSeconds"] = "60",
                });
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IChatClientFactory>();
                services.AddSingleton<IChatClientFactory>(new ScriptedFactory());
            });
            return base.CreateHost(builder);
        }

        /// <summary>
        /// 核对这次 run 真正存进库的东西：会话一条、用户消息一条且正文一致、
        /// 助手消息一条、run 成功一条；最后比对"推给客户端的"和"存下来的"是否同一份。
        /// </summary>
        public void AssertPersisted(
            string conversationId,
            string userText,
            List<(string Name, string Payload)> events)
        {
            var paths = Services.GetRequiredService<AgentWorkbench.Persistence.StoragePaths>();
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection(paths.ConnectionString);
            connection.Open();

            string Scalar(string sql)
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = sql;
                return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
            }

            Assert.Equal("1", Scalar($"select count(*) from conversations where id='{conversationId}'"));
            Assert.Equal("1", Scalar($"select count(*) from messages where conversation_id='{conversationId}' and role='user' and content='{userText}'"));
            Assert.Equal("1", Scalar($"select count(*) from messages where conversation_id='{conversationId}' and role='assistant'"));
            Assert.Equal("1", Scalar($"select count(*) from agent_runs where status='succeeded' and session_id='{conversationId}'"));

            // 用户看到的（逐片拼起来）应该与库里存的正文完全相同。
            var deltas = events.Where(e => e.Name == "ReceiveDelta")
                .Select(e => JsonDocument.Parse(e.Payload).RootElement.GetProperty("delta").GetString())
                .ToList();
            var streamed = string.Concat(deltas);
            var stored = Scalar($"select content from messages where conversation_id='{conversationId}' and role='assistant'");
            Assert.Equal(streamed, stored);
        }

        /// <summary>按请求号取出它走过的闸门阶段名，按发生顺序。</summary>
        public List<string> QueryTrace(string requestId)
        {
            var paths = Services.GetRequiredService<AgentWorkbench.Persistence.StoragePaths>();
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection(paths.ConnectionString);
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "select stage from action_trace where request_id=@id order by seq";
            cmd.Parameters.AddWithValue("@id", requestId);
            var stages = new List<string>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) stages.Add(reader.GetString(0));
            return stages;
        }

        void IDisposable.Dispose() => base.Dispose();
    }

    /// <summary>
    /// 两轮脚本：第一轮提交一个动作（编号在这一刻落库），第二轮给一段答复收尾。
    /// 动作带空参数，所以会在形状检查处停下——本格只需要编号落地，不需要真的执行。
    /// </summary>
    private sealed class ScriptedFactory : IChatClientFactory
    {
        private static readonly ChatEndpoint Endpoint =
            new(null, "http://localhost/scripted", "local-e2e", "scripted-e2e");

        private readonly ScriptedChatClient _client = new ScriptedChatClient()
            .ToolCall(ProposeActionTool.ToolName, new Dictionary<string, object?>
            {
                ["actionKey"] = "erp.query",
                ["argumentsJson"] = "{}",
            })
            .Reply("这是脚本化模型的一次真端到端答复：编号进入作用域，run 完整跑通。");

        public Task<ChatEndpoint?> ResolveAsync(string? modelOverride, CancellationToken cancellationToken)
            => Task.FromResult<ChatEndpoint?>(Endpoint);

        public IChatClient GetClient(ChatEndpoint endpoint) => _client;
    }
}
