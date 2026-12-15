using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using AgentWorkbench.Domain;
using AgentWorkbench.Knowledge.Abstractions.Retrieval;
using AgentWorkbench.Knowledge.Local.Citations;
using AgentWorkbench.Persistence;
using AgentWorkbench.Persistence.ActionStore;
using AgentWorkbench.Ports;
using AgentWorkbench.Runtime.Harness;
using AgentWorkbench.Runtime.Tools;
using AgentWorkbench.Shared;
using AgentWorkbench.Shared.Options;
using AgentWorkbench.Webapi.Action;
using AgentWorkbench.Webapi.Shared;
using AgentWorkbench.Webapi.Identity;
using AgentWorkbench.Webapi.Conversation;
using AgentWorkbench.Webapi.Knowledge;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;
using AgentWorkbench.Webapi.Api;

namespace AgentWorkbench.UnitTests.Host.Api;

/// <summary>
/// <see cref="AgentHub"/> 的单元测试：被测单元是<b>入口守卫的顺序</b>与「事件 → 前端推送」的接线。
/// 会话仓储、harness、身份作用域全是替身；Hub 的 Context / Clients 由测试塞进去。
/// </summary>
/// <remarks>
/// 这组守的是「副作用之前必须判完」：未认证、缺输入标识、空文本、模型未配置——
/// 这四条任何一条漏判，都会走到建会话、落一条 user 消息、起一次 run。
/// 顺序也有讲究：输入标识判空必须在占用连接闸之前，否则拒绝时还要走 finally 清理。
/// </remarks>
public sealed class AgentHubTests
{
    /// <summary>接住 Hub 往"当前调用者"发的所有消息。</summary>
    private sealed class RecordingCaller : ISingleClientProxy
    {
        public List<(string Method, JsonElement Payload)> Sent { get; } = [];

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            var payload = args.Length > 0 ? args[0] : null;
            Sent.Add((method, JsonSerializer.SerializeToElement(payload)));
            return Task.CompletedTask;
        }

        public Task<T> InvokeCoreAsync<T>(string method, object?[] args, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public bool Any(string method) => Sent.Any(s => s.Method == method);

        public JsonElement First(string method) => Sent.First(s => s.Method == method).Payload;
    }

    private sealed class FakeHubContext : HubCallerContext
    {
        public FakeHubContext(string connectionId, ClaimsPrincipal? user)
        {
            ConnectionId = connectionId;
            User = user ?? new ClaimsPrincipal(new ClaimsIdentity());
        }

        public override string ConnectionId { get; }
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User { get; }
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override Microsoft.AspNetCore.Http.Features.IFeatureCollection Features { get; }
            = new Microsoft.AspNetCore.Http.Features.FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }

    /// <summary>可编排的 harness：只实现测试需要的两件事。</summary>
    private sealed class FakeHarness : IAgentHarness
    {
        public bool Llm { get; init; } = true;
        public IReadOnlyList<HarnessStreamEvent> Events { get; init; } = [];
        public Func<Task>? BeforeStream { get; init; }
        public int StreamCalls { get; private set; }
        public int CapabilityCalls { get; private set; }

        public Task<HarnessCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
        {
            CapabilityCalls++;
            return Task.FromResult(new HarnessCapabilities(true, Llm, true, false, []));
        }

        public Task<HarnessRunResult> RunAsync(HarnessRunRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Hub 只走 StreamAsync。");

        public async IAsyncEnumerable<HarnessStreamEvent> StreamAsync(
            HarnessRunRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            StreamCalls++;
            if (BeforeStream is not null) await BeforeStream();

            foreach (var evt in Events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return evt;
                await Task.Yield();
            }
        }
    }

    private sealed class RecordingScope : IActionSubjectScope
    {
        public List<(string? Subject, string Conversation, string Message)> Begins { get; } = [];

        public IDisposable Begin(string? subject, string conversationId, string clientMessageId)
        {
            Begins.Add((subject, conversationId, clientMessageId));
            return new Noop();
        }

