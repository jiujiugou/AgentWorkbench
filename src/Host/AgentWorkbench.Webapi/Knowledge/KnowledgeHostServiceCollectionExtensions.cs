using AgentWorkbench.Tools.Abstractions;

namespace AgentWorkbench.Webapi.Knowledge;

/// <summary>
/// 知识检索在宿主侧的装配：证据作用域 + 检索工具。
/// </summary>
/// <remarks>
/// 为什么不在 <c>Knowledge.Local</c> 自注册：证据作用域要跟一次作答的生命周期绑定，
/// 而「一次作答」是宿主的概念（Hub 建立、Hub 结束）。领域模块只管怎么检索，
/// 不管「这次 run 是什么时候开始的」。
/// </remarks>
public static class KnowledgeHostServiceCollectionExtensions
{
    public static IServiceCollection AddNitroKnowledgeHost(this IServiceCollection services)
    {
        // 单例 + AsyncLocal：工具是单例，值随异步流进入工具调用，并发请求之间不串。
        services.AddSingleton<IKnowledgeEvidenceScope, KnowledgeEvidenceScope>();

        // 普通工具：与 calculator / propose_action 同一条注册路径，模型按 function call 调。
        services.AddSingleton<IAgentToolProvider, SearchKnowledgeTool>();
        return services;
    }
}
