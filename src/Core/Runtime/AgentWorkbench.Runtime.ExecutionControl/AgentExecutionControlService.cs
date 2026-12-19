using Microsoft.Extensions.Options;

namespace AgentWorkbench.Runtime.ExecutionControl;

/// <inheritdoc />
/// <remarks>
/// 无状态的策略提供者：单例注册，持有构造时读到的配置快照（<see cref="IOptions{TOptions}"/>，不热更新）。
/// 除日志外不保存任何运行期状态——每轮 run 的状态都在 <see cref="CreateGuard"/> 新建的守卫里，
/// 所以这个对象本身可以被所有并发 run 共用。
/// </remarks>
public sealed class AgentExecutionControlService : IAgentExecutionControl
{
    private readonly AgentExecutionControlOptions _options;
    private readonly ILogger<AgentExecutionControlService> _logger;

    public AgentExecutionControlService(IOptions<AgentExecutionControlOptions> options, ILogger<AgentExecutionControlService> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    /// <inheritdoc />
    public int MaxIterations => _options.MaxIterations;

    /// <inheritdoc />
    public int TimeoutSeconds => _options.TimeoutSeconds;

    /// <inheritdoc />
    public IAgentRunGuard CreateGuard(IAgentUsageSource? usage = null) => new AgentRunGuard(_options, usage);

    /// <inheritdoc />
    public async Task<T> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        // 用联动令牌把「调用方取消」与「墙钟到点」合到一根令牌传给动作：
        // 动作只要正常响应取消，到点就会被真正取消掉，而不是外层提前返回、里面还在继续跑。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));

        try
        {
            return await action(timeout.Token);
        }
        // 只有「不是调用方取消」的取消才算墙钟超时：调用方令牌已置位时原样冒泡（归类为 cancelled）。
        // 动作自身抛出的其它异常不在这里拦，一律穿透，避免把真故障伪装成「跑太久」。
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Agent run 超时：{TimeoutSeconds}s（MaxIterations={MaxIterations}）",
                _options.TimeoutSeconds, _options.MaxIterations);
            throw new AgentRunTimeoutException(_options.TimeoutSeconds);
        }
    }
}
