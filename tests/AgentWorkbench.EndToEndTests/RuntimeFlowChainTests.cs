using System.Text.Json;
using AgentWorkbench.EndToEndTests.Segments;
using Microsoft.AspNetCore.SignalR.Client;

namespace AgentWorkbench.EndToEndTests;

/// <summary>
/// 一次真 run 走完十格：用户说一句话 → 身份认出来 → 上下文备好 → 模型决定做什么
/// → 五道闸放行 → 审批 → 真的动手 → 结果回给模型 → 答复落库。
///
/// 这里只做编排：按真实执行顺序调十格，每格读上一格写进 <see cref="ChainState"/> 的值。
/// 具体判断标准在 Segments/ 下，一格一个文件，和文档十节、判据十格一一对应。
///
/// 为什么分两条链：第七格天然分叉。需要审批的动作会挂起等人批，挂起时没有终态；
/// 不需要审批的动作直接执行完。一次 run 不可能同时是这两种，所以：
/// <list type="bullet">
/// <item>甲链用免审批的动作，一路跑到底；</item>
/// <item>乙链用需审批的动作，run 内挂起零外呼，再由测试扮演"审批人"批准它继续。</item>
/// </list>
///
/// 这条链能证明什么、不能证明什么：
/// 它证明十个环节接得上——同一个编号、同一个人、同一个请求号从头贯穿到尾。
/// 它不证明每格的承诺都成立——拒绝、超时、并发这些分支不在这条路上，
/// 那些归 Flow/SxxContractTests.cs 守（那边能单独跑、单独红）。
/// 链绿不等于十格通过，这一点别混。
/// </summary>
public sealed class RuntimeFlowChainTests : IClassFixture<ChainFixture>
{
    private const string Approver = "实验室管理员·李";
    private const string ChainArgs = "{\"lab_id\":\"LAB-1\",\"slot_hours\":2,\"attendees\":5}";

    private readonly ChainFixture _fixture;

    public RuntimeFlowChainTests(ChainFixture fixture) => _fixture = fixture;

    /// <summary>
    /// 甲链：用免审批的动作 lab.draft，从输入一路走到答复落库。
    ///
    /// 顺序不是照文档的格子编号排的，是照服务端真实执行顺序排的——
    /// 第一格和第二格在同一个方法里交错，身份先验、编号后判，所以登录要放在发请求之前。
    /// </summary>
    [Fact]
    public async Task ChainA_AutoApprovedActionRunsThrough()
    {
        var chain = new ChainState();

        // 第一步：造出要发的东西。编号在这里生成，后面一直用它反查"这是哪次输入"。
        S01Segments.PrepareInput(chain, _fixture, "lab.draft", ChainArgs,
            "端到端链甲：登记一条实验室草稿");

        // 第二步：真登录拿 cookie，后面建连接要用它，否则服务端直接拒。
        await S02Segments.AuthenticateAsync(chain, _fixture);

        // 第一格第 3 步 + 第二格第 2 步：建连接、发出去、等服务端跑完。
        // 这一句返回时，十格的九步都已经在服务端发生过了。
        var done = await SendAndWaitAsync(chain, S01Segments.ScriptedReply);

        // 第二格第 7 步：从事件里取出服务端给的会话号（客户端发的时候传的是空值）。
        S02Segments.ResolveConversation(chain, _fixture);

        // ── 以下都是事后观察，不是"再跑一遍" ──────────────────────
        // 服务端内部是一个黑盒跑完的，测试只能在结束之后从三个地方取证：
        // 收到的事件、库里的记录、脚本模型收到的请求快照。下面按十格的顺序逐格核对。
        // 括号里是文档步号，方便和 docs/端到端贯通-运行期流程.md 对照。

        S01Segments.AssertAccepted(chain, _fixture, done);                  // 输入被接住了，没被误杀
        S02Segments.AssertIdentityAndText(chain, _fixture);                 // 身份来自登录，原文没被改
        S02Segments.AssertCapabilities(chain, _fixture);                    // 模型探活通过了

        S03Segments.AssertSessionGate(chain, _fixture);                     // 这条会话只有这一个 run
        S03Segments.AssertContextAssembly(chain, _fixture);                 // 输入独立成条，提示没混进消息
        S03Segments.AssertFirstModelRequest(chain, _fixture);               // 第一轮请求成型

        S04Segments.AssertModelDecision(chain, _fixture);                   // 模型看不见别的工具，且真调了入口
        S04Segments.AssertToolExecuted(chain, _fixture);                    // 这次调用真执行了、没报错
        S04Segments.AssertToolTraceAndFeedback(chain, _fixture);            // 事件、库、回填三处同一份

        S05Segments.AssertActionRequestShape(chain, _fixture);              // 动作和参数原样成请求
        chain.RequestId = S05Segments.DeriveRequestId(chain, _fixture);     // 算出能反查的请求号（枢纽）
        S05Segments.AssertIdempotencyDerivation(chain, _fixture);           // 同输入同号、改参数换号

        S06Segments.AssertFiveGates(chain, _fixture);                       // 五道闸按序放行
        S06Segments.AssertValidated(chain, _fixture);                       // 全过，没有任何一道拒

        S07Segments.AssertAutoApproved(chain, _fixture);                    // 免审批：五道之后直接执行

        S08Segments.AssertExecutedOnce(chain, _fixture);                    // 只执行一次，副作用只一次

        S09Segments.AssertResultFeedback(chain, _fixture);                  // 结果回到了模型手里
        S09Segments.AssertNoBudgetStop(chain, _fixture);                    // 护栏没被误触发

        S10Segments.CollectStreamed(chain, _fixture);                       // 拼出用户看到的正文
        S10Segments.AssertRunPersisted(chain, _fixture);                    // run 真落了库
        S10Segments.AssertFinalConsistency(chain, _fixture);                // 用户看到的 == 库里存的
    }

