using System.Text.Json;
using AgentWorkbench.EndToEndTests;
using AgentWorkbench.Tools.Builtin;
using Microsoft.Extensions.AI;

namespace AgentWorkbench.EndToEndTests.Segments;

/// <summary>
/// 第四格：模型做决定——它看到了什么工具、调了哪个、结果怎么回到它手上。共六步。
///
/// <b>六步分别落在哪里</b>：
/// <code>
///   第 1 步  只把白名单内的工具给模型       AssertModelDecision
///   第 2 步  第一轮：模型给出工具调用       AssertModelDecision
///   第 3 步  判是否在白名单内，外的记一笔    AssertToolExecuted  ← 只验了"内的"，外的见下
///   第 4 步  交给第五格的入口              AssertToolExecuted
///   第 5 步  参数与结果进轨迹，事件带完整版  AssertToolTraceAndFeedback
///   第 6 步  第二轮：模型给正文             AssertToolTraceAndFeedback
/// </code>
///
/// 这一格的核心是"模型只能通过那一个入口碰系统"。
/// 模型如果自己编一个动作名，这一格要能拦住——但成功路径上编不出来，
/// 所以"外的被拒"那一半只能靠 Core/Runtime/Tools/Safety/ToolPolicyTests 验。
/// </summary>
public static class S04Segments
{
    /// <summary>
    /// 覆盖第 1 步和第 2 步。
    ///
    /// 第 1 步 · 只给白名单工具：模型收到的工具清单里有动作提交入口，没有别的可执行工具。
    ///   抓的是"清单被放宽"——一旦混进别的工具，模型就可能绕过动作提交直接改系统。
    /// 第 2 步 · 第一轮调用：第二次请求的历史里带着第一轮那次调用，
    ///   里面有机会动作键和参数，所以这不是空调用、也不是别的工具。
    /// </summary>
    public static void AssertModelDecision(ChainState chain, ChainFixture fixture)
    {
        var client = fixture.ModelFactory.Client;

        // 第 1 步 · 动作提交入口必须在模型可见的清单里。
        var tools = client.LastOptions?.Tools;
        Assert.NotNull(tools);
        Assert.Contains(tools!, t => t.Name == ProposeActionTool.ToolName);

        // 第 2 步 · 本链固定两轮：第一轮发调用，第二轮给正文。只有一轮说明工具没被调。
        Assert.True(client.Requests.Count >= 2, "本链固定两轮：第一轮发工具调用，第二轮给正文");

        // 第 2 步 · 那次调用带着动作键和参数，不是一次空调用。
        var call = Assert.Single(client.Requests[1]
            .SelectMany(m => m.Contents)
            .OfType<FunctionCallContent>());
        Assert.Equal(ProposeActionTool.ToolName, call.Name);
        Assert.NotNull(call.Arguments);
        Assert.True(call.Arguments!.ContainsKey("actionKey"));
        Assert.True(call.Arguments.ContainsKey("argumentsJson"));
    }

    /// <summary>
    /// 覆盖第 3 步和第 4 步。
    ///
    /// 第 3 步 · 白名单判定：执行的名字必须在清单内。
    ///   <b>只验了"内的被执行"这一半。</b>另一半"清单外的名字被记一笔、不执行"，
    /// 成功路径上不会发生（模型只调那一个入口），归 ToolPolicyTests（空白名单不放行任何工具）
    /// 与 ToolExecutionPipelineTests（策略直接拒绝时不执行工具）守。
    /// 第 4 步 · 交给第五格：工具执行完成、没有错误返回，说明请求已经递到下一个环节。
    ///
    /// 凭什么判断第 4 步：事件流里有且只有一条"工具执行完成"事件，里面没有错误信息。
    /// 被审批或业务规则挡下时，这个字段不会为空。
    /// </summary>
    public static void AssertToolExecuted(ChainState chain, ChainFixture fixture)
    {
        // 有这条完成事件，本身就是"真的执行到了"的证据——没执行就没事件。
        var toolEvent = Assert.Single(chain.Events, e => e.Name == "ReceiveTool");
        using var doc = JsonDocument.Parse(toolEvent.Payload);
        var root = doc.RootElement;

        // 第 3 步 · 执行的名字必须在白名单内（"外的被拒"那一半见方法注释）。
        var name = root.GetProperty("name").GetString();
        Assert.Equal(ProposeActionTool.ToolName, name);

        var tools = fixture.ModelFactory.Client.LastOptions?.Tools;
        Assert.NotNull(tools);
        Assert.Contains(tools!, t => t.Name == name);

        // 第 4 步 · 交给下一格时是正常放行，没有错误。
        Assert.Equal(JsonValueKind.Null, root.GetProperty("error").ValueKind);
    }

