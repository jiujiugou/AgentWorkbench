namespace AgentWorkbench.Ports;

/// <summary>
/// 动作类型声明。类型定义在底座，实例声明在动作域（ADR 0017 §三）。
/// <paramref name="Arguments"/> 的字段含义底座一律不理解，只做透传与留痕。
///
/// 除四个位置参数外，其余字段是 <b>业务能力目录</b>（方案第 3 步）的元数据：
/// 由动作域填写、底座只透传、不解读、不据此做决策。用 required init 强制每个域补齐，
/// 避免出现「有 ActionKey 但没有描述 / 没有参数 Schema」的半成品目录。
/// </summary>
/// <param name="ActionKey">动作域内唯一标识，底座只当字符串比较。</param>
/// <param name="SchemaId">指向动作域提供的 JSON Schema；第 1 道校验用它判参数是否合法。</param>
/// <param name="SideEffecting">true = 有外部副作用，必须登记幂等键；<b>不再决定是否审批</b>。</param>
/// <param name="Primitive">取自 <see cref="ActionPrimitives"/> 的五个原语之一。</param>
public sealed record ActionSpec(
    string ActionKey,
    string SchemaId,
    bool SideEffecting,
    string Primitive)
{
    /// <summary>给人看的名字。审批单、执行预览、审计里显示；底座不理解内容。</summary>
    public required string DisplayName { get; init; }

    /// <summary>给模型看：什么时候该用这个能力、参数含义是什么。底座不理解内容。</summary>
    public required string Description { get; init; }

    /// <summary>
    /// 风险分级，取自 <see cref="RiskLevels"/>。
    /// <b>仅供展示、排序和管理后台分类；禁止参与任何放行/拒绝决策。</b>
    /// 决策只看 <see cref="RequiresApproval"/> 与动作域给出的 PDP/业务规则结论。
    /// 底座若按 risk 字符串判审批，就等于理解了风险分级，换域时会错（AC-01）。
    /// </summary>
    public required string RiskLevel { get; init; }

    /// <summary>
    /// 是否需要人工审批。与 <see cref="SideEffecting"/> 独立：
    /// 「有副作用但免审批」（如低风险草稿）与「无副作用但需审批」都能表达。
    /// </summary>
    public required bool RequiresApproval { get; init; }

    /// <summary>契约版本。外部系统字段漂移时可据此识别是哪一版目录。</summary>
    public required string Version { get; init; }

    /// <summary>
    /// 参数的 JSON Schema 原文。底座不解析、不校验业务字段，只原样透传给工具面与 Schema 校验器。
    /// 这是「第 3 步 → 第 4 步」能被打通的关键：没有它，模型不知道该传什么。
    /// </summary>
    public required string InputSchemaJson { get; init; }

    /// <summary>
    /// 制度依据声明（注入口 4 的数据半边）。域自己写：这个动作依据什么制度、闸该检索什么。
    /// <c>null</c> = 该动作不需要制度依据，制度闸跳过并在审计记「无需制度依据」——
    /// 语料没铺够的域别声明，声明了却判不出会被拒绝，而不是放行。
    /// </summary>
    public PolicyBasis? PolicyBasis { get; init; }

    /// <summary>
    /// 可回收性声明（值见 <see cref="RecallModes"/>）。域写，底座只在托管出口读它。
    /// 不设默认成「可自动收回」——那会让「没表态」悄悄等于「承诺能自动收回」，
    /// 而它可能根本没有逆动作。默认 <see cref="RecallModes.Unspecified"/>，
    /// 底座对未声明的动作不授予任何自动能力。
    /// </summary>
    public string RecallMode { get; init; } = RecallModes.Unspecified;

    /// <summary>
    /// 动作级回查声明：这个写动作超时后该用哪个动作键查证，以及业务键怎么从原请求取。
    /// <c>null</c> = 未声明，由域级 <c>IActionSet.QuerySpec</c> 兜底（老域兼容）；
    /// 声明了就必须在本域 Specs 里找得到、且是只读动作，否则查证阶段直接拒绝——
    /// 「声明了却找不到」是配置错，不能悄悄回落到域级默认去问另一张单。
    /// <para>
    /// 为什么键在动作上、不在域上：同一个域里不同写动作的业务键不同
    /// （采购单按 order_id、收货单按 reception_id），域级一个 QuerySpec 表达不了。
    /// 底座只把这里当字符串解析、透传，不猜键、不解释参数。
    /// </para>
    /// </summary>
    public string? QueryKey { get; init; }

    /// <summary>
    /// 查证参数构造函数：从原写请求构造查证请求的参数。域提供、底座调用，
    /// 底座不理解字段含义——「采购单的 order_id / 收货单的 reception_id 填到哪」是业务语义。
    /// <c>null</c> 表示参数原样透传（老域行为，如按 request_id 查的假件）。
    /// 与 <see cref="QueryKey"/> 配套：只声明键名却不给参数映射，查证仍会问错字段。
    /// </summary>
    public Func<ActionRequest, JsonElement>? QueryArguments { get; init; }

    /// <summary>
    /// 前像声明：这个写动作该用哪个动作键，在<b>写之前</b>读出对方当前状态（正本 §4.3）。
    /// <c>null</c> = 未声明，底座不读前像——只有声明了可收回（<see cref="RecallModes.Automatic"/> /
    /// <see cref="RecallModes.ManualOnly"/>）的动作才被装配期要求声明。
    /// <para>
    /// 参数原样透传写请求（同查证路径）：读什么由域自己的读口决定，底座不挑字段、不猜键。
    /// 与 <see cref="QueryKey"/> 的分工：这个问「改之前是什么」，那个问「改完之后成没成」。
    /// </para>
    /// </summary>
    public string? BeforeImageQueryKey { get; init; }

    /// <summary>
    /// 前像的另一种形态：这个动作是<b>新建</b>，写之前对方系统里没有它。
    /// <para>
    /// 为什么必须显式声明、不能靠「读一个不存在的对象」推出来：读不存在的对象会拿到 404，
    /// 而 404 在底座看来与「读口坏了」无法区分——要么把建单永远判成拒绝，要么把真故障当成正常。
    /// 「之前不存在」是一个<b>已知</b>的事实，只能由域说出来。
    /// </para>
    /// </summary>
    public bool BeforeImageAbsent { get; init; }
}

