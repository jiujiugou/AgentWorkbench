using System.Text.Json;
using AgentWorkbench.EndToEndTests;
using AgentWorkbench.Tools.Builtin;
using Microsoft.Extensions.AI;

namespace AgentWorkbench.EndToEndTests.Segments;

/// <summary>
/// 第三格：给模型准备这次要看的上下文。共五步。
///
/// <b>五步分别落在哪里</b>：
/// <code>
///   第 1 步  抢会话票，同会话同时只跑一个   AssertSessionGate
///   第 2 步  本轮输入单独成一条 user 消息   AssertContextAssembly
///   第 3 步  系统指令走选项，不进消息       AssertContextAssembly
///   第 4 步  不同会话的上下文互不串         AssertFirstModelRequest
///   第 5 步  组成首轮请求                 AssertFirstModelRequest
/// </code>
///
/// 这一格守的是"隔离"三件事：会话之间不能串、本轮输入不能和历史混、
/// 系统提示不能混进消息（混进去会每轮累积一份，越长越贵，模型也越容易跑偏）。
/// </summary>
public static class S03Segments
{
    /// <summary>
    /// 覆盖第 1 步。
    ///
    /// 第 1 步 · 抢会话票：同一条会话同时只允许一个 run 在跑，后到的直接拒。
    ///
    /// 凭什么判断：库里属于这个会话的 run 恰好一条，事件流里也没有"会话忙"的记录。
    ///
    /// 这条抓的是"互斥键写错"：锁的粒度如果不是会话号（写成全局一把锁，或者干脆没锁），
    /// 同会话并发就会多出 run 或多出"会话忙"，两种现象都能抓到。
    ///
    /// 第 1 步的后半句"被拒的 run 不留轨迹"在成功路径上没有痕迹，
    /// 归 Core/Runtime/Session/SessionRunGateTests 的 G4 / G5 守。
    /// </summary>
    public static void AssertSessionGate(ChainState chain, ChainFixture fixture)
    {
        // 第 1 步 · 会话号是上一格确认的。为空说明前一格没交接好，下面的计数就失去意义。
        Assert.False(string.IsNullOrWhiteSpace(chain.ConversationId));

        // 第 1 步 · 抢到运行权才会有这一条 run。多出一条，就说明互斥键没看会话号。
        Assert.Equal("1",
            fixture.Scalar($"select count(*) from agent_runs where session_id='{chain.ConversationId}'"));

        // 第 1 步后半 · 真被拒时服务端会推"已停止"，内容里带 session_busy。
        // 成功路径上这里必然是空的——"被拒不留轨迹"由 SessionRunGateTests 守，这里只守"没误拒"。
        Assert.DoesNotContain(chain.Events,
            e => e.Payload.Contains("session_busy", StringComparison.Ordinal));
    }

    /// <summary>
    /// 覆盖第 2 步和第 3 步。
    ///
    /// 第 2 步 · 本轮输入单独成条：模型第一轮收到的消息列表恰好只有一条，角色是"用户"，
    ///   正文就是原文。抓的是"把历史消息一起塞进来"——那样列表就不止一条。
    /// 第 3 步 · 指令走选项：系统提示出现在请求的选项里，不在消息列表里。
    ///   抓的是"把系统提示当普通消息发"——那样它会随轮次重复累积。
    /// </summary>
    public static void AssertContextAssembly(ChainState chain, ChainFixture fixture)
    {
        var client = fixture.ModelFactory.Client;

        // 第 2 步 · 第一轮只有本次输入这一条。
        var firstRequest = client.Requests[0];
        var only = Assert.Single(firstRequest);
        Assert.Equal(ChatRole.User, only.Role);
        Assert.Equal(chain.Text, only.Text);

        // 第 3 步 · 系统提示走选项，不走消息。
        var options = client.LastOptions;
        Assert.NotNull(options);
        var instructions = options!.Instructions?.ToString();
        Assert.False(string.IsNullOrWhiteSpace(instructions));
        Assert.DoesNotContain(firstRequest,
            m => m.Text?.Contains(instructions!, StringComparison.Ordinal) == true);
    }

    /// <summary>
    /// 覆盖第 4 步和第 5 步。
    ///
    /// 第 4 步 · 不同会话不串：按上一格确认的会话号能查到这次 run，说明它归到了该归的会话。
    ///   特意按会话号查而不是按 run 号——run 号要到第十格才拿到，
    ///   这里依赖它就会造出一个假的时序依赖。
    /// 第 5 步 · 首轮请求成型：模型确实收到过请求，且请求里带上了工具清单
    ///   （清单里具体有什么，下一格再挑）。
    /// </summary>
    public static void AssertFirstModelRequest(ChainState chain, ChainFixture fixture)
    {
        var client = fixture.ModelFactory.Client;

        // 第 4 步 · 互斥键是会话号，这次 run 必须挂在那个会话下。
        var runCount = fixture.Scalar(
            $"select count(*) from agent_runs where session_id='{chain.ConversationId}'");
        Assert.Equal("1", runCount);

        // 第 5 步 · 请求真的发出去了。
        Assert.NotEmpty(client.Requests);

        // 第 5 步 · 工具清单已装进请求；清单内容下一格验。
        var tools = client.LastOptions?.Tools;
        Assert.NotNull(tools);
        Assert.NotEmpty(tools!);
    }
}
