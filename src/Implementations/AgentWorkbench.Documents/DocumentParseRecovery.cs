namespace AgentWorkbench.Documents;

using AgentWorkbench.Persistence;

/// <summary>
/// 启动恢复端口。
/// </summary>
/// <remarks>
/// 单独抽接口不是为了将来换实现，是为了让「Worker 到底有没有调用恢复」可被断言——
/// 一个恢复服务写好了却没接上，是这类机制最典型的失败方式，而它不会在编译期暴露。
/// </remarks>
public interface IDocumentParseRecovery
{
    /// <summary>把未完成的文档重新入队，返回入队条数。</summary>
    Task<int> RecoverAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// 启动恢复：把上一次进程留下的未完成文档重新放回解析队列。
///
/// <para>
/// 存在的理由是一次具体的不一致：<b>状态落库了，队列没有</b>。
/// <see cref="DocumentParseQueue"/> 是内存 Channel，进程一死就空；
/// 而 <c>documents.status</c> 还停在 <c>parsing</c>（正在解析的那篇）或 <c>pending</c>（排队的那些）。
/// 没有这一步，用户看到的是「文档一直在解析中」，唯一出路是手动点重新解析——
/// 这不是恢复，是把故障处理转嫁给用户。
/// </para>
/// <para>
/// 恢复只做一件事：按状态把 id 读出来再入队。<b>不判断内容、不改状态、不猜失败原因</b>。
/// <c>parsing</c> 直接重跑是安全的：<see cref="DocumentParseWorker"/> 会重新写一遍状态，
/// 且重建索引前先清理旧 chunk 与向量，不会留下孤儿。
/// </para>
/// <para>
/// 与动作侧的 <c>RunRecoveryService</c> 同形不同物：那边是「不知道对方成没成，只能查证」，
/// 这边是「我们自己没做完，重做一遍就是对的」——文档解析是幂等的，动作不是。
/// </para>
/// </summary>
public sealed class DocumentParseRecovery : IDocumentParseRecovery
{
    private readonly IDocumentRepository _repository;
    private readonly IDocumentParseQueue _queue;
    private readonly ILogger<DocumentParseRecovery> _logger;

    public DocumentParseRecovery(
        IDocumentRepository repository,
        IDocumentParseQueue queue,
        ILogger<DocumentParseRecovery> logger)
    {
        _repository = repository;
        _queue = queue;
        _logger = logger;
    }

    /// <summary>返回重新入队的条数。0 是正常结果（上次干净退出）。</summary>
    public async Task<int> RecoverAsync(CancellationToken cancellationToken = default)
    {
        var ids = await _repository.ListUnfinishedAsync(cancellationToken);
        foreach (var id in ids)
            await _queue.EnqueueAsync(id, cancellationToken);

        if (ids.Count > 0)
            _logger.LogInformation("启动恢复：{Count} 篇未完成的文档重新入队", ids.Count);
        else
            _logger.LogDebug("启动恢复：没有未完成的文档");

        return ids.Count;
    }
}
