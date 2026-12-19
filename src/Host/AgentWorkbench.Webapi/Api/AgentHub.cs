// ── v1 遗留壳体 · 冻结 ────────────────────────────────────────
// 旧版「会聊知识库的 AI」的唯一 run 入口。不计进度，但当前仍是运行壳体：
// 前端问答与架构门禁都指向这里，拆之前要先处理这两处依赖。
// 读本项目请从 Core 的五道闸进（正本 §3.2），不要从这里判断项目形态。
// ─────────────────────────────────────────────────────────────

using System.Collections.Concurrent;
using System.Text;
using AgentWorkbench.Runtime.Harness;
using AgentWorkbench.Domain;
using AgentWorkbench.Knowledge.Abstractions.Retrieval;
using AgentWorkbench.Knowledge.Local;
using AgentWorkbench.Knowledge.Local.Citations;
using AgentWorkbench.Webapi.Knowledge;
using AgentWorkbench.Persistence;
using AgentWorkbench.Ports;
using AgentWorkbench.Shared;
using AgentWorkbench.Shared.Options;
using AgentWorkbench.Runtime.Tools;
using AgentWorkbench.Webapi.Action;
using AgentWorkbench.Webapi.Shared;
using AgentWorkbench.Webapi.Identity;
using AgentWorkbench.Webapi.Conversation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace AgentWorkbench.Webapi.Api;

/// <summary>客户端发起的对话请求。</summary>
/// <param name="ConversationId">想接着哪个会话；不属于自己时由仓储另建新会话。</param>
/// <param name="Text">用户输入的自然语言。</param>
/// <param name="ClientMessageId">
/// 本次输入的客户端标识，由前端在点击发送时生成、在一次输入内保持不变。<b>必填</b>：
/// 它是派生动作请求号的输入之一，缺失时 Hub 直接拒绝、不起 run、不落消息。
/// 当前对话入口没有自动重发。<b>若引入重放</b>，除了复用同一次输入的值（服务端现编的号对重试
/// 无效），还必须先在本入口建输入级去重：键只能取认证主体 + 本值，此刻会话 id 尚未确定；
/// <c>action_idempotency</c> 只按 requestId 护住动作，护不住整段 run，缺了这层去重就会
/// 产生两条 user 消息、两次模型调用、两份轨迹。
/// </param>
/// <remarks>
/// 不含历史：历史由 MAF 的 <c>ChatHistoryProvider</c> 从会话存储恢复（见
/// <c>IRequestContextComposer.CreateChatHistoryProvider</c>）。原 <c>History</c> 参数
/// 是「无状态服务端」时期的遗留，后端从未读取、前端恒传空数组，2026-11-14 删除——
/// 留着会让「历史由前端提供」这个假象重新长出第二份历史源。
/// </remarks>
public sealed record ChatRequest(
    string? ConversationId,
    string Text,
    string ClientMessageId);

/// <summary>
/// Agent 实时通道：接收用户消息，流式推送 token，并汇报工具调用事件。
/// 消息历史持久化到数据库，刷新/切换后可恢复。
/// </summary>
/// <remarks>
/// 只有一个入口 <see cref="Send"/>：说什么由模型判断该查资料、该查系统、该提动作还是该直答。
/// 曾经并列的第二条入口（<c>Ask</c>，知识问答）走的是<b>同一条 harness 链路</b>——同一 loop、
/// 同一执行控制、同一轨迹落库，差别只在注入的一句系统指令。它不改变工具集，所以那个「选择」是假的：
/// 选了「知识问答」照样能提动作，选了「通用对话」照样能检索。已删，指令改由
/// <c>KnowledgeInstructions.Entry</c> 按意图分派。
/// <para>
/// 此前这里绕过 harness 直连对话 / 检索服务，于是「用户实际在用的这条路」既没有轨迹也没有预算，
/// 评测一条都覆盖不到——这正是「验收假绿」的结构性来源。
/// 来源面板由工具完成事件驱动（模型调 MCP 检索工具时推送），不依赖服务端预检索。
/// </para>
/// <para>
/// <b>授权姿态写在类上，不靠全局默认。</b><see cref="AuthorizeAttribute"/> 让「要登录」这件事
/// 成为本文件可见、可被架构断言守住的事实；在此之前它只存在于 <c>Program.cs</c> 的
/// <c>FallbackPolicy</c> 里，改那条全局策略就会静默失守而没有任何测试会红。
/// 方法体内的认证判空仍然保留：那是第二道，防的是直接实例化（测试）与将来可能的破例。
/// </para>
/// </remarks>
[Authorize]
public sealed class AgentHub : Hub
{
    /// <summary>Harness 门面：能力位查询与流式 run；本类是唯一的产品起 run 口。</summary>
    private readonly IAgentHarness _harness;

