namespace AgentWorkbench.Memory.Persistence.ChatHistory;

/// <summary>
/// 对话历史的上下文压缩配置：给「模型看到的视图」立一条边界，账本原文不受影响。
/// </summary>
/// <remarks>
/// <para>
/// <b>它压的是视图，不是账本</b>。压缩作用在 <c>IChatMessageStore.LoadAsync</c> 的返回值上——
/// 账本里逐条追加的原文一条不动，受控审查随时能读回全部原文。这正是 G1 的边界：
/// 会话越长，模型视图有上界，而原文账本无损。
/// </para>
/// <para>
/// <b>为什么按 turn 触发而不是 token</b>：项目没有模型 context window 的配置，
/// 编一个窗口数会在换模型时失真。SlidingWindow 按「轮数」触发，配置就是「保留多少轮」，
/// 是可核对的本地决定，不依赖对模型的猜测。
/// </para>
/// <para>
/// <b>默认关闭</b>：开启才在读路径挂压缩。关闭时 decorator 纯透传，行为与没有它完全一致——
/// 这条新边界不悄悄改变既有 run 的语义，要开由部署方显式决定。
/// </para>
/// </remarks>
public sealed class ContextCompactionOptions
{
    public const string SectionName = "Harness:Context:Compaction";

    /// <summary>是否启用读路径压缩。默认 false。</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>触发压缩的轮数阈值：会话轮数超过它就压。必须为正，非正值视为关闭。</summary>
    public int TurnsExceed { get; set; } = 12;

    /// <summary>压缩后至少保留的轮数。必须为正且小于 <see cref="TurnsExceed"/>。</summary>
    public int MinimumPreservedTurns { get; set; } = 6;
}
