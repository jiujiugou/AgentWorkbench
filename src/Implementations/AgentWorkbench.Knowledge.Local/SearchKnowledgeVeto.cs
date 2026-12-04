using System.Text.Json;
using AgentWorkbench.Knowledge.Abstractions;
using AgentWorkbench.Knowledge.Abstractions.Retrieval;
using AgentWorkbench.Knowledge.Local.Sufficiency;
using AgentWorkbench.Runtime.Tools;
using AgentWorkbench.Shared;

namespace AgentWorkbench.Knowledge.Local;

/// <summary>
/// 检索结果否决：模型调了检索工具、判定为「资料不足」时终止这一轮生成。
/// </summary>
/// <remarks>
/// <para>
/// <b>判定留在 C#，不交给工具。</b>把 verdict 塞进工具返回，等于让被校验的一方自己出结论。
/// 这里把工具返回还原成 <see cref="RetrievalHit"/> 后交给既有的 <see cref="SufficiencyGate"/>，
/// 判据不在否决层重写第二遍。
/// </para>
/// <para>
/// <b>它为什么还认工具名</b>：否决是「针对某一次调用的反应」，
/// 必须知道哪次调用算检索——这不是调度依赖（调度器不需要认识工具）。
/// 名字统一取自 <see cref="KnowledgeConstants.SearchToolName"/>，两处共用一份，
/// 分开写字面量迟早漂，漂了不报错、只是否决再也不触发。
/// </para>
/// <para>
/// <b>能力边界（不要误读成已闭环）</b>：阈值当前传的是 <see cref="SufficiencyOptions.Unset"/>，
/// 于是 <see cref="SufficiencyGate"/> 只会命中 <c>no_candidates</c>（一次都没召回）这一条；
/// 其余三条（no_winner / too_far / answered）都会落在 <c>undetermined</c> 而不否决。
/// 也就是说它现在只拦「检索了但一条都没有」，拦不住「召回了一堆但都不够」。
/// </para>
/// <para>
/// 解析失败一律<b>不否决</b>：格式变了应该让来源面板少一块，不该把正常对话全部拒掉。
/// 保守方向在这条链路上是单向的——宁可放过，不可误杀。
/// </para>
/// </remarks>
public sealed class SearchKnowledgeVeto : IToolResultVeto
{
    private static readonly JsonSerializerOptions HitOptions = new(JsonSerializerDefaults.Web);

    public AgentRunStop? Inspect(string toolName, string? result)
    {
        if (!string.Equals(toolName, KnowledgeConstants.SearchToolName, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(result))
            return null;

        try
        {
            using var document = JsonDocument.Parse(result);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("hits", out var hitsElement)
                || hitsElement.ValueKind != JsonValueKind.Array)
                return null; // 不是检索结果（工具报错对象），不否决

            var hits = hitsElement.Deserialize<List<RetrievalHit>>(HitOptions) ?? [];
            var verdict = SufficiencyGate.Judge(hits, SufficiencyOptions.Unset);
            if (!string.Equals(verdict.Verdict, SufficiencyVerdict.Insufficient, StringComparison.Ordinal))
                return null;

            return new AgentRunStop(
                AgentRunStatus.Refused,
                AgentRunCode.KnowledgeInsufficient,
                KnowledgeRefusal.Text);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
