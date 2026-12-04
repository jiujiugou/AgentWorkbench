using AgentWorkbench.Domain;
using AgentWorkbench.Knowledge.Abstractions;
using AgentWorkbench.Knowledge.Abstractions.Embedding;
using AgentWorkbench.Knowledge.Abstractions.Retrieval;
using AgentWorkbench.Knowledge.Local.Indexing;
using AgentWorkbench.Knowledge.Local.Retrieval;
using AgentWorkbench.Shared.Options;
using AgentWorkbench.Persistence;
using Microsoft.Extensions.Options;

namespace AgentWorkbench.Knowledge.Local;

/// <summary>本地知识引擎：索引写入、清理与两路召回；判定不在这里。</summary>
/// <remarks>
/// 写入与检索都在本进程：文档上传 → 解析 → 切片 → 写 FTS/向量，检索走 <see cref="HybridRetriever"/>。
/// 判定（<c>SufficiencyGate</c> / <c>CitationVerifier</c>）由 Host 直接调用，
/// 不经 DI——判定是判据，不是可替换的服务。
/// </remarks>
public sealed class LocalKnowledgeEngine : IKnowledgeEngine
{
    private readonly IDocumentRepository _repository;
    private readonly ChunkIndexer _indexer;
    private readonly HybridRetriever _retriever;
    private readonly IEmbeddingProvider _embedding;
    private readonly KnowledgeOptions _options;

    public LocalKnowledgeEngine(
        IDocumentRepository repository,
        ChunkIndexer indexer,
        HybridRetriever retriever,
        IEmbeddingProvider embedding,
        IOptions<KnowledgeOptions> options)
    {
        _repository = repository;
        _indexer = indexer;
        _retriever = retriever;
        _embedding = embedding;
        _options = options.Value;
    }

    public string Provider => "local";

    /// <summary>召回在本进程执行；问答仍由上层（模型 + 工具）完成。</summary>
    public KnowledgeCapabilities Capabilities =>
        new(Retrieve: true, Ask: false, Upload: false, Rerank: _options.Rerank.Enabled);

    public async Task<KnowledgeStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var documents = await _repository.ListAsync();
        var indexed = await _indexer.CountIndexedChunksAsync();
        return new KnowledgeStatus(
            Provider,
            Capabilities,
            EmbeddingConfigured: _embedding.IsConfigured && _indexer.VectorEnabled,
            EmbeddingProvider: _embedding.Name,
            EmbeddingModel: _embedding.Model,
            DocumentCount: documents.Count,
            IndexedChunkCount: indexed);
    }

    public Task<IndexResult> IndexDocumentAsync(string documentId, CancellationToken cancellationToken)
        => _indexer.IndexDocumentAsync(documentId, cancellationToken);

    public Task<RemoveResult> RemoveDocumentAsync(string documentId, CancellationToken cancellationToken)
        => _indexer.RemoveDocumentAsync(documentId, cancellationToken);

    public Task<IReadOnlyList<RetrievalHit>> RetrieveAsync(
        string query, int? topK, CancellationToken cancellationToken)
        => _retriever.RetrieveAsync(query, topK, cancellationToken);
}
