using System.Text;
using System.Text.Json;
using AgentWorkbench.EndToEndTests;
using AgentWorkbench.Runtime.ExecutionControl;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkbench.EndToEndTests.Segments;

/// <summary>
/// 第十格：把答复交出去，并确认交出去的与存下来的是同一份。共五步。
///
/// <b>五步分别落在哪里</b>：
/// <code>
///   第 1 步  逐片发 ReceiveDelta        CollectStreamed
///   第 2 步  落 agent_runs            AssertRunPersisted
///   第 3 步  assistant 消息落库挂 run 号 AssertFinalConsistency
///   第 4 步  发 ReceiveDone           AssertFinalConsistency
///   第 5 步  两者必须完全相等           AssertFinalConsistency
/// </code>
///
/// 这是整条链的收口。前面所有环节都对，最后用户看到的和库里存的如果不一样，等于白做。
/// </summary>
public static class S10Segments
{
    /// <summary>
    /// 覆盖第 1 步。
    ///
    /// 第 1 步 · 逐片下发：按到达顺序把答复分片拼起来，得到的就是用户实际看到的东西。
    ///
    /// 为什么逐片：答复是边生成边推送的，不是等全部生成完再一次性给。
    ///
    /// 特意断言"至少有一片"：一片都没收到时拼出来是空串，
    /// 后面"流式内容等于库存内容"就会变成两个空串相等——一条恒真的假绿。
    /// </summary>
    public static void CollectStreamed(ChainState chain, ChainFixture fixture)
    {
        var streamed = new StringBuilder();
        var deltaCount = 0;
        foreach (var (name, payload) in chain.Events)
        {
            if (name != "ReceiveDelta") continue;
            deltaCount++;

            using var doc = JsonDocument.Parse(payload);
            Assert.True(doc.RootElement.TryGetProperty("delta", out var delta),
                "答复分片事件必须带内容字段");
            Assert.Equal(JsonValueKind.String, delta.ValueKind);
            streamed.Append(delta.GetString());
        }

        // 第 1 步 · 至少一片，避免"没有事件 → 空串"被后面的比对当成通过。
        Assert.True(deltaCount > 0, "最终正文必须以分片形式发给客户端");
        Assert.NotEmpty(streamed.ToString());
        chain.Streamed = streamed.ToString();
    }

    /// <summary>
    /// 覆盖第 2 步。
    ///
    /// 第 2 步 · 落 agent_runs：按会话号能查到一条 run，状态成功、模型名对得上、
    ///   会话归属对得上；客户端拿到的 run 号与库里那个是同一个。
    ///
    /// 这条抓"事件里的号和库里的号分家"：界面显示第 12 次，库里却是第 13 条，
    /// 事后排查就对不上了。
    /// </summary>
    public static void AssertRunPersisted(ChainState chain, ChainFixture fixture)
    {
        Assert.False(string.IsNullOrWhiteSpace(chain.ConversationId),
            "会话号来自第二格的确认结果");

        // 第 2 步 · 本会话一条 run（前面已守唯一性）。
        var runIdText = fixture.Scalar($"select id from agent_runs where session_id='{chain.ConversationId}'");
        Assert.False(string.IsNullOrWhiteSpace(runIdText), "库里必须有本次 run");
        Assert.True(long.TryParse(runIdText, out var runId), "run 号必须是整数");
        chain.RunId = runId;
        Assert.True(chain.RunId > 0, "落库的 run 号必须为正");

        // 第 2 步 · 状态、模型名、会话归属三列都要对得上。
        Assert.Equal("succeeded",
            fixture.Scalar($"select status from agent_runs where id = {chain.RunId}"));
        Assert.Equal("scripted-e2e",
            fixture.Scalar($"select model from agent_runs where id = {chain.RunId}"));
        Assert.Equal(chain.ConversationId,
            fixture.Scalar($"select session_id from agent_runs where id = {chain.RunId}"));

        // 第 2 步 · 客户端收到的 run 号与库里是同一个。
        var doneRun = RequireRun(chain);
        Assert.True(doneRun.TryGetProperty("runId", out var doneRunId), "完成事件必须带 run 号");
        Assert.Equal(JsonValueKind.Number, doneRunId.ValueKind);
        Assert.Equal(doneRunId.GetInt64(), chain.RunId);
    }

    /// <summary>
    /// 覆盖第 3 步、第 4 步、第 5 步。
    ///
    /// 第 3 步 · 助手消息落库：这次 run 只落一条助手消息，且挂了本次 run 号。
    /// 第 4 步 · 发完成事件：状态、归类码、用量（工具步数、总步数、轮次）都齐。
    /// 第 5 步 · 横向比对：拼出来的流式正文与库里的正文完全相等。
    ///
    /// 第 5 步是整条链唯一一处"两个不同来源的同一份东西必须相等"的断言。
    /// 前面每一格各管一段，只有这里把首尾对上——一条从浏览器到数据库的路，
    /// 走通了却不能保证两头一致，那前面验的都是幻觉。
    /// </summary>
    public static void AssertFinalConsistency(ChainState chain, ChainFixture fixture)
    {
        // 第 3 步 · 助手消息落库并挂上本次 run 号。
        Assert.True(chain.RunId > 0, "依赖上一段交接的 run 号");
        var where = $"conversation_id='{chain.ConversationId}' and role='assistant' and run_id={chain.RunId}";
        // 本轮只落一条助手消息。
        Assert.Equal("1", fixture.Scalar($"select count(*) from messages where {where}"));
        var stored = fixture.Scalar($"select content from messages where {where}");
        Assert.NotEmpty(stored);

        // 第 4 步 · 终态随完成事件下发：状态、归类码、用量都在 run 摘要里。
        var run = RequireRun(chain);
        Assert.Equal("succeeded", run.GetProperty("status").GetString());
        Assert.True(run.TryGetProperty("code", out var code), "run 摘要必须带 code 字段");
        Assert.Equal(JsonValueKind.Null, code.ValueKind);

        // 第 4 步 · 用量如实：工具步数与总步数（总步数 = 工具步 + 一条助手步）。
        var tools = run.GetProperty("tools").GetInt32();
        var steps = run.GetProperty("steps").GetInt32();
        Assert.True(tools >= 1, "本链脚本模型固定调用一次工具");
        Assert.Equal(tools + 1, steps);
        Assert.True(run.GetProperty("iterations").GetInt32() >= 1, "模型至少跑过一轮");

        // 第 5 步 · 收口比对：用户看到的与存下来的是同一份正文。
        Assert.NotEmpty(chain.Streamed);
        Assert.Equal(chain.Streamed, stored);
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
