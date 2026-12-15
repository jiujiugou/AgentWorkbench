namespace AgentWorkbench.ActionGateway;

using System.Linq;
using System.Text.Json;
using AgentWorkbench.Ports;
using Microsoft.Extensions.Logging;

/// <summary>
/// 一次动作 run 的编排（M1 设计 §2.2 六步 / §2.4 状态机 / §6 幂等与审计）。
/// 输入必须是结构化 ActionRequest —— 模型只负责把自然语言翻成它，本类不依赖模型，
/// 因此「拿掉模型系统仍能安全拒绝」在结构上成立，而不是靠提示词保证。
///
/// 两种审批形态：
/// - <see cref="RunAsync"/>：同步审批（IApprovalGate 当场给结论），用于测试与无人工场景；
/// - <see cref="SubmitDeferredAsync"/> + <see cref="ApproveAsync"/> / <see cref="RejectAsync"/>：
///   两阶段挂起，供宿主「待办 + 同意/拒绝」最小闭环使用。挂起期间零外部调用。
///
/// 共同顺序铁律：解析域 → 五道校验 → 审批 → 幂等领取 → 执行 → 超时只查证 → 收口。
///
/// <para>
/// 域只解析一次（<see cref="ResolveOnce"/>）：一个动作进来，按 <see cref="ActionRequest.ActionKey"/>
/// 定下归属域，之后五道闸、审批门、执行体、查证规格全部取自<b>同一个实例</b>。
/// 这条约束是结构性的，不是习惯：闸必须针对同一套规则判定，
/// 执行与查证必须落在同一家系统上——分开取值就会出现「写 A 家、查 B 家」。
/// </para>
/// </summary>
public sealed class ActionRunService : IActionRunAdmin
{
    private readonly IActionSetResolver _resolver;
    private readonly ITraceSink _trace;
    private readonly IActionRunStore _store;
    private readonly IAuditQuery? _audit;
    private readonly IPolicyBasisGate? _policyGate;
    private readonly ILogger<ActionRunService>? _logger;

    /// <param name="logger">
    /// 可选：只用来记<b>不进审计</b>的那两类拒绝（动作键解析不到、规格缺失）。
    /// 它们发生在任何闸与任何落痕之前，库里没有对应行——日志是唯一痕迹。
    /// 进了闸的拒绝一律不在这里重复记：审计表已经有 stage/outcome/code，再写一份日志只是两份会漂的真相。
    /// </param>
    public ActionRunService(
        IActionSetResolver resolver,
        ITraceSink trace,
        IActionRunStore store,
        IAuditQuery? audit = null,
        IPolicyBasisGate? policyGate = null,
        ILogger<ActionRunService>? logger = null)
    {
        _resolver = resolver;
        _trace = trace;
        _store = store;
        _audit = audit;
        _policyGate = policyGate;
        _logger = logger;
    }

    /// <summary>
    /// 单域部署的便捷构造：等价于只装配一个域的解析器。
    /// 保留它是为了让「一个进程只接一套体系」这种真实形态不必写解析器样板，
    /// 而不是为了让调用方绕过域解析——多域一律用上面的构造。
    /// <b>不带制度闸</b>：声明了 PolicyBasis 的动作在单域便捷构造下会被拒绝（闸未接线）。
    /// 需要制度闸的调用方（测试、宿主工厂）一律走上面的解析器构造。
    /// </summary>
    public ActionRunService(
        IActionSet actionSet,
        ITraceSink trace,
        IActionRunStore store,
        IAuditQuery? audit = null)
        : this(new SingleActionSetResolver(actionSet), trace, store, audit, null)
    {
    }

    /// <summary>已装配的域名。多域时按装配顺序拼接，单域时与原值一致。</summary>
    public string ActionSetName => string.Join(",", _resolver.Sets.Select(s => s.Name));

