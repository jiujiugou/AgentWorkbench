using Microsoft.Extensions.Configuration;

namespace AgentWorkbench.Runtime.ExecutionControl;

/// <summary>执行控制模块：迭代预算与 run 级超时策略。</summary>
/// <remarks>
/// 只注册强类型配置和策略服务（单例）；每轮 run 的守卫由 <see cref="IAgentExecutionControl.CreateGuard"/> 现造，
/// 不进容器。本模块不注册后台任务，也不提供循环实现。
/// </remarks>
public static class AgentExecutionControlServiceCollectionExtensions
{
    /// <summary>注册 <see cref="IAgentExecutionControl"/>，并绑定 <c>Harness:ExecutionControl</c> 配置节。</summary>
    public static IServiceCollection AddNitroExecutionControl(
        this IServiceCollection services, IConfiguration configuration)
    {
        // 绑定强类型选项：配置节缺项时保留类里的代码默认值（迭代 6 / 超时 30s / 重复阈值 3 / token 不限制）。
        services.AddOptions<AgentExecutionControlOptions>()
            .Bind(configuration.GetSection(AgentExecutionControlOptions.SectionName));
        // 单例：服务本身只持策略快照与日志，没有跨 run 状态；每次 run 的守卫由它新建。
        services.AddSingleton<IAgentExecutionControl, AgentExecutionControlService>();
        return services;
    }
}
