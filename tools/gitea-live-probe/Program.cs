using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Gitea;
using AgentWorkbench.Ports;
using AgentWorkbench.GiteaLiveProbe;

// Gitea 系统验证探针：判定全走 GiteaActionSet → ActionRunService → GiteaAdapter → 真 HttpGiteaTransport。
// 外部核对（对方系统里到底几张单）由调用方用 curl 做，本程序只输出「我们的判定」。
// 对照表：docs/系统验证-Gitea.md

var baseUrl = Env("GITEA_LIVE_BASE_URL");
var token = Env("GITEA_LIVE_TOKEN");
var owner = Env("GITEA_LIVE_OWNER", "awadmin");
var repo = Env("GITEA_LIVE_REPO", "aw-live-probe");
var writes = Environment.GetEnvironmentVariable("GITEA_LIVE_ALLOW_WRITES") == "true";

if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
{
    Console.Error.WriteLine("缺 GITEA_LIVE_BASE_URL / GITEA_LIVE_TOKEN");
    return 2;
}

var passed = 0;
var failed = 0;

void Check(string id, string label, bool ok, string detail)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {id} {label} — {detail}");
}

GiteaActionSet Set(bool allowWrites) => new(new GiteaOptions(
    BaseUrl: baseUrl!, Token: token!, DefaultOwner: owner, DefaultRepo: repo,
    AllowWrites: allowWrites));

(ActionRunService Service, InMemoryTraceStore Trace, GiteaActionSet Set) Harness(bool allowWrites)
{
    var set = Set(allowWrites);
    var trace = new InMemoryTraceStore();
    return (new ActionRunService(set, trace, new InMemoryActionRunStore(), trace), trace, set);
}

static ActionRequest Req(string key, string args, string id, string? idem = null)
    => new(id, "wang", key, JsonDocument.Parse(args).RootElement.Clone(), idem);

// ── 1. 接口翻译 ──────────────────────────────────────────────
{
    var (svc, _, set) = Harness(false);
    var r = await svc.RunAsync(Req(GiteaActionSpecs.RepoQueryKey, "{}", "probe-1-repo"), default);
    Check("1.1", "repo.query 真通",
        r.Status == ActionStatuses.Succeeded && r.Code == GiteaSuccessCodes.Read,
        $"status={r.Status} code={r.Code} http={set.Adapter.HttpCallCount}");
    var data = r.Data.GetRawText();
    Check("1.2", "白名单投影不含 email",
        !data.Contains("email", StringComparison.OrdinalIgnoreCase) && data.Contains("state_permissions", StringComparison.OrdinalIgnoreCase),
        $"data={data}");

    var q = await svc.RunAsync(Req(GiteaActionSpecs.IssueQueryKey,
        "{\"number\":999999}", "probe-1-404"), default);
    Check("1.3", "issue.query 404 映射",
        q.Status == ActionStatuses.Failed && q.ErrorCode == GiteaErrorCodes.NotFoundOrForbidden,
        $"status={q.Status} error={q.ErrorCode}");
}

if (writes)
{
    // 1.4 PATCH 201：装置发 issue.close，真适配器必须把 201 当成功。
    var (svc, _, _) = Harness(true);
    var c = await svc.RunAsync(Req(GiteaActionSpecs.IssueCreateKey,
        "{\"title\":\"[AW] 系统验证 PATCH201\"}", "probe-1-patch-create"), default);
    var number = c.ExternalId;
    if (number is not null)
    {
        var close = await svc.RunAsync(Req(GiteaActionSpecs.IssueCloseKey,
            $"{{\"number\":{number}}}", "probe-1-patch-close"), default);
        Check("1.4", "PATCH 201 当成功",
            close.Status == ActionStatuses.Succeeded && close.Code == GiteaSuccessCodes.Closed,
            $"issue #{number} → status={close.Status} code={close.Code}");
    }
    else Check("1.4", "PATCH 201 当成功", false, "建单失败，无号可关");
}
else Console.WriteLine("[SKIP] 1.4 PATCH 201 — 未开写权限");

// ── 2. 六句 ─────────────────────────────────────────────────
string? createdNumber = null;
if (writes)
{
    var (svc, _, set) = Harness(true);
    var c = await svc.RunAsync(Req(GiteaActionSpecs.IssueCreateKey,
        "{\"title\":\"[AW] 系统验证 真API查状态\"}", "probe-2-create"), default);
    createdNumber = c.ExternalId;
    if (createdNumber is not null)
    {
        var q = await svc.RunAsync(Req(GiteaActionSpecs.IssueQueryKey,
            $"{{\"number\":{createdNumber}}}", "probe-2-query"), default);
        var txt = q.Data.GetRawText();
        Check("2.1", "真 API 查状态",
            q.Status == ActionStatuses.Succeeded && txt.Contains("\"state\":\"open\""),
            $"#{createdNumber} status={q.Status} data={txt}");
    }
    else Check("2.1", "真 API 查状态", false, $"建单失败 status={c.Status} code={c.Code}");
}
else Console.WriteLine("[SKIP] 2.1 真 API 查状态 — 未开写权限");

