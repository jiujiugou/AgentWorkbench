using System.Text.Json;
using AgentWorkbench.Ports;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentWorkbench.Runtime.Tools;

/// <summary>一次执行的工具预算（由执行控制 ExecutionControl 决定）。</summary>
/// <param name="MaxIterations">工具环上限（落到 MEA 的 <c>MaximumIterationsPerRequest</c>）。</param>
/// <param name="Guard">
/// 执行控制守卫（重复调用 / token 预算）；为 <c>null</c> 时环内不做任何提前终止判定。
/// </param>
/// <param name="Approver">
/// 审批执行者（run 级）：<c>Ask</c> 级工具靠它去问人；为 <c>null</c> 时任何 <c>Ask</c> 都按拒绝处理
/// （fail-closed —— 无人可问就不放行）。
/// </param>
public sealed record ToolExecutionLimits(
    int MaxIterations,
    IAgentRunGuard? Guard = null,
    IToolApprover? Approver = null,
    IToolResultVeto? Veto = null,
    // 循环驱动的四项装配决定（最大迭代 / 连续错误上限 / 并发调用 / 未知工具终止）
    // 由 Runtime.Harness/LoopAssembly 显式产生；这里的默认值只给测试与独立管道用法，
    // 生产路径必须经过 LoopAssembly。
    int MaxConsecutiveErrorsPerRequest = 3,
    bool AllowConcurrentInvocation = false,
    bool TerminateOnUnknownCalls = false);

/// <summary>
/// 结果否决：工具已经返回之后，问一句「这次结果能不能作为依据」；不能就终止这一轮生成。
/// </summary>
/// <remarks>
/// 与 <see cref="IAgentRunGuard"/> 是同一件事的两个时机：守卫看调用前（重复调用 / 预算），
/// 否决看调用后（结果内容）。分开是因为判据来源不同——守卫只需要调用指纹，否决要读结果本身。
/// <para>
/// 契约放在这里而不是领域模块：执行管道不认识"知识库"或"资料不足"，它只知道有人要求停。
/// 领域侧实现这个接口，把判定结果翻译成终止原因。
/// </para>
/// </remarks>
public interface IToolResultVeto
{
    /// <summary>
    /// 工具返回后询问。<paramref name="result"/> 是未截断的完整输出（与轨迹里的截断版不同）。
    /// </summary>
    /// <returns>返回非 <c>null</c> 表示必须终止：该轮不再回问模型，直接按此原因收口。</returns>
    AgentRunStop? Inspect(string toolName, string? result);
}

/// <summary>参数结构校验失败的归类码：与「工具异常」「审批拒绝」分开，回放时能归因。</summary>
public static class ToolValidationCodes
{
    public const string ArgumentValidationFailed = "argument_validation_failed";
}

/// <summary>一次工具调用的轨迹（迭代号 / 工具名 / 参数 / 结果 / 失败原因 / 是否被截断）。</summary>
/// <remarks>
/// <see cref="Result"/> 与 <see cref="Error"/> 互斥：调用成功时只有 <see cref="Result"/>，
/// 工具抛异常（含被取消）时 <see cref="Result"/> 为 null、<see cref="Error"/> 记下异常类型与消息。
/// 没有 <see cref="Error"/> 时，失败的调用在轨迹里与「返回了空」完全无法区分。
/// </remarks>
/// <param name="Truncated">
/// 文本是否被 <c>MaxResultChars</c> 截断过。截断是静默的，没有这个标志，
/// 回放时「模型只看到前 400 字」与「工具本来就返回这么短」看起来一样。
/// </param>
public sealed record ToolCallTrace(
    int Iteration, string Name, string? Arguments, string? Result, string? Error = null,
    bool Truncated = false);

