using System.Text.Json;
using AgentWorkbench.EndToEndTests;
using AgentWorkbench.LabBooking;
using AgentWorkbench.Ports;
using AgentWorkbench.Tools.Builtin;

namespace AgentWorkbench.EndToEndTests.Segments;

/// <summary>
/// 第八格：真的动手，且只动一次。共六步。
///
/// <b>六步分别落在哪里</b>：
/// <code>
///   第 1 步  幂等领取，同号已做过就回放     AssertExecutedOnce
///   第 2 步  连接器把请求翻成对方的调用     （本链不验，见下）
///   第 3 步  真发一次，不假设对方有幂等键    AssertExecutedOnce
///   第 4 步  单号取对方返回的，不本地生成    AssertExternalIdAndReplay
///   第 5 步  终态与执行记录都落库          AssertExecutedOnce
///   第 6 步  终态可回放，不重复执行         AssertExternalIdAndReplay
/// </code>
///
/// <b>第 2 步为什么不验</b>：连接器是动作域自己的适配层（把我们的请求翻译成对方的
/// 接口调用）。本链用的是进程内的实验室执行体，它没有"翻译"这一步。
/// 要验翻译，得对着真外部系统比对请求形状——那是 ERP/Gitea 探针干的事，不是这条链。
///
/// 这一格守三件事：副作用只发生一次；单号是对方给的；同一个请求重放不会再动一次。
/// 第三条尤其重要——对方系统没有幂等键，重放能挡住全靠我们这边的领取机制。
/// </summary>
public static class S08Segments
{
    /// <summary>
    /// 覆盖第 1 步、第 3 步、第 5 步。
    ///
    /// 第 1 步 · 幂等领取：领取表里这一个请求号恰好一行，说明只领到过一次执行权。
    /// 第 3 步 · 真发一次：对方系统的调用计数正好比执行前多 1。
    /// 第 5 步 · 落库：结果表恰好一行且状态成功，流水里只有一条执行记录。
    ///
    /// "多 1"这条是核心。多 2 说明重复执行了，多 0 说明根本没执行还报了成功——
    /// 两种都是事故，这里都能抓到。
    ///
    /// 第 1 步的后半"同号已做过就回放"在第一次执行时看不出来，归第 6 步（重放）验。
    /// </summary>
    public static void AssertExecutedOnce(ChainState chain, ChainFixture fixture)
    {
        var rows = fixture.QueryTraceRows(chain.RequestId);

        // 第 1 步 · 领取记录和结果记录各一条：只允许一次副作用。
        Assert.Equal("1", ClaimCount(fixture, chain.RequestId));
        Assert.Equal("1", ResultCount(fixture, chain.RequestId));

        // 第 3 步 + 第 5 步 · 执行记录恰好一条，终态已落库。
        var execute = Assert.Single(rows, r => r.Stage == "execute");
        Assert.Equal("succeeded", execute.Outcome);
        Assert.Equal(ActionStatuses.Succeeded,
            fixture.Scalar($"select status from action_results where request_id='{chain.RequestId}'"));

        // 第 3 步 · 对方系统被调用次数 = 执行前 + 1，多出来的那一次就是这次真执行。
        chain.ExternalCountAfter = ExecutorCallCount(fixture);
        Assert.Equal(chain.ExternalCountBefore + 1, chain.ExternalCountAfter);
    }

    /// <summary>
    /// 覆盖第 4 步和第 6 步。
    ///
    /// 第 4 步 · 单号取对方返回的：流水、结果表、交接物三处单号完全相同，
    ///   且形状符合对方的编号规则。抓的是"拿本地编的号糊弄"——那样对方系统里的单子就对不上。
    /// 第 6 步 · 重放不再动手：用同样的输入再提交一次，返回"从幂等记录回放"，单号不变，
    ///   对方系统的调用计数不再增加，领取/结果/执行记录仍然各一条。
    ///
    /// 第 6 步抓的是"重复提交做出两个动作"——这是最难靠人工发现的坑，
    /// 因为界面上看不出区别，只有对方系统里会多一条。
    /// </summary>
    public static void AssertExternalIdAndReplay(ChainState chain, ChainFixture fixture)
    {
        var rows = fixture.QueryTraceRows(chain.RequestId);

        // 第 4 步 · 单号取对方返回的：流水、结果表、交接物三处同一个号。
        var execute = Assert.Single(rows, r => r.Stage == "execute");
        Assert.Equal("succeeded", execute.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(chain.ExternalId));
        Assert.Equal(chain.ExternalId, execute.ExternalId);
        // 对方系统的编号形状：LB-年份-序号。
        Assert.StartsWith("LB-", chain.ExternalId!, StringComparison.Ordinal);
        Assert.Matches(@"^LB-\d{4}-\d{4}$", chain.ExternalId!);
        Assert.Equal(chain.ExternalId,
            fixture.Scalar($"select external_id from action_results where request_id='{chain.RequestId}'"));

        // 第 6 步 · 同样的输入重算，号必须一样——不然重试会被当成新请求。
        using var argsDoc = JsonDocument.Parse(chain.ArgumentsJson);
        var replayId = ActionRequestId.Derive(
            chain.ConversationId, chain.MessageId, chain.ActionKey, argsDoc.RootElement);
        Assert.Equal(chain.RequestId, replayId);

        // 第 6 步 · 拿这个号再提交一次：应当直接回放已有结果，不再产生外部副作用。
        var before = ExecutorCallCount(fixture);
        var replayRequest = new ActionRequest(
            replayId, chain.Subject, chain.ActionKey, argsDoc.RootElement.Clone(), replayId);
        var replay = fixture.Admin.SubmitDeferredAsync(replayRequest, CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        Assert.NotNull(replay);
        Assert.Equal(ActionStatuses.Succeeded, replay!.Status);
        Assert.Equal(ActionSuccessCodes.ReplayedFromIdempotency, replay.Code);
        Assert.Equal(chain.ExternalId, replay.ExternalId);

        // 第 6 步 · 计数没变、记录也没多：确实没有第二次副作用。
        Assert.Equal(before, ExecutorCallCount(fixture));
        Assert.Equal("1", ClaimCount(fixture, chain.RequestId));
        Assert.Equal("1", ResultCount(fixture, chain.RequestId));
        var afterRows = fixture.QueryTraceRows(chain.RequestId);
        Assert.Equal(rows.Count, afterRows.Count);
        Assert.Single(afterRows, r => r.Stage == "execute");
    }

    /// <summary>数对方系统一共被调用了几次（四个操作各自计数，加起来）。</summary>
    private static int ExecutorCallCount(ChainFixture fixture)
    {
        // 动作域专属，只在这里用局部变量接住。
        var fakeLab = ((FakeActionSet)fixture.ActionSet).FakeLab;
        return fakeLab.SubmitCallCount + fakeLab.DraftCallCount
            + fakeLab.QueryCallCount + fakeLab.CancelCallCount;
    }

    private static string ClaimCount(ChainFixture fixture, string requestId)
        => fixture.Scalar($"select count(*) from action_idempotency where request_id='{requestId}'");

    private static string ResultCount(ChainFixture fixture, string requestId)
        => fixture.Scalar($"select count(*) from action_results where request_id='{requestId}'");
}
