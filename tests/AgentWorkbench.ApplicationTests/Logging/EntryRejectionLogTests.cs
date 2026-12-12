using AgentWorkbench.ActionGateway;
using AgentWorkbench.TestKit;
using AgentWorkbench.Ports;
using AgentWorkbench.Tools.Builtin;
using Microsoft.Extensions.Logging;
using Xunit;
using AgentWorkbench.TestKit;

namespace AgentWorkbench.ApplicationTests.Logging;

/// <summary>
/// 入口拒绝的日志：只覆盖<b>不进审计</b>的那几类。
///
/// <para>
/// 判据的形状是「日志里有什么」和「日志里不该有什么」两半：
/// 前者证明拒绝有痕迹（否则「模型说它提交了、系统里为什么没有」无法回答），
/// 后者证明日志不是第二份审计（进了闸的拒绝已经有 stage/outcome/code，再写一份就是两份会漂的真相）。
/// </para>
/// <para>
/// 负控写在各条里，均已实跑：去掉 LogEntryRejection 调用 → L1/L2 红；
/// 在 GateAsync 拒绝路径上补一条日志 → L3 红；把参数正文塞进日志 → L4 红。
/// </para>
/// </summary>
public sealed class EntryRejectionLogTests
{
    /// <summary>只收文本的日志替身：不关心结构化字段名，只关心「谁记了、记了什么」。</summary>
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class FixedSubject(string? subject) : IActionSubjectProvider
    {
        public string? CurrentSubject { get; } = subject;
    }

    /// <summary>一个域都不声明：模拟「动作键没有任何域认领」，这是网关之前唯一会拒绝的入口。</summary>
    private sealed class NoDomainResolver : IActionSetResolver
    {
        public IReadOnlyList<IActionSet> Sets { get; } = [];
        public IActionSet? Resolve(string actionKey) => null;
    }

    private static ActionRunService Service(IActionSetResolver resolver, ILogger<ActionRunService>? logger)
        => new(resolver, new InMemoryTraceStore(), new InMemoryActionRunStore(),
            audit: null, policyGate: null, logger: logger);

    [Fact]
    public async Task L1_没有域认领动作键时留一条入口拒绝日志()
    {
        // 负控：删掉 ResolveOnce 里的 LogEntryRejection → Entries 为空，本条红。
        var logger = new CapturingLogger<ActionRunService>();

        var result = await Service(new NoDomainResolver(), logger).SubmitDeferredAsync(
            TestRequests.Create(actionKey: "nope.nope"), CancellationToken.None);

        Assert.Equal(ActionRejectionCodes.UnknownAction, result.Code);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains(ActionRejectionCodes.UnknownAction, entry.Text);
        Assert.Contains("nope.nope", entry.Text);
        Assert.Contains("req-1", entry.Text);
    }

    [Fact]
    public async Task L2_填单工具缺身份时留一条日志且不落审计()
    {
        // 负控：ProposeAsync 的 subject 分支去掉 Reject(...) → Entries 为空，本条红。
        var set = new TestActionSet();
        var logger = new CapturingLogger<ProposeActionTool>();
        var tool = new ProposeActionTool(
            set, new FixedSubject(null), Service(new SingleActionSetResolver(set), null), origin: null, logger: logger);

        var reply = await tool.ProposeAsync("test.submit", """{"amount":1}""");

        Assert.Contains(ProposeActionTool.SubjectUnavailable, reply);
        var entry = Assert.Single(logger.Entries);
        Assert.Contains(ProposeActionTool.SubjectUnavailable, entry.Text);
    }

    [Fact]
    public async Task L3_进了闸的拒绝不再写日志()
    {
        // 这一条防的是「日志当审计用」：权限拒绝已经由 FailClosedActionGateway 落进 action_trace，
        // 再在 ActionRunService 里补一条，等于同一件事有两个来源，改一处忘一处就会对不上。
        // 负控：在 GateAsync 的拒绝返回前加一条 LogWarning → Entries 非空，本条红。
        var set = new TestActionSet();
        set.Pdp.Allow = false;
        var logger = new CapturingLogger<ActionRunService>();

        var result = await Service(new SingleActionSetResolver(set), logger).SubmitDeferredAsync(
            TestRequests.Create(), CancellationToken.None);

        Assert.Equal(ActionRejectionCodes.PermissionDenied, result.Code);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task L4_日志里不出现参数正文()
    {
        // 参数正文属于审计表（它有 schema、有保留期、能被视图组装）；日志里再写一份，
        // 既扩大泄露面，也让「按内容检索」变成日志的隐性用途。
        // 负控：把 request.Arguments 拼进日志消息 → 本条红。
        var logger = new CapturingLogger<ActionRunService>();

        await Service(new NoDomainResolver(), logger).SubmitDeferredAsync(
            TestRequests.Create(actionKey: "nope.nope", argumentsJson: """{"secret":"S3CR3T-VALUE"}"""),
            CancellationToken.None);

        Assert.Single(logger.Entries);
        Assert.DoesNotContain("S3CR3T-VALUE", logger.Entries[0].Text);
    }
}
