namespace AgentWorkbench.Ports;

/// <summary>注入口 1：底座问「能不能做」，不理解判据内容。唯一 PDP 在企业应用层。</summary>
public sealed record PermissionQuery(string Subject, string ActionKey, string Scope);

/// <summary>权限判定。Reason 供审计留痕，不参与决策逻辑。</summary>
public sealed record PermissionDecision(bool Allow, string Reason);

/// <summary>第 1 道：Schema 校验结果。Schema 本体由动作域提供，底座只按 SchemaId 取用。</summary>
public sealed record SchemaDecision(bool Valid, string Reason);

/// <summary>
/// 注入口 2：业务规则判定。<c>Evidence</c> 是条款/依据快照的引用（片段 id、文件名、序号、页码），
/// 由动作域注入，落在 C# 侧；底座不复制正文、不解读内容（M1 设计 §6）。
/// </summary>
public sealed record RuleDecision(bool Allow, string Reason, IReadOnlyList<EvidenceRef>? Evidence);

/// <summary>
/// 证据快照引用。抽象知识层词汇，不含业务语义。
/// <paramref name="DocumentSha256"/> 是来源文档的内容版本（文档入库时的内容哈希）；
/// 手写引用没有版本时留 null——不补占位符，旧引用本来就没有版本。审计引用串会把它带在文件名后
/// （<c>文件#序号@hash</c>），回答「这一单当时引的是哪一版制度」。
/// </summary>
public sealed record EvidenceRef(
    string FragmentId, string FileName, int Ordinal, int? Page, string? DocumentSha256 = null);

/// <summary>
/// 五道校验的 Stage 名，同时是 <see cref="TraceEvent.Stage"/> 的取值。
/// 按序：Schema → Permission → BusinessRule → Policy → Audit（M1 设计 §4，2026-12 增第五道）。
/// </summary>
public static class AuditStages
{
    public const string Schema = "schema";
    public const string Permission = "permission";
    public const string BusinessRule = "business_rule";
    public const string Policy = "policy";
    public const string Audit = "audit";
    public const string Execute = "execute";

    /// <summary>
    /// 前像。<b>不是第六类证据</b>：它写在「执行结果」这一类里，补的是
    /// <see cref="Execute"/> 之前的那一段（写之前对方是什么），与执行后的结局同属一条动作的证据。
    /// 只在前像没读到时单独落一行拒绝——那时还没有执行结果可挂。
    /// </summary>
    public const string BeforeImage = "before_image";

    /// <summary>
    /// 托管收场。<b>不是第六类证据</b>：它写在「执行结果」这一类里，回答的是
    /// 「这一条托管最后由谁、依据什么结束」——补的是 <see cref="AuditStages.Execute"/> 之后的那一段，
    /// 而不是新增一种证据种类。
    /// </summary>
    public const string Escrow = "escrow";
}

/// <summary>第 1 道校验：参数是否符合 ActionSpec.SchemaId 指向的 Schema。</summary>
public interface ISchemaValidator
{
    ValueTask<SchemaDecision> ValidateAsync(ActionSpec spec, ActionRequest request, CancellationToken ct);
}

/// <summary>第 2 道校验：唯一 PDP。底座只拿 allow/deny，不认识金额、层级等判据。</summary>
public interface IPermissionQuery
{
    ValueTask<PermissionDecision> QueryAsync(PermissionQuery query, CancellationToken ct);
}

/// <summary>第 3 道校验：判据、题库、通过线由动作域注入。</summary>
public interface IBusinessRule
{
    ValueTask<RuleDecision> EvaluateAsync(ActionRequest request, CancellationToken ct);
}

/// <summary>
/// 注入口 4：制度依据声明。域在 <see cref="ActionSpec.PolicyBasis"/> 里写的<b>数据</b>：
/// 这个动作依据什么制度条文。底座只透传给判定口，不理解内容——判定依据来自对方制度，
/// 判定本身必须是代码（纯函数），这是「拿掉模型还能安全地拒绝」在这道闸上的成立方式。
/// </summary>
/// <param name="Query">判定用的检索语句。写成"这条动作需要回答什么制度问题"，而不是关键词堆。</param>
/// <param name="Description">给人看的说明；审计与审批单展示用，不参与决策。</param>
public sealed record PolicyBasis(string Query, string? Description = null);

/// <summary>制度闸查询。底座只透传三样：谁在申请、申请什么动作、依据声明原文。</summary>
public sealed record PolicyBasisQuery(string Subject, string ActionKey, PolicyBasis Basis);

/// <summary>制度闸结论的取值。映射在网关里，判定口只报事实。</summary>
public static class PolicyOutcomes
{
    /// <summary>库里有明确依据（有赢家且够近）→ 放行，按 Spec 原有审批档位走。</summary>
    public const string Answered = "answered";

    /// <summary>像但分不出（够近却无赢家）→ 升级人工审批；审批在场时由人定夺。</summary>
    public const string Weak = "weak";

    /// <summary>库里没有依据 → 拒绝自动执行（policy_no_basis）。人工渠道不受影响。</summary>
    public const string NoBasis = "no_basis";

    /// <summary>判定基础设施不可用（引擎未接 / 阈值未配 / 检索故障）→ 拒绝，绝不静默放行。</summary>
    public const string Unavailable = "unavailable";
}

/// <summary>制度闸结论。<paramref name="Citations"/> 落审计（依据哪份文件、第几块），底座不理解内容。</summary>
public sealed record PolicyDecision(string Outcome, string Reason, IReadOnlyList<EvidenceRef>? Citations);

/// <summary>第 4 道校验（2026-12 增）：制度依据判定。实现由组合根注入；未注入时声明了依据的动作一律拒绝。</summary>
public interface IPolicyBasisGate
{
    ValueTask<PolicyDecision> EvaluateAsync(PolicyBasisQuery query, CancellationToken ct);
}

/// <summary>第 4 道校验：审计留痕。写不进去必须拒绝（fail-closed）。</summary>
public interface ITraceSink
{
    ValueTask<AuditWriteResult> WriteAsync(TraceEvent trace, CancellationToken ct);
}

/// <summary>留痕结果。false 时网关必须拒绝，不得继续放行。</summary>
public sealed record AuditWriteResult(bool Written, string Reason);

/// <summary>
/// 底座侧网关：五道校验按序执行，任何一道不过，<see cref="IActionExecutor"/> 一次都不能被调用。
/// 默认实现必须全部返回拒绝，不提供任何「放行」默认（M1 设计 §4）。
/// </summary>
public interface IActionGateway
{
    ValueTask<ActionResult> SubmitAsync(ActionRequest request, CancellationToken ct);
}

/// <summary>适配器半边：动作域实现，只拿已校验参数；不负责权限、幂等、审计。</summary>
public interface IActionExecutor
{
    ValueTask<ActionResult> ExecuteAsync(ActionSpec spec, ActionRequest request, CancellationToken ct);
}

/// <summary>
/// 动作类型注册表：底座按 ActionKey 取规格，实例由动作域注入。
/// <see cref="ListAsync"/> 供工具面把当前域的全部能力枚举出来（方案第 4 步的前提）；
/// 只有 FindAsync 而列不出全部，就永远没法把目录暴露给模型。
/// </summary>
public interface IActionSpecRegistry
{
    ValueTask<ActionSpec?> FindAsync(string actionKey, CancellationToken ct);

    ValueTask<IReadOnlyList<ActionSpec>> ListAsync(CancellationToken ct);
}