    /// <summary>同步审批路径：审批由注入口当场给结论。</summary>
    public async ValueTask<ActionResult> RunAsync(ActionRequest request, CancellationToken ct)
    {
        var (set, rejected) = ResolveOnce(request);
        if (rejected is not null)
            return rejected;

        var blocked = await GateAsync(set!, request, ct);
        if (blocked.Blocked is not null)
            return blocked.Blocked;

        var spec = await set!.Specs.FindAsync(request.ActionKey, ct);
        if (spec is null)
            return ActionResults.Reject(request.RequestId, ActionRejectionCodes.SpecNotFound);

        // 制度闸判 weak 时升级人工，即使该动作原本免审批：
        // 判定说「像但分不出」，这种事不该由代码替人决定。
        string? approver = null;
        if (spec.RequiresApproval || blocked.PolicyEscalated)
        {
            await _store.SuspendAsync(
                request.RequestId,
                ActionRunStates.PendingApproval,
                blocked.PolicyEscalated
                    ? "gate=validated;stage=policy-escalation"
                    : "gate=validated;stage=awaiting-approval",
                ct);
            var decision = await set.Approvals.RequestAsync(request, ct);
            if (!decision.Approved)
            {
                await WriteAsync(request, "approval", "deny", decision.Reason, null, null, spec.Version, ct);
                return ActionResults.Reject(request.RequestId, ActionRejectionCodes.ApprovalDenied);
            }

            approver = decision.Approver;
            // 审计写不进去就不执行：副作用还没发生，此时拒绝是安全的。
            // 反过来——执行了却没有审批记录——事后无法回答「谁批的」，而这正是审批存在的理由。
            if (!await WriteAsync(request, "approval", "allow", decision.Reason, approver, null, spec.Version, ct))
                return ActionResults.Reject(request.RequestId, ActionRejectionCodes.AuditWriteFailed);

            await _store.ResumeAsync(request.RequestId, ct);
        }

        return await ExecuteAsync(set, spec, request, approver, ct);
    }

    /// <summary>
    /// 两阶段提交：先做五道校验，RequiresApproval 或制度闸升级（weak）的动作挂起等人工，
    /// 返回 Pending；其余动作直接执行并返回终态。挂起后必须由 Approve / Reject 收口。
    /// 审批与副作用解耦：草稿可以「有副作用但免审批」，见 ActionSpec.RequiresApproval。
    /// </summary>
    public async ValueTask<ActionResult> SubmitDeferredAsync(ActionRequest request, CancellationToken ct)
    {
        var (set, rejected) = ResolveOnce(request);
        if (rejected is not null)
            return rejected;

        var blocked = await GateAsync(set!, request, ct);
        if (blocked.Blocked is not null)
            return blocked.Blocked;

        var spec = await set!.Specs.FindAsync(request.ActionKey, ct);
        if (spec is null)
            return ActionResults.Reject(request.RequestId, ActionRejectionCodes.SpecNotFound);

        if (!spec.RequiresApproval && !blocked.PolicyEscalated)
            return await ExecuteAsync(set, spec, request, null, ct);

        await _store.SuspendAsync(
            request.RequestId,
            ActionRunStates.PendingApproval,
            PendingRequestCodec.Encode(request),
            ct);
        if (!await WriteAsync(request, "approval", "pending",
                blocked.PolicyEscalated ? "policy weak; waiting for human approval" : "waiting for human approval",
                null, null, spec.Version, ct))
        {
            // 撤销挂起：留一条没有审计的待办，等于让人去批一件查不到来历的事。
            await _store.ResumeAsync(request.RequestId, ct);
            return ActionResults.Reject(request.RequestId, ActionRejectionCodes.AuditWriteFailed);
        }

        return new ActionResult(
            request.RequestId,
            ActionStatuses.Pending,
            ActionRejectionCodes.ApprovalRequired,
            null,
            null,
            ActionResults.Empty);
    }

