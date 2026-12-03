namespace AgentWorkbench.Ports;

/// <summary>
/// 只有一个域时的解析器：所有动作键都归它。
///
/// 存在的理由不只是「兼容旧构造」——单域是<b>语义上真实</b>的部署形态
/// （一个进程只接一套业务体系），此时「解析」退化为恒等，没有判断可做。
/// 但它仍然保留「未知键由该域自己的 spec 查表拒绝」的原行为，不在这里提前放行。
///
/// 放在 Ports 而不是动作闸项目里：工具层（能力清单汇总）与动作闸（判定路径）
/// 都要用它，而工具层不引用动作闸项目。
/// </summary>
public sealed class SingleActionSetResolver(IActionSet actionSet) : IActionSetResolver
{
    public IReadOnlyList<IActionSet> Sets { get; } = [actionSet];

    /// <summary>单域不判断归属：交给该域自己的 spec 查表去拒（保持既有拒绝码 spec_not_found）。</summary>
    public IActionSet? Resolve(string actionKey) => actionSet;
}
