using System.Text.Json;
using AgentWorkbench.Knowledge.Abstractions.Retrieval;
using AgentWorkbench.Knowledge.Local.Citations;
using AgentWorkbench.Runtime.Harness;
using AgentWorkbench.Runtime.Tools;
using AgentWorkbench.Shared;
using AgentWorkbench.Webapi.Conversations;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentWorkbench.UnitTests.Host.Conversations;

/// <summary>
/// <see cref="SignalRConversationSink"/> 的单元测试：被测单元是「编排层事实 → 前端事件形状」这一层翻译。
/// 用 <see cref="ISingleClientProxy"/> 的替身接住推送，不建 Hub、不开连接。
/// </summary>
/// <remarks>
/// 这组守的是前端契约：事件名、字段名、600 字截断、枚举转小写、终态承载的 run 摘要。
/// 这些都在编排层没有意义，一旦挪进编排层就会被两处各算一遍——漂移时两边都不报错。
/// </remarks>
public sealed class SignalRConversationSinkTests
{
    /// <summary>接住 <c>SendCoreAsync</c>，把方法名与载荷留给断言。</summary>
    private sealed class RecordingCaller : ISingleClientProxy
    {
        public List<(string Method, JsonElement Payload)> Sent { get; } = [];

        /// <summary>置为非 null 时，发送会走这里（用于模拟连接已断）。</summary>
        public Func<string, Exception?>? ThrowOn { get; set; }

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            if (ThrowOn?.Invoke(method) is { } ex) throw ex;

            var payload = args.Length > 0 ? args[0] : null;
            Sent.Add((method, JsonSerializer.SerializeToElement(payload)));
            return Task.CompletedTask;
        }

        public Task<T> InvokeCoreAsync<T>(string method, object?[] args, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("本 sink 只用单向发送。");

        public (string Method, JsonElement Payload) Last => Sent[^1];
    }

    private static (SignalRConversationSink Sink, RecordingCaller Caller) Sink(string messageId = "m-1")
    {
        var caller = new RecordingCaller();
        return (new SignalRConversationSink(caller, messageId, NullLogger.Instance), caller);
    }

    // ── 会话与增量 ──────────────────────────────────────────────

    [Fact]
    public async Task ConversationStarted_推真实会话_id_并记下来()
    {
        var (sink, caller) = Sink();

        await sink.ConversationStartedAsync("conv-real", CancellationToken.None);

        Assert.Equal("ReceiveConversation", caller.Last.Method);
        Assert.Equal("conv-real", caller.Last.Payload.GetProperty("conversationId").GetString());
    }

    [Fact]
    public async Task Delta_原文一字不改_不在这里_trim()
    {
        // trim 在前端做；后端只判不修，保证「界面显示的」和「模型看到的」是同一句话。
        // 负控点：给 delta 加 .Trim() → 本条红。
        var (sink, caller) = Sink();
        const string raw = "  前后都有空格，且很长" + "！";

        await sink.DeltaAsync(raw, CancellationToken.None);

        Assert.Equal("ReceiveDelta", caller.Last.Method);
        Assert.Equal("m-1", caller.Last.Payload.GetProperty("messageId").GetString());
        Assert.Equal(raw, caller.Last.Payload.GetProperty("delta").GetString());
    }

    [Fact]
    public async Task Completed_带的是记下的会话_id_不是客户端传的那个()
    {
        // 负控点：把 CompletedAsync 改成接受 conversationId 参数 → 新会话（客户端传 null）时
        // 终态就丢了会话号，前端无法把「这一轮」挂到刚建出来的会话上。
        var (sink, caller) = Sink();

        await sink.ConversationStartedAsync("conv-real", CancellationToken.None);
        await sink.CompletedAsync(null, CancellationToken.None);

        Assert.Equal("ReceiveDone", caller.Last.Method);
        Assert.Equal("conv-real", caller.Last.Payload.GetProperty("conversationId").GetString());
    }