/// <summary>
/// 一个动作「做完之后能不能收回」的声明。声明是数据、判定是代码：
/// 域只写取值，底座在托管出口按取值决定允许哪些结束动作。
///
/// <para>
/// 为什么必须有这一格：托管（<see cref="ActionStatuses.Escrowed"/>）只说明「不知道成没成」，
/// 但它不回答「人能不能把它撤掉」。两者混在一起时，人会对着一个没有逆动作的动作点「已收回」，
/// 于是审计里多一条不存在的撤销记录——比没有托管更糟。
/// </para>
/// </summary>
public static class RecallModes
{
    /// <summary>域没表态。底座按「不允许自动收回」处理，人工结束动作不做能力约束（由人承担并留痕）。</summary>
    public const string Unspecified = "unspecified";

    /// <summary>有逆动作且允许自动执行（自动补偿本身的开启是另一条裁决，见 ORCH-NOCOMPENSATE-001）。</summary>
    public const string Automatic = "automatic";

    /// <summary>逆动作存在，但业务上不允许自动执行，只能由人决定。</summary>
    public const string ManualOnly = "manual_only";

    /// <summary>连逆动作都没有。托管是终点，人只能「接受现状」或「转交别的流程」，不能声称已收回。</summary>
    public const string Unavailable = "unavailable";

    public static readonly IReadOnlyList<string> All = [Unspecified, Automatic, ManualOnly, Unavailable];

    public static bool IsKnown(string? value)
        => value is not null && All.Contains(value, StringComparer.Ordinal);

    /// <summary>声明里是否承诺「存在逆动作」。托管出口据此判断能不能出现 rolled_back。</summary>
    public static bool ClaimsInverse(string? value)
        => string.Equals(value, Automatic, StringComparison.Ordinal)
           || string.Equals(value, ManualOnly, StringComparison.Ordinal);
}

/// <summary>风险等级取值。<b>只用于展示/排序，不是决策枚举</b>，见 <see cref="ActionSpec.RiskLevel"/>。</summary>
public static class RiskLevels
{
    public const string Low = "low";
    public const string Medium = "medium";
    public const string High = "high";
    public const string Critical = "critical";
}

