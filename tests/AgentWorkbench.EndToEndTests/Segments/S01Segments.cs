using System.Text.Json;
using AgentWorkbench.EndToEndTests;
using AgentWorkbench.Tools.Builtin;
using Microsoft.Extensions.AI;

namespace AgentWorkbench.EndToEndTests.Segments;

/// <summary>
/// 第一格：用户点发送，服务端把这句话接住。共七步。
///
/// <b>七步分别落在哪里</b>（跨了三个文件，这是按格分文件的代价，不是漏写）：
/// <code>
///   第 1 步  生成编号        PrepareInput
///   第 2 步  组装请求        PrepareInput
///   第 3 步  发出 Send       RuntimeFlowChainTests.SendAndWaitAsync
///   第 4 步  判编号非空      AssertAccepted            ← 成功路径上只能间接看
///   第 5 步  判文本非空      AssertAccepted            ← 同上
///   第 6 步  原文原样        S02Segments.AssertIdentityAndText  ← 观察点在模型请求里
///   第 7 步  编号进作用域    S05Segments.DeriveRequestId       ← 编号算进请求号才算落地
/// </code>
///
/// 为什么这样散：每一步的"证据"出现在不同地方。编号在客户端、请求在编排层、
/// 判空的结果只能从"没被拒"反推、原文和编号要等模型请求和动作流水出现才看得到。
/// 硬把七步塞进一个方法，会变成一串没地方落脚的断言。
/// </summary>
public static class S01Segments
{
    /// <summary>
    /// 脚本模型的固定答复。本格不验正文，只要求 run 能收尾；
    /// 第十格要把"用户看到的"和"存下来的"横向比对，届时用它当预期值。
    /// </summary>
    public const string ScriptedReply = "贯通段答复：输入已接收，动作已提交。";

    /// <summary>
    /// 覆盖第 1 步和第 2 步。
    ///
    /// 第 1 步 · 生成编号：模拟浏览器点下发送那一刻拿到的号。
    ///   整条链后面靠它回答"这是哪次输入"，所以必须由发起方给。
    ///   服务端自己造号，就永远对不上"用户的哪一次点击"。
    /// 第 2 步 · 组装请求：把编号、原文、要调的动作装在一起；
    ///   同时把脚本模型安排好（第一轮发工具调用，第二轮给正文）。
    /// </summary>
    public static void PrepareInput(
        ChainState chain, ChainFixture fixture, string actionKey, string argumentsJson, string text)
    {
        // 第 1 步 · 生成编号。客户端侧生成，后面一路穿到数据库。
        chain.MessageId = Guid.NewGuid().ToString();

        // 第 2 步 · 组装请求。原文只在这里写一次，后面所有"一字不改"的断言都拿它当标准。
        chain.Text = text;
        chain.ActionKey = actionKey;
        chain.ArgumentsJson = argumentsJson;

        // 第 2 步（续）· 脚本模型按这次的动作回放：第一轮发工具调用，第二轮给答复正文。
        fixture.ModelFactory.Configure(actionKey, argumentsJson, ScriptedReply);
    }

    /// <summary>
    /// 覆盖第 4 步和第 5 步。第 3 步（发出）在编排层，不在这里。
    ///
    /// 这两步在成功路径上<b>没有独立的观察点</b>——它们的"通过"表现就是"没发生坏事"：
    ///   第 4 步判编号非空，不通过会推"拒绝"事件；
    ///   第 5 步判文本非空，不通过也会推"拒绝"事件。
    /// 所以两步合成一组断言。真要验它们"拒得对不对"，去 Flow/S01ContractTests 的
    /// 缺编号、空文本两条负例——那边能单独构造条件、单独看红。
    ///
    /// 这里能证明的只有一件事：正常输入没有被这两道判空误杀。
    /// </summary>
    public static void AssertAccepted(ChainState chain, ChainFixture fixture, string donePayload)
    {
        // 本方法只看事件和完成载荷，不查库；fixture 留着是为了和其它段签名一致。
        var names = chain.EventNames;

        // 第 4 步 · 判编号非空：没被拒 = 通过了。
        //   反过来不成立——这两条绿只说明没误杀，说明不了判空本身有效。
        //   判空整个被删掉，这里照样绿。有效性在 Host/Hubs/AgentHubTests：
        //   「缺输入标识时拒绝」和「空文本时拒绝」两条负例。
        Assert.DoesNotContain("ReceiveRefusal", names);
        // 第 5 步 · 判文本非空：同上，只能看"没被拒"。
        Assert.DoesNotContain("ReceiveStopped", names);
        // 第二格第 3 步 · 未认证会直接返回"出错"，不占连接位、不起 run。
        Assert.DoesNotContain("Error", names);

        // 能走到"完成"，说明前面几关都放行了。
        Assert.NotEmpty(chain.Events);
        Assert.Equal("ReceiveDone", chain.Events[^1].Name);

        using var doc = JsonDocument.Parse(donePayload);
        var root = doc.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);

        // 完成载荷的形状实测是 {messageId, conversationId, run}，三样缺一不可。
        Assert.True(root.TryGetProperty("messageId", out var messageId), "完成事件必须带 messageId");
        Assert.False(string.IsNullOrWhiteSpace(messageId.GetString()), "完成事件里的 messageId 不能为空");
        Assert.True(root.TryGetProperty("conversationId", out var conversationId), "完成事件必须带会话号");
        Assert.False(string.IsNullOrWhiteSpace(conversationId.GetString()), "完成事件里的会话号不能为空");

        // run 摘要：成功的、且至少调用过一轮模型。
        Assert.True(root.TryGetProperty("run", out var run), "完成事件必须带 run 摘要");
        Assert.Equal(JsonValueKind.Object, run.ValueKind);
        Assert.True(run.TryGetProperty("status", out var status), "run 摘要必须带 status");
        Assert.Equal("succeeded", status.GetString());
        Assert.True(run.TryGetProperty("iterations", out var iterations), "run 摘要必须带 iterations");
        Assert.True(iterations.GetInt32() >= 1, "跑完至少调用过一次模型");

        // 存一份给后面的格用。Clone 之后不随这里的 doc 一起释放。
        chain.DonePayload = root.Clone();
    }
}