    [Fact]
    public async Task Completed_run_为null_时字段为_null()
    {
        var (sink, caller) = Sink();

        await sink.CompletedAsync(null, CancellationToken.None);

        Assert.Equal(JsonValueKind.Null, caller.Last.Payload.GetProperty("run").ValueKind);
    }

    [Fact]
    public async Task Completed_的_run_摘要只数_tool_步骤()
    {
        // 「答完了」与「跑满迭代被强制收口」在界面上只能靠这份摘要区分，计数错就等于没有证据。
        var (sink, caller) = Sink();
        var run = new HarnessRunResult(
            RunId: 7, SessionId: "conv-real", Text: "答", Iterations: 3, Model: "m",
            LatencyMs: 120, Steps:
            [
                new HarnessStep(1, "model", null, null, null),
                new HarnessStep(2, "tool", "erp.query", "{}", "{}"),
                new HarnessStep(3, "tool", "erp.query", "{}", "{}"),
                new HarnessStep(3, "model", null, null, null),
            ],
            Status: AgentRunStatus.Succeeded);

        await sink.CompletedAsync(run, CancellationToken.None);

        var summary = caller.Last.Payload.GetProperty("run");
        Assert.Equal(7, summary.GetProperty("runId").GetInt64());
        Assert.Equal(3, summary.GetProperty("iterations").GetInt32());
        Assert.Equal(4, summary.GetProperty("steps").GetInt32());
        Assert.Equal(2, summary.GetProperty("tools").GetInt32());
        Assert.Equal(AgentRunStatus.Succeeded, summary.GetProperty("status").GetString());
    }

    // ── 工具事件与截断 ──────────────────────────────────────────

    [Fact]
    public async Task Tool_长参数被截到_600_并加省略号()
    {
        // 完整内容在轨迹表；界面只要够判断的量。负控点：把 Clip 删掉 → 本条红。
        var (sink, caller) = Sink();
        var longArgs = new string('a', 601);

        await sink.ToolAsync(new ToolCallTrace(1, "erp.query", longArgs, "ok"), CancellationToken.None);

        var arguments = caller.Last.Payload.GetProperty("arguments").GetString();
        Assert.Equal(601, arguments!.Length); // 600 个 a + 一个省略号
        Assert.EndsWith("…", arguments);
    }

    [Fact]
    public async Task Tool_短参数原样_null_原样()
    {
        // null 与空串在界面上是两件事（「没有参数」vs「参数为空」），不能一起被裁成空串。
        var (sink, caller) = Sink();

        await sink.ToolAsync(new ToolCallTrace(1, "t", "{\"a\":1}", "r"), CancellationToken.None);

        Assert.Equal("{\"a\":1}", caller.Last.Payload.GetProperty("arguments").GetString());

        await sink.ToolAsync(new ToolCallTrace(1, "t", null, null), CancellationToken.None);

        Assert.Equal(JsonValueKind.Null, caller.Last.Payload.GetProperty("arguments").ValueKind);
        Assert.Equal(JsonValueKind.Null, caller.Last.Payload.GetProperty("resultPreview").ValueKind);
    }

    [Fact]
    public async Task Tool_的_error_原样带出去()
    {
        // 工具失败必须能在时间线上看见；吞掉它等于把失败显示成「没调用」。
        var (sink, caller) = Sink();

        await sink.ToolAsync(new ToolCallTrace(2, "t", "{}", null, "boom"), CancellationToken.None);

        Assert.Equal("boom", caller.Last.Payload.GetProperty("error").GetString());
        Assert.Equal(2, caller.Last.Payload.GetProperty("iteration").GetInt32());
    }

    // ── 拒答 / 来源 / 引用 ─────────────────────────────────────

