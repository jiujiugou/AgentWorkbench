using System.Diagnostics;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using AgentWorkbench.Domain;
using AgentWorkbench.Persistence;
using AgentWorkbench.Runtime.Harness;
using AgentWorkbench.Shared.Options;
using AgentWorkbench.Webapi.Actions;
using AgentWorkbench.Webapi.Auth;
using AgentWorkbench.Webapi.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace AgentWorkbench.ApplicationTests.Flow;

/// <summary>
/// S01（你输入一句话）的验收装置。<b>一个方法 = 一个步骤功能</b>：方法名说的是「这一步做什么」，
/// 绿还是红由运行给出——名字不当断言用，断言在方法体里。
///
/// <b>三处各说一件事，互不重复</b>：方法名 = 步骤功能；注释 = 改哪里会红 + 边界；
/// <c>docs/运行期流程.md</c> = 为什么要有、不许留下什么、归谁。
///
/// <b>第 1 步曾经测不了，现在能测</b>：编号生成发生在浏览器（<c>web/src/stores/agent.ts</c>），
/// 直到 2026-11-27 本仓都没有可跑的前端装置，所以 <c>S01_01</c> 是一条 Skip、<c>stage_gate.py</c>
/// 报 BLOCKED。现在补上了 <c>web/tests/s01-input-id.spec.ts</c>（vitest + jsdom，零框架改动），
/// <c>S01_01</c> 调它跑、退出码即判定。仍验不了的是「重试间保持不变」——
/// 当前没有自动重发，那半句留在文档 §6.1 的缺口里，不写恒真的断言冒充它。
///
/// <b>编号 07 空缺是故意的</b>：第 7 步（同连接拒绝第二次发送）按文档切点归 S02
/// （S02「不许留下什么」里的「同连接已有生成」那一条），断言在 S02_08，本类不重复写第二份。
///
/// <b>哨兵</b>：名字带 <c>Sentinel</c> 的不是客户会受的伤，只提醒「改了要同步文档」，
/// 由 <c>stage_gate.py</c> 的 filter 排除，不计入这一格。
///
/// <b>层 × 方向（九步的坐标）</b>：本段只写这一格在 Host / Core 边界上的位置，
/// 不重复方法名的「功能」，也不重复文档里的「怕什么 / 不许留下什么」。
///
/// 判层：<b>把网页换成命令行或定时任务，这一步还成立吗</b>。
/// 成立 → <c>Core</c>；不成立 → <c>Host</c>；两边都不纯、正在换形状 → <c>边界</c>。
/// 注意这是**两把尺子**，别混用：这一把「换入口还成立吗」判 Host / Core；
/// 另一把「换域还成立吗」判 Core / 域。后者原写在 <c>docs/归属判据.md</c>，
/// 该文件已不在工作区——判据内容就地保留在下面两行，不再引用路径。
/// 这把尺子的结论：换入口就不成立 → <c>Host</c>，因为「编号在点击时生成」是网页才有的动作。
///
/// 判方向：<c>请求</c> = 值往里送；<c>结果</c> = 值往外送；
/// <c>闸门</c> = 值没走，只决定放不放行 / 释放不释放。
///
/// 01 点击生成编号　　　　　　Host　　请求
/// 02 组装成请求　　　　　　　Host　　请求
/// 03 缺编号拒绝　　　　　　　Host　　闸门
/// 04 空输入不进后续　　　　　Host　　闸门
/// 05 文本原样交给模型　　　　边界　　请求　<c>ChatRequest.Text</c> → 落库 user 消息 + <c>HarnessRunRequest.Input</c>
/// 06 编号带进身份作用域　　　边界　　请求　<c>clientMessageId</c> → <c>IActionSubjectScope.Begin</c>
/// 07 （空缺，归 S02）　　　　—　　　—
/// 08 失败后释放连接　　　　　Host　　闸门
/// 09 同编号跨连接各跑一次　　Host　　不参与（哨兵）
///
/// <b>结论</b>：九步里没有一步属 <c>Core</c>。S01 全在「进去」那半——请求在 Host 成形、
/// 边界换形状，Core 从 <c>AgentHub</c> 调 <c>StreamAsync</c> 才开始（S02 / S03）；
/// 结果侧在 S10 的 <c>ReceiveDelta</c> 回显，同样落在 Host。
///
/// 02 采用「值里还有网页味道」的判法：<c>ChatRequest</c> 是 SignalR 入参，换入口就得重拼。
/// 若改按「离开浏览器即进内核」的位置判，02 / 05 / 06 必须一起改成「边界」，不得只改一格。
///
/// 纪律：行为断言，不是源码字符串断言；每条都写明了改哪里会红。恒真的绿等于没验。
/// </summary>
public sealed class S01ContractTests
{
    // [S01-01] 编号生成发生在 web/src/stores/agent.ts（dispatch 里 crypto.randomUUID）。
    // 这一格曾经是 Skip：本仓没有可跑的前端装置。2026-11-27 补上：
    // web/tests/s01-input-id.spec.ts（vitest + jsdom），本方法调 vitest 跑它，退出码即判定。
    //
    // 断言的是当前真实行为：每次点击一个非空 UUID、两次输入不共用、编号随 Send 发出。
    // 「重试间保持不变」这半句仍验不了——当前没有自动重发，见 docs/...§6.1 的 S01 缺口。
    // 负控：把 dispatch 里的 clientMessageId 改成常量 '' 或删掉该字段 → 前端判据红，本条红。
    [Fact]
    public void S01_01_点击时生成本次输入编号()
    {
        var web = Path.Combine(RepoRoot(), "web");
        var runner = Path.Combine(web, "node_modules", "vitest", "vitest.mjs");
        Assert.True(
            File.Exists(runner),
            $"前端判据装置缺失：先 cd web && npm ci（找不到 {runner}）");

        var psi = new ProcessStartInfo("node")
        {
            WorkingDirectory = web,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(runner);
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add("tests/s01-input-id.spec.ts");

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("起不了 node 进程：检查 node 是否在 PATH 上");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        Assert.True(process.ExitCode == 0,
            $"前端判据失败（exit {process.ExitCode}）：\n{stdout}\n{stderr}");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AgentWorkbench.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到仓库根（AgentWorkbench.slnx）");
    }

    // [S01-02] 协议契约：编号是必填字段。缺省时反序列化为 null，由 Hub 拒绝（S01_03）。
    // 负控（2026-11-27 已验）：给构造器加默认值 `= ""` → 本条第三段红。
    // 另两条未实跑、按源码推断也会红：删掉 ClientMessageId 属性 / 改 JSON 名字。
    // **不用 typeof(string) 判可空**：可空引用在运行时反射里仍是 string，
    // 那条断言对 `string?` 同样为真，是假防护（2026-11-14 修）。
    [Fact]
    public void S01_02_把一次输入组装成请求时编号必填()
    {
        var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        // 缺编号：必须落到 null，不能落成空串或默认值——否则 Hub 的必填校验永远不触发。
        var missing = JsonSerializer.Deserialize<ChatRequest>(
            """{"conversationId":"c1","text":"查一下 PO-1"}""", opts);
        Assert.NotNull(missing);
        Assert.Null(missing!.ClientMessageId);

        // 带编号：必须读得出来。抓的是「字段改名 / 大小写对不上」——
        // 只验缺失那条抓不到这类错误，因为它本来就期望 null。
        var given = JsonSerializer.Deserialize<ChatRequest>(
            """{"conversationId":"c1","text":"查一下 PO-1","clientMessageId":"m-s01-02"}""", opts);
        Assert.Equal("m-s01-02", given!.ClientMessageId);

        // 构造器上不能有默认值：有默认值就等于「编号可缺省」，前端漏传也不会被发现。
        var p = typeof(ChatRequest).GetConstructors().Single()
            .GetParameters().Single(x => x.Name == nameof(ChatRequest.ClientMessageId));
        Assert.False(p.HasDefaultValue);
    }

    // [S01-03] 负控：在缺编号的拒绝路径里补发 ReceiveStopped / ReceiveDone → 本条红。
    [Fact]
    public async Task S01_03_缺编号时拒绝并提示()
    {
        var (hub, harness, conversations, scope, caller) = BuildHub("conn-s01-03");

        await hub.Send(new ChatRequest(null, "查一下 PO-1", string.Empty));

        AssertErrorOnce(caller);
        AssertNoSideEffects(harness, conversations, scope);
        AssertNoTerminalState(caller);
    }

    // [S01-04] 边界：前端已 trim 拦一道，这里验的是「绕过前端直连 Hub 也拦得住」。
    // 负控：删掉 AgentHub.RunAsync 里的空文本判空 → 本条红。
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task S01_04_空输入时不进后续(string text)
    {
        var (hub, harness, conversations, scope, caller) = BuildHub("conn-s01-04-" + text.Length);
        SetReady(harness, conversations, "conv-s01-04");
        harness.Setup(h => h.StreamAsync(It.IsAny<HarnessRunRequest>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("probe-stop-if-not-blocked"));

        await hub.Send(new ChatRequest(null, text, "m-s01-04"));

        AssertNoSideEffects(harness, conversations, scope);
        AssertNoTerminalState(caller);
    }

    // [S01-05] 负控：Hub 里对 request.Text 做 Trim / 替换 → 本条红
    // （改了会让界面消息与模型输入不是同一句话）。
    [Fact]
    public async Task S01_05_把文本原样交给模型()
    {
        const string text = "  查一下 PO-1  ";
        var (hub, harness, conversations, _, _) = BuildHub("conn-s01-05");
        HarnessRunRequest? captured = null;

        SetReady(harness, conversations, "conv-s01-05");
        harness.Setup(h => h.StreamAsync(It.IsAny<HarnessRunRequest>(), It.IsAny<CancellationToken>()))
            .Callback<HarnessRunRequest, CancellationToken>((r, _) => captured = r)
            .Throws(new InvalidOperationException("probe-stop-after-request"));

        await hub.Send(new ChatRequest(null, text, "m-s01-05"));

        conversations.Verify(c => c.AddMessageAsync("conv-s01-05", "user", text), Times.Once);
        Assert.NotNull(captured);
        Assert.Equal(text, captured.Input);
    }

    // [S01-06] 边界（2026-11-11 实测）：编号只到作用域——HarnessRunRequest 只有
    // SessionId / Input / Instructions / Approver，没有编号字段。工具环取编号走
    // IActionSubjectScope → IActionOriginProvider，不经过 run 请求。
    // 负控：Begin 少传 clientMessageId（改成随机值 / 空）→ 本条红。
    [Fact]
    public async Task S01_06_把编号带进身份作用域()
    {
        const string messageId = "m-s01-06";
        var (hub, harness, conversations, scope, _) = BuildHub("conn-s01-06");

        SetReady(harness, conversations, "conv-s01-06");
        harness.Setup(h => h.StreamAsync(It.IsAny<HarnessRunRequest>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("probe-stop-after-scope"));

        await hub.Send(new ChatRequest(null, "查一下 PO-1", messageId));

        scope.Verify(s => s.Begin(It.IsAny<string?>(), "conv-s01-06", messageId), Times.Once);
    }

    // 第 7 步（同连接拒绝第二次发送）归 S02：文档 S02「不许留下什么」写明了「同连接已有生成」
    // 属于入口前拒绝，连接闸在这个范围内。黑盒断言见 S02_08，此处不重复。

    // [S01-08] 负控：删掉 RunAsync 的 finally 里 Generations.TryRemove → 本条红
    // （第二次进不到探活，用户永远卡在「生成中」）。
    [Fact]
    public async Task S01_08_失败后释放连接()
    {
        var (hub, harness, conversations, _, _) = BuildHub("conn-s01-08");
        SetReady(harness, conversations, "conv-s01-08");
        harness.Setup(h => h.StreamAsync(It.IsAny<HarnessRunRequest>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("invoke-failed"));

        await hub.Send(new ChatRequest(null, "第一句", "m-s01-08a"));
        await hub.Send(new ChatRequest(null, "第二句", "m-s01-08b"));

        // 探活发生在占闸之后：两次都到探活，说明第二次没被连接闸挡住。
        harness.Verify(h => h.GetCapabilitiesAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    // [S01-09] 边界：记录现状，不是判据——当前只有连接级 Generations，没有输入级去重，
    // 所以同一编号跨两条连接会各跑一次。文档 S01「不归本格」明写：开重放之前必须先做输入级去重
    // （`action_idempotency` 只护动作，不护 run），键 = 认证主体 + 编号。
    // 负控：在 Hub 里加一层按 (subject, clientMessageId) 的去重 → 本条红，提示必须同步改文档。
    [Fact]
    public async Task S01_09_Sentinel_同一编号跨连接各跑一次()
    {
        const string messageId = "m-s01-09";
        var (hubA, harnessA, conversationsA, _, _) = BuildHub("conn-s01-09a");
        var (hubB, harnessB, conversationsB, _, _) = BuildHub("conn-s01-09b");
        SetReady(harnessA, conversationsA, "conv-s01-09a");
        SetReady(harnessB, conversationsB, "conv-s01-09b");
        harnessA.Setup(h => h.StreamAsync(It.IsAny<HarnessRunRequest>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("probe-stop-a"));
        harnessB.Setup(h => h.StreamAsync(It.IsAny<HarnessRunRequest>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("probe-stop-b"));

        await hubA.Send(new ChatRequest(null, "同一句话", messageId));
        await hubB.Send(new ChatRequest(null, "同一句话", messageId));

        harnessA.Verify(h => h.StreamAsync(It.IsAny<HarnessRunRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        harnessB.Verify(h => h.StreamAsync(It.IsAny<HarnessRunRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── 装配 / 断言 ────────────────────────────────────────────────

    private static void SetReady(
        Mock<IAgentHarness> harness,
        Mock<IConversationRepository> conversations,
        string conversationId)
    {
        harness.Setup(h => h.GetCapabilitiesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HarnessCapabilities(true, true, true, true, []));
        conversations.Setup(c => c.GetOrCreateAsync(
                It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(new ConversationRecord
            {
                Id = conversationId,
                TenantId = "tenant-1",
                UserId = "user-1",
            });
    }

    private static void AssertErrorOnce(Mock<ISingleClientProxy> caller)
        => caller.Verify(
            c => c.SendCoreAsync("Error", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()),
            Times.Once);

    private static void AssertNoTerminalState(Mock<ISingleClientProxy> caller)
    {
        foreach (var terminal in new[] { "ReceiveStopped", "ReceiveDone", "ReceiveRefusal" })
        {
            caller.Verify(
                c => c.SendCoreAsync(terminal, It.IsAny<object?[]>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    private static void AssertNoSideEffects(
        Mock<IAgentHarness> harness,
        Mock<IConversationRepository> conversations,
        Mock<IActionSubjectScope> scope)
    {
        harness.Verify(h => h.GetCapabilitiesAsync(It.IsAny<CancellationToken>()), Times.Never);
        harness.Verify(h => h.StreamAsync(It.IsAny<HarnessRunRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        conversations.Verify(c => c.GetOrCreateAsync(
            It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        conversations.Verify(c => c.AddMessageAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        scope.Verify(s => s.Begin(
            It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    private static ClaimsPrincipal Principal() => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, "user-1"),
        new Claim(CurrentUser.TenantIdClaim, "tenant-1"),
        new Claim(ClaimTypes.Name, "wang"),
    ], "test"));

    private static (
        AgentHub Hub,
        Mock<IAgentHarness> Harness,
        Mock<IConversationRepository> Conversations,
        Mock<IActionSubjectScope> Scope,
        Mock<ISingleClientProxy> Caller) BuildHub(string connectionId)
    {
        var harness = new Mock<IAgentHarness>();
        var conversations = new Mock<IConversationRepository>();
        var scope = new Mock<IActionSubjectScope>();
        var caller = new Mock<ISingleClientProxy>();
        caller.Setup(c => c.SendCoreAsync(
                It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var clients = new Mock<IHubCallerClients>();
        clients.SetupGet(c => c.Caller).Returns(caller.Object);

        var context = new Mock<HubCallerContext>();
        context.SetupGet(c => c.ConnectionId).Returns(connectionId);
        context.SetupGet(c => c.ConnectionAborted).Returns(CancellationToken.None);
        context.SetupGet(c => c.User).Returns(Principal());

        var hub = new AgentHub(
            harness.Object,
            conversations.Object,
            Options.Create(new ProviderOptions()),
            Options.Create(new KnowledgeOptions()),
            scope.Object,
            NullLogger<AgentHub>.Instance)
        {
            Context = context.Object,
            Clients = clients.Object,
        };

        return (hub, harness, conversations, scope, caller);
    }
}
