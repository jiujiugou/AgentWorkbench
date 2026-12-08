using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using AgentWorkbench.Runtime.Model;
using AgentWorkbench.TestKit;
using AgentWorkbench.Tools.Builtin;
using Microsoft.Extensions.AI;

namespace AgentWorkbench.EndToEndTests.Concurrency;

/// <summary>
/// 并发用例的输入标记：把「这是哪一路客户端」写进用户消息正文。
///
/// 为什么不用别的办法：模型工厂的接口只有 <c>GetClient(endpoint)</c>，没有 run 身份，
/// 想按 run 分桶只能从一次请求的内容里认领。消息正文是最稳定的一处——
/// 会话 id、请求号都在服务端生成，拿不到；线程 id 在 await 之后就不作数。
/// </summary>
public static class ConcurrencyMarker
{
    public const string Prefix = "#AWC:";

    private static readonly Regex Pattern = new(
        Regex.Escape(Prefix) + @"([A-Za-z0-9_\-]+)#",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>把标记拼进用户消息，排在正文之前。</summary>
    public static string Wrap(string key, string text) => $"{Prefix}{key}# {text}";

    /// <summary>
    /// 从一次模型请求里取回标记。<b>取最后一条出现的</b>：历史里的旧标记可能是上一轮的，
    /// 只有最后一条对应当前这句话。
    /// </summary>
    public static string? Extract(IEnumerable<ChatMessage> messages)
    {
        string? found = null;
        foreach (var message in messages)
        {
            if (message.Role != ChatRole.User)
                continue;
            var match = Pattern.Match(message.Text ?? string.Empty);
            if (match.Success)
                found = match.Groups[1].Value;
        }
        return found;
    }
}

/// <summary>
/// 按标记路由的脚本模型工厂：每一路客户端一份独立的 <see cref="ScriptedChatClient"/>。
///
/// <b>它要解决的是测试基座自身的假绿风险。</b>原来的 <c>ConfigurableScriptedFactory</c>
/// 只有一个脚本实例，两条连接同时 run 会共用同一个 <c>Queue</c> 与 <c>_callCount</c>——
/// 那不是在测并发，是在测「两个测试互相踩」。
///
/// 分桶之后每一路只被一条异步流访问：<see cref="ScriptedChatClient"/> 内部的
/// <c>Queue</c> 与 <c>List</c> 不是线程安全的，这个前提必须成立，否则测出来的是基座的 bug。
/// </summary>
public sealed class ConcurrentScriptedFactory : IChatClientFactory
{
    private static readonly ChatEndpoint Endpoint =
        new(null, "http://localhost/scripted", "local-concurrent", "scripted-concurrent");

    private readonly ConcurrentDictionary<string, ScriptedChatClient> _byKey =
        new(StringComparer.Ordinal);

    private readonly RoutingClient _router;

    public ConcurrentScriptedFactory() => _router = new RoutingClient(this);

    /// <summary>为一路客户端设置脚本：先调这个动作，再给这段答复。</summary>
    public void Configure(string key, string actionKey, string argumentsJson, string reply)
    {
        _byKey[key] = new ScriptedChatClient()
            .ToolCall(ProposeActionTool.ToolName, new Dictionary<string, object?>
            {
                ["actionKey"] = actionKey,
                ["argumentsJson"] = argumentsJson,
            })
            .Reply(reply);
    }

    /// <summary>为一路客户端设置任意脚本，用于多轮、检索工具、失败等场景。</summary>
    public ScriptedChatClient Script(string key)
    {
        var client = new ScriptedChatClient();
        _byKey[key] = client;
        return client;
    }

    /// <summary>这一路模型被请求过几次。循环与预算的判据读它。</summary>
    public int CallCount(string key)
        => _byKey.TryGetValue(key, out var client) ? client.CallCount : 0;

    /// <summary>这一路模型收到的最后一次请求消息。上下文串没串的判据读它。</summary>
    public IReadOnlyList<ChatMessage> LastRequest(string key)
        => _byKey.TryGetValue(key, out var client) ? client.LastRequest : [];

    internal IChatClient Resolve(string key)
        => _byKey.TryGetValue(key, out var client)
            ? client
            : throw new InvalidOperationException($"没有为 {key} 配置脚本客户端。");

    internal bool Has(string key) => _byKey.ContainsKey(key);

    public Task<ChatEndpoint?> ResolveAsync(string? modelOverride, CancellationToken cancellationToken)
        => Task.FromResult<ChatEndpoint?>(Endpoint);

    /// <summary>所有 run 共用同一个路由器；路由本身无状态，状态在各自的分桶里。</summary>
    public IChatClient GetClient(ChatEndpoint endpoint) => _router;

    /// <summary>
    /// 拿不到标记时直接失败，<b>不回落到任何一路</b>：回落到「第一路」会让并发用例
    /// 在标记写错时安静地跑成单路，绿得毫无意义。
    /// </summary>
    private sealed class RoutingClient(ConcurrentScriptedFactory factory) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
            return factory.Resolve(Require(list)).GetResponseAsync(list, options, cancellationToken);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
            await foreach (var update in factory.Resolve(Require(list))
                               .GetStreamingResponseAsync(list, options, cancellationToken))
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }

        private static string Require(IReadOnlyList<ChatMessage> messages)
            => ConcurrencyMarker.Extract(messages)
               ?? throw new InvalidOperationException(
                   $"这次模型请求没有带并发标记（{ConcurrencyMarker.Prefix}<key>#），无法路由到对应的脚本客户端。");
    }
}
