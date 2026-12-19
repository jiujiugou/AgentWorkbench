namespace AgentWorkbench.Runtime.ExecutionControl;

/// <summary>
/// 执行控制守卫（一次 run 一个实例，状态随 run 增长）：管住「卡在同一个调用上」与「钱」。
/// </summary>
/// <remarks>
/// <para>
/// 由编排层在准备阶段经 <see cref="IAgentExecutionControl.CreateGuard"/> 新建，之后工具执行管道在
/// 每次工具调用真正执行前问 <see cref="InspectToolCall"/>，整轮正常收尾时再问一次
/// <see cref="InspectCompletion"/>。判定只返回 <see cref="AgentRunStop"/>，<b>不抛异常</b>——
/// 环内抛异常会被框架当成「工具失败」回填给模型，模型可能换个写法再试，反而多烧一轮。
/// </para>
/// <para>
/// 守卫只持有本次 run 的状态：用量起点（构造时取的基线）、上次调用指纹与连续次数、见过的最大轮次。
/// 字段不加锁：工具环按串行方式调用（装配层固定不并发调工具），同一 run 内不会有两个回调同时进来；
/// 若哪天允许并发调用工具，这里必须重新审。
/// </para>
/// <list type="bullet">
/// <item>重复调用：连续出现「同工具 + 同参数」达到 <see cref="AgentExecutionControlOptions.MaxRepeatedToolCalls"/> 次即终止。</item>
/// <item>token 预算：把用量来源的读数减去本 run 起点快照，超过 <see cref="AgentExecutionControlOptions.MaxTokensPerRun"/> 即终止。</item>
/// </list>
/// 收尾分类放在 <see cref="InspectCompletion"/>：框架跑满 <c>MaximumIterationsPerRequest</c> 后不会报错，
/// 而是清空工具、逼模型用文本收口再正常返回；若最后一次工具调用的轮次已经顶到预算，
/// 说明这轮是「被截断」而不是「答完了」。
/// </remarks>
public sealed class AgentRunGuard : IAgentRunGuard
{
    private readonly AgentExecutionControlOptions _options;
    private readonly IAgentUsageSource? _usage;

    // 构造时（run 开始前）取一次读数作为起点；之后每次判定都用「当前读数 − 本基线」得本次 run 的增量。
    private readonly AgentUsage _baseline;

    // 上一次工具调用的指纹（工具名 + 参数文本）；null 表示还没调用过。
    private string? _lastSignature;

    // 与 _lastSignature 连续相同的次数；指纹一变就重置为 1（不是 0）。
    private int _repeats;

    // 见过的最大工具轮次（0 起）；-1 表示本次 run 还没发生过工具调用。
    private int _lastIteration = -1;

    /// <param name="options">执行控制策略（预算与阈值）；直接引用配置快照，不在守卫内复制。</param>
    /// <param name="usage">
    /// 本次 run 的用量来源；为 <c>null</c> 时不判 token 预算。
    /// 构造时立即取一次基线快照并保存，作为「本次 run 已用 0」的参照——
    /// 所以必须在本次 run 发起任何模型调用之前构造（生产路径正是准备阶段新建）。
    /// </param>
    public AgentRunGuard(AgentExecutionControlOptions options, IAgentUsageSource? usage = null)
    {
        _options = options;
        _usage = usage;
        _baseline = usage?.GetUsage() ?? default;
    }

    /// <inheritdoc />
    public AgentRunStop? InspectToolCall(ToolCallObservation call)
    {
        // 先记下轮次：哪怕这次判定马上要停，也要让随后 InspectCompletion / 日志知道「是跑到第几轮才停的」。
        if (call.Iteration > _lastIteration)
            _lastIteration = call.Iteration;

        // 优先级固定：重复调用在前、预算在后（同一时刻两者都命中时，停因报循环而不是预算）。
        // 顺序由判据锁住，不是随手排列——它决定模型卡住时归因是 loop_detected 还是 budget_exceeded。
        return DetectLoop(call) ?? DetectBudgetOverage();
    }

    /// <inheritdoc />
    public AgentRunStop? InspectCompletion()
    {
        // 一次工具调用都没发生：模型直接答完，谈不上「跑满」。
        if (_lastIteration < 0 || _options.MaxIterations <= 0)
            return null;

        // 工具轮次 0 起：最后一个允许的轮次是 MaxIterations - 1。模型在这一轮还要调工具，
        // 说明它想要更多轮，而框架下一轮已清空工具、只能收口 —— 这就是「预算跑满」。
        if (_lastIteration < _options.MaxIterations - 1)
            return null;

        return new AgentRunStop(AgentRunStatus.IterationLimit, AgentRunCode.IterationLimit,
            $"已跑满迭代预算（{_options.MaxIterations} 轮工具调用），模型被强制收口",
            // 结构化依据：观测值是实际跑到的轮数（轮次 + 1），上限是配置的 MaxIterations。
            new RunStopDetail("iteration_budget", _lastIteration + 1, _options.MaxIterations));
    }

    private AgentRunStop? DetectLoop(ToolCallObservation call)
    {
        // 0 = 关闭检测，不累计也不报循环。
        if (_options.MaxRepeatedToolCalls <= 0)
            return null;

        // 指纹 = 工具名 + 参数文本（参数文本键序稳定，见 ToolExecutionPipeline）。
        // 参数也进指纹：同一工具换了参数说明模型在推进任务，不算卡住。
        // 分隔符用 \u0000：工具名与参数文本里都不会出现空字符，避免拼接歧义。
        var signature = $"{call.Name}\u0000{call.Arguments}";
        if (string.Equals(signature, _lastSignature, StringComparison.Ordinal))
            _repeats++;
        else
        {
            // 换了指纹就重新从 1 开始数（本次调用是「新序列的第 1 次」），不会累计历史重复。
            _lastSignature = signature;
            _repeats = 1;
        }

        // 达到阈值的那一次就返回 stop：调用方据此不执行这次工具，所以实际执行次数是上限 - 1。
        if (_repeats < _options.MaxRepeatedToolCalls)
            return null;

        return new AgentRunStop(AgentRunStatus.LoopDetected, AgentRunCode.LoopDetected,
            $"模型连续 {_repeats} 次以相同参数重复调用工具 {call.Name}，判定为循环，已终止",
            new RunStopDetail("repeated_tool_calls", _repeats, _options.MaxRepeatedToolCalls, call.Name));
    }

    private AgentRunStop? DetectBudgetOverage()
    {
        // 两个关闭条件：预算配成 0，或调用方没给用量来源（不猜用量、也不退化成进程累计值）。
        if (_options.MaxTokensPerRun <= 0 || _usage is null)
            return null;

        // 按本 run 增量算：当前读数 − 构造时基线；AgentUsage.Tokens = 输入 + 输出。
        var used = _usage.GetUsage().Tokens - _baseline.Tokens;

        // 正好等于上限不算超支（预算就是「最多用这么多」）；只有严格大于才停。
        if (used <= _options.MaxTokensPerRun)
            return null;

        return new AgentRunStop(AgentRunStatus.BudgetExceeded, AgentRunCode.BudgetExceeded,
            $"token 预算耗尽（已用 {used}，上限 {_options.MaxTokensPerRun}），已终止",
            new RunStopDetail("token_budget", used, _options.MaxTokensPerRun));
    }
}
