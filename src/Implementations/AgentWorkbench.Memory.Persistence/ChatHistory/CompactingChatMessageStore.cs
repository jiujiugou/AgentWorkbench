using Microsoft.Extensions.AI;

namespace AgentWorkbench.Memory.Persistence.ChatHistory;

/// <summary>
/// 对话历史存储的读路径 decorator：读回时按配置压缩「模型视图」，写入时原样追加「账本」。
/// </summary>
/// <remarks>
/// <para>
/// <b>两条路径必须分开</b>：<see cref="LoadAsync"/> 交给 reducer 压缩后返回给模型，
/// <see cref="AppendAsync"/> 原样透传给底层 store。压缩结果从不写回账本——否则受控审查
/// 就再也拿不到原文，「谁/何时/看到什么」只能看到被压缩后的版本。这是 G1 的核心约束。
/// </para>
/// <para>
/// reducer 为 <c>null</c>（压缩关闭）时本 decorator 是纯透传，行为与没有它完全一致。
/// 它是单例、无状态：reducer 由工厂按配置构造一次，会话隔离仍由底层 store 的
/// <c>sessionId</c> 参数承担，与本类无关。
/// </para>
/// </remarks>
public sealed class CompactingChatMessageStore(IChatMessageStore inner, IChatReducer? reducer)
    : IChatMessageStore
{
    public async Task<IReadOnlyList<ChatMessage>> LoadAsync(
        string sessionId, CancellationToken cancellationToken = default)
    {
        var messages = await inner.LoadAsync(sessionId, cancellationToken);
        if (reducer is null || messages.Count == 0)
            return messages;

        var reduced = await reducer.ReduceAsync(messages, cancellationToken);
        return reduced as IReadOnlyList<ChatMessage> ?? reduced.ToList();
    }

    public Task AppendAsync(
        string sessionId, IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken = default)
        // 写路径原样透传：压缩只作用于视图，账本必须是完整原文。
        => inner.AppendAsync(sessionId, messages, cancellationToken);
}