    /// <summary>会话仓储：建/取会话、落用户与助手消息。</summary>
    private readonly IConversationRepository _conversations;

    /// <summary>供应商配置快照，只读 SystemPrompt 拼进系统指令。</summary>
    private readonly ProviderOptions _providerOptions;

    /// <summary>知识配置快照，只读引用覆盖率阈值与无出处比例阈值。</summary>
    private readonly KnowledgeOptions _knowledgeOptions;

    /// <summary>动作主体作用域：把 (用户名, 会话号, 输入号) 带入工具环里的动作请求号派生。</summary>
    private readonly IActionSubjectScope _subjectScope;

    /// <summary>知识证据作用域：检索工具在 run 内交回证据，Hub 只取不解析工具返回。</summary>
    private readonly IKnowledgeEvidenceScope _knowledgeEvidence;

    /// <summary>输入回执存储：按 (认证主体, clientMessageId) 做输入级去重。</summary>
    private readonly IInputReceiptStore _inputReceipts;

    /// <summary>日志出口：记录输入开始/收尾（不记正文）与保存失败。</summary>
    private readonly ILogger<AgentHub> _logger;

    /// <summary>每个连接当前的生成任务，用于"停止生成"与断线取消。</summary>
    /// <remarks>
    /// 键是 SignalR 连接号而非会话号：同一会话的两个标签页是两条连接，各自独立 Stop。
    /// 会话级互斥交给 Harness 的 ISessionRunGate，两者不能合并。
    /// </remarks>
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> Generations = new();

    /// <summary>注入 harness、会话仓储、配置快照、作用域工厂与日志。</summary>
    /// <param name="harness">起 run 与能力位查询的门面。</param>
    /// <param name="conversations">会话与消息的持久化入口。</param>
    /// <param name="providerOptions">IOptions 包装的供应商配置，构造时取 Value。</param>
    /// <param name="knowledgeOptions">IOptions 包装的知识配置，构造时取 Value。</param>
    /// <param name="subjectScope">动作主体作用域工厂。</param>
    /// <param name="knowledgeEvidence">知识证据作用域工厂。</param>
    /// <param name="inputReceipts">输入级去重回执存储。</param>
    /// <param name="logger">日志出口。</param>
    public AgentHub(
        IAgentHarness harness,
        IConversationRepository conversations,
        IOptions<ProviderOptions> providerOptions,
        IOptions<KnowledgeOptions> knowledgeOptions,
        IActionSubjectScope subjectScope,
        IKnowledgeEvidenceScope knowledgeEvidence,
        IInputReceiptStore inputReceipts,
        ILogger<AgentHub> logger)
    {
        _harness = harness;
        _conversations = conversations;
        _providerOptions = providerOptions.Value;
        _knowledgeOptions = knowledgeOptions.Value;
        _subjectScope = subjectScope;
        _knowledgeEvidence = knowledgeEvidence;
        _inputReceipts = inputReceipts;
        _logger = logger;
    }

    /// <summary>发送一条消息并流式接收回复。</summary>
    /// <param name="request">用户消息；ConversationId 可空（新建），ClientMessageId 必填且参与输入级去重。</param>
    /// <remarks>只是转发到 <see cref="RunAsync"/>；真正的编排、鉴权、去重与收尾都在那里。</remarks>
    public Task Send(ChatRequest request) => RunAsync(request);

