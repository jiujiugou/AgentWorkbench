namespace AgentWorkbench.Runtime.ExecutionControl;

/// <summary>
/// 执行控制：为一次 Agent 运行定义「最多跑几轮、最多跑多久」，并把提前中止的条件（循环 / token 预算）
/// 做成每轮 run 一个的守卫，交给工具环在每次工具调用前询问。
/// </summary>
/// <remarks>
/// <para>
/// 本模块只判「该不该停、停了算什么」，不执行循环也不执行工具：
/// 循环本体是 Microsoft.Extensions.AI 的 <c>FunctionInvokingChatClient</c>（由工具执行管道装配），
/// 判定点嵌在工具执行管道里（调用前问 <see cref="IAgentRunGuard.InspectToolCall"/>，收尾问
/// <see cref="IAgentRunGuard.InspectCompletion"/>），最终终态与归类码由编排层写进结果。
/// </para>
/// <para>
/// 四道阈值各自挡住不同的失败方式：迭代上限挡「绕不出工具环」，run 级墙钟挡「一次 run 太久」，
/// 连续重复检测挡「模型卡在同一次调用上」，token 预算挡「墙钟没到但钱已烧光」。
/// </para>
/// <para>
/// 墙钟由 <see cref="ExecuteAsync{T}"/> 实现：超时令牌链进正在执行的动作（真取消），
/// 到点后抛 <see cref="AgentRunTimeoutException"/>；调用方自己的取消原样冒泡，不归入超时。
/// </para>
/// </remarks>
public interface IAgentExecutionControl
{
    /// <summary>
    /// 工具环允许的迭代上限（0 = 不设限）；它是本模块与循环装配之间唯一的迭代预算来源。
    /// </summary>
    int MaxIterations { get; }

    /// <summary>单次 run 的总墙钟超时（秒），由 <see cref="ExecuteAsync{T}"/> 使用。</summary>
    int TimeoutSeconds { get; }

    /// <summary>
    /// 为一次 run 新建执行控制守卫（重复调用检测 / token 预算），交给工具执行环在环内调用。
    /// </summary>
    /// <param name="usage">
    /// 本次 run 的用量读数来源；为 <c>null</c>（或配置的 token 预算为 0）时不判 token 预算。
    /// 编排层传入的是按 run 计数的装饰客户端读数，不能传进程累计值（别的 run 的消耗会混进来）。
    /// </param>
    /// <remarks>
    /// 每次调用必须返回新实例：守卫内部记录「本 run 的用量起点、上次调用指纹、已到轮次」，
    /// 跨 run 复用会让两个会话的判定互相污染。
    /// </remarks>
    IAgentRunGuard CreateGuard(IAgentUsageSource? usage = null);

    /// <summary>
    /// 在 run 级墙钟约束下执行 <paramref name="action"/>，并把本次 run 的超时令牌传给它。
    /// </summary>
    /// <param name="action">实际执行整轮 run 的动作；只应使用传入的令牌响应用时取消。</param>
    /// <param name="cancellationToken">调用方的取消令牌（用户停止 / 连接断开）。</param>
    /// <returns>动作正常完成时的返回值，原样返回。</returns>
    /// <exception cref="AgentRunTimeoutException">墙钟超时导致令牌取消。</exception>
    /// <exception cref="OperationCanceledException">调用方主动取消；原样冒泡，不转换成超时。</exception>
    /// <remarks>
    /// 只把「不是调用方引起的取消」翻译成 <see cref="AgentRunTimeoutException"/>；
    /// 动作自己抛出的其它异常一律原样穿透（不能被伪装成超时，否则真故障会被误读成「跑太久」）。
    /// </remarks>
    Task<T> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// run 级超时（区别于模型请求自身的超时）：调用方可以按它区分「整轮跑太久」还是「单次请求太久」。
/// </summary>
/// <remarks>
/// 继承 <see cref="TimeoutException"/>，所以只 <c>catch (TimeoutException)</c> 的调用方仍能兜住；
/// 编排层要在 catch 链里把它排在通用 <see cref="TimeoutException"/> 之前，
/// 否则归类码会从 <c>run_timeout</c> 退化成 <c>model_timeout</c>。
/// </remarks>
public sealed class AgentRunTimeoutException(int timeoutSeconds)
    : TimeoutException($"Harness 运行超时（{timeoutSeconds}s）")
{
    /// <summary>触发本次超时的墙钟秒数（配置里的值），供日志与结果说明引用。</summary>
    public int TimeoutSeconds { get; } = timeoutSeconds;
}