    /// <summary>
    /// 人工同意后恢复执行。返回 null 表示没有该 request_id 的待审记录。
    ///
    /// 域从待办快照里反查：<see cref="PendingRequestCodec"/> 存了 ActionKey，
    /// 所以跨进程重启、跨配置变更都能认出「这单属于谁」，不需要另存域标识。
    ///
    /// 批后复查（正本 §3.5 第 4 条）：审批通过后、真正提交前，必须重新检查幂等与五道闸。
    /// 挂起期间权限可能撤销、业务条件可能变化、spec 可能下线——原审批不能沿用。
    /// 复查不过就落终态、出队列、执行体零调用、零外部调用。
    /// 与 <see cref="SubmitDeferredAsync"/> 共用同一个 <see cref="GateAsync"/>，判据只有一份。
    /// 制度闸判 weak 时人已在场：这一单的升级归宿就是他此刻的决定，不再二次升级；
    /// no_basis / unavailable 照常拒绝——挂起期间制度改版，原审批不能沿用。
    /// </summary>
    public async ValueTask<ActionResult?> ApproveAsync(string requestId, string approver, CancellationToken ct)
    {
        var request = await LoadPendingAsync(requestId, ct);
        if (request is null)
            return null;

        var (set, rejected) = ResolveOnce(request);
        if (rejected is not null)
        {
            // 挂起期间该域被移出装配（配置改了）：不能假装成功，也不能凭空执行。
            // 与拒绝收口同序——先落终态再出队列，宁可留幽灵待办也不丢结果。
            await WriteAsync(request, "approval", "deny", rejected.Code, approver, null,
                await FindSpecVersionAsync(request.ActionKey, ct), ct);
            await _store.SaveResultAsync(rejected, ct);
            await _store.ResumeAsync(requestId, ct);
            return rejected;
        }

        // 复查在 Resume 之前，与首次提交共用同一份 GateAsync。复查不过走拒绝收口：
        // 先落终态再出队列（与 RejectAsync 同序），宁可留幽灵待办也不让结果没落就清队。
        var blocked = await GateAsync(set!, request, ct, weakAllowedByHuman: true);
        if (blocked.Blocked is not null)
        {
            await WriteAsync(request, "approval", "deny", blocked.Blocked.Code, approver, null,
                await FindSpecVersionAsync(request.ActionKey, ct), ct);
            await _store.SaveResultAsync(blocked.Blocked, ct);
            await _store.ResumeAsync(requestId, ct);
            return blocked.Blocked;
        }

        var spec = await set!.Specs.FindAsync(request.ActionKey, ct);
        if (spec is null)
            return ActionResults.Reject(request.RequestId, ActionRejectionCodes.SpecNotFound);

        // 顺序与上面两处一致：先留痕，再出队，最后执行。写不进去时待办留在原地，
        // 人可以再批一次——此时这一单还没碰外部系统，重批不会造成第二次副作用。
        if (!await WriteAsync(request, "approval", "allow", "approved by human", approver, null, spec.Version, ct))
            return ActionResults.Reject(request.RequestId, ActionRejectionCodes.AuditWriteFailed);

        await _store.ResumeAsync(requestId, ct);
        return await ExecuteAsync(set, spec, request, approver, ct);
    }

    /// <summary>
    /// 只查证，不执行。供崩溃扫尾使用：写动作已经发出去了，但不知道成没成，
    /// 只能拿 <see cref="IActionSet.QuerySpec"/> 去问对方。
    ///
    /// <para>
    /// 放在这里而不是让扫尾自己调执行体，是为了守住「执行体只有动作闸一个出口」——
    /// 否则「只有动作闸能碰外部系统」这句话就不再成立。
    /// </para>
    /// </summary>
    public async ValueTask<ActionResult> VerifyOnlyAsync(ActionRequest request, CancellationToken ct)
    {
        var set = _resolver.Resolve(request.ActionKey);
        if (set is null)
        {
            // 扫尾拿不到域时不能猜一个默认域去查——那是在问另一家的单号。拒绝并留痕。
            LogEntryRejection(request, ActionRejectionCodes.UnknownAction);
            return ActionResults.Reject(request.RequestId, ActionRejectionCodes.UnknownAction);
        }

        // 按原动作解析：扫尾手里是写请求（如 reception.create），要查的是它自己声明的读口。
        var written = await set.Specs.FindAsync(request.ActionKey, ct);
        var query = await ResolveQuerySpecAsync(set, written, ct);
        if (query is null)
            return ActionResults.Escrow(request.RequestId, ActionRejectionCodes.VerificationUnavailable);

        return await set.Executor.ExecuteAsync(query, request, ct);
    }

