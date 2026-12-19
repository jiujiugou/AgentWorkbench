namespace AgentWorkbench.Runtime.ExecutionControl;

/// <summary>
/// 执行控制配置（配置节 <c>Harness:ExecutionControl</c>）：整个任务的迭代预算与总耗时上限。
/// </summary>
/// <remarks>
/// 四个阈值：<see cref="MaxIterations"/>、<see cref="TimeoutSeconds"/>、
/// <see cref="MaxRepeatedToolCalls"/>、<see cref="MaxTokensPerRun"/>。
/// 可关闭的阈值一律用 <c>0</c> 表示「关闭 / 不限制」，不是「立刻停」——
/// 各判定处都有 <c>&lt;= 0</c> 的早退，不会被这个值误触发。
/// 循环环上另外四项装配决定（并发调用 / 未知工具终止等）不在这里，由 <c>Runtime.Harness/LoopAssembly</c> 固定给出。
/// </remarks>
public sealed class AgentExecutionControlOptions
{
    /// <summary>配置节名：<c>Harness:ExecutionControl</c>。</summary>
    public const string SectionName = "Harness:ExecutionControl";

    /// <summary>单次 run 的最多工具迭代轮次（即工具环的迭代上限）。<c>0</c> = 不设限。</summary>
    /// <remarks>
    /// 工具调用的迭代号从 0 开始，所以允许的最后一轮是 <c>MaxIterations - 1</c>；
    /// 工具环上限与收尾分类（<see cref="AgentRunGuard.InspectCompletion"/>）都读这一个值，不各存一份。
    /// </remarks>
    public int MaxIterations { get; set; } = 6;

    /// <summary>单次 run 的总墙钟超时（秒），由执行控制的超时包装器施加。</summary>
    /// <remarks>到点真取消正在执行的动作；与调用方主动取消分开归类（run 超时 vs 用户停止）。</remarks>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// 连续重复调用「同一工具、同一参数」的次数上限；达到即判定「卡在同一个调用上」并终止。
    /// <c>0</c> = 关闭检测。
    /// </summary>
    /// <remarks>
    /// 默认 3：同样的调用连着来三次，几乎只可能是循环，而不是模型在有序地推进任务。
    /// 只统计「连续」重复——中间夹了别的调用就重新计数，避免误伤正常的多轮调用。
    /// 指纹由工具名 + 按键排序稳定输出的参数文本组成；同工具换了参数不算重复。
    /// </remarks>
    public int MaxRepeatedToolCalls { get; set; } = 3;

    /// <summary>单次 run 的 token 预算（输入 + 输出）；超出即终止。<c>0</c> = 不限制。</summary>
    /// <remarks>
    /// 墙钟超时管不住「钱」：一次 run 可以在超时窗口内把 token 烧光。默认不限制，
    /// 需要限额的宿主自己在 <c>Harness:ExecutionControl:MaxTokensPerRun</c> 里给数字。
    /// 判定按「本次 run 起点快照」的增量算（<see cref="AgentRunGuard"/> 构造时取基线），不是进程累计总量；
    /// 正好等于上限不算超支。
    /// </remarks>
    public int MaxTokensPerRun { get; set; }
}
