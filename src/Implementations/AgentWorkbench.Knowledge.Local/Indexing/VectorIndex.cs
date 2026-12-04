using System.Diagnostics;
using AgentWorkbench.Knowledge.Abstractions;
using AgentWorkbench.Knowledge.Local.Retrieval;
using CommunityToolkit.VectorData.SqliteVec;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.VectorData;

namespace AgentWorkbench.Knowledge.Local.Indexing;

/// <summary>
/// 向量索引：封装 sqlite-vec 的懒加载与错误降级。
/// </summary>
/// <remarks>
/// <para><b>Score 的语义是余弦距离</b>（0 = 同一向量，1 = 正交），与
/// <see cref="AgentWorkbench.Knowledge.Abstractions.Retrieval.RetrievalHit.VectorScore"/> 一致，
/// 也与 <c>SufficiencyGate</c>「取最小值」的判定方向一致。实测确认过，不是按文档猜的。</para>
/// <para>后端不可用时 <see cref="Enabled"/> 置 false，写入侧自动退回「只建全文索引」，
/// 检索侧返回空——两个方向都不能抛，否则一次扩展缺失会让整条知识库链路停摆。</para>
/// </remarks>
public sealed class VectorIndex
{
    private readonly SqliteVectorStore _store;
    private readonly ILogger<VectorIndex> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private VectorStoreCollection<long, ChunkVectorRecord>? _collection;

    public VectorIndex(SqliteVectorStore store, ILogger<VectorIndex> logger)
    {
        _store = store;
        _logger = logger;
    }

    public bool Enabled { get; private set; } = true;

    public async Task<VectorStoreCollection<long, ChunkVectorRecord>?> GetCollectionAsync(
        bool create, CancellationToken cancellationToken)
    {
        if (!Enabled)
            return null;
        if (_collection is not null)
            return _collection;

        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (_collection is null)
            {
                var sw = Stopwatch.StartNew();
                var collection = _store.GetCollection<long, ChunkVectorRecord>(KnowledgeConstants.VectorCollection);
                if (create)
                {
                    await collection.EnsureCollectionExistsAsync(cancellationToken);
                    await VerifyCollectionAsync(collection, cancellationToken);
                }
                _collection = collection;
                _logger.LogInformation("VectorIndex initialized: Enabled={Enabled} ElapsedMs={ElapsedMs}", Enabled, sw.ElapsedMilliseconds);
            }
            return _collection;
        }
        catch (Exception ex)
        {
            Enabled = false;
            _logger.LogError(ex, "向量库初始化失败，降级为纯全文检索：{Message}", ex.Message);
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task UpsertAsync(IReadOnlyList<ChunkVectorRecord> records, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var collection = await GetCollectionAsync(create: true, cancellationToken);
        if (collection is null)
        {
            _logger.LogDebug("UpsertAsync skipped: collection null ElapsedMs={ElapsedMs}", sw.ElapsedMilliseconds);
            return;
        }
        await collection.UpsertAsync(records, cancellationToken);
        _logger.LogDebug("UpsertAsync: {Count} records ElapsedMs={ElapsedMs}", records.Count, sw.ElapsedMilliseconds);
    }

    public async Task DeleteAsync(IEnumerable<long> chunkIds, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var collection = await GetCollectionAsync(create: false, cancellationToken);
        if (collection is null)
        {
            _logger.LogDebug("DeleteAsync skipped: collection null ElapsedMs={ElapsedMs}", sw.ElapsedMilliseconds);
            return;
        }
        try
        {
            await collection.DeleteAsync(chunkIds, cancellationToken);
        }
        catch (Exception ex) when (IsMissingTable(ex))
        {
            // 集合从未建立（例如刚换过模型的空库）：没有表等于没有可删的向量，不是失败。
            // 早先这里会把「删不掉」传回索引层，导致重建索引在第一步就中止。
            _logger.LogDebug("DeleteAsync: 向量集合不存在，视为已清理");
            return;
        }

        _logger.LogDebug("DeleteAsync: {Count} ids ElapsedMs={ElapsedMs}", chunkIds.Count(), sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// 向量召回：返回 chunkId 与<b>余弦距离</b>（越小越相似）。
    /// </summary>
    /// <remarks>
    /// 索引不可用（扩展缺失、集合未建）时返回空集合而不抛：调用方据此退回纯全文，
    /// 而不是让整个检索失败。空结果与「确实没有相近块」在调用方眼里是同一种情况，
    /// 这是可以接受的——因为向量路本来就是可选增强。
    /// </remarks>
    public async Task<IReadOnlyList<(long ChunkId, double Distance)>> SearchAsync(
        ReadOnlyMemory<float> queryVector, int topK, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var collection = await GetCollectionAsync(create: false, cancellationToken);
        if (collection is null)
        {
            _logger.LogDebug("SearchAsync skipped: collection null");
            return [];
        }

        var hits = new List<(long, double)>(topK);
        try
        {
            await foreach (var result in collection.SearchAsync(queryVector, topK, cancellationToken: cancellationToken))
            {
                // Score 缺失按 1（最大距离）处理：不能当 0，否则无关块会被当成完全匹配。
                hits.Add((result.Record.ChunkId, result.Score ?? 1.0));
            }
        }
        catch (Exception ex) when (IsMissingTable(ex))
        {
            // 集合未建立：向量路本来就没有可搜的东西，返回空让调用方退回纯全文。
            _logger.LogDebug("SearchAsync: 向量集合不存在，返回空");
            return [];
        }

        _logger.LogDebug("SearchAsync: topK={TopK} hits={Hits} ElapsedMs={ElapsedMs}",
            topK, hits.Count, sw.ElapsedMilliseconds);
        return hits;
    }

    /// <summary>
    /// 核对集合真的建出来了。
    /// </summary>
    /// <remarks>
    /// <c>EnsureCollectionExists</c> 不抛异常不等于表存在：vec0 扩展不可用时它会静默跳过建表，
    /// 故障要等到第一次写入才以 <c>no such table</c> 的形式冒出来，而那时已经离现场很远了
    /// （看起来像"写入失败"，实际是"扩展没加载"）。这里主动读一次，把静默失败变成显式失败。
    /// </remarks>
    private static async Task VerifyCollectionAsync(
        VectorStoreCollection<long, ChunkVectorRecord> collection, CancellationToken cancellationToken)
    {
        try
        {
            await collection.GetAsync(0L, cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (IsMissingTable(ex))
        {
            throw new InvalidOperationException(
                "向量集合未建立：sqlite-vec 扩展不可用（no such module: vec0）。" +
                "检索将退回纯全文；请确认进程中先加载了带 vec0 的 SQLite provider。", ex);
        }
    }

    /// <summary>
    /// 判断异常链里是否有「表不存在」。CommunityToolkit 会把它包进
    /// <c>VectorStoreException</c>，只看最外层会漏掉。
    /// </summary>
    private static bool IsMissingTable(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
