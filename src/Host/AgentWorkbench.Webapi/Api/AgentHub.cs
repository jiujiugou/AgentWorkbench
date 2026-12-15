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
    private readonly IAgentHarness _harness;
    private readonly IConversationRepository _conversations;
    private readonly ProviderOptions _providerOptions;
    private readonly KnowledgeOptions _knowledgeOptions;
    private readonly IActionSubjectScope _subjectScope;
    private readonly IKnowledgeEvidenceScope _knowledgeEvidence;
    private readonly IInputReceiptStore _inputReceipts;
    private readonly ILogger<AgentHub> _logger;

    /// <summary>每个连接当前的生成任务，用于"停止生成"与断线取消。</summary>
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> Generations = new();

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
    public Task Send(ChatRequest request) => RunAsync(request);

    /// <summary>
    /// 唯一入口的实现：建/取会话 → 起一次 harness 流 → 按事件推进前端。
    /// </summary>
    private async Task RunAsync(ChatRequest request)
    {
        var messageId = Guid.NewGuid().ToString("N");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(Context.ConnectionAborted);

        // 出口只认「往这个调用者发」：形状与字段名收在 sink 里，本方法不再出现 SendAsync。
        // 抽它的理由不是好看——一旦加第二个入口（CLI / 定时任务），这段编排不该被复制一份。
        var sink = new SignalRConversationSink(Clients.Caller, messageId, _logger);

        // 第二道，不是第一道：管道上的 [Authorize] 已经在协商阶段拦住未登录连接（实测未登录
        // negotiate 与直连 WS 接入点均 401）。这里防的是「绕过管道直调方法」——单元测试就是
        // 这样进来的，将来若某个端点被显式放行也走这条。
        // 连接也必须有身份：多租户下「谁在说话」不能靠客户端自报。
        if (Context.User.Identity?.IsAuthenticated != true)
        {
            await sink.ErrorAsync("未登录：请刷新页面重新登录。", linked.Token);
            return;
        }
        var (tenantId, userId) = Context.User.Owner();

        // 输入身份是判重的地基，必须在任何副作用之前判，且必须在占连接闸之前。
        // 缺了就静默退化成随机 requestId，同一句话重放会变成两张单——整套幂等白搭。
        // 放在 TryAdd 之前：判空返回时没有占用 Generations 槽位，不需要走 finally 清理。
        if (!InputIdentity.IsPresent(request.ClientMessageId))
        {
            await sink.ErrorAsync($"缺少本次输入的标识（{InputIdentity.MissingCode}），请刷新页面重试。", linked.Token);
            return;
        }

        // 空文本不能只靠前端拦：绕过前端直连 Hub 时，空串会一路走到建会话、
        // 落一条空 user 消息并起一次 run。放在占连接闸之前：拒绝时不占槽位、
        // 不需要 finally 清理，也不产生终态。
        if (string.IsNullOrWhiteSpace(request.Text))
        {
            await sink.ErrorAsync("输入为空：请输入内容后再发送。", linked.Token);
            return;
        }

        // 放开并行调用后 Stop 才能插队进来，代价是同连接可以同时发起两次 Send；
        // 这里用 TryAdd 挡掉第二条，否则后到的会覆盖前一条的 CTS，导致前一条再也停不掉。
        //
        // 注意本闸的职责边界：它是<b>连接级防抖</b>，只保 Stop 能找到正确的 CTS。
        // 它<b>不</b>承担会话互斥——两个标签页是两条连接，本闸对它们完全无感；
        // 同一会话的并发由 Harness 的 ISessionRunGate 拦（返回 session_busy）。
        // 不要把这两层混成一层：删掉它 Stop 会坏，靠它挡并发则挡不住。
        if (!Generations.TryAdd(Context.ConnectionId, linked))
        {
            await sink.ErrorAsync("已有生成在进行中，请先停止或等待完成。", linked.Token);
            return;
        }

        var answer = new StringBuilder();
        ConversationRecord? conversation = null;
        HarnessRunResult? run = null;
        // 收尾日志的状态兜底：正常路径取 run.Status，取消与异常这两条路径 run 可能为 null。
        string? finalStatus = null;

        // 本次作答真正用到的证据：检索工具执行时自己交进来，Hub 不解析工具返回、
        // 也不认识工具名字——「哪个工具是检索工具」这件事只存在于工具自己那里。
        // 作用域随本次 run 建立与释放，并发请求之间不串。
        using var knowledgeEvidence = _knowledgeEvidence.Begin();

        // 日志作用域不写成 using var：它必须活到 finally 里的「输入收尾」之后。
        // 写成 using var 的话，异常路径上块内 finally 先 dispose、外层 finally 后执行，
        // 收尾那条日志恰好丢掉会话与消息标识——最需要它的一条反而没有。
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
            bool accepted;
            try
            {
                accepted = await _inputReceipts.TryAcceptAsync(inputSubject, request.ClientMessageId, linked.Token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "输入回执写入失败，拒绝本次 run");
                await sink.ErrorAsync(
                    $"输入去重记录写入失败（{InputIdentity.ReceiptWriteFailedCode}），本次未执行，请稍后重试。",
                    CancellationToken.None);
                return;
            }
            if (!accepted)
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

            await foreach (var evt in _harness.StreamAsync(runRequest, linked.Token))
            {
                switch (evt.Kind)
                {
                    case HarnessStreamEventKind.TextDelta:
                        answer.Append(evt.Text);
                        await sink.DeltaAsync(evt.Text, linked.Token);
                        break;

                    case HarnessStreamEventKind.ToolCompleted:
                        // 执行过程要看得见：每次工具调用完成就推一条，前端按序拼成时间线。
                        // 证据不在这里取——检索工具执行时已把它交给作用域，Hub 不看工具返回。
                        if (evt.Tool is { } tool)
                            await sink.ToolAsync(tool, linked.Token);

                        break;

                    case HarnessStreamEventKind.Failed:
                        // 失败已由 harness 落轨迹（含失败分类码），这里只负责让用户看见。
                        // 同时把终态发下去：没有它，「用户取消」和「服务出错」在界面上长得一样。
                        // Code 再细分一层：session_busy 表示这条会话正忙、本次根本没开始跑，前端应提示「稍候」。
                        await sink.StoppedAsync(evt.Status, evt.Error, evt.Code, linked.Token);
                        await sink.ErrorAsync(evt.Error ?? "生成失败。", linked.Token);
                        break;

                    case HarnessStreamEventKind.Completed:
                        // 终态由下面统一收尾（保存答复 + ReceiveDone），此处只接住结果。
                        run = evt.Result;
                        break;
                }
            }

            // 拒答是代码的结论，不是模型的输出：正文换成固定文案（此刻模型一个字都没产出），
            // 并且不跑引用校验——没有证据可引，跑一遍只会得到"全句无出处"，把拒答计进无出处句比例。
            var refused = string.Equals(run?.Code, AgentRunCode.KnowledgeInsufficient, StringComparison.Ordinal);
            if (refused)
            {
                answer.Clear().Append(run!.Text);
                await sink.RefusedAsync(run.Text, run.Code, linked.Token);
            }

            var evidence = _knowledgeEvidence.Last;
            await SaveAnswerAsync(conversation.Id, answer, run?.RunId);
            if (!refused)
            {
                // 来源面板与引用报告读同一份证据，只取一次：分开各读一遍会漂，
                // 漂的时候两边都不报错（「编号对得上、内容对不上」就是这么来的）。
                if (evidence is { Count: > 0 })
                    await sink.SourcesAsync(evidence, linked.Token);

                await PushCitationsAsync(sink, answer.ToString(), evidence, linked.Token);
            }
            await sink.CompletedAsync(run, linked.Token);
        }
        catch (OperationCanceledException)
        {
            finalStatus = AgentRunStatus.Cancelled;
            // 取消时 harness 的 Failed 事件常常送不进来（读端 token 已取消，await foreach 直接抛），
            // 所以终态要在这里补发一次，否则界面上的轨迹条永远停在「运行中」。
            // 这里刻意用 None：token 已经取消，带它发只会再抛一次，终态就永远送不出去。
            await sink.StoppedAsync(AgentRunStatus.Cancelled, "已停止生成。", null, CancellationToken.None);
            await SaveAnswerAsync(conversation?.Id, answer, run?.RunId);
            await sink.ErrorAsync("已停止生成。", CancellationToken.None);
        }
        catch (Exception ex)
        {
            finalStatus = AgentRunStatus.Failed;
            await SaveAnswerAsync(conversation?.Id, answer, run?.RunId);
            _logger.LogError(ex, "生成失败");
            await sink.ErrorAsync(ex.Message, CancellationToken.None);
        }
        finally
        {
            // 一条收尾，三路合一：正常 / 取消 / 异常都在这里落一行。
            // 分开三处各记一条，迟早有一处忘了改——然后日志里那次输入就没有结尾。
            // 这里也不记正文，只记长度与计数：正文的权威来源是消息表与 run 轨迹。
            _logger.LogInformation(
                "输入收尾 run={RunId} status={Status} code={Code} iterations={Iterations} " +
                "latencyMs={LatencyMs} steps={Steps} answerChars={AnswerChars}",
                run?.RunId,
                finalStatus ?? run?.Status ?? "unknown",
                run?.Code,
                run?.Iterations,
                run?.LatencyMs,
                run?.Steps.Count,
                answer.Length);

            logScope?.Dispose();
            Generations.TryRemove(Context.ConnectionId, out _);
        }
    }

    /// <summary>
    /// 本次 run 的系统指令：按意图分派的通用规范放在前面，设置页里的自定义提示词接在后面。
    /// </summary>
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

    /// <summary>停止当前生成。</summary>
    public Task Stop()
    {
        if (Generations.TryGetValue(Context.ConnectionId, out var cts))
            cts.Cancel();
        return Task.CompletedTask;
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        if (Generations.TryRemove(Context.ConnectionId, out var cts))
            cts.Cancel();
        return base.OnDisconnectedAsync(exception);
    }
}
