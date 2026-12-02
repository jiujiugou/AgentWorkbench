using System.Buffers;
using System.Text;
using System.Text.Json;
using AgentWorkbench.EndToEndTests;
using AgentWorkbench.Tools.Builtin;

namespace AgentWorkbench.EndToEndTests.Segments;

/// <summary>
/// 第五格：把"模型想做什么"变成一条规范的请求，并算出一个能反查的请求号。共六步。
///
/// <b>六步分别落在哪里</b>：
/// <code>
///   第 1 步  唯一入口，畸形参数直接拒   AssertActionRequestShape  ← 只验了"合法通过"那半
///   第 2 步  身份从作用域取            AssertActionRequestShape
///   第 3 步  组成 ActionRequest        AssertActionRequestShape
///   第 4 步  算请求号 Derive           DeriveRequestId
///   第 5 步  重复触发收敛到同号         AssertIdempotencyDerivation
///   第 6 步  交给网关                 （表现为动作流水里有这条请求的记录）
/// </code>
///
/// <b>这一格是整条链的枢纽。</b> 第一格拿到的编号、第二格确认的会话号，
/// 在这里被一起算进请求号。从这一刻起，"这是哪次输入触发的动作"可以在库里查到，
/// 不再只活在内存里。
/// </summary>
public static class S05Segments
{
    /// <summary>
    /// 覆盖第 1 步的前半、第 2 步、第 3 步。
    ///
    /// 第 1 步 · 唯一入口：参数必须是 JSON 对象。非对象、缺字段的在入口就被拒，进不了网关。
    /// <b>这里只验了"合法参数通过"那一支</b>；"畸形参数被拒且不递单"由
    /// Core/Tools/Builtin/ProposeActionToolTests 守。
    /// 第 2 步 · 身份从作用域取：拿"会话号 + 编号 + 动作键 + 参数"重算一个请求号，
    ///   按这个号能在动作流水里查到记录。查得到 = 用的就是登录态的身份，
    ///   不是模型自己塞在参数里的同名字段（塞了也白塞，算不出这个号）。
    /// 第 3 步 · 组成请求：动作名和参数原样进请求，没被裁剪、没被改写。
    /// </summary>
    public static void AssertActionRequestShape(ChainState chain, ChainFixture fixture)
    {
        using var argsDoc = JsonDocument.Parse(chain.ArgumentsJson);
        // 第 1 步 · 参数必须是对象（"非对象被拒"那一支见方法注释）。
        Assert.Equal(JsonValueKind.Object, argsDoc.RootElement.ValueKind);

        // 第 2 步 · 按作用域里的值重算号，能查到记录 = 用的就是作用域身份。
        var requestId = DeriveFrom(chain);
        var rows = fixture.QueryTraceRows(requestId);
        Assert.NotEmpty(rows);

        // 第 3 步 · 动作名和参数原样进请求。
        var expectedArguments = ActionRequestId.Canonicalize(argsDoc.RootElement);
        Assert.All(rows, row =>
        {
            Assert.Equal(chain.ActionKey, row.Intent);
            Assert.NotNull(row.Arguments);
            using var rowDoc = JsonDocument.Parse(row.Arguments!);
            Assert.Equal(expectedArguments, ActionRequestId.Canonicalize(rowDoc.RootElement));
        });
    }