    /// <summary>
    /// 解析查证规格：动作级 <see cref="ActionSpec.QueryKey"/> 优先，且必须从<b>同一个域</b>解析。
    /// 没声明才回落域级 <see cref="IActionSet.QuerySpec"/>（老域兼容）。声明了却在目录里找不到，
    /// 是配置错——直接返回 null 让调用方落托管，绝不悄悄回落默认问另一张单。
    /// </summary>
    private static async ValueTask<ActionSpec?> ResolveQuerySpecAsync(
        IActionSet set, ActionSpec? written, CancellationToken ct)
    {
        if (written?.QueryKey is { Length: > 0 } key)
        {
            var declared = await set.Specs.FindAsync(key, ct);
            if (declared is null || declared.SideEffecting ||
                !string.Equals(declared.Primitive, ActionPrimitives.Query, StringComparison.Ordinal))
                return null;
            return declared;
        }

        // 动作没声明回查口时用域级兜底：这是老域的行为，不追究它是否只读（由域自己负责）。
        return set.QuerySpec;
    }

    /// <summary>
    /// 读前像：按动作自己声明的读口，在写之前把对方当前状态取回来。
    ///
    /// <para>
    /// 三条边界，写在代码里而不是靠调用方自觉：
    /// </para>
    /// <list type="number">
    /// <item><b>声明的读口必须在本域、且是只读的 Query。</b>找不到 / 有副作用 → 拒绝，
    /// 不回落域级默认——拿另一个动作去读前像，读到的是另一张单的旧样子。</item>
    /// <item><b>读不到就不写。</b>超时、报错、无权限、参数不合法一律拒绝（fail-closed），
    /// 与「制度闸判不了就拒」同一条原则。这里不做托管：托管是「不知道成没成」的出口，
    /// 而这一次连写都没开始，没什么可托的。</item>
    /// <item><b>新建类动作不读。</b>对方系统里还没有这个对象，「之前」是一个已知事实（不存在），
    /// 由域声明 <see cref="ActionSpec.BeforeImageAbsent"/>，底座只落标记、不去问一个不存在的对象。</item>
    /// </list>
    /// </summary>
    private static async ValueTask<(JsonElement? Image, ActionResult? Rejection)> ReadBeforeImageAsync(
        IActionSet set,
        ActionSpec spec,
        ActionRequest request,
        CancellationToken ct)
    {
        if (spec.BeforeImageAbsent)
            return (JsonSerializer.SerializeToElement(new { exists = false }), null);

        var declared = await set.Specs.FindAsync(spec.BeforeImageQueryKey!, ct);
        if (declared is null || declared.SideEffecting ||
            !string.Equals(declared.Primitive, ActionPrimitives.Query, StringComparison.Ordinal))
            return (null, ActionResults.Reject(request.RequestId, ActionRejectionCodes.BeforeImageUnavailable));

        // 参数原样透传写请求：读什么字段由域自己的读口决定，底座不挑键。
        var read = await set.Executor.ExecuteAsync(declared, request, ct);
        return string.Equals(read.Status, ActionStatuses.Succeeded, StringComparison.Ordinal)
            ? (read.Data, null)
            : (null, ActionResults.Reject(request.RequestId, ActionRejectionCodes.BeforeImageUnavailable));
    }

    /// <summary>人工拒绝：零外部调用直接进终态。</summary>
    public async ValueTask<ActionResult?> RejectAsync(string requestId, string reason, CancellationToken ct)
    {
        var request = await LoadPendingAsync(requestId, ct);
        if (request is null)
            return null;

        await WriteAsync(request, "approval", "deny", reason, null, null,
            await FindSpecVersionAsync(request.ActionKey, ct), ct);
        var result = ActionResults.Reject(requestId, ActionRejectionCodes.ApprovalDenied);
        await _store.SaveResultAsync(result, ct);
        // 收口后离开待办队列。顺序放在落库之后：宁可留一条幽灵待办（再批会被幂等回放挡住），
        // 也不要「队列清了但结果没落」——那才是真的丢单。
        await _store.ResumeAsync(requestId, ct);
        return result;
    }

    public ValueTask<IReadOnlyList<TraceEvent>> AuditTrailAsync(string requestId, CancellationToken ct)
        => _audit is null
            ? ValueTask.FromResult<IReadOnlyList<TraceEvent>>(Array.Empty<TraceEvent>())
            : _audit.AuditTrailAsync(requestId, ct);

