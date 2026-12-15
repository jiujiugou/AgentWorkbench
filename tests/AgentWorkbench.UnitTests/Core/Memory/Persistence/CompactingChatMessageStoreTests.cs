#pragma warning disable MAAI001 // MAF Compaction / 策略 为 experimental API（1.23.0）
using AgentWorkbench.Memory.Persistence.ChatHistory;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Memory.Persistence;

/// <summary>
/// 读路径压缩的判据（G1）：<see cref="CompactingChatMessageStore"/> 只在 Load 时压「模型视图」，
/// Append 原样透传「账本」。压缩触发后模型视图变小，而落库原文一条不少。
/// </summary>
/// <remarks>
/// 负控：把 decorator 的 AppendAsync 改成也过 reducer → 账本不再完整，本组账本判据全红；
/// 把 LoadAsync 的 reducer 分支删掉 → 视图不再变小，压缩判据红。
/// </remarks>
public sealed class CompactingChatMessageStoreTests
{
    private sealed class FakeStore : IChatMessageStore
    {
        private readonly Dictionary<string, List<ChatMessage>> _data = new();

        public IReadOnlyList<ChatMessage> LedgerOf(string sessionId)
            => _data.TryGetValue(sessionId, out var list) ? list : [];

        public Task<IReadOnlyList<ChatMessage>> LoadAsync(
            string sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ChatMessage>>(LedgerOf(sessionId).ToList());

        public Task AppendAsync(
            string sessionId, IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken = default)
        {
            if (!_data.TryGetValue(sessionId, out var list))
                _data[sessionId] = list = [];
            list.AddRange(messages);
            return Task.CompletedTask;
        }
    }

    private static IChatReducer Reducer() => new SlidingWindowCompactionStrategy(
        trigger: CompactionTriggers.TurnsExceed(3), minimumPreservedTurns: 1).AsChatReducer();

    private static List<ChatMessage> Conversation(int turns)
    {
        var messages = new List<ChatMessage>();
        for (var i = 0; i < turns; i++)
        {
            messages.Add(new ChatMessage(ChatRole.User, $"第{i}问"));
            messages.Add(new ChatMessage(ChatRole.Assistant, $"第{i}答"));
        }
        return messages;
    }

    [Fact]
    public async Task 关闭压缩时读路径纯透传()
    {
        var inner = new FakeStore();
        var store = new CompactingChatMessageStore(inner, reducer: null);
        await store.AppendAsync("s", Conversation(4));

        var loaded = await store.LoadAsync("s");

        Assert.Equal(8, loaded.Count);
    }

    [Fact]
    public async Task 压缩触发时模型视图变小()
    {
        var inner = new FakeStore();
        var store = new CompactingChatMessageStore(inner, Reducer());
        await store.AppendAsync("s", Conversation(6)); // 12 条 / 6 轮，超过 TurnsExceed(3)

        var view = await store.LoadAsync("s");

        Assert.True(view.Count < 12, $"压缩后视图 {view.Count} 应小于账本 12");
    }

    [Fact]
    public async Task 压缩触发时账本仍是完整原文()
    {
        var inner = new FakeStore();
        var store = new CompactingChatMessageStore(inner, Reducer());
        var original = Conversation(6);
        // 必须走 store 的写路径：这才是负控变异（Append 也压缩）会碰到的地方。
        await store.AppendAsync("s", original);

        _ = await store.LoadAsync("s"); // 触发读路径压缩

        // 账本一条不少、顺序不变——写路径从未压缩。
        Assert.Equal(original.Count, inner.LedgerOf("s").Count);
        Assert.Equal(
            original.Select(m => m.Text),
            inner.LedgerOf("s").Select(m => m.Text));
    }

    [Fact]
    public async Task 写路径原样透传_工具调用结果不丢()
    {
        var inner = new FakeStore();
        var store = new CompactingChatMessageStore(inner, Reducer());
        var batch = new List<ChatMessage>
        {
            new(ChatRole.User, "调用工具"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "Echo", new Dictionary<string, object?>())]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "echo:hi")])
        };

        await store.AppendAsync("s", batch);

        Assert.Equal(3, inner.LedgerOf("s").Count);
        var raw = System.Text.Json.JsonSerializer.Serialize(
            inner.LedgerOf("s").ToList(), AIJsonUtilities.DefaultOptions);
        Assert.Contains("functionCall", raw, StringComparison.Ordinal);
        Assert.Contains("functionResult", raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 不同会话的视图互不串_账本各自完整()
    {
        var inner = new FakeStore();
        var store = new CompactingChatMessageStore(inner, Reducer());
        await store.AppendAsync("a", Conversation(6));
        await store.AppendAsync("b", Conversation(1));

        var viewA = await store.LoadAsync("a");
        var viewB = await store.LoadAsync("b");

        Assert.True(viewA.Count < 12);
        Assert.Equal(2, viewB.Count);               // b 只有 1 轮，不触发压缩
        Assert.All(viewB, m => Assert.Contains("第", m.Text)); // 都是 b 自己的消息形状
        Assert.Equal(12, inner.LedgerOf("a").Count);
        Assert.Equal(2, inner.LedgerOf("b").Count);
    }
}
