using System.Text.Json;
using AgentWorkbench.EndToEndTests;
using AgentWorkbench.Tools.Builtin;
using Microsoft.Extensions.AI;

namespace AgentWorkbench.EndToEndTests.Segments;

/// <summary>
/// 第二格：搞清楚"你是谁、你在哪个会话里"。共九步。
///
/// <b>九步分别落在哪里</b>：
/// <code>
///   第 1 步  登录换 cookie     AuthenticateAsync
///   第 2 步  带 cookie 建连接  RuntimeFlowChainTests.SendAndWaitAsync → fixture.ConnectAsync
///   第 3 步  判是否已认证      S01Segments.AssertAccepted        ← 成功路径上只看"没出错"
///   第 4 步  从声明取身份      AssertIdentityAndText
///   第 5 步  占连接槽位        （无独立观察点）                    ← 前置，见下
///   第 6 步  模型探活          AssertCapabilities
///   第 7 步  取或建会话        ResolveConversation
///   第 8 步  建身份作用域      与第一格第 7 步同一次 Begin          ← 见下
///   第 9 步  交给运行循环      （无独立观察点，表现为第三格开始计时）
/// </code>
///
/// 两处需要解释：
/// <b>第 5 步</b>占连接槽位，目的是"同一条连接同时只跑一个 run"。成功路径上它没有任何痕迹，
/// 只有并发时才有；验它在 Host/Hubs/AgentHubTests 的「同一连接已有生成时第二次被拒」。
/// <b>第 8 步</b>建身份作用域，和第一格第 7 步是<b>同一次</b>调用——代码里 Begin 只调一次，
/// 文档拆两行是因为它同时服务两条线：编号线（第一格）和身份线（第二格）。
/// </summary>
public static class S02Segments
{
    /// <summary>
    /// 覆盖第 1 步。
    ///
    /// 第 1 步 · 登录换 cookie：真登录，不是伪造身份头。
    /// 这条 cookie 是后面所有"身份来自声明"的前提；没有它，第 2 步建连接会被直接拒。
    /// </summary>
    public static async Task AuthenticateAsync(ChainState chain, ChainFixture fixture)
    {
        chain.Cookie = await fixture.LoginAsync();
    }

    /// <summary>
    /// 覆盖第 7 步。
    ///
    /// 第 7 步 · 取或建会话：客户端发请求时会话号传的是空值，服务端在库里找一条已有的、
    /// 没有就新建。所以这里拿到一个非空的号，就等于确认了"服务端真在库里建/找了一条会话"，
    /// 不是客户端随便报一个号就认。
    /// </summary>
    public static void ResolveConversation(ChainState chain, ChainFixture fixture)
    {
        // 会话号从事件里取，不用查库；fixture 留着是为了签名一致。
        var payload = RequirePayload(chain, "ReceiveConversation");

        using var doc = JsonDocument.Parse(payload);
        Assert.True(doc.RootElement.TryGetProperty("conversationId", out var id),
            "会话事件必须带会话号");
        var conversationId = id.GetString();

        // 非空 = 服务端真给了号，而不是把客户端传的空值原样回显。
        Assert.False(string.IsNullOrWhiteSpace(conversationId),
            "会话号应由服务端生成，不能是客户端传进来的空值");

        chain.ConversationId = conversationId!;
    }

    /// <summary>
    /// 覆盖第 4 步。顺带验第一格第 6 步（原文原样）——观察点在这里，所以合在一起看。
    ///
    /// 第 4 步 · 身份从声明取，不从请求体取：库里那条会话的两个归属列都非空，
    ///   用户列是登录用户的内部编号（GUID）。客户端发来的请求体里根本没有身份字段，
    ///   这两列还能填上，只能是服务端从登录凭据里取的。
    /// 第一格第 6 步 · 原文原样：模型第一轮收到的消息里，有一条正文与原文逐字相等。
    ///
    /// 这条抓的是"身份被请求体带偏"：如果哪天允许客户端传 userId，客户端就能冒充别人，
    /// 而这两个断言会因为"用的是自己的号"照样绿。越权那一面靠两处守：
    /// Host/Auth/CurrentUserTests（租户与用户只从声明取、缺了就抛）与
    /// Core/Tools/Builtin/ProposeActionToolTests（参数里塞身份也不认）。
    /// 这里只保证"身份确实来自服务端"。
    /// </summary>
    public static void AssertIdentityAndText(ChainState chain, ChainFixture fixture)
    {
        // 第 4 步 · 会话的两个归属列由服务端从声明写入。
        var (tenantId, userId) = fixture.QueryConversationOwner(chain.ConversationId);
        Assert.False(string.IsNullOrWhiteSpace(tenantId), "会话必须归属到某个租户");
        Assert.False(string.IsNullOrWhiteSpace(userId), "会话必须归属到某个用户");
        // 用户列存的是内部编号（GUID），不是登录名。登录名 wang 只存在于登录凭据里，不落这一列。
        Assert.True(Guid.TryParse(userId, out _), "会话的用户列应是登录凭据里的内部用户编号");
        chain.TenantId = tenantId;

        // 第一格第 6 步 · 原文原样进模型第一轮请求：既不裁剪，也不加前缀后缀。
        var requests = fixture.ModelFactory.Client.Requests;
        Assert.NotEmpty(requests);
        var firstRoundTexts = requests[0]
            .SelectMany(m => m.Contents)
            .OfType<TextContent>()
            .Select(c => c.Text ?? string.Empty)
            .ToList();
        Assert.Contains(chain.Text, firstRoundTexts);
    }

    /// <summary>
    /// 覆盖第 6 步。
    ///
    /// 第 6 步 · 模型探活：模型收到的工具清单非空，而且里面有动作提交入口。
    /// 如果模型不可用，服务端在这一步之前就会返回"出错"，压根不会有"模型收到过请求"这件事。
    /// 所以"清单存在"本身就是"这一关过了"的证据。
    /// </summary>
    public static void AssertCapabilities(ChainState chain, ChainFixture fixture)
    {
        // 清单在模型快照里，不从交接物读；chain 留着是为了签名一致。
        var tools = fixture.ModelFactory.Client.LastOptions?.Tools;
        Assert.NotNull(tools);
        Assert.NotEmpty(tools);

        var names = tools!.OfType<AIFunction>().Select(f => f.Name).ToList();
        Assert.Contains(ProposeActionTool.ToolName, names);
    }

    /// <summary>按事件名取原始内容。事件本身不在，说明这一格的前提就断了，后面无从谈起。</summary>
    private static string RequirePayload(ChainState chain, string eventName)
    {
        var index = chain.Events.FindIndex(e => e.Name == eventName);
        Assert.True(index >= 0, $"缺少 {eventName} 事件");
        return chain.Events[index].Payload;
    }
}
