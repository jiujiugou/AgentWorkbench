using AgentWorkbench.LabBooking;

namespace AgentWorkbench.EndToEndTests.Concurrency;

/// <summary>
/// C05 · 循环（模型—工具往返）的并发判据。
///
/// 场景：甲路脚本走三轮（两次工具调用 + 一次正文），乙路只走一轮。
/// 判据：两路的模型调用次数各自等于自己的脚本长度。
///
/// 为什么这条能抓串：迭代计数与"当前第几轮"如果落在单例上，
/// 两路会互相推进对方（甲跑三轮会把乙也推到第三轮），次数立刻对不上。
///
/// 负控（改哪里会红）：把 <c>AgentExecutionControl</c> 的迭代计数从每次 run 新建的实例
/// 提到单例字段，甲的三轮会让乙的计数变成 3 → <c>Equal(1, ...)</c> 红。
/// </summary>
public sealed class C05LoopIsolationTests(ConcurrencyFixture fixture) : IClassFixture<ConcurrencyFixture>
{
    private readonly ConcurrencyFixture _fixture = fixture;

    private static string Key(string hint) => $"{hint}{Guid.NewGuid():N}"[..12];

    [Fact]
    public async Task C05_两条连接同时生成_迭代计数各走各的()
    {
        var keyA = Key("l");
        var keyB = Key("m");

        var a = await _fixture.OpenAsync(keyA, "wang", "甲路要连查三次");
        var b = await _fixture.OpenAsync(keyB, "zhao", "乙路只查一次");

        // 甲：两次工具调用 + 一段正文 = 三次模型调用。
        // 工具选 get_current_time：内置、无外部依赖，避免"检索引擎没起来"把这一格
        // 变成在测知识库装配，而不是在测循环计数。
        _fixture.ConcurrentModel.Script(keyA)
            .ToolCall("get_current_time", new Dictionary<string, object?>(), "ca1")
            .ToolCall("get_current_time", new Dictionary<string, object?>(), "ca2")
            .Reply("甲路完毕");

        // 乙：一段正文 = 一次模型调用。
        _fixture.ConcurrentModel.Script(keyB).Reply("乙路完毕");

        await Task.WhenAll(_fixture.SendAsync(a), _fixture.SendAsync(b));
        await Task.WhenAll(ConcurrencyFixture.WaitDoneAsync(a), ConcurrencyFixture.WaitDoneAsync(b));

        Assert.Equal(3, _fixture.ConcurrentModel.CallCount(keyA));
        Assert.Equal(1, _fixture.ConcurrentModel.CallCount(keyB));

        Assert.Contains("甲路完毕", a.Streamed);
        Assert.Contains("乙路完毕", b.Streamed);
        Assert.DoesNotContain("乙路完毕", a.Streamed);
    }
}