    /// <summary>一次 run 的累积状态：正文、Completed 结果与收尾状态兜底。</summary>
    /// <remarks>
    /// 取消与异常路径上 <see cref="Run"/> 常为 null，收尾日志只能靠 <see cref="FinalStatus"/> 兜底。
    /// 三者收进一个对象，是为了让三路都改同一份状态，而不是各自修改散装局部变量、漏掉其中一个。
    /// </remarks>
    private sealed class RunState
    {
        /// <summary>流式累积的答复正文；异常路径上可能只收到一部分。</summary>
        public StringBuilder Answer { get; } = new();

        /// <summary>Completed 事件带回来的执行结果；失败与取消轮为 null。</summary>
        public HarnessRunResult? Run { get; set; }

        /// <summary>取消/异常分支写死的收尾状态，优先于 <see cref="Run"/> 的状态。</summary>
        public string? FinalStatus { get; set; }
    }

    /// <summary>起 run 前的四道前置闸：认证 → 输入标识 → 空文本 → 连接级防抖。</summary>
    /// <param name="request">用户消息。</param>
    /// <param name="sink">当前调用者的推送出口；拒绝时只推错误、不发终态。</param>
    /// <param name="generation">本连接的取消源，放行时由调用方放进 Generations。</param>
    /// <param name="cancellationToken">已与断线联动的令牌。</param>
    /// <returns>是否放行；放行时带出认证主体，供后续判重与会话归属使用。</returns>
    /// <remarks>
    /// 四道失败都发生在 <c>Generations.TryAdd</c> 之前，所以拒绝路径不占槽位、不需要 finally 清理。
    /// 最后一道只是<b>连接级防抖</b>，保 Stop 能找到正确的 CTS；它不承担会话互斥，
    /// 同一会话的并发由 Harness 的 ISessionRunGate 拦（返回 session_busy）。
    /// </remarks>
    private async Task<(bool Accepted, string TenantId, string UserId)> TryBeginAsync(
        ChatRequest request,
        SignalRConversationSink sink,
        CancellationTokenSource generation,
        CancellationToken cancellationToken)
    {
        // 第二道，不是第一道：管道上的 [Authorize] 已经在协商阶段拦住未登录连接（实测未登录
        // negotiate 与直连 WS 接入点均 401）。这里防的是「绕过管道直调方法」——单元测试就是
        // 这样进来的，将来若某个端点被显式放行也走这条。
        // 连接也必须有身份：多租户下「谁在说话」不能靠客户端自报。
        if (Context.User.Identity?.IsAuthenticated != true)
        {
            await sink.ErrorAsync("未登录：请刷新页面重新登录。", cancellationToken);
            return (false, string.Empty, string.Empty);
        }
        var (tenantId, userId) = Context.User.Owner();

        // 输入身份是判重的地基，必须在任何副作用之前判，且必须在占连接闸之前。
        // 缺了就静默退化成随机 requestId，同一句话重放会变成两张单——整套幂等白搭。
        // 放在 TryAdd 之前：判空返回时没有占用 Generations 槽位，不需要走 finally 清理。
        if (!InputIdentity.IsPresent(request.ClientMessageId))
        {
            await sink.ErrorAsync($"缺少本次输入的标识（{InputIdentity.MissingCode}），请刷新页面重试。", cancellationToken);
            return (false, tenantId, userId);
        }

        // 空文本不能只靠前端拦：绕过前端直连 Hub 时，空串会一路走到建会话、
        // 落一条空 user 消息并起一次 run。放在占连接闸之前：拒绝时不占槽位、
        // 不需要 finally 清理，也不产生终态。
        if (string.IsNullOrWhiteSpace(request.Text))
        {
            await sink.ErrorAsync("输入为空：请输入内容后再发送。", cancellationToken);
            return (false, tenantId, userId);
        }

        // 放开并行调用后 Stop 才能插队进来，代价是同连接可以同时发起两次 Send；
        // 这里用 TryAdd 挡掉第二条，否则后到的会覆盖前一条的 CTS，导致前一条再也停不掉。
        // 两层闸不能混：删掉它 Stop 会坏，靠它挡会话并发则挡不住。
        if (!Generations.TryAdd(Context.ConnectionId, generation))
        {
            await sink.ErrorAsync("已有生成在进行中，请先停止或等待完成。", cancellationToken);
            return (false, tenantId, userId);
        }

        return (true, tenantId, userId);
    }

