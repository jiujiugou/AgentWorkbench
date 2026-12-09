namespace AgentWorkbench.ApplicationTests.ActionGateway;

using AgentWorkbench.Ports;
using AgentWorkbench.Webapi.Action;
using Xunit;

/// <summary>
/// 可回收性声明（<see cref="ActionSpec.RecallMode"/>）的装配期判据。
///
/// <para>
/// 命题：<b>「这个动作能不能收回」不能靠一个字符串默认成立。</b>
/// 它是托管出口决定给不给「已收回」的依据，所以拼错、或声明与副作用自相矛盾，
/// 都必须在装配期判死——运行时遇到就晚了，而失效的方向恰好是「不拦」。
/// </para>
/// <para>
/// 负控（改哪里会红）：
/// <list type="bullet">
/// <item>把 <c>ValidateRecall</c> 的未知取值检查删掉 → 第一条红。</item>
/// <item>把 <c>automatic + SideEffecting=false</c> 的检查删掉 → 第二条红。</item>
/// <item>把 <see cref="ActionSpec.RecallMode"/> 的默认值改成 <c>automatic</c> → 第三条红：
///       「没表态」会悄悄变成「承诺能自动收回」。</item>
/// </list>
/// </para>
/// </summary>
public sealed class RecallModeAssemblyTests
{
    private static ActionSpec Spec(
        string key = "demo.submit",
        bool sideEffecting = true,
        string? recallMode = null,
        string primitive = ActionPrimitives.Submit,
        string? beforeImageQueryKey = null,
        bool beforeImageAbsent = false)
    {
        return new ActionSpec(key, "demo.schema", sideEffecting, primitive)
        {
            DisplayName = "演示动作",
            Description = "仅用于装配期校验的规格。",
            RiskLevel = RiskLevels.Low,
            RequiresApproval = false,
            Version = "1",
            InputSchemaJson = "{}",
            RecallMode = recallMode ?? RecallModes.Unspecified,
            BeforeImageQueryKey = beforeImageQueryKey,
            BeforeImageAbsent = beforeImageAbsent,
        };
    }