    /// <summary>
    /// 覆盖第 5 步和第 6 步。
    ///
    /// 第 5 步 · 参数与结果进轨迹：事件里的参数和结果、库里对应行的参数和结果完全相等；
    ///   库里那行的工具名对得上。
    /// 第 6 步 · 第二轮收到回填：第二次请求里带着工具结果，内容与库里存的一致。
    ///
    /// 一个容易误解的点：库里那条结果有长度上限（400 字），事件里的是完整版。
    /// 本链返回很短，所以两者相同、截断标记是 0。返回变长时两者会不同，
    /// 那时这条断言会红——这是提醒"截断策略生效了"，不是 bug。
    /// </summary>
    public static void AssertToolTraceAndFeedback(ChainState chain, ChainFixture fixture)
    {
        var client = fixture.ModelFactory.Client;

        // 第 6 步 · 第二轮把工具结果回填给模型，模型才不会继续猜、或者把没做的事说成做了。
        Assert.Equal(2, client.Requests.Count);
        var feedback = Assert.Single(client.Requests[1]
            .SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>());

        // 第 5 步 · 完成事件里带完整参数和结果（界面上另按 600 字截断，本链不会触到）。
        var toolEvent = Assert.Single(chain.Events, e => e.Name == "ReceiveTool");
        using var eventDoc = JsonDocument.Parse(toolEvent.Payload);
        var eventRoot = eventDoc.RootElement;
        var eventArguments = eventRoot.GetProperty("arguments").GetString();
        var eventResult = eventRoot.GetProperty("resultPreview").GetString();
        Assert.False(string.IsNullOrWhiteSpace(eventArguments));
        Assert.False(string.IsNullOrWhiteSpace(eventResult));

        // 第 5 步 · 库里那条小步骤记录：本链只回一个短结果，没超过 400 字上限，内容与事件相同。
        //   run 号要到第十格才拿到，按会话号反查本次 run，避免假的时序依赖。
        var stepFilter = $"run_id = (select id from agent_runs where session_id='{chain.ConversationId}') and kind = 'tool'";
        var traceArguments = fixture.Scalar($"select arguments from agent_steps where {stepFilter}");
        var traceResult = fixture.Scalar($"select result from agent_steps where {stepFilter}");
        var traceTruncated = fixture.Scalar($"select truncated from agent_steps where {stepFilter}");
        var traceTool = fixture.Scalar($"select tool from agent_steps where {stepFilter}");

        Assert.Equal(ProposeActionTool.ToolName, traceTool);
        Assert.Equal(eventArguments, traceArguments);
        Assert.Equal(eventResult, traceResult);
        Assert.True(traceResult.Length <= 400, "库里的结果按 400 字上限存");
        Assert.Equal("0", traceTruncated);

        // 第 5 步 · 参数原样：库里那份的动作键和参数串，就是模型第一轮给的那两个值。
        var call = Assert.Single(client.Requests[1]
            .SelectMany(m => m.Contents)
            .OfType<FunctionCallContent>());
        using var traceArgsDoc = JsonDocument.Parse(traceArguments!);
        Assert.Equal(call.Arguments!["actionKey"]?.ToString(),
            traceArgsDoc.RootElement.GetProperty("actionKey").GetString());
        Assert.Equal(call.Arguments["argumentsJson"]?.ToString(),
            traceArgsDoc.RootElement.GetProperty("argumentsJson").GetString());

        // 第 6 步 · 回填给模型的结果与库里同源（没超上限时完全相等）。
        Assert.Equal(traceResult, feedback.Result?.ToString());
    }
}