    /// <summary>
    /// 按动作键查当前装配域里的规格版本；域或规格已下线时返回 null——不猜版本号。
    /// 给拿不到规格实例、但要在轨迹上补「依据版本」的调用方用（审批拒绝、崩溃扫尾）。
    /// </summary>
    public async ValueTask<string?> FindSpecVersionAsync(string actionKey, CancellationToken ct)
    {
        var set = _resolver.Resolve(actionKey);
        if (set is null)
            return null;

        var spec = await set.Specs.FindAsync(actionKey, ct);
        return spec?.Version;
    }

    /// <summary>待办详情：只解码已挂起的输入快照，不解读业务字段含义。</summary>
    public ValueTask<ActionRequest?> LoadPendingRequestAsync(string requestId, CancellationToken ct)
        => LoadPendingAsync(requestId, ct);

    private async ValueTask<ActionRequest?> LoadPendingAsync(string requestId, CancellationToken ct)
    {
        var checkpoint = await _store.LoadCheckpointAsync(requestId, ct);
        if (checkpoint is null ||
            !string.Equals(checkpoint.State, ActionRunStates.PendingApproval, StringComparison.Ordinal))
            return null;

        // 解码失败按「不可恢复」处理，不猜参数继续执行。
        return PendingRequestCodec.TryDecode(checkpoint.ProgressBlob);
    }

    /// <summary>
    /// 域解析的唯一入口：一个动作只在这里定归属，之后不再问第二次。
    ///
    /// 解析不到就拒绝，且拒绝发生在任何闸、任何审计、任何外部调用之前——
    /// 因为此时连「该用谁的规则判」都不知道，继续往下走只能靠猜。
    /// </summary>
    private (IActionSet? Set, ActionResult? Rejected) ResolveOnce(ActionRequest request)
    {
        var set = _resolver.Resolve(request.ActionKey);
        if (set is not null)
            return (set, null);

        LogEntryRejection(request, ActionRejectionCodes.UnknownAction);
        return (null, ActionResults.Reject(request.RequestId, ActionRejectionCodes.UnknownAction));
    }

    /// <summary>
    /// 入口级拒绝：没有任何域声明过这个动作键。它发生在任何闸之前——网关根本没被调用，
    /// 库里没有审计行，日志是唯一痕迹。没有它，「模型说它提交了、系统里却没有单子」
    /// 只能靠猜。
    /// <para>
    /// 只记标识与归因码，不记参数正文：进了闸的动作，参数会原样落进审计表；在日志里再写一份，
    /// 就是两份会各自漂移的真相，而且日志不是数据库，按内容检索本来就不该是它的用法。
    /// </para>
    /// <para>
    /// 规格缺失（spec_not_found）不在这里记：那个判断在网关内部，已经落了一条
    /// <c>stage=schema / outcome=deny</c> 的审计。同一件事两个来源，改一处忘一处就会对不上。
    /// </para>
    /// </summary>
    private void LogEntryRejection(ActionRequest request, string code)
        => _logger?.LogWarning(
            "动作入口拒绝 code={Code} request={RequestId} actionKey={ActionKey} subject={Subject}",
            code, request.RequestId, request.ActionKey, request.Subject);

    /// <summary>
    /// 幂等回放 + 五道校验。返回 <paramref name="weakAllowedByHuman"/> 时制度闸的 weak 由在场人定夺
    /// （仅审批复查入口传 true）；返回值第一项非 null 即终态，第二项是制度闸是否要求升级人工。
    /// </summary>
    private async ValueTask<(ActionResult? Blocked, bool PolicyEscalated)> GateAsync(
        IActionSet set,
        ActionRequest request,
        CancellationToken ct,
        bool weakAllowedByHuman = false)
    {
        var prior = await _store.LoadResultAsync(request.RequestId, ct);
        if (prior is not null)
            return (prior with { Code = ActionSuccessCodes.ReplayedFromIdempotency }, false);

        // 每次请求按当次解析到的域建闸，不做缓存：FromActionSet 只捕获六个引用，
        // 构造成本可忽略；而缓存会引入「域换了、缓存没换」这类只在重启后才显形的错。
        var gateway = FailClosedActionGateway.FromActionSet(set, _trace, _policyGate);
        var (result, escalated) = await gateway.SubmitWithPolicyAsync(request, ct, weakAllowedByHuman);
        return (result.Status == ActionStatuses.Validated ? null : result,
            result.Status == ActionStatuses.Validated && escalated);
    }