/// <summary>
/// 一次 run 专用的工具执行句柄与账本：由 <see cref="IToolExecutionPipeline.Create"/> 每个 run 新建一个。
/// 给出装了工具环的 <see cref="Client"/>，并记下这轮工具调用留下的全部事实。
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>为什么存在</b>：工具调用在框架的 <c>FunctionInvokingChatClient</c> 环内执行，外层拿不到逐次返回值；
/// 环内把发生过的事写回这里，Harness 才看得到「调了什么、为什么停、抛过什么」。</item>
/// <item><b>写</b>：仅 <c>ToolExecutionPipeline.Create</c> 里的 <c>FunctionInvoker</c> 与
/// <c>ToolCallGuardChatClient</c> 回调，经 <c>internal</c> 方法写入。</item>
/// <item><b>读</b>：Harness 的 <c>PreparedRun.Execution</c>——用 <see cref="Client"/> 建 Agent、
/// 订阅 <see cref="ToolCompleted"/>、在各出口读取其余成员；对外只读。</item>
/// <item><b>寿命</b>：仅一个 run。不跨 run 复用，无 Clear / Reset；本对象不落库、不做任何判定。</item>
/// <item><b>非线程安全</b>：内部是普通列表、无锁，依赖工具调用串行
/// （<c>LoopAssembly.AllowConcurrentInvocation = false</c>）。打开并发前须重新审查本类。</item>
/// <item><b>先占位后补全</b>：<see cref="BeginCall"/> 先插入空结果条目，<see cref="CompleteCall"/> 再补全；
/// 中途被取消或超时，仍留有「尝试调过它」的记录。</item>
/// </list>
/// </remarks>
public sealed class ToolExecutionRun
{
    private readonly List<ToolCallTrace> _traces = [];
    private readonly List<Exception> _toolFailures = [];
    private readonly List<string> _unknownCalls = [];

    // 仅由 ToolExecutionPipeline.Create 构造：Client 与账本必须成对产生。
    internal ToolExecutionRun(IChatClient client) => Client = client;

    /// <summary>已装配函数调用环（迭代上限已设）的客户端；交给 <c>ChatClientAgent</c> 的必须是它。</summary>
    /// <remarks>
    /// 传 <c>Create</c> 的入参 <c>innerClient</c> 下去：模型仍会输出工具调用，但没有人执行，这里也不会有轨迹。
    /// </remarks>
    public IChatClient Client { get; }

    /// <summary>本次 run 的工具调用轨迹。实时视图，不是快照。</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>执行中也可读：超时或取消后在 <c>catch</c> 里取回已完成的部分。</item>
    /// <item>每条先由 <see cref="BeginCall"/> 占位（<see cref="ToolCallTrace.Result"/> 为 <c>null</c>），
    /// <see cref="CompleteCall"/> 才补齐结果、错误与截断标志；仍为空的条目即「进行中或被打断」。</item>
    /// </list>
    /// </remarks>
    public IReadOnlyList<ToolCallTrace> Traces => _traces;

    /// <summary>模型请求过、但不在本次工具清单里的工具名。</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>不进 <see cref="Traces"/>、不触发 <see cref="ToolCompleted"/>：框架内部直接回填「找不到」，
    /// 走不到 <c>FunctionInvoker</c>。</item>
    /// <item>由 <c>ToolCallGuardChatClient</c> 在模型响应里发现，经 <see cref="MarkUnknownCall"/> 记入。</item>
    /// <item>不记下来，「模型曾请求过不存在的工具」就无从追溯。</item>
    /// </list>
    /// </remarks>
    public IReadOnlyList<string> UnknownCalls => _unknownCalls;

    /// <summary>记入一条清单外工具名；只由 <c>ToolCallGuardChatClient</c> 的核对回调调用，不改变执行语义。</summary>
    internal void MarkUnknownCall(string name) => _unknownCalls.Add(name);

    /// <summary>提前终止原因（重复调用、预算耗尽、结果否决等）；未提前终止为 <c>null</c>。</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>收口方式是 <c>FunctionInvocationContext.Terminate = true</c> 加正常返回，返回值与异常里
    /// 都看不出原因，必须由判定方调 <see cref="StopAt"/> 显式留下。</item>
    /// <item>当前路径至多写一次：守卫命中后直接返回，不会再走到否决。</item>
    /// <item>Harness 收尾时优先读它（<c>Execution.Stop ?? Guard.InspectCompletion()</c>）。</item>
    /// </list>
    /// </remarks>
    public AgentRunStop? Stop { get; private set; }

    /// <summary>工具执行体实际抛出过的异常实例（按抛出顺序；只记录，不归类）。</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>只由异常分支在重抛前经 <see cref="MarkToolFailure"/> 记入。</item>
    /// <item>存实例而非消息：框架可能包装或重抛，Harness 的 <c>ClassifyFailure</c> 按引用或
    /// 「类型 + 消息」匹配它，才能把异常归类为工具异常。</item>
    /// <item>审批拒绝、参数校验失败、守卫或否决终止都不算工具失败，不进此列表。</item>
    /// </list>
    /// </remarks>
    public IReadOnlyList<Exception> ToolFailures => _toolFailures;