    /// <summary>
    /// 唯一入口的实现：建/取会话 → 起一次 harness 流 → 按事件推进前端。
    /// </summary>
    /// <param name="request">用户消息；Text 为空或缺 ClientMessageId 时在起 run 前就拒绝。</param>
    /// <remarks>
    /// 顺序不可随意调换：四道前置闸 → 探活 → 输入回执 → 建会话/落 user 消息 →
    /// 建主体与日志作用域 → 流式消费 → 统一收尾。前置闸拒绝不占 Generations 槽位；
    /// 占闸后的一切都在 try/finally 里，异常、取消、正常三路共用一条收尾日志并释放槽位。
    /// </remarks>
    private async Task RunAsync(ChatRequest request)
    {
        var messageId = Guid.NewGuid().ToString("N");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(Context.ConnectionAborted);

        // 出口只认「往这个调用者发」：形状与字段名收在 sink 里，本方法不再出现 SendAsync。
        // 抽它的理由不是好看——一旦加第二个入口（CLI / 定时任务），这段编排不该被复制一份。
        var sink = new SignalRConversationSink(Clients.Caller, messageId, _logger);

        var (accepted, tenantId, userId) = await TryBeginAsync(request, sink, linked, linked.Token);
        if (!accepted)
            return;

        var state = new RunState();
        ConversationRecord? conversation = null;

        // 证据作用域显式成块：Begin 只把一次 run 的证据容器挂到 AsyncLocal，
        // 值从 _knowledgeEvidence.Last 读；块结束时 Dispose 还原上一个值，
        // 不把本次证据漏给同一执行上下文的后续代码。
        using (_knowledgeEvidence.Begin())
        {
            // 日志作用域仍手动释放：它必须活到下面 finally 的收尾日志之后。
            // 证据作用域交给 using 块是因为它不参与日志；日志的释放点要显式可见。
            IDisposable? logScope = null;

            try
            {
                // 先探活：模型没配就当场告诉用户，不必白跑一次 run、白落一条失败轨迹。
                var capabilities = await _harness.GetCapabilitiesAsync(linked.Token);
                if (!capabilities.Llm)
                {
                    await sink.ErrorAsync("模型未配置：请在「设置」页添加供应商与模型。", linked.Token);
                    return;
                }

                // 输入级去重（P17）：键 =（认证主体, 输入号），会话号此刻尚未确定、不能进键。
                // 必须在建会话 / 落 user 消息 / 起模型 run 之前占位：同一输入重复送达只允许一次 run。
                // 写入失败不降级——吞掉异常照跑，等于同一输入第二次来时找不到回执、去重失效。
                var inputSubject = $"{tenantId}:{userId}";
                bool receiptAccepted;
                try
                {
                    receiptAccepted = await _inputReceipts.TryAcceptAsync(inputSubject, request.ClientMessageId, linked.Token);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "输入回执写入失败，拒绝本次 run");
                    await sink.ErrorAsync(
                        $"输入去重记录写入失败（{InputIdentity.ReceiptWriteFailedCode}），本次未执行，请稍后重试。",
                        CancellationToken.None);
                    return;
                }
                if (!receiptAccepted)
                {
                    await sink.ErrorAsync(
                        $"该输入已提交过（{InputIdentity.DuplicateCode}），未重复执行。", linked.Token);
                    return;
                }

                // 客户端给的 conversationId 只是「我想接着哪个」，是否属于我由仓储判定：
                // 别人的 id 会新建一个新会话，既不越权也不泄露存在性。
                conversation = await _conversations.GetOrCreateAsync(request.ConversationId, tenantId, userId);
                await sink.ConversationStartedAsync(conversation.Id, linked.Token);
                await _conversations.AddMessageAsync(conversation.Id, "user", request.Text);

                // 翻译工具在 harness 的工具环里执行，此刻的 HttpContext 不保证还在（长连接）。
                // 整段生成期间显式建立作用域，值随异步流进入工具调用；工具取不到身份会拒绝。
                // 作用域在会话确定之后建立：conversationId 是派生请求号的输入，必须用真实会话 id，
                // 不能用客户端传来的那个（新会话时它为 null）。
                // clientMessageId 已在入口判空，这里放进去的是非空值——工具环里的
                // IActionOriginProvider 因而永远拿得到「这是哪一次输入」。
                using var subjectScope = _subjectScope.Begin(
                    Context.User?.Identity?.Name, conversation.Id, request.ClientMessageId);

                // 日志作用域与身份作用域同时建立、同时释放：这一段里发生的所有日志
                // （检索、工具、动作闸、落库）都带上「哪一次输入」。
                // 没有它，日志只能按时间顺序读——排障时第一个问题恰恰是「这一句话到底发生了什么」。
                // 只放标识与计数，不放正文：日志不是第二份对话记录，正文已经在消息表里。
                logScope = _logger.BeginScope(new Dictionary<string, object>
                {
                    ["conversationId"] = conversation.Id,
                    ["clientMessageId"] = request.ClientMessageId,
                    ["userId"] = userId,
                });
                _logger.LogInformation("输入开始 chars={Chars}", request.Text.Length);

                // conversationId 同时就是 harness 的 sessionId：一个会话一份跨 run 记忆。
                // 消息正文另存对话表，专供界面恢复（会话快照是模型记忆，两者职责不同，不重复读）。
                var runRequest = new HarnessRunRequest(
                    conversation.Id, request.Text, ResolveInstructions());

                await PumpAsync(state, sink, runRequest, linked.Token);
                await FinishAsync(conversation, state, sink, linked.Token);
            }
            catch (OperationCanceledException)
            {
                state.FinalStatus = AgentRunStatus.Cancelled;
                // 取消时 harness 的 Failed 事件常常送不进来（读端 token 已取消，await foreach 直接抛），
                // 所以终态要在这里补发一次，否则界面上的轨迹条永远停在「运行中」。
                // 这里刻意用 None：token 已经取消，带它发只会再抛一次，终态就永远送不出去。
                await sink.StoppedAsync(AgentRunStatus.Cancelled, "已停止生成。", null, CancellationToken.None);
                await SaveAnswerAsync(conversation?.Id, state.Answer, state.Run?.RunId);
                await sink.ErrorAsync("已停止生成。", CancellationToken.None);
            }
            catch (Exception ex)
            {
                state.FinalStatus = AgentRunStatus.Failed;
                await SaveAnswerAsync(conversation?.Id, state.Answer, state.Run?.RunId);
                _logger.LogError(ex, "生成失败");
                await sink.ErrorAsync(ex.Message, CancellationToken.None);
            }
            finally
            {
                WriteCompletionLog(state);
                logScope?.Dispose();
                Generations.TryRemove(Context.ConnectionId, out _);
            }
        }
    }

    /// <summary>消费一次 harness 流：把四类事件翻译成推送与累积状态。</summary>
    /// <param name="state">本次 run 的累积状态；正文与 Completed 结果写在这里。</param>
    /// <param name="sink">当前调用者的推送出口。</param>
    /// <param name="runRequest">会话号、输入正文与系统指令；会话号即 harness 的 sessionId。</param>
    /// <param name="cancellationToken">断线联动后的令牌。</param>
    /// <remarks>
    /// 四类分支职责分开：文本只累加并推送，工具只推可见性，失败同时推终态与错误，
    /// Completed 只接住结果——终态由 <see cref="FinishAsync"/> 统一发，避免两处各发一次。
    /// 证据不在这里取：检索工具执行时已把它交给作用域，Hub 不看工具返回。
    /// </remarks>
    private async Task PumpAsync(
        RunState state,
        SignalRConversationSink sink,
        HarnessRunRequest runRequest,
        CancellationToken cancellationToken)
    {
        await foreach (var evt in _harness.StreamAsync(runRequest, cancellationToken))
        {
            switch (evt.Kind)
            {
                case HarnessStreamEventKind.TextDelta:
                    state.Answer.Append(evt.Text);
                    await sink.DeltaAsync(evt.Text, cancellationToken);
                    break;
    
                case HarnessStreamEventKind.ToolCompleted:
                    // 执行过程要看得见：每次工具调用完成就推一条，前端按序拼成时间线。
                    if (evt.Tool is { } tool)
                        await sink.ToolAsync(tool, cancellationToken);
                    break;
    
                case HarnessStreamEventKind.Failed:
                    // 失败已由 harness 落轨迹（含失败分类码），这里只负责让用户看见。
                    // 同时把终态发下去：没有它，「用户取消」和「服务出错」在界面上长得一样。
                    // session_busy 表示这条会话正忙、本次根本没开始跑，前端应提示「稍候」。
                    await sink.StoppedAsync(evt.Status, evt.Error, evt.Code, cancellationToken);
                    await sink.ErrorAsync(evt.Error ?? "生成失败。", cancellationToken);
                    break;
    
                case HarnessStreamEventKind.Completed:
                    state.Run = evt.Result;
                    break;
            }
        }
    }
    
    /// <summary>流结束后的统一收尾：拒答改写、落库、证据推送与终态。</summary>
    /// <param name="conversation">已确定归属的会话。</param>
    /// <param name="state">累积状态；拒答时正文会被替换。</param>
    /// <param name="sink">当前调用者的推送出口。</param>
    /// <param name="cancellationToken">断线联动后的令牌。</param>
    /// <remarks>
    /// 顺序不可换：先落库再发 Completed，界面刷新时才能看到刚存的答复。
    /// 拒答是代码的结论、不是模型输出——正文换成固定文案且不跑引用校验，否则会把拒答
    /// 计进「无出处句比例」。来源与引用报告读同一份证据且只取一次，分开各读一遍会漂，
    /// 漂的时候两边都不报错（「编号对得上、内容对不上」就是这么来的）。
    /// </remarks>
    private async Task FinishAsync(
        ConversationRecord conversation,
        RunState state,
        SignalRConversationSink sink,
        CancellationToken cancellationToken)
    {
        var refused = string.Equals(state.Run?.Code, AgentRunCode.KnowledgeInsufficient, StringComparison.Ordinal);
        if (refused)
        {
            state.Answer.Clear().Append(state.Run!.Text);
            await sink.RefusedAsync(state.Run.Text, state.Run.Code, cancellationToken);
        }
    
        var evidence = _knowledgeEvidence.Last;
        await SaveAnswerAsync(conversation.Id, state.Answer, state.Run?.RunId);
        if (!refused)
        {
            if (evidence is { Count: > 0 })
                await sink.SourcesAsync(evidence, cancellationToken);
    
            await PushCitationsAsync(sink, state.Answer.ToString(), evidence, cancellationToken);
        }
        await sink.CompletedAsync(state.Run, cancellationToken);
    }
    
    /// <summary>写一条三路合一的收尾日志；不记正文，只记标识与计数。</summary>
    /// <param name="state">累积状态；状态取 FinalStatus 优先、Run.Status 兜底。</param>
    /// <remarks>
    /// 正常 / 取消 / 异常都在这里落一行。分开三处各记一条，迟早有一处忘了改——
    /// 然后日志里那次输入就没有结尾。正文的权威来源是消息表与 run 轨迹。
    /// </remarks>
    private void WriteCompletionLog(RunState state)
    {
        _logger.LogInformation(
            "输入收尾 run={RunId} status={Status} code={Code} iterations={Iterations} " +
            "latencyMs={LatencyMs} steps={Steps} answerChars={AnswerChars}",
            state.Run?.RunId,
            state.FinalStatus ?? state.Run?.Status ?? "unknown",
            state.Run?.Code,
            state.Run?.Iterations,
            state.Run?.LatencyMs,
            state.Run?.Steps.Count,
            state.Answer.Length);
    }

    /// <summary>
    /// 本次 run 的系统指令：按意图分派的通用规范放在前面，设置页里的自定义提示词接在后面。
    /// </summary>
    /// <returns>拼接后的系统指令；没有自定义提示词时只返回通用规范。</returns>
    /// <remarks>
    /// 顺序是刻意的：规范先出现，模型先看到「哪些事不能编」；用户提示词属于个性化约束，
    /// 放在后面补足语气与风格。反过来（用户提示词在前）容易被读成「这些规矩可以覆盖」。
    /// </remarks>
    private string ResolveInstructions()
    {
        var prompt = _providerOptions.SystemPrompt;
        return string.IsNullOrWhiteSpace(prompt)
            ? KnowledgeInstructions.Entry
            : KnowledgeInstructions.Entry + "\n\n" + prompt;
    }

    /// <summary>
    /// 推一次引用的体检报告：句级统计、逐条校验结论、剥掉越界标注后的正文。
    /// </summary>
    /// <param name="sink">当前调用者的推送出口。</param>
    /// <param name="answer">本次答复正文，引用标注从其中解析。</param>
    /// <param name="evidence">本次 run 检到的证据；无证据时不该调用本方法。</param>
    /// <param name="cancellationToken">请求取消令牌。</param>
    /// <remarks>
    /// 只在知识问答里推。普通对话没有证据集，所有标注都会被判越界——把一份"全无出处"的报告
    /// 推给一个本来就不查资料的对话，等于用错误的前提制造噪音。
    /// 推送失败不中断对话：报告是增益，正文已经发出去了。
    /// </remarks>
    private async Task PushCitationsAsync(
        IConversationSink sink,
        string answer,
        IReadOnlyList<RetrievalHit>? evidence,
        CancellationToken cancellationToken)
    {
        try
        {
            var report = CitationVerifier.Verify(answer, evidence, _knowledgeOptions.CitationCoverageThreshold);

            // 第二层「承认」：这一整段有没有资料撑着。判定只在这里算一次，前端只读结论——
            // 两处各算一遍，迟早漂移，而漂移时两边都不报错。
            var support = CitationSupport.Judge(report, _knowledgeOptions.UnsupportedRatio);

            await sink.CitationsAsync(
                report,
                support.ToString().ToLowerInvariant(),
                CitationSupport.UncitedRatio(report),
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "推送引用校验结果失败");
        }
    }

    /// <summary>把本次答复落进消息表；空会话号或空答复直接跳过，持久化失败只记警告不中断。</summary>
    /// <param name="conversationId">会话 Id；取消/异常路径上可能还没建会话，此时为 null。</param>
    /// <param name="answer">累积的答复正文。</param>
    /// <param name="runId">执行 run id；只在 Completed 时拿到，失败/取消轮为 null。</param>
    /// <remarks>runId 落到消息上，界面「回看历史」才能找回当时的执行过程；不按时间戳猜归属。</remarks>
    private async Task SaveAnswerAsync(string? conversationId, StringBuilder answer, long? runId)
    {
        if (string.IsNullOrEmpty(conversationId) || answer.Length == 0)
            return;
        try
        {
            // runId 落到消息上，界面上「回看历史」才能顺着它找回当时的执行过程。
            // 失败/取消轮可能还没拿到 run（HarnessRunResult 只在 Completed 时给出），此时为 null，
            // 界面按「没有过程」显示——不按时间戳猜归属。
            await _conversations.AddMessageAsync(conversationId, "assistant", answer.ToString(), runId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "保存助手消息失败：{ConversationId}", conversationId);
        }
    }

    /// <summary>停止当前生成：按连接号找到生成任务并取消；没有任务时是无操作。</summary>
    /// <remarks>取消后终态由 RunAsync 的 OperationCanceledException 分支补发。</remarks>
    public Task Stop()
    {
        if (Generations.TryGetValue(Context.ConnectionId, out var cts))
            cts.Cancel();
        return Task.CompletedTask;
    }

    /// <summary>连接断开时取消该连接上正在进行的生成，并释放 Generations 槽位。</summary>
    /// <param name="exception">框架给出的断线异常，可为 null；原样交给基类。</param>
    public override Task OnDisconnectedAsync(Exception? exception)
    {
        if (Generations.TryRemove(Context.ConnectionId, out var cts))
            cts.Cancel();
        return base.OnDisconnectedAsync(exception);
    }
}