    private async ValueTask<ActionResult> ExecuteAsync(
        IActionSet set,
        ActionSpec spec,
        ActionRequest request,
        string? approver,
        CancellationToken ct)
    {
        // 前像：写之前对方是什么（正本 §4.3）。位置在领取之前，不是随手挑的——
        //
        // 「领取并留痕 → 执行 → 写结果 → 清记录」是这一段的铁律，中间不插外部调用。
        // 若把读前像放在领取之后，读失败就多出一种状态：「已领取、没执行、没结果」，
        // 而扫尾与幂等都要为它写分支；放在领取之前，读失败就是一次干净的拒绝：
        // 不领取、不留待办、零外部写。
        //
        // 读失败一律不写（fail-closed），理由同制度闸判不了就拒：读不到前像就写，
        // 做完之后永远答不出「改之前是什么」，而这份证据事后补不回来。
        // 代价要说清：对方读口抖动一次，这次写就失败一次。
        JsonElement? beforeImage = null;
        if (spec.SideEffecting && (spec.BeforeImageAbsent || spec.BeforeImageQueryKey is { Length: > 0 }))
        {
            var (image, rejection) = await ReadBeforeImageAsync(set, spec, request, ct);
            if (rejection is not null)
            {
                await WriteAsync(request, AuditStages.BeforeImage, "deny", rejection.Code, approver, null,
                    spec.Version, ct);
                return rejection;
            }

            beforeImage = image;
        }

        // 幂等领取 + 执行前留痕，必须是同一个事务（见 IActionRunStore.TryBeginExecutionAsync 注释）：
        // 两件事分开写，中间断掉就留下「已领取、无现场」——去重表挡住重发，却没人能查清这一单成没成。
        // 取消令牌在事务中途触发时整体回滚，领取一并撤销，稍后重试仍可正常领取。
        //
        // 顺序铁律：领取并留痕 → 执行 → 写结果 → 清记录。
        // 先写结果再清记录：结果已落但记录未清是可恢复的（扫尾见到终态直接清）；
        // 反过来先清记录再写结果，中间崩溃就丢了「这一单到底成没成」的唯一线索。
        //
        // 请求快照在实参位置先算：编码失败时还没领取，不会留下半截状态。
        if (!await _store.TryBeginExecutionAsync(
                request.RequestId,
                request.IdempotencyKey,
                PendingRequestCodec.Encode(request),
                ct))
        {
            var existing = await _store.LoadResultAsync(request.RequestId, ct);
            return existing ?? ActionResults.Reject(request.RequestId, ActionRejectionCodes.DuplicateClaim);
        }

        // 执行体抛异常时 checkpoint 故意保留：异常只说明「不知道成没成」，不是「没做」。
        // 扫尾会拿它去查证，绝不重放写动作。
        var result = await set.Executor.ExecuteAsync(spec, request, ct);

        // 超时 / 状态未知 → 只查证，不重放。写动作永远不在这里被调用第二次。
        // 查证规格与执行体取自同一个域：跨域查证问的是另一家的单号，等于没查。
        //
        // 查证结果是三态，不是两态。以前这里只有「查到 / 没查到」两分支，于是
        // 「查证本身失败」被写成了 failed —— 而 failed 的意思是「确定没成」，
        // 调用方看到就会重做，副作用可能因此发生第二次。这一格是本轮修的缺陷本身。
        if (result.Status is ActionStatuses.Unknown or ActionStatuses.Timeout)
        {
            // 用这个写动作自己声明的回查口（P04）：同一个域、按动作键解析。声明了却解析不到
            // 就落托管——问不出结论不能当成「确定没成」，也不能回落域级去问另一张单。
            var query = await ResolveQuerySpecAsync(set, spec, ct);
            if (query is null)
            {
                result = ActionResults.Escrow(request.RequestId, ActionRejectionCodes.VerificationUnavailable);
            }
            else
            {
                var verified = await set.Executor.ExecuteAsync(query, request, ct);
                result = verified.Status switch
                {
                    // 查到了，对方确实做过这次写。
                    ActionStatuses.Succeeded => new ActionResult(
                        request.RequestId,
                        ActionStatuses.Succeeded,
                        ActionSuccessCodes.VerifiedByQuery,
                        verified.ExternalId,
                        null,
                        verified.Data),

                    // 对方明确回答「没有这条」：这是确定没成，判失败是对的。
                    ActionStatuses.Failed => ActionResults.Fail(request.RequestId, ActionRejectionCodes.Timeout),

                    // 其余（查询自身超时 / 报错 / 无权限 / 返回不可解读）：不知道。
                    // 不知道就只能冻结，等有权限的人拿对方系统去核。
                    // 注意 Rejected 也落在这里：查证被拒是「我们没资格看」，不是「对方说没有」。
                    _ => ActionResults.Escrow(request.RequestId, ActionRejectionCodes.VerificationUnavailable),
                };
            }
        }

        // 前像与结局一起落：同一行的两端才叫证据。查证分支换了 Data（用对方回读的结果），
        // 但「改之前」仍取执行前读到的那一份，不被覆盖。
        result = result with { BeforeImage = beforeImage };

        // 执行段是唯一「副作用已经发生、无法回滚」的地方，所以这里不能像前面那样拒绝。
        // 写失败时结果照落，但带上 audit_complete=0：这条结果自己声明「证据缺一段」，
        // 视图能看见、日志有 ERROR、SQL 能数出来。把「没记上账」和「没做」分开，是这条的意义。
        var auditComplete = await WriteAsync(
            request, AuditStages.Execute, result.Status, result.Code, approver, result.ExternalId,
            spec.Version, ct);
        await _store.SaveResultAsync(result, ct, auditComplete);

        // 终态已落库，才清执行中记录。走到这里说明这一单已经有结论了。
        // 清不掉（例如进程恰好死在这一行）也不丢结论：扫尾见到 executing + 既有终态会直接清。
        //
        // 唯一的例外是托管：它不是结论，是「等人收场」。这里若照常删记录，托管就退化成
        // 结果表里一条没人看得见的孤行——而「必须有出口」正是要防这个。改成把它挂进
        // 待处置队列（同一个 checkpoint，换个状态），人才能在列表里看见并结束它。
        // 注意这不影响幂等：占号在 action_idempotency，那条记录从头到尾没被碰过。
        if (string.Equals(result.Status, ActionStatuses.Escrowed, StringComparison.Ordinal))
        {
            await _store.SuspendAsync(
                request.RequestId,
                ActionStatuses.Escrowed,
                PendingRequestCodec.Encode(request),
                ct);
        }
        else
        {
            await _store.ResumeAsync(request.RequestId, ct);
        }

        return result;
    }

