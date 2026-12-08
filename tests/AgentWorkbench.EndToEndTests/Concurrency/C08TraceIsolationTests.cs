using AgentWorkbench.LabBooking;

namespace AgentWorkbench.EndToEndTests.Concurrency;

/// <summary>
/// C08 · 轨迹（审计流水）的并发判据。
///
/// 场景：两条连接同时提交一张需要审批的动作单，各带不同的业务标识。
/// 判据：每个业务标识只落在一个请求号下——两条 run 的动作流水没有互相串写。
///
/// 为什么用「业务标识落在几个请求号下」当判据：动作流水按 <c>request_id</c> 分组，
/// 一旦串写，同一个业务对象的记录会被拆到两个请求号里，审批页与反查就此对不上。
///
/// 负控（改哪里会红）：把 <c>ActionRequestId.Derive</c> 里的会话/输入标识换成随机值，
/// 同一批记录会被拆散 → 计数不再是 1，红。
/// </summary>
public sealed class C08TraceIsolationTests(ConcurrencyFixture fixture) : IClassFixture<ConcurrencyFixture>
{
    private readonly ConcurrencyFixture _fixture = fixture;

    private static string Key(string hint) => $"{hint}{Guid.NewGuid():N}"[..12];

    [Fact]
    public async Task C08_两条连接同时提交动作_轨迹按业务对象各自成组()
    {
        var keyA = Key("x");
        var keyB = Key("y");
        var tagA = $"LAB-{keyA}";
        var tagB = $"LAB-{keyB}";

        var a = await _fixture.OpenAsync(keyA, "wang", "甲路要确认预约");
        var b = await _fixture.OpenAsync(keyB, "zhao", "乙路要确认预约");

        _fixture.ConcurrentModel.Configure(keyA, LabActionSpecs.SubmitKey,
            $$"""{"lab_id":"{{tagA}}","slot_hours":2,"attendees":3}""", "甲路已提交待审");
        _fixture.ConcurrentModel.Configure(keyB, LabActionSpecs.SubmitKey,
            $$"""{"lab_id":"{{tagB}}","slot_hours":2,"attendees":3}""", "乙路已提交待审");

        await Task.WhenAll(_fixture.SendAsync(a), _fixture.SendAsync(b));
        await Task.WhenAll(ConcurrencyFixture.WaitDoneAsync(a), ConcurrencyFixture.WaitDoneAsync(b));

        // 每个业务对象只落在一个请求号下。
        Assert.Equal("1", _fixture.Scalar(
            $"select count(distinct request_id) from action_trace where arguments like '%{tagA}%'"));
        Assert.Equal("1", _fixture.Scalar(
            $"select count(distinct request_id) from action_trace where arguments like '%{tagB}%'"));

        // 两个对象落在两个不同的请求号下，没有合并成一条。
        Assert.Equal("2", _fixture.Scalar(
            $"select count(distinct request_id) from action_trace where arguments like '%{tagA}%' or arguments like '%{tagB}%'"));

        // 两条流水都进入了闸门，不是"其中一条悄悄没跑"。
        Assert.True(int.Parse(_fixture.Scalar(
            $"select count(*) from action_trace where arguments like '%{tagA}%'")) > 0);
        Assert.True(int.Parse(_fixture.Scalar(
            $"select count(*) from action_trace where arguments like '%{tagB}%'")) > 0);
    }
}
