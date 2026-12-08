using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentWorkbench.Runtime.Model;
using AgentWorkbench.Webapi.Api;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;

namespace AgentWorkbench.EndToEndTests.Concurrency;

/// <summary>
/// 并发用例的真服务：一个进程、一个依赖注入容器、一个 SQLite 库、<b>多条客户端连接</b>。
///
/// 它比 <see cref="ChainFixture"/> 只多两件事：
///   1. 模型工厂换成按标记分桶的 <see cref="ConcurrentScriptedFactory"/>，两路各有自己的脚本，
///      共用一份脚本必然互相踩队列——那测的是基座不是产品；
///   2. 事件收进 <see cref="ConcurrentQueue{T}"/>，SignalR 回调可能在连接的处理线程上并发到达。
///
/// 其余一律不改：网关、审批、执行、持久化、身份作用域、证据作用域都是生产代码。
/// </summary>
public sealed class ConcurrencyFixture : ChainFixture
{
    /// <summary>
    /// 本 fixture 独占的库文件。
    ///
    /// 为什么要在构造函数里设环境变量：Program 是顶层语句，<c>AddNitroPersistence</c> 在
    /// <c>builder.Build()</c> 之前就把连接串算死了，而 <c>CreateHost</c> 里的任何配置源注入
    /// 都发生在 Program 正文执行完之后——那条路走不通（现有 S 系列全部红在内核就是这个原因）。
    /// 环境变量在 <c>WebApplication.CreateBuilder</c> 构造时就进了配置，是唯一早于 Program 的注入口。
    /// </summary>
    private readonly string _dbPath;

    public ConcurrencyFixture()
    {
        var scratch = Path.Combine(AppContext.BaseDirectory, "aw-tmp");
        Directory.CreateDirectory(scratch);
        // 与 ChainFixture 同因：系统临时目录不可写，SQLite 建 FTS5 shadow table 时会失败。
        Environment.SetEnvironmentVariable("TEMP", scratch);
        Environment.SetEnvironmentVariable("TMP", scratch);
        Environment.SetEnvironmentVariable("SQLITE_TMPDIR", scratch);

        _dbPath = Path.Combine(scratch, $"aw-concurrent-{Environment.ProcessId}-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("Storage__DbPath", _dbPath);
    }

    /// <summary>本 fixture 的模型工厂（按标记路由）。</summary>
    public ConcurrentScriptedFactory ConcurrentModel { get; } = new();

    protected override IChatClientFactory ModelFactoryForContainer => ConcurrentModel;

    /// <summary>用指定种子账号登录。<c>wang</c>/<c>zhao</c> 同租户，<c>li</c> 另一个租户。</summary>
    public async Task<string> LoginAsAsync(string userName)
    {
        var http = CreateClient();
        var login = await http.PostAsJsonAsync("/api/auth/login",
            new { userName, password = "Demo1234" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return login.Headers.GetValues("Set-Cookie")
            .Select(x => x.Split(';')[0])
            .First(x => x.StartsWith("aw.auth=", StringComparison.Ordinal));
    }

    /// <summary>一路客户端：身份、连接、事件、正文都在这里，两条线程各持一个。</summary>
    public async Task<ActorRun> OpenAsync(string key, string userName, string text)
    {
        var actor = new ActorRun(key, userName, text)
        {
            Cookie = await LoginAsAsync(userName),
        };

        var handler = Server.CreateHandler();
        var conn = new HubConnectionBuilder()
            .WithUrl("http://localhost/hubs/agent", HttpTransportType.LongPolling, options =>
            {
                options.HttpMessageHandlerFactory = _ => new CookieInjectingHandler(handler, actor.Cookie);
            })
            .Build();

        foreach (var name in new[] { "ReceiveConversation", "ReceiveDelta", "ReceiveTool", "ReceiveSources",
                     "ReceiveCitations", "ReceiveDone", "ReceiveStopped", "ReceiveRefusal", "Error" })
        {
            conn.On<JsonElement>(name, payload => actor.Observe(name, payload.GetRawText()));
        }

        await conn.StartAsync();
        actor.Connection = conn;
        return actor;
    }

    /// <summary>发一条消息。正文前拼上并发标记，服务端会把它当普通文本一路带进模型请求。</summary>
    public Task SendAsync(ActorRun actor)
        => actor.Connection.InvokeAsync("Send",
            new ChatRequest(actor.ConversationId, ConcurrencyMarker.Wrap(actor.Key, actor.Text), actor.ClientMessageId));

    /// <summary>等到这一路收到完成（或错误）事件，最多 30 秒。</summary>
    public static Task<bool> WaitDoneAsync(ActorRun actor, int seconds = 30)
        => actor.Done.Task.WaitAsync(TimeSpan.FromSeconds(seconds));
}

/// <summary>
/// 一路客户端在一次并发 run 里的全部观察。所有可变字段都按线程安全方式写：
/// 这一份实例会被 SignalR 的推送线程和测试线程同时碰。
/// </summary>
public sealed class ActorRun
{
    private readonly StringBuilder _answer = new();

    public ActorRun(string key, string userName, string text)
    {
        Key = key;
        UserName = userName;
        Text = text;
    }

    public string Key { get; }
    public string UserName { get; }
    public string Text { get; }
    public string Cookie { get; init; } = string.Empty;
    public string ClientMessageId { get; } = Guid.NewGuid().ToString("N");
    public HubConnection Connection { get; set; } = null!;

    /// <summary>服务端建/找到的会话号，从会话事件里取。</summary>
    public string ConversationId { get; private set; } = string.Empty;

    public ConcurrentQueue<(string Name, string Payload)> Events { get; } = new();

    public TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>这一路收到的全部正文分片，按到达顺序拼起来。</summary>
    public string Streamed
    {
        get { lock (_answer) return _answer.ToString(); }
    }

    public IReadOnlyList<string> EventNames => Events.Select(e => e.Name).ToList();

    public int CountOf(string name) => Events.Count(e => e.Name == name);

    /// <summary>这条连接收到的正文里出现过的标记（应当是它自己的那一个，且只有一个）。</summary>
    public IReadOnlyList<string> MarkersInAnswer
    {
        get
        {
            var text = Streamed;
            var found = new List<string>();
            var index = 0;
            while ((index = text.IndexOf(ConcurrencyMarker.Prefix, index, StringComparison.Ordinal)) >= 0)
            {
                var end = text.IndexOf('#', index + ConcurrencyMarker.Prefix.Length);
                if (end < 0) break;
                found.Add(text[(index + ConcurrencyMarker.Prefix.Length)..end]);
                index = end + 1;
            }
            return found;
        }
    }

    internal void Observe(string name, string payload)
    {
        Events.Enqueue((name, payload));

        switch (name)
        {
            case "ReceiveConversation":
                ConversationId = ReadString(payload, "conversationId") ?? ConversationId;
                break;
            case "ReceiveDelta":
                // 字段名是 delta，不是 text——见 SignalRConversationSink.DeltaAsync 的载荷形状。
                var delta = ReadString(payload, "delta");
                if (delta is not null)
                    lock (_answer) _answer.Append(delta);
                break;
            case "ReceiveDone":
            case "Error":
                Done.TrySetResult(true);
                break;
        }
    }

    private static string? ReadString(string payload, string property)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty(property, out var value)
                   && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