    /// <summary>
    /// 每条工具调用结束时触发（成功、校验失败、审批拒绝、守卫终止、异常）。
    /// 在函数调用环内<b>同步</b>触发。
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>触发点是 <see cref="CompleteCall"/> 末尾；未知工具名不触发。</item>
    /// <item>订阅方只应做非阻塞写入（如 <c>Channel.TryWrite</c>），否则会拖住模型循环。</item>
    /// <item>事件 payload 用完整结果；<see cref="Traces"/> 里存的是截断版
    /// （<see cref="ToolExecutionOptions.MaxResultChars"/>）。界面用前者，回放用后者。</item>
    /// </list>
    /// </remarks>
    public event Action<ToolCallTrace>? ToolCompleted;

    /// <summary>执行前占位一条轨迹，返回索引供 <see cref="CompleteCall"/> 补全。</summary>
    /// <remarks>
    /// 先占位是为了让中途取消或超时的 run 仍留下「尝试调过它 + 参数」的条目。
    /// 期间列表只追加、不改变顺序，返回的索引在补全前保持有效。
    /// </remarks>
    internal int BeginCall(ToolCallTrace trace)
    {
        _traces.Add(trace);
        return _traces.Count - 1;
    }

    /// <summary>按索引补全一条轨迹，并在末尾触发 <see cref="ToolCompleted"/>。</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>每个调用分支恰好调一次：成功、参数校验失败、审批拒绝、守卫终止、异常（重抛前）。</item>
    /// <item><paramref name="result"/>（截断版）写进 <see cref="Traces"/>；
    /// <paramref name="fullResult"/>（完整版）只替换事件 payload，为空时退回 <paramref name="result"/>。</item>
    /// <item><paramref name="truncated"/> 与截断共用同一阈值（<c>IsTruncated</c>），
    /// 否则回放分不清「只看到前 N 字」与「本来就短」。</item>
    /// </list>
    /// </remarks>
    internal void CompleteCall(
        int index, string? result, string? error = null, string? fullResult = null, bool truncated = false)
    {
        var completed = _traces[index] with { Result = result, Error = error, Truncated = truncated };
        _traces[index] = completed;
        // 事件payload 用完整结果；轨迹本体保持截断语义不变。
        ToolCompleted?.Invoke(completed with { Result = fullResult ?? result });
    }

    /// <summary>记录提前终止原因；由 <c>FunctionInvoker</c> 在返回前调用。</summary>
    internal void StopAt(AgentRunStop stop) => Stop = stop;

    /// <summary>记录工具执行体抛出的异常实例；归类由 Harness 的 <c>ClassifyFailure</c> 负责。</summary>
    internal void MarkToolFailure(Exception exception) => _toolFailures.Add(exception);
}

/// <summary>工具执行管道：把模型生成的工具调用转换为真实执行，并把结果回填给模型。</summary>
public interface IToolExecutionPipeline
{
    /// <summary>
    /// 在 <paramref name="innerClient"/> 外装上函数调用环与工具执行体，返回<b>本次 run 专用</b>的句柄。
    /// </summary>
    /// <param name="innerClient">已具备超时 / 重试的模型客户端（由 ModelRuntime 包装出来）。</param>
    /// <param name="limits">本次 run 的限额与判定入口：迭代上限、执行控制守卫、审批者、结果否决器与三个循环选项。</param>
    /// <remarks>
    /// <para>
    /// 每次调用都新建一个 <see cref="ToolExecutionRun"/>：轨迹、提前终止原因、未知工具名单互不共享，不跨 run 复用。
    /// 交给 <c>ChatClientAgent</c> 的必须是返回句柄的 <see cref="ToolExecutionRun.Client"/>；
    /// 直接传 <paramref name="innerClient"/> 的话，模型提出的工具调用不会被执行。
    /// </para>
    /// <para>
    /// <see cref="ToolExecutionRun.ToolCompleted"/> 由工具环在执行过程中<b>同步</b>触发，订阅方只应做非阻塞写入；
    /// 事件携带未截断结果，<see cref="ToolExecutionRun.Traces"/> 留存的是截断版。
    /// 未知工具名不会触发该事件（回填发生在框架内部、走不到本层），由 <see cref="ToolExecutionRun.UnknownCalls"/> 单独记账。
    /// </para>
    /// </remarks>
    ToolExecutionRun Create(IChatClient innerClient, ToolExecutionLimits limits);
}

