using AgentWorkbench.Knowledge.Abstractions;
using AgentWorkbench.Knowledge.Abstractions.Retrieval;
using AgentWorkbench.Knowledge.Local.Sufficiency;
using AgentWorkbench.Ports;
using AgentWorkbench.Shared.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentWorkbench.Knowledge.Local.Policy;

/// <summary>
/// 制度闸的检索实现：把「这个动作依据什么制度」翻译成检索 + 判定，再翻译回底座认识的结论。
/// 底座只认识 <see cref="PolicyOutcomes"/> 四个值与证据引用，不认识 RAG——
/// 换掉这里的实现（换引擎、换判定规则），五道闸的形状不变。
/// </summary>
/// <remarks>
/// 失败语义只有一句：判不出来就不是放行。引擎没开、阈值没配、检索抛异常，全部返回
/// <see cref="PolicyOutcomes.Unavailable"/>，由网关落成 policy_unavailable 拒绝——
/// 「没资格判」和「判过没依据」是两个码（<see cref="ActionRejectionCodes"/>），审计里分得清。
/// </remarks>
public sealed class KnowledgePolicyBasisGate : IPolicyBasisGate
{
    private readonly IKnowledgeEngine _engine;
    private readonly KnowledgeOptions _options;
    private readonly ILogger<KnowledgePolicyBasisGate> _logger;

    public KnowledgePolicyBasisGate(
        IKnowledgeEngine engine,
        IOptions<KnowledgeOptions> options,
        ILogger<KnowledgePolicyBasisGate> logger)
    {
        _engine = engine;
        _options = options.Value;
        _logger = logger;
    }

    public async ValueTask<PolicyDecision> EvaluateAsync(PolicyBasisQuery query, CancellationToken ct)
    {
        if (!_engine.Capabilities.Retrieve)
            return new PolicyDecision(PolicyOutcomes.Unavailable, "knowledge_engine_retrieve_disabled", null);

        IReadOnlyList<RetrievalHit> hits;
        try
        {
            hits = await _engine.RetrieveAsync(query.Basis.Query, _options.Retrieval.TopK, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 检索基础设施故障：对声明了依据的动作等于「无法判定」，fail-closed，绝不放行。
            _logger.LogError(ex, "制度闸检索失败：action={ActionKey} query={Query}", query.ActionKey, query.Basis.Query);
            return new PolicyDecision(PolicyOutcomes.Unavailable, "retrieval_failed", null);
        }

        var verdict = SufficiencyGate.Judge(hits, new SufficiencyOptions(
            _options.Retrieval.RefuseMargin, _options.Retrieval.SufficientDistance));

        var decision = verdict.Verdict switch
        {
            SufficiencyVerdict.Answered => new PolicyDecision(PolicyOutcomes.Answered, "sufficient", Citations(hits)),
            // 像但分不出：升级人工。带引用走——审批人要看闸为什么犹豫。
            SufficiencyVerdict.Weak => new PolicyDecision(PolicyOutcomes.Weak, verdict.Reason ?? "weak", Citations(hits)),
            // 库里没有依据：拒绝自动执行。不带引用——把"有点像"的条文报上去会误导人。
            SufficiencyVerdict.Insufficient => new PolicyDecision(PolicyOutcomes.NoBasis, verdict.Reason ?? "insufficient", null),
            _ => new PolicyDecision(PolicyOutcomes.Unavailable, verdict.Reason ?? "undetermined", null),
        };

        _logger.LogInformation(
            "制度闸判定：action={ActionKey} verdict={Verdict} top={TopDistance} margin={Margin} → {Outcome}",
            query.ActionKey, verdict.Verdict, verdict.TopDistance, verdict.Margin, decision.Outcome);
        return decision;
    }

    /// <summary>
    /// 命中的前几条翻译成证据引用。底座只拿引用（文件/序号/页/文档内容版本），不拿正文。
    /// 版本来自 <c>documents.sha256</c>，由检索器经 <see cref="RetrievalHit"/> 带到这里——
    /// 审计引用串带上它，制度改版后还能说明当时引用的是哪一版。
    /// </summary>
    private static IReadOnlyList<EvidenceRef> Citations(IReadOnlyList<RetrievalHit> hits)
        => [.. hits.Take(SufficiencyGate.MarginWindow).Select(h => new EvidenceRef(
            h.ChunkId.ToString(), h.FileName, h.Seq, h.PageFrom, h.DocumentSha256))];
}
