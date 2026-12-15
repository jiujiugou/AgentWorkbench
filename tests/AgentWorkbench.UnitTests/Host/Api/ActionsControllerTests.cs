using System.Security.Claims;
using System.Text.Json;
using AgentWorkbench.Ports;
using AgentWorkbench.Webapi.Action;
using AgentWorkbench.Webapi.Shared;
using AgentWorkbench.Webapi.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;
using PortsActionResult = AgentWorkbench.Ports.ActionResult;
using AgentWorkbench.Webapi.Api;

namespace AgentWorkbench.UnitTests.Host.Api;

/// <summary>
/// <see cref="ActionsController"/> 的单元测试：被测单元是「查询 / 审批 / 待办」的读与状态转换，
/// 以及每个返回值对应的状态码。服务和存储全部是替身，不起宿主、不碰真库。
/// </summary>
/// <remarks>
/// 写动作的提交不在这个控制器里——唯一入口是工具环的 propose_action，
/// 判据在 EndToEndTests 的动作链上。这里只守控制器的读侧和审批侧。
/// </remarks>
public sealed class ActionsControllerTests
{
    private const string Tenant = "tenant-a";
    private const string UserId = "user-42";

    private sealed record Rig(
        ActionsController Controller,
        Mock<IActionRunAdmin> Service,
        Mock<IActionRunStore> Store,
        Mock<IActionSubjectProvider> Subjects,
        Mock<IActionHistoryQuery> History,
        Mock<IActionSet> ActionSet,
        Mock<IFlowContinuation> Continuation);

    private static Rig Build(
        string? subjectFromPort = "wang",
        string? approverDisplayName = "王工",
        bool authenticated = true,
        bool withTenant = true,
        string? nameIdentifier = UserId)
    {
        var service = new Mock<IActionRunAdmin>();
        var store = new Mock<IActionRunStore>();
        var subjects = new Mock<IActionSubjectProvider>();
        var history = new Mock<IActionHistoryQuery>();
        var actionSet = new Mock<IActionSet>();
        var escrows = new Mock<IEscrowExit>();
        var continuation = new Mock<IFlowContinuation>();

        subjects.SetupGet(s => s.CurrentSubject).Returns(subjectFromPort);
        actionSet.SetupGet(a => a.Name).Returns("ErpActionSet");
        actionSet.SetupGet(a => a.Specs).Returns(new NoSpecs());

        var claims = new List<Claim>();
        if (nameIdentifier is not null) claims.Add(new Claim(ClaimTypes.NameIdentifier, nameIdentifier));
        if (withTenant) claims.Add(new Claim(CurrentUser.TenantIdClaim, Tenant));
        if (approverDisplayName is not null) claims.Add(new Claim(ClaimTypes.GivenName, approverDisplayName));

        var identity = authenticated
            ? new ClaimsIdentity(claims, "test", ClaimTypes.Name, ClaimTypes.Role)
            : new ClaimsIdentity(claims);
        if (approverDisplayName is not null && authenticated)
            identity.AddClaim(new Claim(ClaimTypes.Name, approverDisplayName));

        var controller = new ActionsController(
                service.Object, store.Object, subjects.Object, history.Object,
                new SingleActionSetResolver(actionSet.Object), escrows.Object,
                continuation: continuation.Object)
            .InHttp(new ClaimsPrincipal(identity));

        return new Rig(controller, service, store, subjects, history, actionSet, continuation);
    }

    /// <summary>当前域里没有这个动作键时的注册表（切域后残留的待办就是这种情况）。</summary>
    private sealed class NoSpecs : IActionSpecRegistry
    {
        public ValueTask<ActionSpec?> FindAsync(string actionKey, CancellationToken ct)
            => ValueTask.FromResult<ActionSpec?>(null);

        public ValueTask<IReadOnlyList<ActionSpec>> ListAsync(CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<ActionSpec>>([]);
    }

    private static PortsActionResult Result(string status, string code = "ok") => new(
        "req-1", status, code, null, null, JsonSerializer.SerializeToElement(new { ok = true }));

    // ── 查询 ───────────────────────────────────────────────────