/// <inheritdoc />
public sealed class ToolExecutionPipeline : IToolExecutionPipeline
{
    private readonly ToolExecutionOptions _options;
    private readonly IToolApprovalPolicy _approval;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IServiceProvider _services;

    public ToolExecutionPipeline(
        IOptions<ToolExecutionOptions> options,
        IToolApprovalPolicy approval,
        ILoggerFactory loggerFactory,
        IServiceProvider services)
    {
        _options = options.Value;
        _approval = approval;
        _loggerFactory = loggerFactory;
        _services = services;
    }

    public ToolExecutionRun Create(IChatClient innerClient, ToolExecutionLimits limits)
    {
        // 核对层夹在「真实模型」与「函数调用环」之间：模型响应先过它，再交给 MEA 决定调不调。
        // 只记录、不改语义——「工具找不到」的回填由 MEA 自己做
        // （TerminateOnUnknownCalls 由 LoopAssembly 显式设为 false，不靠框架默认），
        // 这里补的是它做完之后没人留下痕迹的那一笔。
        ToolExecutionRun? run = null;
        var logger = _loggerFactory.CreateLogger<ToolExecutionPipeline>();
        var guard = new ToolCallGuardChatClient(innerClient, name =>
        {
            run?.MarkUnknownCall(name);
            logger.LogWarning("模型请求了不在本次工具清单里的工具：{Tool}", name);
        });

        // 循环本体是 MEA 的 FunctionInvokingChatClient，本仓不自研。
        // 四个选项全部显式赋值：不靠框架隐式默认——升级 MEA 改了默认值时，
        // 本仓行为不该跟着变。值由 Runtime.Harness/LoopAssembly 决定。
        var invoking = new FunctionInvokingChatClient(guard, _loggerFactory, _services)
        {
            MaximumIterationsPerRequest = limits.MaxIterations,
            MaximumConsecutiveErrorsPerRequest = limits.MaxConsecutiveErrorsPerRequest,
            AllowConcurrentInvocation = limits.AllowConcurrentInvocation,
            TerminateOnUnknownCalls = limits.TerminateOnUnknownCalls
        };

        run = new ToolExecutionRun(invoking);
        invoking.FunctionInvoker = async (context, token) =>
        {
            var arguments = Serialize(context.Arguments);
            var index = run.BeginCall(new ToolCallTrace(
                context.Iteration, context.Function.Name, arguments, null));

            // 执行控制：判「重复调用」与「token 预算」的信息只有到环内、调用发出时才有，
            // 判定必须发生在真正执行之前 —— 否则「省钱」就成了事后追认。
            var stop = limits.Guard?.InspectToolCall(
                new ToolCallObservation(context.Iteration, context.Function.Name, arguments));
            if (stop is not null)
            {
                run.CompleteCall(index, result: null, error: $"{stop.Code}: {stop.Message}");
                run.StopAt(stop);
                // 干净收口：这一轮不再回问模型（抛异常会被框架当成「工具失败」喂回模型）。
                context.Terminate = true;
                return null;
            }

            // 参数结构校验：按工具自己声明的形状，在执行体之前挡下缺必填 / 类型不符的调用。
            // 放在审批之前 —— 畸形参数不必去打扰审批者；挡下后把拒绝码作为结果回填给模型，
            // 让模型自己改参数或换路，与「被拒」「工具失败」在轨迹里分得开。
            var validationError = ValidateArguments(context.Function, context.Arguments);
            if (validationError is not null)
            {
                var payload = ValidationPayload(context.Function.Name, validationError);
                run.CompleteCall(index, Truncate(payload),
                    error: ToolValidationCodes.ArgumentValidationFailed, fullResult: payload,
                    truncated: IsTruncated(payload));
                return payload;
            }

            // 第二维（审批）：在白名单「能不能用」之外，再决定「这次调用要不要先问人」。
            // 顺序放在守卫之后：守卫判的是「整轮要不要停」（循环 / 预算），是更上层的止损，
            // 已经决定要停的调用不必再走审批。
            var denial = await InspectApprovalAsync(limits, context.Function.Name, arguments, token);
            if (denial is not null)
            {
                // 拒绝：工具绝不执行，把「被拒」当作这次调用的结果回填给模型 ——
                // 模型据此换路或收口，而不是反复重试同一个被拒的调用。
                // 轨迹里 result 是结构化拒绝载荷、error 是归类码，回放时「被拒」与「工具失败」分得开。
                var payload = DenialPayload(context.Function.Name, denial);
                run.CompleteCall(index, Truncate(payload), error: denial, fullResult: payload,
                    truncated: IsTruncated(payload));
                return payload;
            }

            try
            {
                var result = await context.Function.InvokeAsync(context.Arguments, token);
                var text = result?.ToString();
                // 轨迹存截断版（省账本），事件带完整版（来源面板要用）；
                // 截断标志一起记下——否则回放分不清「只看到前 N 字」与「本来就短」。
                run.CompleteCall(index, Truncate(text), fullResult: text, truncated: IsTruncated(text));

                // 结果否决：先落轨迹、再判——拒答时那份命中仍然是证据，事后要能查"它看到了什么才拒的"。
                // 收口方式与守卫完全一致（Terminate 让这一轮不再回问模型），区别只在判定时机。
                var veto = limits.Veto?.Inspect(context.Function.Name, text);
                if (veto is not null)
                {
                    run.StopAt(veto);
                    context.Terminate = true;
                }

                // 进模型的结果与轨迹同源，按同一上界截断；事件仍带完整版（来源面板用）。
                // 只截轨迹会把全文留在模型上下文里，上界就白设了。
                return Truncate(text);
            }
            catch (Exception ex)
            {
                // 只记录、不改语义：异常原样抛回 MEA（由它决定转成给模型的错误结果还是向外传播取消）。
                // 记录必须在这一层做 —— 异常一旦进了 MEA，就再也回不到这里了。
                run.MarkToolFailure(ex);
                var error = $"{ex.GetType().Name}: {ex.Message}";
                run.CompleteCall(index, result: null, error: Truncate(error), truncated: IsTruncated(error));
                throw;
            }
        };

        return run;
    }

