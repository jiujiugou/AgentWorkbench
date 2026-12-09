namespace AgentWorkbench.Ports;

/// <summary>
/// 按动作键取动作域。这是「域从哪来」的唯一注入口。
///
/// 为什么必须存在：五道闸（Schema / 权限 / 业务规则 / 制度依据 / 审计）与执行体、查证规格必须
/// <b>同属一个域</b>——ERP 的参数校验配 Gitea 的业务规则，判出来的结论没有意义。
/// 所以一个动作进来时只解析一次，之后整条链都用同一个实例。
///
/// 实现约束（AC-02）：归属只能来自各域自己声明的 <see cref="IActionSet.Specs"/>。
/// 不得按名字前缀、配置表或任何隐式规则推断——那等于把某一家系统的命名习惯写进底座。
/// </summary>
public interface IActionSetResolver
{
    /// <summary>本次装配的全部动作域。审批页、能力清单汇总用；判定路径不读它。</summary>
    IReadOnlyList<IActionSet> Sets { get; }

    /// <summary>
    /// 该动作键的归属域。返回 <c>null</c> 表示没有任何域声明过它——调用方必须拒绝，
    /// 不得猜一个默认域继续执行。
    /// </summary>
    IActionSet? Resolve(string actionKey);
}
