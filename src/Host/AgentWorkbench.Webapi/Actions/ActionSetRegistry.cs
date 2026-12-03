namespace AgentWorkbench.Webapi.Actions;

using AgentWorkbench.Ports;

/// <summary>
/// 装配期建表：<c>actionKey → 动作域</c>。运行时纯查表，不做任何推断。
///
/// 为什么归属必须来自各域自己声明的 <see cref="IActionSet.Specs"/>，而不是配置表或名字前缀：
/// 前缀映射（<c>"erp." → ErpActionSet</c>）会把「域按前缀命名」这个假设写进底座，
/// 换一家动作名不带前缀的系统就得改配置——而配置属于底座，AC-01（换体系底座 diff 为空）立刻失效。
/// 更直接的是，AC-02 原文禁止「通过配置、条件分支或隐式映射把某一家系统的语义藏在底座中」，
/// 前缀表三条全占。让域自己举手，是唯一不引入命名假设的做法。
///
/// 三条启动期规矩（都是 fail-closed，宁可起不来也不要静默降级）：
/// 1. 两个域声明同一个动作键 → 直接失败。若让后者覆盖，实际生效的域取决于装配顺序，
///    那是隐式的，排错时完全看不出来。
/// 2. 动作键冲突信息里必须点名两个域名，否则没人知道该删哪一个。
/// 3. 未知动作键在运行时返回 <c>null</c>，由调用方拒绝；本类不提供「默认域」。
/// </summary>
public sealed class ActionSetRegistry : IActionSetResolver
{
    private readonly Dictionary<string, IActionSet> _byActionKey;

    public ActionSetRegistry(IReadOnlyList<IActionSet> sets)
    {
        Sets = sets;
        _byActionKey = new Dictionary<string, IActionSet>(StringComparer.Ordinal);

        foreach (var set in sets)
        {
            // ListAsync 在现有实现里都是内存集合，启动期同步取值不引入 I/O 等待。
            var specs = set.Specs.ListAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
            foreach (var spec in specs)
            {
                if (_byActionKey.TryGetValue(spec.ActionKey, out var owner))
                {
                    throw new InvalidOperationException(
                        $"动作键冲突：'{spec.ActionKey}' 同时声明于 '{owner.Name}' 与 '{set.Name}'。" +
                        "归属必须唯一——若按装配顺序覆盖，实际生效的域将是隐式的，" +
                        "既无法从配置看出，也无法从日志看出。请改掉其中一方的动作名。");
                }

                _byActionKey[spec.ActionKey] = set;
            }
        }
    }

    public IReadOnlyList<IActionSet> Sets { get; }

    public IActionSet? Resolve(string actionKey)
        => _byActionKey.TryGetValue(actionKey, out var set) ? set : null;

    /// <summary>诊断用：本次装配每个域贡献了多少动作键。</summary>
    public IReadOnlyDictionary<string, int> CountsBySet()
        => _byActionKey.Values
            .GroupBy(s => s.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
}