    /// <summary>
    /// 审批闸门：返回 <c>null</c> = 放行执行；返回归类码 = 拒绝（工具不得执行）。
    /// </summary>
    /// <remarks>
    /// <c>Auto</c> 不触碰审批者（不打扰、不引入通道故障面）；<c>Deny</c> 直接拒；
    /// <c>Ask</c> 必须拿到明确批准，其余一切情况（无审批者 / 超时 / 通道故障）一律按拒绝处理 ——
    /// 安全闸坏了必须往「不放行」倒，绝不能因为「没人回答」就当成同意。
    /// </remarks>
    private async Task<string?> InspectApprovalAsync(
        ToolExecutionLimits limits, string toolName, string? arguments, CancellationToken token)
    {
        var mode = _approval.Decision(toolName);

        if (mode == ToolApprovalMode.Auto)
            return null;

        if (mode == ToolApprovalMode.Deny)
            return ToolApprovalCodes.PolicyDenied;

        // Ask：无人可问 = 不放行。
        if (limits.Approver is null)
            return ToolApprovalCodes.Unavailable;

        var timeout = _options.ApprovalTimeoutSeconds <= 0
            ? Timeout.InfiniteTimeSpan
            : TimeSpan.FromSeconds(_options.ApprovalTimeoutSeconds);

        try
        {
            var approved = await limits.Approver
                .RequestAsync(new ToolApprovalRequest(toolName, arguments), token)
                .WaitAsync(timeout, token);
            return approved ? null : ToolApprovalCodes.UserDenied;
        }
        catch (TimeoutException)
        {
            // 超时即拒绝：审批是安全闸，等不到答复不等于默认同意。
            return ToolApprovalCodes.Unavailable;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 调用方取消是取消本身，不是审批结论 —— 原样抛，由上层按取消归类。
            throw;
        }
        catch (Exception)
        {
            // 审批通道自身故障同样按拒绝处理（fail-closed）。
            return ToolApprovalCodes.Unavailable;
        }
    }