    /// <summary>
    /// 覆盖第 4 步，顺带证明第 6 步（已经交给网关了）。
    ///
    /// 第 4 步 · 算请求号：按"会话号 + 编号 + 动作键 + 参数"算出号，写回交接物。
    /// 第 6 步 · 交给网关：按这个号在动作流水里查得到记录，说明请求已经进了网关。
    ///
    /// 这一步是整条链"编号真的流到磁盘"的唯一机器可验形式——
    /// 用户那次点击的编号，此刻变成了库里一个可查询的主键。
    /// </summary>
    public static string DeriveRequestId(ChainState chain, ChainFixture fixture)
    {
        // 这里特意不调被测的算号函数来算预期值，而是把固定输入下的正确答案写死。
        // 为什么：如果测试和生产都调同一个函数算号，那函数被改坏时两边一起错、测试照样绿。
        // 实测验证过——把它中间一个输入换成常量，两条链全绿。这条断言就是补那个洞。
        // 下面这个值用独立的哈希实现算出，与被测代码无关。
        using var goldenDoc = JsonDocument.Parse("{\"b\":2,\"a\":1}");
        Assert.Equal("4672f5557ec9b21bec30748ff51dab14",
            ActionRequestId.Derive("golden-session", "golden-message", "lab.query", goldenDoc.RootElement));

        var requestId = DeriveFrom(chain);
        // 第 4 步 · 请求号是定长的小写十六进制串，不是随机 GUID——否则同样输入会得到不同号。
        Assert.Equal(ActionRequestId.Length, requestId.Length);
        Assert.Equal(requestId.ToLowerInvariant(), requestId);

        chain.RequestId = requestId;

        // 第 6 步 · 编号真的流到了磁盘：查得到这条请求的记录，说明它进了网关。
        Assert.NotEmpty(fixture.QueryTraceRows(requestId));
        return requestId;
    }

    /// <summary>
    /// 覆盖第 5 步。
    ///
    /// 第 5 步 · 重复触发收敛到同号：同样的输入算两次，号必须一样；
    ///   参数只是键序不同，号也必须一样；参数真变了，号必须变。
    ///
    /// 为什么两头都要：同号是防重复提交的前提（同一请求重试不会做出两个动作），
    /// 换号是防误吞的前提（用户改了参数重发，不能被当成重复丢掉）。
    /// 这两个要求方向相反，任一方向写错都会出事。
    ///
    /// 这是纯函数断言，不依赖 run，也不读库。
    /// </summary>
    public static void AssertIdempotencyDerivation(ChainState chain, ChainFixture fixture)
    {
        using var doc = JsonDocument.Parse(chain.ArgumentsJson);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);

        var first = ActionRequestId.Derive(
            chain.ConversationId, chain.MessageId, chain.ActionKey, doc.RootElement);
        var second = ActionRequestId.Derive(
            chain.ConversationId, chain.MessageId, chain.ActionKey, doc.RootElement.Clone());

        // 第 5 步 · 同样的输入，两次算出来必须一样。
        Assert.Equal(first, second);

        // 第 5 步 · 参数只是键的顺序不同，算出来也必须一样——
        //   否则客户端换个序列化顺序就会被当成新请求。
        var reordered = RewriteObject(chain.ArgumentsJson, reverse: true);
        using var reorderedDoc = JsonDocument.Parse(reordered);
        Assert.Equal(
            ActionRequestId.Canonicalize(doc.RootElement),
            ActionRequestId.Canonicalize(reorderedDoc.RootElement));
        Assert.Equal(first, ActionRequestId.Derive(
            chain.ConversationId, chain.MessageId, chain.ActionKey, reorderedDoc.RootElement));

        // 第 5 步 · 参数真变了，就必须换号，不能被当成重复而吞掉。
        var changed = RewriteObject(
            chain.ArgumentsJson, reverse: false, extraProperty: "__probe_param_changed");
        using var changedDoc = JsonDocument.Parse(changed);
        Assert.NotEqual(first, ActionRequestId.Derive(
            chain.ConversationId, chain.MessageId, chain.ActionKey, changedDoc.RootElement));
    }

    /// <summary>用交接物里的四个输入重算请求号。只读，不改交接物。</summary>
    private static string DeriveFrom(ChainState chain)
    {
        using var doc = JsonDocument.Parse(chain.ArgumentsJson);
        return ActionRequestId.Derive(
            chain.ConversationId, chain.MessageId, chain.ActionKey, doc.RootElement);
    }

    /// <summary>
    /// 把参数换个键序重写（reverse），或追加一个新参数（extraProperty）。
    /// 用来构造"意思一样但键序不同"和"参数确实变了"两种输入，验证算号的两条规则。
    /// </summary>
    private static string RewriteObject(string json, bool reverse, string? extraProperty = null)
    {
        using var doc = JsonDocument.Parse(json);
        var properties = doc.RootElement.EnumerateObject().ToList();
        if (reverse) properties.Reverse();

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in properties)
            {
                writer.WritePropertyName(property.Name);
                property.Value.WriteTo(writer);
            }
            if (extraProperty is not null)
                writer.WriteNumber(extraProperty, 1);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
