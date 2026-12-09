using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Ports;
using AgentWorkbench.Tools.Builtin;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Tools.Builtin;

/// <summary>
/// <see cref="ProposeActionTool"/>：模型输出变成动作请求的唯一入口。
/// </summary>
/// <remarks>
/// 这个类守着三条边界，本文件按边界逐条给判据：
/// <list type="number">
/// <item><b>参数只做格式判断、原样透传</b>——业务含义归动作域的 Schema 校验，工具不替它判。</item>
/// <item><b>身份只从登录态取</b>——工具参数里写了 subject 也读不到。这条最要紧：
/// 一旦允许模型自带身份，「谁批的、谁下的单」全部作废，五道校验的权限那道就成了摆设。</item>
/// <item><b>请求号的三个来源项只能来自宿主作用域</b>——会话号与客户端编号写进参数也不作数，
/// 否则模型可以自己指定「这是同一次输入」，把去重表绕过去。</item>
/// </list>
///
/// 本文件<b>不</b>验「工具拿不到审批面」——那是结构约束，由
/// <c>tests/AgentWorkbench.ArchitectureTests/副作用出口门禁.cs</c> 的源码扫描钉住，这里重复没有意义。
/// </remarks>
public sealed class ProposeActionToolTests
{
    private const string ActionKey = "test.submit";

    // 负控：把 ProposeAsync 里 `_subjects.CurrentSubject` 改成读 arguments 里的 subject
    //       → 本条红（提交面收到的 Subject 变成 attacker）。
    [Fact]
    public async Task 工具参数里塞身份字段也不会被采用()
    {
        var submitter = new CapturingSubmitter();
        var tool = Build(submitter, subject: "wang");
        var arguments = """{"document_id":"PO-1","subject":"attacker","approver":"attacker"}""";

        var reply = await tool.ProposeAsync(ActionKey, arguments);

        var request = Assert.Single(submitter.Requests);
        Assert.Equal("wang", request.Subject);
        // 参数原样透传：不删字段，也不解释字段。业务含义交给动作域的 Schema。
        Assert.Equal(arguments, request.Arguments.GetRawText());
        Assert.Equal("pending", Status(reply));
    }

    // 负控：把 `_subjects.CurrentSubject` 换成 `_origin?.ClientMessageId` 之类的兜底 → 本条红
    //       （取不到身份时会拿一个非空串继续往下递单）。
    [Fact]
    public async Task 取不到登录态时直接拒绝且不进提交面()
    {
        var submitter = new CapturingSubmitter();
        var tool = Build(submitter, subject: null);

        var reply = await tool.ProposeAsync(ActionKey, "{}");

        Assert.Empty(submitter.Requests);
        Assert.Equal("rejected", Status(reply));
        Assert.Equal(ProposeActionTool.SubjectUnavailable, Code(reply));
    }

    /// <summary>
    /// 请求号只能按「宿主作用域给的会话号 + 客户端编号 + 能力名 + 参数」算，
    /// 参数里出现的同名项一概不读。
    /// </summary>
    /// <remarks>
    /// 这条比「身份不被采用」更隐蔽：身份被顶替，权限那道还会按错误的人判，至少留痕是错的；
    /// 请求号被顶替则是<b>去重表直接失效</b>——模型每次换一个自报编号，
    /// 同一件事就能重复执行很多次，而每一步都看起来合规。
    /// </remarks>
    // 负控：把 Derive 的入参换成从 arguments 里取 conversation_id / client_message_id → 本条红。
    [Fact]
    public async Task 请求号只按宿主作用域算_参数里的同名项不作数()
    {
        var submitter = new CapturingSubmitter();
        var tool = Build(
            submitter,
            subject: "wang",
            origin: new FixedOrigin("conv-from-scope", "msg-from-scope"));
        const string arguments = """{"document_id":"PO-1","conversation_id":"forged","client_message_id":"forged"}""";

        await tool.ProposeAsync(ActionKey, arguments);

        var request = Assert.Single(submitter.Requests);
        using var doc = JsonDocument.Parse(arguments);
        var expected = ActionRequestId.Derive(
            "conv-from-scope", "msg-from-scope", ActionKey, doc.RootElement.Clone());
        Assert.Equal(expected, request.RequestId);
        // 幂等键与请求号同源：判重表的主键不能比请求号更宽松。
        Assert.Equal(expected, request.IdempotencyKey);
    }

