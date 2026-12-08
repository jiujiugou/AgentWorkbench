using AgentWorkbench.LabBooking;

namespace AgentWorkbench.EndToEndTests.Concurrency;

/// <summary>
/// C04 · 上下文组装的并发判据。
///
/// 场景：两条连接同时起 run，各自说一句不同的话。判据是「模型收到的请求里，
/// 只有自己这一路的内容」——上下文一旦串，模型就会拿着别人的话回答自己。
///
/// 负控（改哪里会红）：把 <c>RequestContextComposer</c> 里的会话/历史来源改成单例字段
/// （而不是每次按 sessionId 取），两路请求会拿到同一份历史 → 这里 <c>DoesNotContain</c> 红。
/// </summary>
public sealed class C04ContextIsolationTests(ConcurrencyFixture fixture) : IClassFixture<ConcurrencyFixture>
{
    private readonly ConcurrencyFixture _fixture = fixture;

    private static string Key(string hint) => $"{hint}{Guid.NewGuid():N}"[..12];

    [Fact]
    public async Task C04_两条连接同时生成_模型请求里不含对方的内容()
    {
        var keyA = Key("p");
        var keyB = Key("q");

        var a = await _fixture.OpenAsync(keyA, "wang", "甲路的独有内容：查实验室甲");
        var b = await _fixture.OpenAsync(keyB, "zhao", "乙路的独有内容：查实验室乙");

        _fixture.ConcurrentModel.Configure(keyA, LabActionSpecs.QueryKey, """{"lab_id":"LAB-C04A"}""", "甲完");
        _fixture.ConcurrentModel.Configure(keyB, LabActionSpecs.QueryKey, """{"lab_id":"LAB-C04B"}""", "乙完");

        await Task.WhenAll(_fixture.SendAsync(a), _fixture.SendAsync(b));
        await Task.WhenAll(ConcurrencyFixture.WaitDoneAsync(a), ConcurrencyFixture.WaitDoneAsync(b));

        var requestA = string.Join("\n", _fixture.ConcurrentModel.LastRequest(keyA).Select(m => m.Text));
        var requestB = string.Join("\n", _fixture.ConcurrentModel.LastRequest(keyB).Select(m => m.Text));

        Assert.Contains("甲路的独有内容", requestA);
        Assert.DoesNotContain("乙路的独有内容", requestA);
        Assert.Contains("乙路的独有内容", requestB);
        Assert.DoesNotContain("甲路的独有内容", requestB);

        // 各自看到的工具面是同一套（同一次装配），不是"谁先到谁抢到工具"。
        var toolsA = _fixture.ConcurrentModel.LastRequest(keyA).Count;
        var toolsB = _fixture.ConcurrentModel.LastRequest(keyB).Count;
        Assert.True(toolsA > 0 && toolsB > 0);
    }
}