        private sealed class Noop : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed record Rig(
        AgentHub Hub,
        RecordingCaller Caller,
        FakeHarness Harness,
        Mock<IConversationRepository> Conversations,
        RecordingScope Scope);

    private static ClaimsPrincipal User(string name = "wang", string userId = "user-42")
        => new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(CurrentUser.TenantIdClaim, "tenant-a"),
            ],
            "test", ClaimTypes.Name, ClaimTypes.Role));

    private sealed class ThrowingReceipts : IInputReceiptStore
    {
        public ValueTask<bool> TryAcceptAsync(string subject, string clientMessageId, CancellationToken ct)
            => throw new InvalidOperationException("receipt store unavailable");
    }

    private static Rig Build(
        string connectionId = "conn-1",
        bool authenticated = true,
        bool llm = true,
        IReadOnlyList<HarnessStreamEvent>? events = null,
        Func<Task>? beforeStream = null,
        string conversationId = "conv-1",
        string userName = "wang",
        string userId = "user-42",
        IInputReceiptStore? receipts = null)
    {
        var harness = new FakeHarness { Llm = llm, Events = events ?? [], BeforeStream = beforeStream };
        var conversations = new Mock<IConversationRepository>();
        conversations
            .Setup(c => c.GetOrCreateAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(new ConversationRecord { Id = conversationId, TenantId = "tenant-a", UserId = userId });
        conversations
            .Setup(c => c.AddMessageAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long?>()))
            .Returns(Task.CompletedTask);

        var scope = new RecordingScope();
        var caller = new RecordingCaller();
        var clients = new Mock<IHubCallerClients>();
        clients.SetupGet(c => c.Caller).Returns(caller);

        var hub = new AgentHub(
            harness,
            conversations.Object,
            Options.Create(new ProviderOptions()),
            Options.Create(new KnowledgeOptions()),
            scope,
            new KnowledgeEvidenceScope(),
            receipts ?? new InMemoryInputReceiptStore(),
            NullLogger<AgentHub>.Instance)
        {
            Context = new FakeHubContext(connectionId, authenticated ? User(userName, userId) : null),
            Clients = clients.Object,
        };

        return new Rig(hub, caller, harness, conversations, scope);
    }

    private static ChatRequest Ask(string text = "查一下采购单", string? clientMessageId = "msg-1")
        => new(null, text, clientMessageId!);

    // ── 入口守卫 ───────────────────────────────────────────────

    [Fact]
    public async Task 未认证时只回错误_不起_run_不碰会话()
    {
        // 管道上的 [Authorize] 是第一道；这里防的是绕过管道直调（测试与将来的显式放行端点）。
        var rig = Build(authenticated: false);

        await rig.Hub.Send(Ask());

        Assert.True(rig.Caller.Any("Error"));
        Assert.Contains("未登录", rig.Caller.First("Error").GetProperty("message").GetString());
        Assert.Equal(0, rig.Harness.StreamCalls);
        rig.Conversations.Verify(c => c.AddMessageAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long?>()), Times.Never);
    }

    [Fact]
    public async Task 缺输入标识时拒绝_且带出归类码()
    {
        // 负控点：删掉 IsPresent(request.ClientMessageId) 这段 → 本条红。
        // 缺了它会静默退化成随机 requestId，同一句话重放就变成两件事。
        var rig = Build();

        await rig.Hub.Send(Ask(clientMessageId: "   "));

        Assert.Contains(InputIdentity.MissingCode, rig.Caller.First("Error").GetProperty("message").GetString());
        Assert.Equal(0, rig.Harness.StreamCalls);
        Assert.Empty(rig.Scope.Begins);
    }

    [Fact]
    public async Task 同一输入号重复送达_只起一次run不重复落消息()
    {
        // 负控点：删掉 Hub 里的 TryAcceptAsync 判重 → 第二次仍建会话/落消息/起 run，本条红。
        var receipts = new InMemoryInputReceiptStore();
        var rig = Build(receipts: receipts);

        await rig.Hub.Send(Ask(clientMessageId: "msg-same"));
        await rig.Hub.Send(Ask(clientMessageId: "msg-same"));

        Assert.Equal(1, rig.Harness.StreamCalls);
        rig.Conversations.Verify(c => c.AddMessageAsync(
            "conv-1", "user", It.IsAny<string>(), It.IsAny<long?>()), Times.Once);
        Assert.Contains(InputIdentity.DuplicateCode, rig.Caller.First("Error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task 输入回执写入失败_按fail_closed拒绝本次run()
    {
        // 负控点：把 TryAcceptAsync 的异常吞掉继续 → 会建会话/起 run，本条红。
        var rig = Build(receipts: new ThrowingReceipts());

        await rig.Hub.Send(Ask(clientMessageId: "msg-1"));

        Assert.Equal(0, rig.Harness.StreamCalls);
        Assert.Contains(InputIdentity.ReceiptWriteFailedCode, rig.Caller.First("Error").GetProperty("message").GetString());
        rig.Conversations.Verify(c => c.GetOrCreateAsync(
            It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        rig.Conversations.Verify(c => c.AddMessageAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long?>()), Times.Never);
        Assert.Empty(rig.Scope.Begins);
    }

    [Fact]
    public async Task 同一输入号不同认证主体互不影响()
    {
        // 去重键是（认证主体, 输入号）：两个用户碰巧用了同一个编号不该互相挡住。
        var receipts = new InMemoryInputReceiptStore();
        var a = Build(connectionId: "conn-a", receipts: receipts, userName: "wang", userId: "u1");
        var b = Build(connectionId: "conn-b", receipts: receipts, userName: "li", userId: "u2");

        await a.Hub.Send(Ask(clientMessageId: "msg-shared"));
        await b.Hub.Send(Ask(clientMessageId: "msg-shared"));

        Assert.Equal(1, a.Harness.StreamCalls);
        Assert.Equal(1, b.Harness.StreamCalls);
        Assert.False(b.Caller.Any("Error"));
    }

    [Fact]
    public async Task 空文本时拒绝_不建会话不落消息()
    {
        // 绕过前端直连 Hub 时，空串会一路走到建会话、落一条空 user 消息并起一次 run。
        var rig = Build();

        await rig.Hub.Send(Ask(text: "   "));

        Assert.True(rig.Caller.Any("Error"));
        Assert.Equal(0, rig.Harness.StreamCalls);
        rig.Conversations.Verify(c => c.GetOrCreateAsync(
            It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task 模型未配置时当场告知_不白跑一次_run()
    {
        // 负控点：去掉 Llm 判空 → 会白跑一次 run、白落一条失败轨迹。
        var rig = Build(llm: false);

        await rig.Hub.Send(Ask());

        Assert.Equal(1, rig.Harness.CapabilityCalls);
        Assert.Equal(0, rig.Harness.StreamCalls);
        Assert.Contains("模型未配置", rig.Caller.First("Error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task 同一连接已有生成时第二次被拒()
    {
        // TryAdd 是连接级防抖，只保 Stop 能找到正确的 CTS；不能靠它挡同一会话的并发
        //（那是 Harness 的 ISessionRunGate 的事）。
        var reached = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var rig = Build(
            connectionId: "conn-concurrent",
            events: [new HarnessStreamEvent(HarnessStreamEventKind.TextDelta, Text: "答")],
            beforeStream: async () => { reached.TrySetResult(); await release.Task; });

        var first = rig.Hub.Send(Ask());
        await reached.Task;

        // 不直接 await 第二次：如果闸坏了，它会走进 StreamAsync 一起等 release，
        // 于是整个测试挂死而不是变红——挂死比红更难查。用 WhenAny 把「卡住」变成可断言的事实。
        var second = rig.Hub.Send(Ask());
        var settled = await Task.WhenAny(second, Task.Delay(1500));

        release.SetResult();
        await first;
        await second;

        Assert.Same(second, settled);
        Assert.True(rig.Caller.Any("Error"), "第二条不该被放行");
        Assert.Contains("已有生成在进行中", rig.Caller.First("Error").GetProperty("message").GetString());
    }

    // ── 正常链路 ───────────────────────────────────────────────

    [Fact]
    public async Task 正常一轮_推增量_落两条消息_以_Done_收尾()
    {
        var rig = Build(events:
        [
            new HarnessStreamEvent(HarnessStreamEventKind.TextDelta, Text: "你"),
            new HarnessStreamEvent(HarnessStreamEventKind.TextDelta, Text: "好"),
            new HarnessStreamEvent(HarnessStreamEventKind.Completed,
                Result: new HarnessRunResult(9, "conv-1", "你好", 1, "m", 5, [], AgentRunStatus.Succeeded)),
        ]);

        await rig.Hub.Send(Ask());

        // 增量一字不改地转出去
        Assert.Equal(2, rig.Caller.Sent.Count(s => s.Method == "ReceiveDelta"));

        // 会话确定后立刻建作用域，且带的是真实会话 id 与本次输入标识
        var begin = Assert.Single(rig.Scope.Begins);
        Assert.Equal(("wang", "conv-1", "msg-1"), begin);

        // user 与 assistant 各落一条；assistant 带 runId，回看历史才找得到执行过程
        rig.Conversations.Verify(c => c.AddMessageAsync("conv-1", "user", "查一下采购单", null), Times.Once);
        rig.Conversations.Verify(c => c.AddMessageAsync("conv-1", "assistant", "你好", 9), Times.Once);

        Assert.True(rig.Caller.Any("ReceiveConversation"));
        Assert.True(rig.Caller.Any("ReceiveDone"));
    }

    [Fact]
    public async Task 失败事件同时推终态与错误_两者不能少一个()
    {
        // 只有错误没有终态时，界面上的轨迹条会永远停在「运行中」。
        var rig = Build(events:
        [
            new HarnessStreamEvent(HarnessStreamEventKind.Failed,
                Error: "会话正忙", Status: AgentRunStatus.Failed, Code: "session_busy"),
        ]);

        await rig.Hub.Send(Ask());

        Assert.True(rig.Caller.Any("ReceiveStopped"));
        Assert.True(rig.Caller.Any("Error"));
        Assert.Equal("session_busy", rig.Caller.First("ReceiveStopped").GetProperty("code").GetString());
    }

    [Fact]
    public async Task 拒答时正文换成代码给的文案_且不推引用报告()
    {
        // 拒答是代码的结论，模型一个字都没产出；跑引用校验只会得到「全句无出处」，
        // 把一次正确的拒答计进无出处句比例。
        var rig = Build(events:
        [
            new HarnessStreamEvent(HarnessStreamEventKind.TextDelta, Text: "模型编的半句"),
            new HarnessStreamEvent(HarnessStreamEventKind.Completed,
                Result: new HarnessRunResult(9, "conv-1", "资料里没有依据。", 1, "m", 5, [],
                    AgentRunStatus.Succeeded, AgentRunCode.KnowledgeInsufficient)),
        ]);

        await rig.Hub.Send(Ask());

        Assert.True(rig.Caller.Any("ReceiveRefusal"));
        Assert.False(rig.Caller.Any("ReceiveCitations"));

        // 落库的是拒答文案，不是模型编的那半句
        rig.Conversations.Verify(c => c.AddMessageAsync("conv-1", "assistant", "资料里没有依据。", 9), Times.Once);
    }

    // ── 授权姿态 ───────────────────────────────────────────────

    [Fact]
    public void 授权写在类上_不靠全局默认策略()
    {
        // 改 Program.cs 的 FallbackPolicy 时，这里不会静默失守。
        // 负控点：删掉类上的 [Authorize] → 本条红。
        Assert.NotNull(typeof(AgentHub).GetCustomAttribute<AuthorizeAttribute>());
    }

    [Fact]
    public async Task 没有在跑的生成时_Stop_不抛()
    {
        var rig = Build();
        await rig.Hub.Stop();
        await rig.Hub.OnDisconnectedAsync(null);
    }
}
