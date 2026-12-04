using AgentWorkbench.Knowledge.Abstractions.Retrieval;

namespace AgentWorkbench.Webapi.Knowledge;

/// <summary>
/// 一次作答的证据作用域：检索工具执行时把命中交进来，Hub 在收尾时读它。
/// </summary>
/// <remarks>
/// <para>
/// 这是「证据不从工具返回里捞，而由产出它的工具自己交」的落点。有了它，
/// 调用方不需要认识工具名、也不需要解析工具返回的 JSON——两件容易漂且不报错的事同时消失。
/// </para>
/// <para>
/// 与 <c>IActionSubjectScope</c> 同一个模式：工具是单例，值随异步流进入工具调用，
/// 作用域结束自动还原，并发请求之间不串。
/// </para>
/// </remarks>
public interface IKnowledgeEvidenceScope
{
    /// <summary>为一次 run 建立证据作用域；<c>Dispose</c> 即结束。</summary>
    IDisposable Begin();

    /// <summary>
    /// 本次 run <b>最后一次</b>有效检索的命中；从未检索到任何东西时为 <c>null</c>。
    /// </summary>
    /// <remarks>
    /// 只留最后一次、不累积：每次检索返回的块各自从 1 编号，模型写的 <c>[n]</c>
    /// 对应的是它最后一次看到的那批。合并会让编号互相撞号。
    /// </remarks>
    IReadOnlyList<RetrievalHit>? Last { get; }

    /// <summary>登记一批命中。空集合不算一次有效检索，不覆盖基准。</summary>
    void Add(IReadOnlyList<RetrievalHit> hits);
}

/// <summary><see cref="IKnowledgeEvidenceScope"/> 的宿主实现。</summary>
public sealed class KnowledgeEvidenceScope : IKnowledgeEvidenceScope
{
    private static readonly AsyncLocal<RunEvidence?> Scoped = new();

    public IDisposable Begin() => new Scope(new RunEvidence());

    public IReadOnlyList<RetrievalHit>? Last => Scoped.Value?.Last;

    public void Add(IReadOnlyList<RetrievalHit> hits)
    {
        // 空结果不覆盖：第二次检索零命中时若清空，前一批证据会连同引用一起失效。
        if (hits.Count == 0)
            return;

        // 不在作用域内（工具被直接调用、测试、后台任务）时静默丢弃：
        // 证据只在一次作答里有意义，没有 run 就没有「引用基准」这回事。
        if (Scoped.Value is { } current)
            current.Last = hits;
    }

    /// <summary>一次 run 的证据状态。可变对象：同一异步流内外共享同一个引用。</summary>
    private sealed class RunEvidence
    {
        public IReadOnlyList<RetrievalHit>? Last { get; set; }
    }

    private sealed class Scope : IDisposable
    {
        private readonly RunEvidence? _previous;
        private bool _disposed;

        public Scope(RunEvidence current)
        {
            _previous = Scoped.Value;
            Scoped.Value = current;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            Scoped.Value = _previous;
        }
    }
}