    [Fact]
    public async Task Refusal_推固定文案与归类码()
    {
        var (sink, caller) = Sink();

        await sink.RefusedAsync("资料里没有", AgentRunCode.KnowledgeInsufficient, CancellationToken.None);

        Assert.Equal("ReceiveRefusal", caller.Last.Method);
        Assert.Equal("资料里没有", caller.Last.Payload.GetProperty("text").GetString());
        Assert.Equal(AgentRunCode.KnowledgeInsufficient, caller.Last.Payload.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Sources_字段名是前端契约()
    {
        var (sink, caller) = Sink();
        var hit = new RetrievalHit
        {
            ChunkId = 12, DocumentId = "doc-1", FileName = "a.md", Seq = 3,
            Heading = "§1", PageFrom = 1, PageTo = 2, Content = "正文",
            VectorScore = 0.1, TextScore = 0.9, FusedScore = 1.2,
        };

        await sink.SourcesAsync([hit], CancellationToken.None);

        var source = caller.Last.Payload.GetProperty("sources")[0];
        Assert.Equal(12, source.GetProperty("chunkId").GetInt64());
        Assert.Equal("a.md", source.GetProperty("fileName").GetString());
        Assert.Equal("§1", source.GetProperty("heading").GetString());
        Assert.Equal(1.2, source.GetProperty("fusedScore").GetDouble(), 3);
    }

    [Fact]
    public async Task Citations_的_check_转小写_判定值回传不重算()
    {
        // 数字枚举前端没法判断、也不可读；判定值（supportVerdict / uncitedRatio）
        // 由编排层算好传进来，这里必须原样回传。负控点：删掉 ToLowerInvariant → 本条红。
        var (sink, caller) = Sink();
        var report = new CitationReport(
            SentenceCount: 2, CitedSentenceCount: 1, UncitedSentenceCount: 1,
            OutOfRangeCount: 1, UnsupportedCount: 0,
            CleanedAnswer: "正文",
            Citations:
            [
                new Citation(0, 1, "a.md", 1, 12, CiteCheck.OutOfRange, null),
            ]);

        await sink.CitationsAsync(report, supportVerdict: "unsupported", uncitedRatio: 0.5, CancellationToken.None);

        var payload = caller.Last.Payload;
        Assert.Equal("outofrange", payload.GetProperty("citations")[0].GetProperty("check").GetString());
        Assert.Equal("unsupported", payload.GetProperty("supportVerdict").GetString());
        Assert.Equal(0.5, payload.GetProperty("uncitedRatio").GetDouble(), 3);
        Assert.Equal(1, payload.GetProperty("outOfRangeCount").GetInt32());
    }

    // ── 终态与错误 ──────────────────────────────────────────────

    [Fact]
    public async Task Stopped_status_为_null_时什么都不发()
    {
        // 约定的「没东西要说」= 静默。负控点：删掉 status is null 的提前返回 → 本条红。
        var (sink, caller) = Sink();

        await sink.StoppedAsync(null, null, null, CancellationToken.None);

        Assert.Empty(caller.Sent);
    }

    [Fact]
    public async Task Stopped_发送失败被吞掉_不掩盖原始运行结果()
    {
        // 连接已断时终态送不出去是正常情况；让它抛会把真正要上报的失败盖掉。
        // 负控点：去掉 try/catch → 本条红。
        var (sink, caller) = Sink();
        caller.ThrowOn = _ => new InvalidOperationException("connection closed");

        await sink.StoppedAsync(AgentRunStatus.Cancelled, "已停止", null, CancellationToken.None);
    }

    [Fact]
    public async Task Error_刻意不带_messageId()
    {
        // 这类错误可能发生在会话与回答 id 都还没确立之前——带上半截 id 反而误导前端归组。
        var (sink, caller) = Sink();

        await sink.ErrorAsync("未登录", CancellationToken.None);

        Assert.Equal("Error", caller.Last.Method);
        Assert.Equal("未登录", caller.Last.Payload.GetProperty("message").GetString());
        Assert.False(caller.Last.Payload.TryGetProperty("messageId", out _));
    }
}
