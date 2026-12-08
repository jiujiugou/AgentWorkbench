using AgentWorkbench.LabBooking;

namespace AgentWorkbench.EndToEndTests.Concurrency;

/// <summary>
/// C03 · 工具执行的并发判据。
///
/// 场景：两条连接同时生成，各自让模型调同一个工具、传入不同参数。
/// 判据：每一路看到的工具结果只对应自己那次的入参——工具结果串了，
/// 模型会拿别人的计算结果回答，而两边都不报错。
///
/// 负控（改哪里会红）：把工具结果的回填从「按本次调用的 callId」改成「按工具名找最后一条」，
/// 并发下先到的那条会被后到的覆盖 → 这里的结果断言红。
/// </summary>
public sealed class C03ToolIsolationTests(ConcurrencyFixture fixture) : IClassFixture<ConcurrencyFixture>
{
    private readonly ConcurrencyFixture _fixture = fixture;

    private static string Key(string hint) => $"{hint}{Guid.NewGuid():N}"[..12];

    [Fact]
    public async Task C03_两条连接同时调同一工具_各自看到自己的结果()
    {
        var keyA = Key("t");
        var keyB = Key("u");

        var a = await _fixture.OpenAsync(keyA, "wang", "甲路算 11+11");
        var b = await _fixture.OpenAsync(keyB, "zhao", "乙路算 22+22");

        // 同一个工具、不同入参、不同应答，是这个格唯一能区分两路的地方。
        _fixture.ConcurrentModel.Script(keyA)
            .ToolCall("calculator", new Dictionary<string, object?> { ["expression"] = "11+11" }, "ta")
            .Reply("甲路算完");
        _fixture.ConcurrentModel.Script(keyB)
            .ToolCall("calculator", new Dictionary<string, object?> { ["expression"] = "22+22" }, "tb")
            .Reply("乙路算完");

        await Task.WhenAll(_fixture.SendAsync(a), _fixture.SendAsync(b));
        await Task.WhenAll(ConcurrencyFixture.WaitDoneAsync(a), ConcurrencyFixture.WaitDoneAsync(b));

        var toolsA = ToolPayloads(a);
        var toolsB = ToolPayloads(b);

        Assert.NotEmpty(toolsA);
        Assert.NotEmpty(toolsB);

        var dumpA = string.Join(" || ", toolsA);
        var dumpB = string.Join(" || ", toolsB);

        // 判据落在「结果预览」上：11+11=22 与 22+22=44 的返回值互不相同，
        // 这是这个格唯一能区分两路、又不受 JSON 转义影响的位置。
        Assert.True(toolsA.Any(p => p.Contains("\"resultPreview\":\"22\"", StringComparison.Ordinal)), $"甲路结果：{dumpA}");
        Assert.False(toolsA.Any(p => p.Contains("\"resultPreview\":\"44\"", StringComparison.Ordinal)), $"甲路串到乙路：{dumpA}");

        Assert.True(toolsB.Any(p => p.Contains("\"resultPreview\":\"44\"", StringComparison.Ordinal)), $"乙路结果：{dumpB}");
        Assert.False(toolsB.Any(p => p.Contains("\"resultPreview\":\"22\"", StringComparison.Ordinal)), $"乙路串到甲路：{dumpB}");
    }

    private static List<string> ToolPayloads(ActorRun actor)
        => actor.Events.Where(e => e.Name == "ReceiveTool").Select(e => e.Payload).ToList();
}
