namespace AgentWorkbench.Knowledge.Abstractions;

/// <summary>知识库常量。</summary>
public static class KnowledgeConstants
{
    /// <summary>
    /// 向量维度（bge-small-zh-v1.5 = 512）。<b>必须与 Embedding 模型一致</b>。
    /// </summary>
    /// <remarks>
    /// 从 1024（bge-m3）改成 512 会让既有的 <c>chunks_vec</c> 列类型失配，
    /// 旧向量一律作废、必须重建——这是显式的代价，不是可以忽略的迁移。
    /// </remarks>
    public const int EmbeddingDimensions = 512;

    /// <summary>sqlite-vec 向量集合名。</summary>
    public const string VectorCollection = "chunks_vec";

    /// <summary>FTS5 全文表名。</summary>
    public const string FtsTable = "chunks_fts";

    /// <summary>
    /// 检索工具的对外名（function call）。
    /// </summary>
    /// <remarks>
    /// 两个地方要用同一个名字：工具的注册名，与「零命中即终止生成」的否决判断。
    /// 分写两份字面量迟早漂——漂了不报错，只是否决再也不触发。
    /// </remarks>
    public const string SearchToolName = "search_knowledge";
}