    /// <summary>
    /// 乙链：用需审批的动作 lab.submit，挂起 → 批准 → 执行。
    ///
    /// 这里有个真实产品行为，不是设计缺陷：工具只能"提交一个待批单"，
    /// 批准是人在审批台上点的，不在模型的循环里。所以 run 内走到"待审批"就结束了，
    /// 后面批准和执行是 run 结束之后由测试扮演审批人驱动的。
    /// 十格里的第九、第十格仍然正常成立——提交返回后模型照常给答复、照常落库。
    /// </summary>
    [Fact]
    public async Task ChainB_ApprovalHeldThenExecuted()
    {
        var chain = new ChainState();

        // 这个动作要审批。第七格据此选分支，所以编排层造输入时一并写进交接物。
        chain.RequiresApproval = true;
        S01Segments.PrepareInput(chain, _fixture, "lab.submit", ChainArgs,
            "端到端链乙：确认一条实验室预约");

        await S02Segments.AuthenticateAsync(chain, _fixture);

        // 一次真 run：run 内只到"待审批"，不会碰对方系统。
        var done = await SendAndWaitAsync(chain, S01Segments.ScriptedReply);

        S02Segments.ResolveConversation(chain, _fixture);
        S01Segments.AssertAccepted(chain, _fixture, done);
        S02Segments.AssertIdentityAndText(chain, _fixture);
        S02Segments.AssertCapabilities(chain, _fixture);

        S03Segments.AssertSessionGate(chain, _fixture);
        S03Segments.AssertContextAssembly(chain, _fixture);
        S03Segments.AssertFirstModelRequest(chain, _fixture);
        S04Segments.AssertModelDecision(chain, _fixture);
        S04Segments.AssertToolExecuted(chain, _fixture);
        S04Segments.AssertToolTraceAndFeedback(chain, _fixture);

        S05Segments.AssertActionRequestShape(chain, _fixture);
        chain.RequestId = S05Segments.DeriveRequestId(chain, _fixture);
        S05Segments.AssertIdempotencyDerivation(chain, _fixture);
        S06Segments.AssertFiveGates(chain, _fixture);
        S06Segments.AssertValidated(chain, _fixture);

        // 挂起了：有"待审批"记录，但没有任何执行记录，对方系统一次都没被调用。
        S07Segments.AssertSuspended(chain, _fixture);

        // 批准 → 审批人进记录 → 真执行一次 → 单号来自对方、重放不再动手。
        await S07Segments.ApproveAndAssertAsync(chain, _fixture, Approver);
        S08Segments.AssertExecutedOnce(chain, _fixture);
        S08Segments.AssertExternalIdAndReplay(chain, _fixture);

        // run 本身的收口不受审批影响：提交返回"待审批"之后，模型照常给答复、照常落库。
        S09Segments.AssertResultFeedback(chain, _fixture);
        S09Segments.AssertNoBudgetStop(chain, _fixture);
        S10Segments.CollectStreamed(chain, _fixture);
        S10Segments.AssertRunPersisted(chain, _fixture);
        S10Segments.AssertFinalConsistency(chain, _fixture);
    }

    /// <summary>
    /// 覆盖第一格第 3 步（发出）和第二格第 2 步（带 cookie 建连接）。
    ///
    /// 这两步没有对应的段文件，因为它们纯属传输：把请求递进去、把事件收回来。
    /// 业务判断一条都不在这里，全在各段。
    ///
    /// 收到"出错"就算失败——这条链要的是一次成功贯通，错误路径归 Flow。
    /// </summary>
    private async Task<string> SendAndWaitAsync(ChainState chain, string reply)
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var error = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var conn = await _fixture.ConnectAsync(chain.Cookie, chain, (c, _) =>
        {
            c.On<JsonElement>("ReceiveDone", p => done.TrySetResult(p.GetRawText()));
            c.On<JsonElement>("Error", p => error.TrySetResult(p.GetRawText()));
        });
        try
        {
            await conn.InvokeAsync("Send", new
            {
                ConversationId = (string?)null,
                Text = chain.Text,
                ClientMessageId = chain.MessageId,
            });

            var first = await Task.WhenAny(done.Task, error.Task).WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Same(done.Task, first); // 先到的是"出错"，说明这条链断了
            return await done.Task;
        }
        finally
        {
            await conn.StopAsync();
            await conn.DisposeAsync();
        }
    }
}