    // 负控：把 argumentsJson 的 `ValueKind != Object` 判断去掉、或吞掉 JsonException → 对应用例变红。
    // 注意空串<b>不在</b>这里：空串被当成「没有参数」，等价于 {}，是合法输入（见下一条）。
    [Theory]
    [InlineData("[]")]
    [InlineData("not-json")]
    [InlineData("\"just a string\"")]
    public async Task 参数不是合法json对象时拒绝且不递单(string arguments)
    {
        var submitter = new CapturingSubmitter();
        var tool = Build(submitter, subject: "wang");

        var reply = await tool.ProposeAsync(ActionKey, arguments);

        Assert.Empty(submitter.Requests);
        Assert.Equal("rejected", Status(reply));
        Assert.Equal(ProposeActionTool.InvalidArgumentsJson, Code(reply));
    }

    /// <summary>
    /// 空参数按空对象处理，不算畸形。
    /// </summary>
    /// <remarks>
    /// 只读能力常常一个参数都不用，模型在这种时候会直接给空串。
    /// 若把空串当非法输入拒掉，那些本来合法的查询就永远调不动了。
    /// </remarks>
    // 负控：把 `string.IsNullOrWhiteSpace(argumentsJson) ? "{}"` 的兜底去掉 → 本条红。
    [Fact]
    public async Task 空参数按空对象处理而不是拒绝()
    {
        var submitter = new CapturingSubmitter();
        var tool = Build(submitter, subject: "wang");

        var reply = await tool.ProposeAsync(ActionKey, "");

        var request = Assert.Single(submitter.Requests);
        Assert.Equal("{}", request.Arguments.GetRawText());
        Assert.Equal("pending", Status(reply));
    }

    // 负控：把 actionKey 的判空去掉 → 本条红（空能力名会被递到动作域）。
    [Fact]
    public async Task 缺能力名时拒绝且不递单()
    {
        var submitter = new CapturingSubmitter();
        var tool = Build(submitter, subject: "wang");

        var reply = await tool.ProposeAsync("  ", "{}");

        Assert.Empty(submitter.Requests);
        Assert.Equal(ProposeActionTool.ActionKeyRequired, Code(reply));
    }