    [Fact]
    public void 回收声明拼错时装配失败_并点名动作与域与合法取值()
    {
        var domain = new FixedSet("DemoSet", Spec(recallMode: "manual-only"));

        var ex = Assert.Throws<InvalidOperationException>(() => new ActionSetRegistry([domain]));

        Assert.Contains("demo.submit", ex.Message, StringComparison.Ordinal);
        Assert.Contains("DemoSet", ex.Message, StringComparison.Ordinal);
        Assert.Contains(RecallModes.Unavailable, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 声明可自动收回但动作没有副作用时装配失败()
    {
        var domain = new FixedSet("DemoSet", Spec(sideEffecting: false, recallMode: RecallModes.Automatic));

        var ex = Assert.Throws<InvalidOperationException>(() => new ActionSetRegistry([domain]));

        Assert.Contains("demo.submit", ex.Message, StringComparison.Ordinal);
        Assert.Contains("automatic", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 没声明回收方式时按未声明处理_不得悄悄等于可自动收回()
    {
        var domain = new FixedSet("DemoSet", Spec());

        var registry = new ActionSetRegistry([domain]);
        var spec = Assert.Single(
            registry.Sets[0].Specs.ListAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult());

        Assert.Equal(RecallModes.Unspecified, spec.RecallMode);
        // 未声明不得被授予自动能力：这是「默认值不能替域做承诺」的唯一落点。
        Assert.False(RecallModes.ClaimsInverse(spec.RecallMode));
    }

    [Fact]
    public void 三种合法声明都能装配_不被门禁误杀()
    {
        // 声明「可收回」的两个动作必须同时声明前像（P05 的门禁），
        // 所以这里给它们各配一份：一个读现状、一个声明「之前不存在」。
        var domain = new FixedSet(
            "DemoSet",
            Spec("demo.query", sideEffecting: false, primitive: ActionPrimitives.Query),
            Spec("demo.a", recallMode: RecallModes.Automatic, beforeImageQueryKey: "demo.query"),
            Spec("demo.b", recallMode: RecallModes.ManualOnly, beforeImageAbsent: true),
            Spec("demo.c", recallMode: RecallModes.Unavailable));

        var registry = new ActionSetRegistry([domain]);
        Assert.Equal(4, registry.Sets[0].Specs.ListAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult().Count);
    }

    /// <summary>
    /// P05-3：声明可收回、却答不出「改之前是什么」的写动作，装配期就判死。
    ///
    /// <para>
    /// 负控：把 <c>ValidateBeforeImage</c> 里那条 <c>recallable &amp;&amp; 无声明</c> 的检查删掉 → 本条红。
    /// 另一条负控：把 <c>BeforeImageAbsent</c> 的默认值改成 <c>true</c> → 本条红
    /// （「没声明」会悄悄变成「之前不存在」，比不拦更糟）。
    /// </para>
    /// </summary>
    [Fact]
    public void P05_4_声明可收回却没有前像时装配失败()
    {
        var domain = new FixedSet("DemoSet", Spec("demo.submit", recallMode: RecallModes.ManualOnly));

        var ex = Assert.Throws<InvalidOperationException>(() => new ActionSetRegistry([domain]));

        Assert.Contains("demo.submit", ex.Message, StringComparison.Ordinal);
        Assert.Contains("DemoSet", ex.Message, StringComparison.Ordinal);
        Assert.Contains("BeforeImageAbsent", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// P05-5：前像读口必须在本域、且是只读动作。
    ///
    /// <para>
    /// 负控：把 <c>ValidateBeforeImage</c> 里对读口的检查换成「只要键名非空就放行」→ 两条都红。
    /// </para>
    /// </summary>
    [Fact]
    public void P05_5_前像读口不存在或有副作用时装配失败()
    {
        var missing = new FixedSet("DemoSet",
            Spec("demo.submit", recallMode: RecallModes.ManualOnly, beforeImageQueryKey: "demo.nope"));
        var exMissing = Assert.Throws<InvalidOperationException>(() => new ActionSetRegistry([missing]));
        Assert.Contains("demo.nope", exMissing.Message, StringComparison.Ordinal);

        // 读口存在但有副作用：拿一次会改对方状态的调用去「读前像」，读到的是自己造成的状态。
        var dirty = new FixedSet("DemoSet",
            Spec("demo.write", recallMode: RecallModes.ManualOnly, beforeImageQueryKey: "demo.other"),
            Spec("demo.other"));
        var exDirty = Assert.Throws<InvalidOperationException>(() => new ActionSetRegistry([dirty]));
        Assert.Contains("只读", exDirty.Message, StringComparison.Ordinal);
    }

    /// <summary>只提供一份规格清单的域替身：装配期校验只读 Name 与 Specs，别的一概不碰。</summary>
    private sealed class FixedSet : IActionSet
    {
        private readonly FixedRegistry _registry;

        public FixedSet(string name, params ActionSpec[] specs)
        {
            Name = name;
            _registry = new FixedRegistry(specs);
        }

        public string Name { get; }
        public IActionSpecRegistry Specs => _registry;
        public ISchemaValidator Schema => throw new NotSupportedException();
        public IPermissionQuery Permissions => throw new NotSupportedException();
        public IBusinessRule Rules => throw new NotSupportedException();
        public IActionExecutor Executor => throw new NotSupportedException();
        public IApprovalGate Approvals => throw new NotSupportedException();
        public ActionSpec QuerySpec => throw new NotSupportedException();

        private sealed class FixedRegistry : IActionSpecRegistry
        {
            private readonly IReadOnlyList<ActionSpec> _specs;

            public FixedRegistry(IReadOnlyList<ActionSpec> specs) => _specs = specs;

            public ValueTask<ActionSpec?> FindAsync(string actionKey, CancellationToken ct)
                => ValueTask.FromResult(_specs.FirstOrDefault(
                    s => string.Equals(s.ActionKey, actionKey, StringComparison.Ordinal)));

            public ValueTask<IReadOnlyList<ActionSpec>> ListAsync(CancellationToken ct)
                => ValueTask.FromResult(_specs);
        }
    }
}
