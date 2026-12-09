namespace AgentWorkbench.Webapi.Action;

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
                ValidateRecall(spec, set.Name);
                ValidateBeforeImage(spec, set.Name, specs);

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

    /// <summary>
    /// 装配期校验可回收性声明。与动作键冲突同一处、同一性质：<b>宁可起不来</b>。
    ///
    /// <para>
    /// 为什么必须在这里拦，而不是运行时遇到再说：<see cref="ActionSpec.RecallMode"/> 是字符串
    /// （沿用本工程 RiskLevels / ActionStatuses 的写法）。字符串的第一个代价就是拼错不报错——
    /// <c>manual-only</c>、<c>Manual</c>、<c>manualonly</c> 都会让「能不能自动收回」静默失效，
    /// 而失效的方向是「不拦」，比报错危险。第二条是自相矛盾：声明可自动收回、动作却无副作用。
    /// </para>
    /// </summary>
    private static void ValidateRecall(ActionSpec spec, string setName)
    {
        if (!RecallModes.IsKnown(spec.RecallMode))
        {
            throw new InvalidOperationException(
                $"可回收性声明取值未知：'{spec.ActionKey}'（域 '{setName}'）的 RecallMode='{spec.RecallMode}'，" +
                $"合法取值只有 {string.Join(" / ", RecallModes.All)}。" +
                "未知取值会让「这个动作能不能收回」静默失效，而失效方向是不拦，所以这里直接判死。");
        }

        if (string.Equals(spec.RecallMode, RecallModes.Automatic, StringComparison.Ordinal) && !spec.SideEffecting)
        {
            throw new InvalidOperationException(
                $"可回收性声明与副作用矛盾：'{spec.ActionKey}'（域 '{setName}'）声明 RecallMode=automatic，" +
                "但 SideEffecting=false——没有副作用的动作没有任何东西需要收回。" +
                "这不是风格问题：它会让「可自动收回」这个承诺出现在一份根本没有副作用的能力目录里。");
        }
    }

    /// <summary>
    /// 装配期校验前像声明（正本 §4.3）。三条都是 fail-closed，理由与上一条同源：
    /// 声明写错的方向是「静默不读前像」，而没人会察觉——只有事后想查「改之前是什么」时才发现。
    ///
    /// <para>
    /// <b>这条门禁的射程是「声明了可收回的动作」，不是所有写动作。</b>
    /// <see cref="ActionSpec.RecallMode"/> 默认 <see cref="RecallModes.Unspecified"/>，
    /// 域不表态就绕过去了——这是已知的缺口，不是特性：强行要求全部写动作，
    /// 就要给假件与实验域也造前像，那是为完整性发工资。
    /// </para>
    /// </summary>
    private static void ValidateBeforeImage(ActionSpec spec, string setName, IReadOnlyList<ActionSpec> specs)
    {
        var readKey = spec.BeforeImageQueryKey is { Length: > 0 } key ? key : null;

        if (readKey is not null && spec.BeforeImageAbsent)
        {
            throw new InvalidOperationException(
                $"前像声明自相矛盾：'{spec.ActionKey}'（域 '{setName}'）同时声明了 " +
                $"BeforeImageQueryKey='{readKey}' 与 BeforeImageAbsent=true。" +
                "「读对方当前状态」与「对方还没有这个对象」是两件事，只能取其一。");
        }

        var recallable = spec.SideEffecting &&
            (string.Equals(spec.RecallMode, RecallModes.Automatic, StringComparison.Ordinal) ||
             string.Equals(spec.RecallMode, RecallModes.ManualOnly, StringComparison.Ordinal));

        if (recallable && readKey is null && !spec.BeforeImageAbsent)
        {
            throw new InvalidOperationException(
                $"可收回却没有前像：'{spec.ActionKey}'（域 '{setName}'）声明 RecallMode='{spec.RecallMode}'，" +
                "但既没有 BeforeImageQueryKey 也没有 BeforeImageAbsent。" +
                "收回的前提是知道「改之前是什么」——不能回答这一句的写动作，不该声称能收回。" +
                "新建类动作请显式声明 BeforeImageAbsent=true（「之前不存在」也是一个已知事实）。");
        }

        if (readKey is null)
            return;

        var declared = specs.FirstOrDefault(s => string.Equals(s.ActionKey, readKey, StringComparison.Ordinal));
        if (declared is null || declared.SideEffecting ||
            !string.Equals(declared.Primitive, ActionPrimitives.Query, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"前像读口不可用：'{spec.ActionKey}'（域 '{setName}'）的 BeforeImageQueryKey='{readKey}'" +
                (declared is null ? " 在本域动作目录里不存在。" : " 不是只读的 Query 动作。") +
                "前像必须由本域自己的只读动作读取，否则读到的是另一个对象的旧样子，而它会被当成「改之前」。");
        }
    }
}
