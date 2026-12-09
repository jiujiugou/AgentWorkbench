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
/// <see cref="ActionsController"/> 的单元测试：被测单元是「HTTP 输入 → 域请求」这一层转换，
/// 以及每个返回值对应的状态码。服务和存储全部是替身，不起宿主、不碰真库。
/// </summary>
/// <remarks>
/// 这组守三条：
/// ① 输入身份缺失必须在<b>任何副作用之前</b>拒绝（否则同一句话重放会变成两张单）；
/// ② 主体只从统一身份端口来，请求体里没有这个字段；
/// ③ 状态码映射（Pending → 202 / Rejected → 422 / 其他 → 200）。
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
        Mock<IActionSet> ActionSet);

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
                new SingleActionSetResolver(actionSet.Object), escrows.Object)
            .InHttp(new ClaimsPrincipal(identity));

        return new Rig(controller, service, store, subjects, history, actionSet);
    }

    private static ActionSubmitBody Body(
        string actionKey = "erp.query",
        string? argumentsJson = """{"document_id":"PO-1"}""",
        string? clientMessageId = "msg-1")
        => new(actionKey,
            argumentsJson is null ? null : JsonDocument.Parse(argumentsJson).RootElement.Clone(),
            clientMessageId!);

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

    // ── 输入校验：必须在副作用之前 ──────────────────────────────

    [Fact]
    public async Task 缺_ActionKey_返回_400_且零提交()
    {
        var rig = Build();

        var result = await rig.Controller.Submit(Body(actionKey: "  "), CancellationToken.None);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(400, bad.StatusCode);
        Assert.Contains("action_key_required", JsonSerializer.Serialize(bad.Value));
        rig.Service.Verify(s => s.SubmitDeferredAsync(
            It.IsAny<ActionRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task 缺_ClientMessageId_返回归类码_且零提交()
    {
        // 负控点：删掉 IsPresent(body.ClientMessageId) 这段 → 本条红。
        // 那等于让服务端现编一个号，重放那次会拿到新号，判重表认不出是同一次输入。
        var rig = Build();

        var result = await rig.Controller.Submit(Body(clientMessageId: "   "), CancellationToken.None);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains(InputIdentity.MissingCode, JsonSerializer.Serialize(bad.Value));
        rig.Service.Verify(s => s.SubmitDeferredAsync(
            It.IsAny<ActionRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task 缺归属声明时抛_不静默退化成匿名()
    {
        // 负控点：把 User.Owner() 换成 User.UserId() ?? "anonymous" → 本条红。
        var rig = Build(withTenant: false);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Controller.Submit(Body(), CancellationToken.None));
        rig.Service.Verify(s => s.SubmitDeferredAsync(
            It.IsAny<ActionRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── 主体来源 ───────────────────────────────────────────────

    [Fact]
    public async Task 主体取自统一身份端口()
    {
        var rig = Build(subjectFromPort: "from-port");
        ActionRequest? captured = null;
        rig.Service
            .Setup(s => s.SubmitDeferredAsync(It.IsAny<ActionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActionRequest, CancellationToken>((r, _) => captured = r)
            .ReturnsAsync(Result(ActionStatuses.Pending));

        await rig.Controller.Submit(Body(), CancellationToken.None);

        Assert.NotNull(captured);
        Assert.Equal("from-port", captured!.Subject);
    }

    [Fact]
    public async Task 端口取不到主体时回退到归属用户_id()
    {
        // 端口为 null 表示「拿不到认证名」；这里回退到 UserId 而不是拒绝，
        // 因为归属声明已经由 Owner() 判过——第 2 道闸仍会按 PDP 判它有没有权限。
        var rig = Build(subjectFromPort: null);
        ActionRequest? captured = null;
        rig.Service
            .Setup(s => s.SubmitDeferredAsync(It.IsAny<ActionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActionRequest, CancellationToken>((r, _) => captured = r)
            .ReturnsAsync(Result(ActionStatuses.Pending));

        await rig.Controller.Submit(Body(), CancellationToken.None);

        Assert.Equal(UserId, captured!.Subject);
    }

    [Fact]
    public async Task 请求号由归属与输入标识派生_同输入两次相同()
    {
        // 判重的前提：号在重试之前就稳定。负控点：改成 Guid.NewGuid() → 本条红。
        var rig = Build();
        var seen = new List<string>();
        rig.Service
            .Setup(s => s.SubmitDeferredAsync(It.IsAny<ActionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActionRequest, CancellationToken>((r, _) => seen.Add(r.RequestId))
            .ReturnsAsync(Result(ActionStatuses.Pending));

        await rig.Controller.Submit(Body(), CancellationToken.None);
        await rig.Controller.Submit(Body(), CancellationToken.None);

        Assert.Equal(2, seen.Count);
        Assert.Equal(seen[0], seen[1]);
        Assert.False(string.IsNullOrWhiteSpace(seen[0]));
    }

    [Fact]
    public async Task 请求号同时用作幂等键_不接受客户端自报()
    {
        // ActionRequest 的最后一个参数是幂等键；它必须等于派生出来的请求号，
        // 不能取客户端传来的任何值——那会把判重权交出去。
        var rig = Build();
        ActionRequest? captured = null;
        rig.Service
            .Setup(s => s.SubmitDeferredAsync(It.IsAny<ActionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActionRequest, CancellationToken>((r, _) => captured = r)
            .ReturnsAsync(Result(ActionStatuses.Pending));

        await rig.Controller.Submit(Body(), CancellationToken.None);

        Assert.Equal(captured!.RequestId, captured.IdempotencyKey);
    }

    [Fact]
    public async Task 参数为空时按空对象下发_不是_null()
    {
        // 底座拿到的参数必须始终是一个 JSON 对象；null 会让下游 TryGetProperty 直接抛。
        var rig = Build();
        ActionRequest? captured = null;
        rig.Service
            .Setup(s => s.SubmitDeferredAsync(It.IsAny<ActionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActionRequest, CancellationToken>((r, _) => captured = r)
            .ReturnsAsync(Result(ActionStatuses.Pending));

        await rig.Controller.Submit(Body(argumentsJson: null), CancellationToken.None);

        Assert.Equal(JsonValueKind.Object, captured!.Arguments.ValueKind);
        Assert.Equal("{}", captured.Arguments.GetRawText());
    }

    // ── 状态码映射 ─────────────────────────────────────────────

    [Theory]
    [InlineData(ActionStatuses.Pending, 202)]
    [InlineData(ActionStatuses.Rejected, 422)]
    [InlineData(ActionStatuses.Succeeded, 200)]
    [InlineData(ActionStatuses.Failed, 200)]
    public async Task 提交结果按状态映射到状态码(string status, int expected)
    {
        // 负控点：把 Rejected 也映射成 200 → 前端会把「被规则拒绝」显示成成功。
        var rig = Build();
        rig.Service
            .Setup(s => s.SubmitDeferredAsync(It.IsAny<ActionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result(status));

        var result = await rig.Controller.Submit(Body(), CancellationToken.None);

        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(expected, objectResult.StatusCode);
    }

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
}
