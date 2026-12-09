using System.Text.Json;
using AgentWorkbench.EndToEndTests;
using AgentWorkbench.LabBooking;
using AgentWorkbench.Ports;
using AgentWorkbench.Tools.Builtin;

namespace AgentWorkbench.EndToEndTests.Segments;

/// <summary>
/// 第七格：这个动作要不要人批准。共两条分支、十条步。
///
/// <b>两条分支互斥，所以分两条链跑</b>：一次 run 不可能既"挂起没结果"又"执行完了"。
///
/// <b>十条步分别落在哪里</b>（甲乙两支互斥，一条链只走一支）：
/// <code>
///   A1  判要不要审批 → 不用，直接放行    AssertAutoApproved
///   A2  不建待批单、不通知审批者          AssertAutoApproved
///   A3  原样交给第八格                  AssertAutoApproved
///   B1  判要不要审批 → 要，挂起          AssertSuspended
///   B2  存提交时的原始快照               AssertSuspended
///   B3  挂起期间对方系统零调用            AssertSuspended
///   B4  没人批就一直挂着                 AssertSuspended
///   B5  批准时取回原始快照               ApproveAndAssertAsync
///   B6  审批判定与审批人进流水            ApproveAndAssertAsync
///   B7  快照完好才交给执行               ApproveAndAssertAsync  ← 只验了"完好"那半
/// </code>
///
/// <b>一个反直觉但真实的地方</b>：乙支的批准发生在 run 结束之后。
/// 模型这边只能提交一个待批的单子就收工，批准是人在审批台上点的，不在模型的循环里。
/// 所以 B5–B7 由测试扮演审批人驱动，不是同一条 run 里往下走。
/// </summary>
public static class S07Segments
{
    /// <summary>免审批动作走完之后的流水形状：五道闸之后直接执行（本链未声明制度依据，第五道记 skip）。</summary>
    private static readonly string[] AutoApprovedStages =
        ["schema", "permission", "business_rule", "policy", "audit", "execute"];

    /// <summary>对应的结论：前三道放行、制度闸跳过、审计已记录、最后执行成功。</summary>
    private static readonly string[] AutoApprovedOutcomes =
        ["allow", "allow", "allow", "skip", "written", "succeeded"];

    /// <summary>
    /// 【甲支】覆盖 A1、A2、A3 步。
    ///
    /// A1 · 判要不要审批：不用，所以流水里五道闸之后直接就是执行，中间没有审批记录。
    /// A2 · 不建待批单：待批列表查不到这一单，每条记录的审批人列都是空。
    /// A3 · 原样交给执行：执行那一条的动作名和参数，就是提交时那一份。
    ///
    /// 这条抓"该免的没免"或"该免的偷偷进了审批"：多出审批记录、待批列表非空、
    /// 审批人有值，三种现象都能抓到。
    /// </summary>
    public static void AssertAutoApproved(ChainState chain, ChainFixture fixture)
    {
        var rows = fixture.QueryTraceRows(chain.RequestId);

        // A1 · 免审批（这个标志由编排层按动作声明写入交接物）。
        Assert.False(chain.RequiresApproval, "链甲用的动作声明为免审批");
        Assert.Equal(AutoApprovedStages, rows.Select(r => r.Stage));
        Assert.Equal(AutoApprovedOutcomes, rows.Select(r => r.Outcome));
        Assert.DoesNotContain(rows, r => r.Stage == "approval");

        // A2 · 不建待批单、不需要审批人。
        Assert.Equal("0", PendingCount(fixture, chain.RequestId));
        Assert.All(rows, r => Assert.Null(r.Approver));
        Assert.True(string.IsNullOrEmpty(chain.Approver), "免审批分支没有审批人");

        // A3 · 执行那一条用的动作名和参数，就是提交时那一份，没被替换。
        var execute = Assert.Single(rows, r => r.Stage == "execute");
        Assert.Equal(chain.ActionKey, execute.Intent);
        Assert.NotNull(execute.Arguments);
        using var argsDoc = JsonDocument.Parse(chain.ArgumentsJson);
        using var traceArgsDoc = JsonDocument.Parse(execute.Arguments!);
        Assert.Equal(ActionRequestId.Canonicalize(argsDoc.RootElement),
            ActionRequestId.Canonicalize(traceArgsDoc.RootElement));

        // 甲支的执行在 run 内部就完成了。观察时已经执行完，只能用
        // "只有一条执行记录 + 只有一条幂等领取"锁定它只跑了一次，
        // 再据此倒推执行前的计数（当前计数 - 1），交给第八格核对。
        Assert.Equal("1", ClaimCount(fixture, chain.RequestId));
        var count = ExecutorCallCount(fixture);
        chain.ExternalCountBefore = count - 1;
        chain.ExternalCountAfter = count;
    }

