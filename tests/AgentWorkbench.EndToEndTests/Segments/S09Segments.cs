using System.Text;
using System.Text.Json;
using AgentWorkbench.EndToEndTests;
using AgentWorkbench.Runtime.ExecutionControl;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkbench.EndToEndTests.Segments;

/// <summary>
/// 第九格：把动作结果交回给模型，让它接着说。共四步。
///
/// <b>四步分别落在哪里</b>：
/// <code>
///   第 1 步  结果作消息回填给模型        AssertResultFeedback  ← 只验了正常回填那半
///   第 2 步  同一次调用反复请求到上限收口  AssertNoBudgetStop    ← 只验"没触发"
///   第 3 步  跑满迭代预算收尾带归类码     AssertNoBudgetStop    ← 只验"没触发"
///   第 4 步  正常收口，无停因无预算耗尽    AssertResultFeedback
/// </code>
///
/// 这一格守的是"模型知道事情做成了没有"。结果不回填，模型就会继续猜，
/// 或者把没做的事说成做了——那是比报错更难发现的问题。
///
/// 第 2、3 步是护栏：同一次调用反复重试到上限、或者轮次跑满预算时，系统强制收口。
/// 成功路径不该碰到它们，所以这里只验"没误触发"；"触发了会怎样"归
/// Core/Runtime/Harness/HarnessRunSemanticsTests。
/// </summary>
public static class S09Segments
{
    /// <summary>
    /// 覆盖第 1 步（正常那半）和第 4 步。
    ///
    /// 第 1 步 · 结果回填：第二次请求里带着工具结果，内容非空，模型才不会继续猜。
    ///   <b>只验了"正常返回后回填"这一半。</b> 另一半"工具抛异常时轨迹标失败、
    /// 异常文字仍回填"要模型抛错才能触发，<b>当前没有对应断言，是已知缺口</b>。
    /// 第 4 步 · 正常收口：完成载荷说 run 成功，且没有给出任何"为什么停"的归类码。
    ///
    /// "没有归类码"的意思是：这次结束是因为模型自己说完了，
    /// 不是因为超时、预算耗尽或者被强制中断——那几种都会带一个归类码。
    /// </summary>
    public static void AssertResultFeedback(ChainState chain, ChainFixture fixture)
    {
        var client = fixture.ModelFactory.Client;

        // 第 1 步 · 本链固定两轮：第一轮调工具，第二轮必须带着工具结果。
        Assert.True(client.Requests.Count >= 2, "本链固定两轮：第一轮发调用，第二轮收正文");
        var feedback = Assert.Single(client.Requests[1]
            .SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>());
        Assert.NotNull(feedback.Result);

        // 第 4 步 · 正常收尾：状态成功，且没有停因归类码。
        var run = RequireRun(chain);
        var status = run.GetProperty("status");
        Assert.Equal("succeeded", status.GetString());
        Assert.True(run.TryGetProperty("code", out var code), "run 摘要必须带 code 字段");
        Assert.Equal(JsonValueKind.Null, code.ValueKind);
    }

    /// <summary>
    /// 覆盖第 2 步和第 3 步——只验"没被误触发"。
    ///
    /// 第 2 步 · 反复请求到上限：链里只调了一次工具，够不到上限。
    /// 第 3 步 · 迭代预算跑满：链里固定两轮就收，够不到预算。
    ///
    /// 凭什么判断"没触发"：库里这次 run 没有停因归类；轮次确实少于配置的上限。
    /// 上限值特意从真配置读，不写死——配置改了这条跟着变，不会变成一句过期的话。
    ///
    /// 真正"触发护栏会怎样"，需要构造反复调用或跑满预算，归 HarnessRunSemanticsTests。
    /// </summary>
    public static void AssertNoBudgetStop(ChainState chain, ChainFixture fixture)
    {
        Assert.False(string.IsNullOrWhiteSpace(chain.ConversationId),
            "要靠会话号查 run 摘要");

        // 第 2、3 步 · 本会话只有一条 run（前面已守唯一性），
        //   按会话号查不必依赖第十格才拿到的 run 号。
        var where = $"session_id='{chain.ConversationId}'";
        var stopKind = fixture.Scalar($"select stop_kind from agent_runs where {where}");
        Assert.True(string.IsNullOrEmpty(stopKind),
            "正常路径不应留下任何停因归类");

        var iterationsText = fixture.Scalar($"select iterations from agent_runs where {where}");
        Assert.True(int.TryParse(iterationsText, out var iterations), "轮次必须是整数");

        // 第 3 步 · 用真配置里的上限判"没跑满"，不写死数字。
        var maxIterations = fixture.Services.GetRequiredService<IAgentExecutionControl>().MaxIterations;
        Assert.True(maxIterations > 0, "迭代预算必须为正，否则这条断言没有意义");
        Assert.True(iterations < maxIterations, "脚本模型固定两轮就收，不该跑满预算");
    }

    /// <summary>取出完成载荷里的 run 摘要。形状不对说明这一格的前提就断了。</summary>
    private static JsonElement RequireRun(ChainState chain)
    {
        Assert.Equal(JsonValueKind.Object, chain.DonePayload.ValueKind);
        Assert.True(chain.DonePayload.TryGetProperty("run", out var run), "完成事件必须带 run 摘要");
        Assert.Equal(JsonValueKind.Object, run.ValueKind);
        return run;
    }
}