    /// <summary>
    /// 写一条审计，返回是否写进去了。
    ///
    /// <para>
    /// 调用方分两类：<b>执行前</b>必须看返回值——写不进去就拒绝，因为副作用还没发生；
    /// <b>执行后</b>只看不拦——副作用已经发生，拒绝等于撒谎，改为在结果上留标记。
    /// 拒绝路径（deny）的返回值可以丢：它本来就不执行，写不进去只是「这次拒绝没留痕」。
    /// </para>
    /// </summary>
    private async ValueTask<bool> WriteAsync(
        ActionRequest request,
        string stage,
        string outcome,
        string? result,
        string? approver,
        string? externalId,
        string? specVersion,
        CancellationToken ct)
    {
        var write = await _trace.WriteAsync(
            TraceEvents.Create(request, stage, outcome, result, approver, externalId, specVersion), ct);
        if (write.Written)
            return true;

        // 审计写不进去必须有人知道：它不是「没做」，是「做了但没记上」。
        // 只记标识与阶段，不记参数正文——参数属于审计表，日志不是它的第二份。
        _logger?.LogError(
            "审计写入失败 stage={Stage} request={RequestId} actionKey={ActionKey} reason={Reason}",
            stage, request.RequestId, request.ActionKey, write.Reason);
        return false;
    }
}
