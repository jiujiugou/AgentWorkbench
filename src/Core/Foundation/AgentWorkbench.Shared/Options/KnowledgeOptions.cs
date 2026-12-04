namespace AgentWorkbench.Shared.Options;

/// <summary>
/// 知识库配置：索引写入 + 检索召回 + 引用判定。
/// </summary>
/// <remarks>
/// 检索参数在本进程内生效（<c>HybridRetriever</c>），不再是「改了没反应」的旋钮；
/// 拒答的两个阈值 <see cref="SufficiencyOptions"/> 也在这里，未配时判定如实返回
/// <c>undetermined</c>，不假装通过。
/// </remarks>
public sealed class KnowledgeOptions
{
    public const string SectionName = "Knowledge";

    /// <summary>知识引擎：local | anythingllm | ragflow | opencontracts。只影响索引写入实现。</summary>
    public string Provider { get; set; } = "local";

    /// <summary>引用二级校验的覆盖率下限（0 到 1）：该句的两字组合有多少出现在所指的那一块里。</summary>
    public double? CitationCoverageThreshold { get; set; }

    /// <summary>无出处句比例达到它，整段答案标「无资料支撑」。默认 1.0：一句出处都没有才标。</summary>
    public double? UnsupportedRatio { get; set; } = 1.0;

    /// <summary>索引写入用的 embedding 配置。</summary>
    public EmbeddingOptions Embedding { get; set; } = new();

    /// <summary>混合召回的参数。</summary>
    public RetrievalOptions Retrieval { get; set; } = new();

    public RerankOptions Rerank { get; set; } = new();
}

/// <summary>
/// 两路召回的参数。
/// </summary>
/// <remarks>
/// 三个阈值分工不同：<see cref="MaxVectorDistance"/> 挡「语义上也不像」的块，
/// <see cref="MinKeywordCoverage"/> 挡「只有一个碎片碰巧匹配」的块（实测「滞纳金」库里 0 块
/// 仍返 5 条，就是 OR 拼接造成的），<see cref="SufficiencyOptions"/> 回答「留下的这些够不够」。
/// 三者缺一，都会出现「有结果但没依据」。
/// </remarks>
public sealed class RetrievalOptions
{
    /// <summary>返回给模型的块数。</summary>
    public int TopK { get; set; } = 5;

    /// <summary>每路多取几倍候选，供过滤后仍有足量可选。</summary>
    public int CandidateMultiplier { get; set; } = 4;

    /// <summary>查询的两字组合至少有这个比例出现在块里，文字路才算命中。</summary>
    public double MinKeywordCoverage { get; set; } = 0.5;

    /// <summary>向量余弦距离上限（0 同向、1 正交）。实测中文无关句距离约 0.45，故取 0.45。</summary>
    public double MaxVectorDistance { get; set; } = 0.45;

    /// <summary>语义路在融合分里的权重。</summary>
    public double SemanticWeight { get; set; } = 0.9;

    /// <summary>关键词路在融合分里的权重。</summary>
    public double KeywordWeight { get; set; } = 0.1;

    /// <summary>字面命中下限：关键词路归一后低于它直接归零，避免单碎片命中拿到高分。</summary>
    public double KeywordFloor { get; set; } = 0.01;

    /// <summary>
    /// 判定块：第一名距离低于它才算"够近"（制度闸判 answered 的必要条件）。
    /// 与 MaxVectorDistance 同源但语义不同：那是召回过滤线，这是判定线。未在真实语料校准前不要改小。
    /// </summary>
    public double SufficientDistance { get; set; } = 0.45;

    /// <summary>
    /// 判定块：第二名到第五名平均距离与第一名的间隔低于它，判"无赢家"（weak）。
    /// 校准参数不是规则——换模型或换语料分布必须重新实测，默认值取自 2026-12 六篇语料首测。
    /// </summary>
    public double RefuseMargin { get; set; } = 0.10;
}

/// <summary>Embedding 配置：Provider = none | ollama | openai | onnx（进程内 ONNX 模型）。</summary>
public sealed class EmbeddingOptions
{
    public string Provider { get; set; } = "none";

    public string BaseUrl { get; set; } = "http://localhost:11434";

    /// <summary>
    /// 模型名。留空由各 provider 自己兜底：onnx → bge-small-zh-v1.5，ollama → bge-m3，
    /// openai → 视为未配置（必须显式给模型名）。
    /// </summary>
    /// <remarks>
    /// 不在这里写死默认值：写死会盖掉 provider 的兜底，换模型时只改了地址、忘了改名，
    /// 就会带着上一个模型的名字去请求，而且不报错。
    /// </remarks>
    public string Model { get; set; } = string.Empty;

    public string ApiKey { get; set; } = string.Empty;

    /// <summary>ONNX 模型文件路径（<c>Provider=onnx</c> 时必填）。空则视为未配置。</summary>
    public string ModelPath { get; set; } = string.Empty;

    /// <summary>ONNX 模型的 BERT 词表路径（<c>vocab.txt</c>，<c>Provider=onnx</c> 时必填）。</summary>
    public string VocabPath { get; set; } = string.Empty;

    public int Dimensions { get; set; } = 512;

    /// <summary>
    /// 一轮批量向量化的总预算（含全部重试与退避）。超时按暂时性失败处理。
    /// </summary>
    /// <remarks>
    /// 是"总寿命"而不是"单次超时"：单次超时由装饰器从总预算内派生（约 80% / (重试次数+1)）。
    /// 若把总预算当单次超时用，重试加退避必然超出它，RetryCount 会形同虚设。
    /// </remarks>
    public int TimeoutSeconds { get; set; } = 20;

    /// <summary>暂时性失败的重试次数；0 = 不重试。永久性失败（401/404/维度不符）一律不重试。</summary>
    public int MaxRetryAttempts { get; set; } = 2;
}

/// <summary>重排配置（P1 默认关闭）。</summary>
public sealed class RerankOptions
{
    public bool Enabled { get; set; }
}
