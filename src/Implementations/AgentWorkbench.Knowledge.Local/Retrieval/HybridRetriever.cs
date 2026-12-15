using System.Diagnostics;
using AgentWorkbench.Knowledge.Abstractions.Embedding;
using AgentWorkbench.Knowledge.Abstractions.Retrieval;
using AgentWorkbench.Knowledge.Local.Indexing;
using AgentWorkbench.Persistence;
using AgentWorkbench.Shared.Options;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentWorkbench.Knowledge.Local.Retrieval;

/// <summary>
/// 两路召回 + 融合：全文（bigram / bm25）与向量（bge-small-zh / 余弦距离）各出候选，
/// 过滤后按加权分排序，产出 <see cref="RetrievalHit"/>（含两路原始分数，供判定与面板）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不是 RRF：</b>RRF 只看名次不看分数，两路候选数量差异大时（文字路常常 0 条）
/// 名次的含义会漂。这里两路的分数都能归一到 0..1，加权平均更可解释，也更容易解释
/// 「为什么这条排第一」。
/// </para>
/// <para>
/// <b>为什么要覆盖率过滤：</b>bigram 的 MATCH 是 OR 拼接，任一片段命中就入选，
/// 于是「滞纳金」在库里 0 块也会捞回 5 条无关块（实测）。用「查询的 bigram 有多少比例
/// 真的出现在块里」再筛一次，才能让「资料里没有」被如实报出来。
/// </para>
/// <para>
/// <b>为什么不在这里做判定：</b>够不够由 <c>SufficiencyGate</c> 决定，它是纯函数，
/// 需要看到全部候选的距离分布。检索器只负责把候选和分数如实交出去。
/// </para>
/// </remarks>
public sealed class HybridRetriever
{
    private readonly IDocumentRepository _repository;
    private readonly IDbConnectionFactory _factory;
    private readonly IEmbeddingProvider _embedding;
    private readonly VectorIndex _vectorIndex;
    private readonly RetrievalOptions _options;
    private readonly ILogger<HybridRetriever> _logger;

    public HybridRetriever(
        IDocumentRepository repository,
        IDbConnectionFactory factory,
        IEmbeddingProvider embedding,
        VectorIndex vectorIndex,
        IOptions<KnowledgeOptions> options,
        ILogger<HybridRetriever> logger)
    {
        _repository = repository;
        _factory = factory;
        _embedding = embedding;
        _vectorIndex = vectorIndex;
        _options = options.Value.Retrieval;
        _logger = logger;
    }

    public async Task<IReadOnlyList<RetrievalHit>> RetrieveAsync(
        string query, int? topK, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var sw = Stopwatch.StartNew();
        var take = Math.Max(1, topK ?? _options.TopK);
        var candidates = Math.Max(take, take * Math.Max(1, _options.CandidateMultiplier));

        var vectorHits = await SearchVectorsAsync(query, candidates, cancellationToken);
        var keywordHits = await SearchKeywordAsync(query, candidates, cancellationToken);

        if (vectorHits.Count == 0 && keywordHits.Count == 0)
        {
            _logger.LogInformation(
                "检索无候选：Query 长度={Length} 向量可用={VectorAvailable} ElapsedMs={ElapsedMs}",
                query.Length, _vectorIndex.Enabled && _embedding.IsConfigured, sw.ElapsedMilliseconds);
            return [];
        }

        // 候选并集：同一个块可能两路都命中，取两路分数。
        var ids = vectorHits.Keys.Union(keywordHits.Keys).ToArray();
        var chunks = await LoadChunksAsync(ids);

        var queryTokens = BigramTokenizer.Tokens(query).Distinct(StringComparer.Ordinal).ToArray();
        var maxKeyword = keywordHits.Count == 0 ? 0 : keywordHits.Values.Max();
        var hits = new List<RetrievalHit>(ids.Length);

        foreach (var (chunkId, chunk) in chunks)
        {
            vectorHits.TryGetValue(chunkId, out var distance);
            keywordHits.TryGetValue(chunkId, out var keywordScore);
            var hasVector = vectorHits.ContainsKey(chunkId);
            var hasKeyword = keywordHits.ContainsKey(chunkId);

            // 两条路各自判断「这一次的分数可不可信」，而不是「这个块要不要淘汰」。
            // 早先的写法是两路各自 continue：一个块被两路同时命中反而更容易被杀
            // （向量距离达标、文字覆盖率低 → 整块淘汰）。召回越全越容易被淘汰，
            // 跟双路召回的目的正好相反。
            var vectorUsable = hasVector && distance <= _options.MaxVectorDistance;

            var keyword = 0d;
            if (hasKeyword && maxKeyword > 0)
            {
                var coverage = Coverage(queryTokens, chunk.Content);

                // 覆盖率不达标 = 文字分不可信（典型的「只命中一个碎片」），不是块不可用。
                if (coverage >= _options.MinKeywordCoverage)
                {
                    keyword = keywordScore / maxKeyword;
                    if (keyword < _options.KeywordFloor)
                        keyword = 0;
                }
            }

            // 两路都给不出可信分数，才淘汰。
            if (!vectorUsable && keyword == 0)
            {
                _logger.LogDebug(
                    "淘汰 ChunkId={ChunkId} 有向量={HasVector} 距离={Distance} 可用={VectorUsable} " +
                    "有文字={HasKeyword} 文字分={Keyword}",
                    chunkId, hasVector, distance, vectorUsable, hasKeyword, keyword);
                continue;
            }

            // 语义分：距离越小越好，转成 0..1 的相似度。
            var semantic = vectorUsable ? Math.Clamp(1 - distance, 0, 1) : 0;

            var weightSum =
                (vectorUsable ? _options.SemanticWeight : 0) + (keyword > 0 ? _options.KeywordWeight : 0);
            var fused = weightSum == 0
                ? 0
                : ((vectorUsable ? _options.SemanticWeight * semantic : 0)
                   + (keyword > 0 ? _options.KeywordWeight * keyword : 0)) / weightSum;

            hits.Add(new RetrievalHit
            {
                ChunkId = chunkId,
                DocumentId = chunk.DocumentId,
                FileName = chunk.FileName,
                DocumentSha256 = chunk.DocumentSha256,
                Seq = chunk.Seq,
                Heading = chunk.Heading,
                PageFrom = chunk.PageFrom,
                PageTo = chunk.PageTo,
                Content = chunk.Content,
                // 超出阈值的距离不写进来：判定块只该看到「可信的证据」，
                // 把超标距离记成 null，比记一个「反正不能用」的数更容易解释。
                VectorScore = vectorUsable ? distance : null,
                TextScore = keyword > 0 ? keywordScore : null,
                FusedScore = fused
            });
        }

        var result = hits
            .OrderByDescending(h => h.FusedScore)
            .ThenBy(h => h.VectorScore ?? double.MaxValue)
            .Take(take)
            .ToList();

        _logger.LogInformation(
            "检索完成：候选 向量={VectorCount} 关键词={KeywordCount} 载入={Loaded} 保留={Kept} 返回={Returned} ElapsedMs={ElapsedMs}",
            vectorHits.Count, keywordHits.Count, chunks.Count, hits.Count, result.Count,
            sw.ElapsedMilliseconds);

        return result;
    }