    /// <summary>
    /// 工具回给模型的只有结论码与请求号，不回业务数据、不回外部单号。
    /// </summary>
    /// <remarks>
    /// 执行体故意返回一个带 ExternalId 和 Data 的结果：如果哪天有人把 result 整个塞回模型，
    /// 本条会红。业务结果属于用户的界面，不属于模型的上下文。
    /// </remarks>
    // 负控：把 Reply 改成序列化整个 ActionResult → 本条红（回复里出现 EXT-1）。
    [Fact]
    public async Task 回复里只有结论码与请求号_不含外部单号()
    {
        var submitter = new CapturingSubmitter();
        var tool = Build(submitter, subject: "wang");

        var reply = await tool.ProposeAsync(ActionKey, """{"document_id":"PO-1"}""");

        using var doc = JsonDocument.Parse(reply);
        var fields = doc.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal);
        Assert.Equal(["code", "requestId", "status"], fields);
        Assert.DoesNotContain("EXT-1", reply);
    }

    private static string Status(string reply) => Field(reply, "status");

    private static string? Code(string reply) => Field(reply, "code");

    private static string? Field(string reply, string name)
    {
        using var doc = JsonDocument.Parse(reply);
        return doc.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
    }

    private static ProposeActionTool Build(
        IActionRunSubmitter submitter,
        string? subject,
        IActionOriginProvider? origin = null)
        => new(new SingleActionSet(), new FixedSubjects(subject), submitter, origin);

    private sealed class FixedSubjects(string? subject) : IActionSubjectProvider
    {
        public string? CurrentSubject => subject;
    }

    private sealed class FixedOrigin(string conversationId, string clientMessageId) : IActionOriginProvider
    {
        public string? ConversationId => conversationId;

        public string? ClientMessageId => clientMessageId;
    }

    /// <summary>只记下被递了什么，不执行任何东西——本文件验的是「递单之前」，不是执行。</summary>
    private sealed class CapturingSubmitter : IActionRunSubmitter
    {
        public List<ActionRequest> Requests { get; } = [];

        public ValueTask<ActionResult> SubmitDeferredAsync(ActionRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return ValueTask.FromResult(new ActionResult(
                request.RequestId,
                ActionStatuses.Pending,
                ActionRejectionCodes.ApprovalRequired,
                "EXT-1",
                null,
                ActionResults.Empty));
        }
    }

    /// <summary>只提供一份能力清单；本文件不验五道校验，其余端口给最简实现。</summary>
    private sealed class SingleActionSet : IActionSet
    {
        public string Name => "UnitTestActionSet";

        public IActionSpecRegistry Specs { get; } = new SingleRegistry();

        public ISchemaValidator Schema { get; } = new UnusedSchema();

        public IPermissionQuery Permissions { get; } = new UnusedPermission();

        public IBusinessRule Rules { get; } = new UnusedRule();

        public IActionExecutor Executor { get; } = new UnusedExecutor();

        public IApprovalGate Approvals { get; } = new UnusedApproval();

        public ActionSpec QuerySpec { get; } = Spec(ActionKey, ActionPrimitives.Query);

        private static ActionSpec Spec(string key, string primitive) => new(key, "test.schema", true, primitive)
        {
            DisplayName = "测试动作",
            Description = "单元测试用动作规格。",
            RiskLevel = RiskLevels.High,
            RequiresApproval = true,
            Version = "1",
            InputSchemaJson = "{}",
        };

        private sealed class SingleRegistry : IActionSpecRegistry
        {
            private static readonly ActionSpec Only = Spec(ActionKey, ActionPrimitives.Submit);

            public ValueTask<ActionSpec?> FindAsync(string actionKey, CancellationToken ct)
                => ValueTask.FromResult<ActionSpec?>(Only);

            public ValueTask<IReadOnlyList<ActionSpec>> ListAsync(CancellationToken ct)
                => ValueTask.FromResult<IReadOnlyList<ActionSpec>>([Only]);
        }

        private sealed class UnusedSchema : ISchemaValidator
        {
            public ValueTask<SchemaDecision> ValidateAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
                => throw new InvalidOperationException("本文件不该走到五道校验");
        }

        private sealed class UnusedPermission : IPermissionQuery
        {
            public ValueTask<PermissionDecision> QueryAsync(PermissionQuery query, CancellationToken ct)
                => throw new InvalidOperationException("本文件不该走到五道校验");
        }

        private sealed class UnusedRule : IBusinessRule
        {
            public ValueTask<RuleDecision> EvaluateAsync(ActionRequest request, CancellationToken ct)
                => throw new InvalidOperationException("本文件不该走到五道校验");
        }

        private sealed class UnusedExecutor : IActionExecutor
        {
            public ValueTask<ActionResult> ExecuteAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
                => throw new InvalidOperationException("本文件不该走到执行");
        }

        private sealed class UnusedApproval : IApprovalGate
        {
            public ValueTask<ApprovalDecision> RequestAsync(ActionRequest request, CancellationToken ct)
                => throw new InvalidOperationException("本文件不该走到审批");
        }
    }
}
