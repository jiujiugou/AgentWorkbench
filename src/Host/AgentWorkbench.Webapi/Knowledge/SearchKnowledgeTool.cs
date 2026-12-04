using System.Text.Json;
using AgentWorkbench.Knowledge.Abstractions;
using AgentWorkbench.Knowledge.Abstractions.Retrieval;
using AgentWorkbench.Tools.Abstractions;
using Microsoft.Extensions.AI;

namespace AgentWorkbench.Webapi.Knowledge;

/// <summary>
/// 工具 <c>search_knowledge</c>：在本进程的知识库里做一次检索。
/// </summary>
/// <remarks>
/// <para>
/// <b>它就是一个普通工具。</b>注册走 <see cref="IAgentToolProvider"/>，调用走 function call，
/// 跟 <c>propose_action</c>、<c>run_action_flow</c> 没有区别——没有 MCP 外壳、没有特殊路由。
/// </para>
/// <para>
/// 与普通工具唯一的差别在<b>产物</b>：它除了把结果返回给模型，还把结构化命中交给
/// <see cref="IKnowledgeEvidenceScope"/>。这是因为这批命中要在答案写完之后再被用一次
/// （引用核对、来源面板），而这次使用的对象是「哪一块、第几页、原文」，
/// 不是「模型看到了什么文本」。让产出的工具自己交，比让调度器回头解析返回更可靠：
/// 后者依赖工具名与返回格式，两者都会漂，漂了都不报错。
/// </para>
/// <para>
/// <b>返回形状是对模型的契约</b>：<c>{"hits":[{"chunkId","fileName","pageFrom","pageTo","content"}]}</c>。
/// 改形状会同时影响模型看到的文本与前端来源面板的解析。
/// </para>
/// </remarks>
public sealed class SearchKnowledgeTool : IAgentToolProvider
{
    private const int DefaultTopK = 5;

    private static readonly JsonSerializerOptions ReplyOptions = new(JsonSerializerDefaults.Web);

    private readonly IKnowledgeEngine _engine;
    private readonly IKnowledgeEvidenceScope _evidence;

    public SearchKnowledgeTool(IKnowledgeEngine engine, IKnowledgeEvidenceScope evidence)
    {
        _engine = engine;
        _evidence = evidence;
    }

    public IReadOnlyList<AITool> GetTools() =>
    [
        AIFunctionFactory.Create(
            SearchAsync,
            KnowledgeConstants.SearchToolName,
            "在企业资料库中检索。涉及企业规章、制度、流程、手册、产品资料时先调用它，" +
            "只依据返回的原文作答，并按返回顺序用 [1][2][3] 标注引用。" +
            "返回空数组表示资料库里没有相关内容——此时必须说明「资料中未找到」，不得凭常识作答。")
    ];

    /// <summary>
    /// 工具本体。公开是为了让验收测试直接调用，与模型走同一条路径。
    /// </summary>
    public async Task<string> SearchAsync(string query, int? topK = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return """{"hits":[]}""";

        var hits = await _engine.RetrieveAsync(query, topK ?? DefaultTopK, cancellationToken);

        // 先交证据再回给模型：即便序列化失败，本次证据也已经登记，
        // 来源面板不会因为「模型没读懂返回」而整块丢失。
        _evidence.Add(hits);

        // 回给模型的形状必须带 no（从 1 起）：提示词要求模型用 [n] 标注出处，
        // 而 [n] 的 n 就是这里的下标 + 1。缺了它，模型只能自己数数组，
        // 数错也不报错——引用会整体偏移一位。
        var payload = hits.Select((hit, index) => new
        {
            no = index + 1,
            hit.ChunkId,
            hit.FileName,
            hit.Seq,
            hit.Heading,
            hit.PageFrom,
            hit.PageTo,
            hit.Content
        });

        return JsonSerializer.Serialize(new { hits = payload }, ReplyOptions);
    }
}