    /// <summary>拒绝载荷：结构化的「被拒」结果，回填给模型也进轨迹（截断后）。</summary>
    private static string DenialPayload(string toolName, string code)
        => JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["denied"] = "true",
            ["tool"] = toolName,
            ["reason"] = code
        });

    /// <summary>
    /// 执行前按 <c>AIFunction.JsonSchema</c> 校验参数，只判 <c>required</c> 与 <c>type</c> 两个字段。
    /// 这不是一套 JSON Schema 引擎 —— enum / pattern / 嵌套 / 组合类型仍交给 MEA 的参数绑定，
    /// 绑定失败按工具异常归类；这里只把最常见的畸形参数在调用前挡下并给出可归因拒绝码。
    /// </summary>
    /// <returns>null = 结构可放行；非 null = 拒绝原因。</returns>
    private static string? ValidateArguments(AIFunction function, AIFunctionArguments arguments)
    {
        var schema = function.JsonSchema;
        if (schema.ValueKind != JsonValueKind.Object ||
            !schema.TryGetProperty("properties", out var properties) ||
            properties.ValueKind != JsonValueKind.Object)
            return null; // 没有可判的结构，交给框架绑定

        if (schema.TryGetProperty("required", out var required) &&
            required.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in required.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    continue;
                var name = item.GetString()!;
                if (!arguments.ContainsKey(name))
                    return $"缺少必填参数 {name}";
            }
        }

        foreach (var property in properties.EnumerateObject())
        {
            // 无 type / 联合类型（type 为数组）：不擅自判，交给绑定。
            if (!property.Value.TryGetProperty("type", out var typeDecl) ||
                typeDecl.ValueKind != JsonValueKind.String)
                continue;

            if (!arguments.TryGetValue(property.Name, out var value))
                continue; // 非必填且未提供

            if (!MatchesDeclaredType(typeDecl.GetString(), value))
                return $"参数 {property.Name} 应为 {typeDecl.GetString()}，实际为 {Describe(value)}";
        }

        return null;
    }

    private static bool MatchesDeclaredType(string? type, object? value)
    {
        if (value is JsonElement element)
        {
            return type switch
            {
                "string" => element.ValueKind == JsonValueKind.String,
                "integer" => element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out _),
                "number" => element.ValueKind == JsonValueKind.Number,
                "boolean" => element.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "array" => element.ValueKind == JsonValueKind.Array,
                "object" => element.ValueKind == JsonValueKind.Object,
                "null" => element.ValueKind == JsonValueKind.Null,
                _ => true
            };
        }

        if (value is null)
            return type is "null";

        return type switch
        {
            "string" => value is string,
            "integer" => value is byte or sbyte or short or ushort or int or uint or long or ulong,
            "number" => value is byte or sbyte or short or ushort or int or uint or long or ulong
                or float or double or decimal,
            "boolean" => value is bool,
            "array" => value is System.Collections.IEnumerable && value is not string,
            "object" => value is System.Collections.IDictionary,
            "null" => false,
            _ => true
        };
    }

    private static string Describe(object? value)
        => value switch
        {
            null => "null",
            JsonElement element => element.ValueKind.ToString(),
            _ => value.GetType().Name
        };

    private static string ValidationPayload(string toolName, string reason)
        => JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["invalid_arguments"] = "true",
            ["tool"] = toolName,
            ["reason"] = ToolValidationCodes.ArgumentValidationFailed,
            ["detail"] = reason
        });

    /// <summary>序列化工具参数，并按参数名排序 —— 键序稳定，重复调用的指纹才可比。</summary>
    private static string Serialize(AIFunctionArguments arguments)
        => JsonSerializer.Serialize(arguments
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => ArgValue(kv.Value)));

    /// <summary>轨迹参数值：JsonElement 按其 JSON 值写入，标量保持 ToString()（字符串不带引号）。</summary>
    private static object? ArgValue(object? value) => value switch
    {
        JsonElement element => element.Clone(),
        _ => value?.ToString()
    };

    /// <summary>该文本进轨迹前会被截断吗？置位与截断共用同一个上界，避免两处阈值漂移。</summary>
    private bool IsTruncated(string? value)
        => value is not null && value.Length > _options.MaxResultChars;

    private string? Truncate(string? value)
        => value is null || value.Length <= _options.MaxResultChars
            ? value
            : value[.._options.MaxResultChars];
}