    [Fact]
    public async Task Get_有终态时回_200()
    {
        var rig = Build();
        rig.Store
            .Setup(s => s.LoadResultAsync("req-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result(ActionStatuses.Succeeded));

        var result = await rig.Controller.Get("req-1", CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Equal(200, ok.StatusCode);
    }

    [Fact]
    public async Task Get_仍在待审时回_202_并给出审批归类码()
    {
        var rig = Build();
        rig.Store
            .Setup(s => s.LoadResultAsync("req-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((PortsActionResult?)null);
        rig.Service
            .Setup(s => s.LoadPendingRequestAsync("req-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActionRequest(
                "req-1", "wang", "erp.query",
                JsonDocument.Parse("""{"document_id":"PO-1"}""").RootElement.Clone(), "req-1"));

        var result = await rig.Controller.Get("req-1", CancellationToken.None);

        var accepted = Assert.IsType<AcceptedResult>(result);
        Assert.Contains(ActionRejectionCodes.ApprovalRequired, JsonSerializer.Serialize(accepted.Value));
    }

    [Fact]
    public async Task Get_查不到时回_404_而不是空_200()
    {
        var rig = Build();
        rig.Store
            .Setup(s => s.LoadResultAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PortsActionResult?)null);
        rig.Service
            .Setup(s => s.LoadPendingRequestAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ActionRequest?)null);

        var result = await rig.Controller.Get("missing", CancellationToken.None);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task Recent_把_limit_原样交给历史查询()
    {
        var rig = Build();
        rig.History
            .Setup(h => h.RecentAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        await rig.Controller.Recent(7, CancellationToken.None);

        rig.History.Verify(h => h.RecentAsync(7, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── 审批 ───────────────────────────────────────────────────

    [Fact]
    public async Task Approve_用登录用户的显示名作为审批人()
    {
        // 审批人取自 claim，不信请求体——否则谁都能把自己写成「车间主任」。
        var rig = Build(approverDisplayName: "车间主任·李");
        rig.Service
            .Setup(s => s.ApproveAsync("req-1", "车间主任·李", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result(ActionStatuses.Succeeded));

        await rig.Controller.Approve("req-1", CancellationToken.None);

        rig.Service.Verify(s => s.ApproveAsync("req-1", "车间主任·李", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Approve_已不是待审时回_404()
    {
        var rig = Build();
        rig.Service
            .Setup(s => s.ApproveAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PortsActionResult?)null);

        var result = await rig.Controller.Approve("req-1", CancellationToken.None);

        Assert.IsType<NotFoundObjectResult>(result);
        rig.Continuation.Verify(
            c => c.ContinueAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Approve_批准后触发确定性续跑_服务端自动推进流程()
    {
        // 负控点：删掉控制器里的 ContinueAsync 调用 → 批准后链停在本步，续跑相关断言红。
        var rig = Build();
        rig.Service
            .Setup(s => s.ApproveAsync("req-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result(ActionStatuses.Succeeded));

        var result = await rig.Controller.Approve("req-1", CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        rig.Continuation.Verify(
            c => c.ContinueAsync("req-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Reject_拒绝后触发续跑_让链离开挂起态()
    {
        var rig = Build();
        rig.Service
            .Setup(s => s.RejectAsync("req-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result(ActionStatuses.Rejected));

        await rig.Controller.Reject("req-1", new ActionRejectBody("不同意"), CancellationToken.None);

        rig.Continuation.Verify(
            c => c.ContinueAsync("req-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Reject_空理由时写默认文案_不落空串()
    {
        // 审计里「为什么拒」不能是空白；空白等于没记录。
        var rig = Build();
        rig.Service
            .Setup(s => s.RejectAsync("req-1", "rejected by human", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result(ActionStatuses.Rejected));

        await rig.Controller.Reject("req-1", new ActionRejectBody("   "), CancellationToken.None);

        rig.Service.Verify(s => s.RejectAsync("req-1", "rejected by human", It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── 待办列表 ───────────────────────────────────────────────

    [Fact]
    public async Task Pending_规格缺失时不崩_显示回退到动作键()
    {
        // 审批页必须能显示「有一单待批」，哪怕这个动作键在当前域里已经不存在
        //（切域后残留的待办就是这种情况）。负控点：改成 spec!.DisplayName → 本条抛 NRE。
        var rig = Build();
        rig.Store
            .Setup(s => s.ListCheckpointsAsync(ActionRunStates.PendingApproval, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RunCheckpoint("req-1", ActionRunStates.PendingApproval, "{}", DateTimeOffset.UnixEpoch)]);
        rig.Service
            .Setup(s => s.LoadPendingRequestAsync("req-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActionRequest(
                "req-1", "wang", "erp.query",
                JsonDocument.Parse("""{"document_id":"PO-1"}""").RootElement.Clone(), "req-1"));

        var result = await rig.Controller.Pending(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var json = JsonSerializer.Serialize(ok.Value);
        Assert.Contains("erp.query", json);
        Assert.Contains("\"sideEffecting\":true", json);
        Assert.Contains("ErpActionSet", json);
    }

    // ── 链目录 ─────────────────────────────────────────────────

    /// <summary>
    /// 链目录里的步数必须是真实步骤数。列表查询只取头部、Steps 是空的，
    /// 直接取 Steps.Count 会让每条链都显示 0 步——前端目录页于是看不到步骤。
    /// 负控：把 LoadAsync 去掉、改回 r.Steps.Count，本条断言 stepCount==2 失败。
    /// </summary>
    [Fact]
    public async Task Flows_步数取链详情而不是列表里的空步骤()
    {
        var audit = new Mock<IFlowAuditStore>();
        audit.Setup(a => a.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<FlowAuditRecord>)
            [
                new FlowAuditRecord(
                    "chain-a", "hr.department.provision", "flow_completed",
                    Array.Empty<FlowAuditStep>(), null, "2026-12-15T00:00:00Z"),
            ]);
        audit.Setup(a => a.LoadAsync("chain-a", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FlowAuditRecord(
                "chain-a", "hr.department.provision", "flow_completed",
                [
                    new FlowAuditStep(0, "odoo.hr.department.create", "r-0", ActionStatuses.Succeeded, "14", "{}"),
                    new FlowAuditStep(1, "dolibarr.supplierorder.create", "r-1", ActionStatuses.Succeeded, "3", "{}"),
                ],
                null, "2026-12-15T00:00:00Z"));

        var controller = new ActionsController(
            new Mock<IActionRunAdmin>().Object,
            new Mock<IActionRunStore>().Object,
            new Mock<IActionSubjectProvider>().Object,
            new Mock<IActionHistoryQuery>().Object,
            new SingleActionSetResolver(new Mock<IActionSet>().Object),
            new Mock<IEscrowExit>().Object,
            audit.Object);

        var result = await controller.Flows(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var row = doc.RootElement[0];
        Assert.Equal("chain-a", row.GetProperty("chainId").GetString());
        Assert.Equal("hr.department.provision", row.GetProperty("flowId").GetString());
        Assert.Equal(2, row.GetProperty("stepCount").GetInt32());
    }
}
