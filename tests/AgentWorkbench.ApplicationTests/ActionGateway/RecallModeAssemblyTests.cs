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
        string? recallMode = null)
    {
        var spec = new ActionSpec(key, "demo.schema", sideEffecting, ActionPrimitives.Submit)
        {
            DisplayName = "演示动作",
            Description = "仅用于装配期校验的规格。",
            RiskLevel = RiskLevels.Low,
            RequiresApproval = false,
            Version = "1",
            InputSchemaJson = "{}",
        };
        return recallMode is null ? spec : spec with { RecallMode = recallMode };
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
        var domain = new FixedSet(
            "DemoSet",
            Spec("demo.a", recallMode: RecallModes.Automatic),
            Spec("demo.b", recallMode: RecallModes.ManualOnly),
            Spec("demo.c", recallMode: RecallModes.Unavailable));

        var registry = new ActionSetRegistry([domain]);
        Assert.Equal(3, registry.Sets[0].Specs.ListAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult().Count);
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
