using AgentWorkbench.Knowledge.Abstractions;
using AgentWorkbench.Knowledge.Abstractions.Embedding;
using AgentWorkbench.Knowledge.Local.Embedding;
using AgentWorkbench.Knowledge.Local.Indexing;
using AgentWorkbench.Knowledge.Local.Policy;
using AgentWorkbench.Knowledge.Local.Retrieval;
using AgentWorkbench.Persistence;
using AgentWorkbench.Ports;
using AgentWorkbench.Runtime.Tools;
using AgentWorkbench.Shared.Options;
using CommunityToolkit.VectorData.SqliteVec;
using Microsoft.Extensions.Configuration;

namespace AgentWorkbench.Knowledge.Local;

/// <summary>
/// 知识库模块自注册入口：索引写入 + 检索执行 + 结果否决，全在本进程。
/// </summary>
/// <remarks>
/// <para>
/// 检索<b>不再经外部进程</b>：工具由宿主侧注册（见 <c>AddNitroKnowledgeHost</c>），
/// 调用的是本模块的 <c>IKnowledgeEngine.RetrieveAsync</c>。原先的 Python MCP server
/// 是「能力在别处」的协议解法，而检索能力从来就在本进程里。
/// </para>
/// <para>
/// 引用判定（<c>CitationVerifier</c> / <c>SufficiencyGate</c>）留在 C# 由 Host 直接调用，
/// 不经 DI——判定是判据，不是可替换的服务。
/// </para>
/// </remarks>
public static class KnowledgeServiceCollectionExtensions
{
    public static IServiceCollection AddNitroKnowledge(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<KnowledgeOptions>().Bind(configuration.GetSection(KnowledgeOptions.SectionName));
        services.AddHttpClient();

        services.AddSingleton<IEmbeddingProvider, EmbeddingProviderRegistry>();
        services.AddSingleton(sp => new SqliteVectorStore(sp.GetRequiredService<StoragePaths>().ConnectionString));
        services.AddSingleton<VectorIndex>();
        services.AddSingleton<ChunkIndexer>();
        services.AddSingleton<HybridRetriever>();
        services.AddSingleton<LocalKnowledgeEngine>();
        services.AddSingleton<IKnowledgeEngine>(sp => new KnowledgeEngineRegistry(
            sp.GetRequiredService<LocalKnowledgeEngine>(),
            sp.GetRequiredService<IOptions<KnowledgeOptions>>()).Resolve());

        // 结果否决：检索零命中时终止生成。判定留在 C#，不在工具里做。
        // 管道只认识接口，不认识「知识库」——领域判断留在领域模块。
        services.AddSingleton<IToolResultVeto, SearchKnowledgeVeto>();

        // 制度闸实现（注入口 4）：宿主的动作闸工厂用 GetService<IPolicyBasisGate> 取它，
        // 取不到（没装配知识库）时声明了依据的动作会被拒绝——fail-closed，不降级放行。
        services.AddSingleton<IPolicyBasisGate, KnowledgePolicyBasisGate>();
        return services;
    }
}