    /// <summary>
    /// 【乙支】覆盖 B1 到 B4 步。
    ///
    /// B1 · 判要不要审批：要，五道闸之后挂起，没有执行记录。
    /// B2 · 存原始快照：待批列表里能按请求号取回原始请求，逐字段与提交时一致。
    /// B3 · 零外呼：对方系统一次都没被调用，没产生新记录，结果表也没有这一单。
    /// B4 · 一直挂着：待批记录的状态就是"待审批"，没有默认放行。
    ///
    /// B3 是这一格最关键的一条。挂起只是"等人批"，绝不能顺手把事做了——
    /// 一旦挂起期间发生外部调用，审批机制就等于形同虚设。
    /// </summary>
    public static void AssertSuspended(ChainState chain, ChainFixture fixture)
    {
        var rows = fixture.QueryTraceRows(chain.RequestId);

        // B1 · 需审批的动作，五道闸之后挂起：五道记录齐，没有执行记录。
        Assert.True(chain.RequiresApproval, "链乙用的动作声明为需审批");
        Assert.Equal(["schema", "permission", "business_rule", "policy", "audit"],
            rows.Take(5).Select(r => r.Stage));
        var pendingTrace = Assert.Single(rows, r => r.Stage == "approval" && r.Outcome == "pending");
        Assert.Null(pendingTrace.Approver);
        Assert.DoesNotContain(rows, r => r.Stage == "execute");

        // B2 · 待批存档存的是提交时的原始快照，审批台能按请求号取回来，逐字段一致。
        Assert.Equal("1", PendingCount(fixture, chain.RequestId));
        var request = fixture.Admin.LoadPendingRequestAsync(chain.RequestId, CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        Assert.NotNull(request);
        Assert.Equal(chain.RequestId, request!.RequestId);
        Assert.Equal(chain.ActionKey, request.ActionKey);
        using var argsDoc = JsonDocument.Parse(chain.ArgumentsJson);
        Assert.Equal(ActionRequestId.Canonicalize(argsDoc.RootElement),
            ActionRequestId.Canonicalize(request.Arguments));

        // B3 · 零外呼：对方系统没被调用过，没产生新记录，结果表也没有这一单。
        var fakeLab = ((FakeActionSet)fixture.ActionSet).FakeLab;
        Assert.Equal(0, fakeLab.SubmitCallCount);
        Assert.Equal(0, fakeLab.DocumentCount);
        Assert.Equal("0", ResultCount(fixture, chain.RequestId));

        // B4 · 待批记录还在，状态是"待审批"——没有默认放行（B2 那条查到记录已经证明了这一点）。

        // 执行还没发生，此刻的计数就是真正的"执行前"基线；批准之后应该只多 1。
        chain.ExternalCountBefore = ExecutorCallCount(fixture);
    }

    /// <summary>
    /// 【乙支】覆盖 B5、B6、B7 步。
    ///
    /// B5 · 批准取原始快照：批准入口返回成功并带回对方系统的单号。
    /// B6 · 审批人进流水：追加一条"审批放行"，审批人列就是刚传进去的那个人。
    /// B7 · 交给执行：追加一条"执行成功"，带同一个审批人和同一个单号。
    ///
    /// <b>B7 只验了"快照完好时交出去"这一半。</b> 另一半"快照损坏就拒绝、不猜参数"
    /// 需要人为破坏存档才能触发，归 Core/Actions/PendingRequestCodecTests
    /// （坏 JSON、缺字段、参数非法一律返回 null，不猜参数继续执行）。
    ///
    /// 这一段由测试直接驱动审批台，不是 run 里自动发生的——原因见类注释。
    /// </summary>
    public static async Task ApproveAndAssertAsync(ChainState chain, ChainFixture fixture, string approver)
    {
        var result = await fixture.Admin.ApproveAsync(chain.RequestId, approver, CancellationToken.None);

        // B5 · 批准后直接完成执行，带回对方系统的单号。
        Assert.NotNull(result);
        Assert.Equal(ActionStatuses.Succeeded, result!.Status);
        Assert.False(string.IsNullOrWhiteSpace(result.ExternalId));
        chain.Approver = approver;
        chain.ExternalId = result.ExternalId;

        var rows = fixture.QueryTraceRows(chain.RequestId);
        // B6 · 审批判定与审批人进了流水。
        var allow = Assert.Single(rows, r => r.Stage == "approval" && r.Outcome == "allow");
        Assert.Equal(approver, allow.Approver);
        // B7 · 存档的原始请求原样交给执行，执行记录带同一审批人与同一个单号。
        var execute = Assert.Single(rows, r => r.Stage == "execute");
        Assert.Equal("succeeded", execute.Outcome);
        Assert.Equal(approver, execute.Approver);
        Assert.Equal(chain.ExternalId, execute.ExternalId);
        // 批完就离开待办队列，不能再被批准一次。
        Assert.Equal("0", PendingCount(fixture, chain.RequestId));
    }

    /// <summary>
    /// 数对方系统一共被调用了几次（四个操作各自计数，加起来）。
    /// 用它做"执行前后差 1"的比对，比数库里的记录更直接。
    /// </summary>
    private static int ExecutorCallCount(ChainFixture fixture)
    {
        // 这是动作域专属的东西，只在这里用局部变量接住，不写进任何公开签名。
        var fakeLab = ((FakeActionSet)fixture.ActionSet).FakeLab;
        return fakeLab.SubmitCallCount + fakeLab.DraftCallCount
            + fakeLab.QueryCallCount + fakeLab.CancelCallCount;
    }

    private static string PendingCount(ChainFixture fixture, string requestId)
        => fixture.Scalar($"select count(*) from action_checkpoints where request_id='{requestId}' and state='pending_approval'");

    private static string ClaimCount(ChainFixture fixture, string requestId)
        => fixture.Scalar($"select count(*) from action_idempotency where request_id='{requestId}'");

    private static string ResultCount(ChainFixture fixture, string requestId)
        => fixture.Scalar($"select count(*) from action_results where request_id='{requestId}'");
}