{
    // 2.2 未审批零外呼：GiteaApprovalGate.Approved=false 由独立 ActionSet 注入。
    var set = Set(allowWrites: true);
    set.ApprovalGate.Approved = false;
    var trace = new InMemoryTraceStore();
    var svc = new ActionRunService(set, trace, new InMemoryActionRunStore(), trace);
    var r = await svc.RunAsync(Req(GiteaActionSpecs.IssueCreateKey,
        "{\"title\":\"[AW] 不应建成\"}", "probe-2-noapproval"), default);
    Check("2.2", "未审批零外呼",
        r.Status == ActionStatuses.Rejected && set.Adapter.HttpCallCount == 0,
        $"status={r.Status} code={r.Code} http={set.Adapter.HttpCallCount}");
}

if (writes)
{
    // 2.3 同 request_id 两次：第二次必须终态回放，不产生第二次写。
    var (svc, _, set) = Harness(true);
    var id = "probe-2-idempotent-" + Guid.NewGuid().ToString("N")[..8];
    var request = Req(GiteaActionSpecs.IssueCreateKey,
        "{\"title\":\"[AW] 幂等只一张\"}", id, id);
    var first = await svc.RunAsync(request, default);
    var second = await svc.RunAsync(request, default);
    Check("2.3", "同 request_id 只一条",
        first.Status == ActionStatuses.Succeeded && second.Status == ActionStatuses.Succeeded && set.Adapter.HttpCallCount == 1,
        $"first={first.Status}/{first.Code} second={second.Status}/{second.Code} http={set.Adapter.HttpCallCount} external={first.ExternalId}");
}
else Console.WriteLine("[SKIP] 2.3 同 request_id 只一条 — 未开写权限");

if (writes)
{
    // 2.4 超时只查证不重放：用包裹 transport 只让第一次 POST 超时，其余转发真实例。
    var inner = new HttpGiteaTransport(new GiteaOptions(baseUrl!, token!, owner, repo, AllowWrites: true));
    var timeout = new TimeoutOnceTransport(inner);
    var set = new GiteaActionSet(new GiteaOptions(baseUrl!, token!, owner, repo, AllowWrites: true), timeout);
    var trace = new InMemoryTraceStore();
    var svc = new ActionRunService(set, trace, new InMemoryActionRunStore(), trace);
    var r = await svc.RunAsync(Req(GiteaActionSpecs.IssueCreateKey,
        "{\"title\":\"[AW] 超时查证\"}", "probe-2-timeout"), default);
    Check("2.4", "超时只查证不重放",
        timeout.WriteCalls == 1 && timeout.QueryCalls == 1,
        $"write={timeout.WriteCalls} query={timeout.QueryCalls} status={r.Status} code={r.Code} external={r.ExternalId}（查证打 issues/0 是已知设计缺口）");
}
else Console.WriteLine("[SKIP] 2.4 超时只查证不重放 — 未开写权限");

if (createdNumber is not null)
{
    var (auditSvc, trace, _) = Harness(false);
    await auditSvc.RunAsync(Req(GiteaActionSpecs.RepoQueryKey, "{}", "probe-2-create"), default);
    var trail = await trace.AuditTrailAsync("probe-2-create", default);
    var ok = trail.Count > 0 && trail.All(e =>
        !string.IsNullOrWhiteSpace(e.RequestId) &&
        !string.IsNullOrWhiteSpace(e.Stage) &&
        !string.IsNullOrWhiteSpace(e.Outcome) &&
        !string.IsNullOrWhiteSpace(e.Arguments));
    var withExternal = trail.Count(e => e.ExternalId is not null);
    Check("2.5", "审计五字段", ok,
        $"trail={trail.Count} 四字段齐={ok} 带外部单号={withExternal}（外部核对：单号 #{createdNumber} 用 curl 查）");
}
else Console.WriteLine("[SKIP] 2.5 审计五字段 — 未建单");

// ── 3. 协议假设 ─────────────────────────────────────────────
{
    var bad = new GiteaActionSet(new GiteaOptions(baseUrl!, "wrong-token-000", owner, repo));
    var trace = new InMemoryTraceStore();
    var svc = new ActionRunService(bad, trace, new InMemoryActionRunStore(), trace);
    var r = await svc.RunAsync(Req(GiteaActionSpecs.RepoQueryKey, "{}", "probe-3-401"), default);
    Check("3.1", "401 映射",
        r.Status == ActionStatuses.Failed && r.ErrorCode == GiteaErrorCodes.NotAuthenticated,
        $"status={r.Status} error={r.ErrorCode}");
    Check("3.2", "401 不重试", bad.Adapter.HttpCallCount == 1,
        $"http={bad.Adapter.HttpCallCount}");
}

{
    var (svc2, _, _) = Harness(false);
    var r2 = await svc2.RunAsync(Req(GiteaActionSpecs.RepoQueryKey, "{}", "probe-3-time"), default);
    var data2 = r2.Data.GetRawText();
    Check("3.3", "时间标注按后缀",
        data2.Contains("source-offset-rfc3339", StringComparison.Ordinal) &&
        !data2.Contains("utc-rfc3339", StringComparison.Ordinal),
        $"time_basis 从 ActionResult.Data 读；真件 created_at=+08:00 → source-offset-rfc3339");
}

Console.WriteLine($"\n合计 PASS={passed} FAIL={failed}");
if (createdNumber is not null)
    Console.WriteLine($"外部核对：用 curl 查 #{createdNumber} 并数 ?state=all 总数（跑前基线 N 由调用方记录）");
return failed == 0 ? 0 : 1;

static string Env(string name, string fallback = "")
    => Environment.GetEnvironmentVariable(name) ?? fallback;