    private async Task<Dictionary<long, double>> SearchVectorsAsync(
        string query, int limit, CancellationToken cancellationToken)
    {
        var hits = new Dictionary<long, double>();
        if (!_embedding.IsConfigured || !_vectorIndex.Enabled)
            return hits;

        try
        {
            var vectors = await _embedding.EmbedAsync([query], cancellationToken);
            if (vectors.Length == 0)
                return hits;

            foreach (var (chunkId, distance) in
                     await _vectorIndex.SearchAsync(vectors[0], limit, cancellationToken))
            {
                hits[chunkId] = distance;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 向量路失败不阻断检索：全文路仍然可用，这是设计上的降级点。
            _logger.LogWarning(ex, "向量召回失败，本次仅用全文路：{Message}", ex.Message);
        }

        return hits;
    }

    private async Task<Dictionary<long, double>> SearchKeywordAsync(
        string query, int limit, CancellationToken cancellationToken)
    {
        var tokens = BigramTokenizer.Tokens(query).Distinct(StringComparer.Ordinal).ToArray();
        if (tokens.Length == 0)
            return [];

        // 每个 token 用引号包住，避免 H5U-02 这类含连字符的型号被当成 FTS 语法。
        var match = string.Join(" OR ", tokens.Select(t => $"\"{t.Replace("\"", "\"\"")}\""));

        using var connection = _factory.Create();
        var rows = await connection.QueryAsync<(long ChunkId, double Score)>(
            new CommandDefinition(
                """
                SELECT CAST(chunk_id AS INTEGER) AS ChunkId, bm25(chunks_fts) AS Score
                FROM chunks_fts
                WHERE chunks_fts MATCH @match
                ORDER BY Score
                LIMIT @limit
                """,
                new { match, limit },
                cancellationToken: cancellationToken));

        // FTS5 的 bm25 是负数（越小越相关），取反成「越大越相关」再参与归一。
        return rows
            .Where(r => double.IsFinite(r.Score))
            .GroupBy(r => r.ChunkId)
            .ToDictionary(g => g.Key, g => -g.Min(r => r.Score));
    }

    /// <summary>查询的 bigram 有多少比例出现在块里（0..1）。用块正文现算，不依赖索引。</summary>
    private static double Coverage(IReadOnlyList<string> queryTokens, string content)
    {
        if (queryTokens.Count == 0)
            return 0;

        var contentTokens = BigramTokenizer.Tokens(content).ToHashSet(StringComparer.Ordinal);
        var matched = queryTokens.Count(contentTokens.Contains);
        return (double)matched / queryTokens.Count;
    }

    private async Task<Dictionary<long, ChunkView>> LoadChunksAsync(long[] ids)
    {
        if (ids.Length == 0)
            return [];

        using var connection = _factory.Create();
        var rows = await connection.QueryAsync<ChunkView>(
            """
            SELECT c.id AS ChunkId, c.document_id AS DocumentId, d.file_name AS FileName,
                   d.sha256 AS DocumentSha256,
                   c.seq AS Seq, c.heading AS Heading,
                   c.page_from AS PageFrom, c.page_to AS PageTo, c.content AS Content
            FROM chunks c
            JOIN documents d ON d.id = c.document_id
            WHERE c.id IN @ids
            """,
            new { ids });

        return rows.ToDictionary(r => r.ChunkId);
    }

    private sealed class ChunkView
    {
        public long ChunkId { get; set; }
        public string DocumentId { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string? DocumentSha256 { get; set; }
        public int Seq { get; set; }
        public string? Heading { get; set; }
        public int PageFrom { get; set; }
        public int PageTo { get; set; }
        public string Content { get; set; } = string.Empty;
    }
}
