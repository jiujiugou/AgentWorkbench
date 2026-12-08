using System.Buffers;
using System.Text;
using System.Text.Json;
using AgentWorkbench.EndToEndTests;
using AgentWorkbench.Tools.Builtin;

namespace AgentWorkbench.EndToEndTests.Segments;

/// <summary>
/// 第六格：五道闸依次放行。共六步。
///
/// <b>五步分别落在哪里</b>：
/// <code>
///   第 1 步  形状闸（Schema）     AssertFiveGates
///   第 2 步  权限闸（Permission） AssertFiveGates
///   第 3 步  业务规则闸（Rule）   AssertFiveGates
///   第 4 步  制度闸（Policy）     AssertFiveGates
///   第 5 步  审计闸（Audit）      AssertFiveGates
///   第 6 步  交 Validated        AssertValidated
/// </code>
///
/// 前几道之所以合成一个方法：动作流水按发生顺序编号（seq），五道一次查出来
/// 才能断言"顺序对"。拆成五个方法反而看不出顺序——而顺序本身是硬要求。
///
/// 顺序为什么重要：审计必须在放行之后记。反过来就会出现"没有审计记录的放行动作"，
/// 那是查不出责任人的动作。
/// </summary>
public static class S06Segments
{
    /// <summary>五道闸的顺序，写在这里当唯一标准。</summary>
    private static readonly string[] GatewayStages = ["schema", "permission", "business_rule", "policy", "audit"];

    /// <summary>五道闸各自的结论：前三道"放行"，制度闸本链未声明依据记"跳过"，最后一道是"已记录"。</summary>
    private static readonly string[] GatewayOutcomes = ["allow", "allow", "allow", "skip", "written"];

    /// <summary>
    /// 覆盖第 1 到第 5 步。
    ///
    /// 五步一起验：形状 → 权限 → 业务规则 → 制度 → 审计（五道，2026-12 增第五道）。
    ///
    /// 凭什么判断：按请求号查动作流水，前五条记录必须依次是这五道，
    /// 结论依次是放行、放行、放行、跳过（本链规格未声明制度依据）、已记录；动作名一致。
    ///
    /// 这条抓"跳闸"和"换序"：少一道（比如漏了审计）、多一道、顺序反了，都会红。
    /// 至于"哪一道该拒绝时拒绝得对不对"，成功路径上碰不到——
    /// 那是 Core/Actions/DefaultDenyComponentsTests（默认全拒）与 ActionRunServiceTests
    /// （五道任一拒绝时执行体零调用）守的。
    /// </summary>
    public static void AssertFiveGates(ChainState chain, ChainFixture fixture)
    {
        var rows = fixture.QueryTraceRows(chain.RequestId);
        Assert.NotEmpty(rows);

        // 第 1–5 步 · 前五条必须是这五道，不能少、不能换序。
        Assert.Equal(GatewayStages, rows.Take(5).Select(r => r.Stage));
        // 前 3 道放行，制度闸未声明依据记跳过，审计是"已记录"（不是放行）。
        Assert.Equal(GatewayOutcomes, rows.Take(5).Select(r => r.Outcome));

        // 五道属于同一个请求：动作名必须与组成请求时那个一致。
        Assert.All(rows, row => Assert.Equal(chain.ActionKey, row.Intent));
    }

    /// <summary>
    /// 覆盖第 6 步。
    ///
    /// 第 6 步 · 交 Validated：五道全过才往下走，网关自己不动手执行。
    ///
    /// 凭什么判断：流水至少有五条记录（五道都在），且没有任何一道给出"拒绝"。
    /// 两条链都会在五道之后继续（一个直接执行、一个进审批），所以"不少于五条"对两条都成立。
    /// 真正区分甲乙两条链的是下一格。
    /// </summary>
    public static void AssertValidated(ChainState chain, ChainFixture fixture)
    {
        var rows = fixture.QueryTraceRows(chain.RequestId);

        // 第 6 步 · 五道记录必须齐，且都在。
        Assert.True(rows.Count >= GatewayStages.Length, "五道闸的记录必须齐全");
        // 第 6 步 · 任一道拒绝，就不会走到这里，也不会留下后续记录。
        Assert.DoesNotContain(rows, row => row.Outcome == "deny");
    }
}