/// <summary>五个原语。动作类型，不是一次 run 的动作清单（后者见 M1 设计 §10 待确认 3）。</summary>
/// <remarks>
/// <para><see cref="Draft"/> 是<b>本地提案</b>：只在我们的系统里落一条意图，对方系统零记录。
/// <see cref="Stage"/> 是<b>外部草稿</b>：对方系统里真的多一条未生效的记录（草稿单、待提交对象）。
/// 两者不能合并——合并后「审批前零外部调用」就没有可判的原语名，只能靠各域自己写文档声明，而文档会漂。</para>
/// <para>第五个原语只由域声明，底座仍然不理解内容：它不据此决定审批、权限或能否执行，
/// 只在目录里透传、在审计里留痕。判定仍看 <see cref="ActionSpec.SideEffecting"/> 与域给的结论。</para>
/// </remarks>
public static class ActionPrimitives
{
    public const string Query = "Query";

    /// <summary>本地提案：零外部记录。</summary>
    public const string Draft = "Draft";

    /// <summary>外部草稿：对方系统里留下未生效记录；有外部副作用，须按域声明审批。</summary>
    public const string Stage = "Stage";

    public const string Submit = "Submit";
    public const string Cancel = "Cancel";

    public static readonly IReadOnlyList<string> All = [Query, Draft, Stage, Submit, Cancel];
}

/// <summary>
/// 一次动作请求。<c>RequestId</c> 从入口贯穿到外部单号回写与所有轨迹（M1 设计 §6）。
/// </summary>
/// <param name="Arguments">对底座不透明的 JSON；底座不解析、不校验业务字段、不据此决策。</param>
/// <param name="IdempotencyKey">与 RequestId 同源；有副作用时必填，去重表在底座侧。</param>
public sealed record ActionRequest(
    string RequestId,
    string Subject,
    string ActionKey,
    JsonElement Arguments,
    string? IdempotencyKey);

/// <summary>动作终态。<c>Status</c> / <c>Code</c> 为字符串常量，取值见 <see cref="ActionStatuses"/>。</summary>
/// <param name="ExternalId">外部系统单号；只有真正产生外部副作用后才有值。</param>
public sealed record ActionResult(
    string RequestId,
    string Status,
    string Code,
    string? ExternalId,
    string? ErrorCode,
    JsonElement Data,
    /// <summary>
    /// 写之前对方是什么（前像）。原文照存、底座不解析字段——它和 <see cref="Data"/> 是同一条
    /// 证据的两端，拆成两条动作就还得靠人拿请求号去拼。非写动作或未声明前像时为 <c>null</c>。
    /// </summary>
    JsonElement? BeforeImage = null);

/// <summary>
/// 终态字符串。与 <c>AgentWorkbench.Shared.Execution.AgentRunStatus/Code</c> 同源，
/// 但本工程按 M1 设计 §7 门禁 4 保持零 ProjectReference，故不引用那些类型，
/// 由网关/组合根负责取值对齐 —— 这处张力见 README「待裁决」。
/// <c>InProgress</c> / <c>Pending</c> / <c>Timeout</c> 用于超时查证的状态记录；
/// 流程暂停与续跑属 run 状态机，是 §9 第 4 步的契约，不在本块定义。
/// </summary>
public static class ActionStatuses
{
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Rejected = "rejected";
    // Validated 是五道校验的通过态，非终态：表示「允许进入后续审批 / 执行」，不代表动作已成功。
    public const string Validated = "validated";
    public const string InProgress = "in_progress";
    public const string Pending = "pending";
    public const string Timeout = "timeout";
    public const string Unknown = "unknown";

    /// <summary>
    /// 托管：副作用已发生或可能已发生，但系统无法判断成没成，因此<b>冻结</b>，等人接手。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="Pending"/> 的区别是这条值的全部意义所在，混用会毁掉「未审批零外呼」：
    /// <para>
    /// <b>Pending</b> 是事前——还没碰对方系统，等的是「准不准做」，外部风险为零。
    /// <b>Escrowed</b> 是事后——已经碰了（或可能碰了），等的是「谁来收场」，外部副作用已存在。
    /// </para>
    /// 三条不变量：
    /// <list type="number">
    /// <item>不可重放：托管中的请求号仍被幂等挡住，否则会走进「托管→重试→又执行一次」。</item>
    /// <item>不计入成功：任何统计口径里它都不算绿。</item>
    /// <item>必须有出口：没有结束路径的托管等于官方认证的黑洞，所以托管必须可查、可被有权限的人结束。</item>
    /// </list>
    /// 它不是「失败的一种」：失败表示确定没成，托管表示不知道。人对这两种的反应相反——
    /// 看到失败会重做，看到托管不会。
    /// </remarks>
    public const string Escrowed = "escrowed";
}
