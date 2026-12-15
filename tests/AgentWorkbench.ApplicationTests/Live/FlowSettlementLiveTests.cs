using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.ActionSettlement;
using AgentWorkbench.Dolibarr;
using AgentWorkbench.OdooHr;
using AgentWorkbench.Ports;
using AgentWorkbench.Webapi.Action;
using Xunit;

namespace AgentWorkbench.ApplicationTests.Live;

/// <summary>
/// 跨系统收场的<b>真连</b>验收：Odoo 真建一个部门，Dolibarr 真拒一张采购单，
/// 然后看系统能不能答出「第一步留下了什么、第二步为什么被拒、抵消到哪一步」。
///
/// <para>
/// 为了让第二步<b>确定失败</b>，采购单故意用一个不存在的供应商编号——
/// 这不是造假，现实里最常见的就是「主数据过期」：部门建好了，采购建不出来。
/// 失败原因由 Dolibarr 自己给出，不是我们编的。
/// </para>
///
/// <para>
/// <b>开关（缺一即返回，属「没跑」不是「通过」）</b>：
/// <c>AW_ODOO_WRITE_LIVE=1</c> + <c>AW_ODOO_PASSWORD</c>；
/// <c>AW_DOLIBARR_WRITE_LIVE=1</c> + <c>AW_DOLIBARR_APIKEY</c>。
/// 两个开关都要求显式打开写能力：只有确认「这次允许在真系统里留痕迹」才会跑。
/// </para>
///
/// <para>
/// 收尾：无论断言成败，finally 里都会按部门名归档一次（best-effort）。
/// 换句话说，这个测试在云端留下的唯一痕迹是一个 active=false 的部门记录。
/// </para>
/// </summary>
public sealed class FlowSettlementLiveTests
{
    [Fact]
    public async Task 真连_第二步被拒后补偿第一步_并答得出两边状态()
    {
        var odooPassword = Environment.GetEnvironmentVariable("AW_ODOO_PASSWORD");
        var doliKey = Environment.GetEnvironmentVariable("AW_DOLIBARR_APIKEY");
        if (Environment.GetEnvironmentVariable("AW_ODOO_WRITE_LIVE") != "1" || string.IsNullOrWhiteSpace(odooPassword))
            return;
        if (Environment.GetEnvironmentVariable("AW_DOLIBARR_WRITE_LIVE") != "1" || string.IsNullOrWhiteSpace(doliKey))
            return;

        var departmentName = $"B4-Probe-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";

        var odoo = new OdooHrActionSet(new OdooHrOptions(
            BaseUrl: Environment.GetEnvironmentVariable("AW_ODOO_BASE") ?? "http://127.0.0.1:8069",
            Database: Environment.GetEnvironmentVariable("AW_ODOO_DB") ?? "awodoo",
            Login: Environment.GetEnvironmentVariable("AW_ODOO_LOGIN") ?? "admin",
            Password: odooPassword,
            AllowWrites: true));

        var dolibarr = new DolibarrActionSet(new DolibarrOptions(
            BaseUrl: Environment.GetEnvironmentVariable("AW_DOLIBARR_BASEURL") ?? "http://127.0.0.1:8090",
            ApiKey: doliKey,
            AllowWrites: true));

        var registry = new ActionSetRegistry([odoo, dolibarr]);
        var trace = new InMemoryTraceStore();
        var store = new InMemoryActionRunStore();
        var run = new ActionRunService(registry, trace, store, trace);
        var orchestrator = new ActionOrchestrator(run);
        var settlement = new FlowSettlementService(run, registry);

        var flow = new ActionFlow(
            "hr.department.provision",
            [
                new FlowStep(
                    OdooHrActionSpecs.DepartmentCreateKey,
                    _ => Json(("name", departmentName)),
                    new FlowVerification(
                        OdooHrActionSpecs.DepartmentQueryKey,
                        r => Json(("complete_name", Str(r.Arguments, "name") ?? departmentName)))),
                new FlowStep(
                    DolibarrActionSpecs.OrderCreateKey,
                    h => Json((
                        "supplier_id", 999_999),
                        ("lines", new object[]
                        {
                            new
                            {
                                product_id = int.TryParse(
                                    Environment.GetEnvironmentVariable("AW_DOLIBARR_PRODUCT_ID"), out var pid) ? pid : 1,
                                qty = 1,
                                unit_price = 0,
                                label = "新部门：" + (Str(h.Data, "complete_name") ?? departmentName),
                            },
                        }))),
            ],
            new FlowCompensation(
                OdooHrActionSpecs.DepartmentArchiveKey,
                done =>
                {
                    var externalId = done.Count > 0 ? done[0].Result.ExternalId : null;
                    return int.TryParse(externalId, out var id) && id > 0
                        ? Json(("department_id", id))
                        : Json();
                }));

        ActionResult? created = null;
        var compensated = false;
        try
        {
            // 真系统的写动作都要人点头，所以这里按真实节奏走：
            // 提交 → 挂起 → 批 → 重跑（幂等回放已完成的步骤）→ 再挂起 → 再批 → 收口。
            // 编排无状态，靠的就是「同一请求号重放」；这一段也是那句「不要重试挂起」的实测。
            string StepId(int i) => $"live-b4-step-{i}";

            var first = await orchestrator.SubmitAsync(flow, "wang", "chain-1", StepId, default);
            Assert.Equal(FlowStates.Suspended, first.State);
            var firstApproved = await run.ApproveAsync(first.Stopped!.Request.RequestId, "live-probe", default);
            Assert.Equal(ActionStatuses.Succeeded, firstApproved!.Status);
            created = firstApproved;

            var second = await orchestrator.SubmitAsync(flow, "wang", "chain-1", StepId, default);
            Assert.Equal(FlowStates.Suspended, second.State);
            Assert.Equal(DolibarrActionSpecs.OrderCreateKey, second.Stopped!.ActionKey);

            // 批准第二步 → Dolibarr 用自己给的拒绝理由把它判失败（供应商编号不存在）。
            var secondApproved = await run.ApproveAsync(second.Stopped.Request.RequestId, "live-probe", default);
            Assert.Equal(ActionStatuses.Failed, secondApproved!.Status);

            var result = await orchestrator.SubmitAsync(flow, "wang", "chain-1", StepId, default);

            // ① 第二步必须是对方明确拒绝，而不是超时/托管。
            Assert.Equal(FlowStates.Failed, result.State);
            Assert.NotNull(created);
            Assert.False(string.IsNullOrWhiteSpace(created!.ExternalId));

            var settle = await settlement.SettleAsync(flow, result, "wang", k => $"live-b4-settle-{k}", default);

            // ② 确定失败 → 抵消，且抵消先停在等审批（动作闸不会替人点头）。
            Assert.Equal(SettlementDecisions.Compensate, settle.Decision);
            Assert.Equal(ActionStatuses.Pending, settle.Compensation!.Result.Status);

            // ③ 结案能答三句话。
            var firstStep = Assert.Single(settle.Completed);
            Assert.Equal(firstStep.ExternalId, created.ExternalId);      // 第一步在 Odoo 里是哪个 id
            Assert.Equal(ActionStatuses.Failed, settle.Stopped!.Status); // 第二步在 Dolibarr 里是什么状态
            Assert.False(string.IsNullOrWhiteSpace(settle.Stopped.Code)); // 对方为什么拒

            // ④ 批准后才真的抵消，然后回读对方系统确认 archived。
            var approved = await run.ApproveAsync(settle.Compensation.Result.RequestId, "live-probe", default);
            Assert.Equal(ActionStatuses.Succeeded, approved!.Status);
            compensated = true;

            // 按 id 读，不按名字搜：Odoo 的 search_read 默认只搜 active=true 的记录，
            // 刚归档的部门按 complete_name 根本搜不到——那会让我们误以为「抵消没生效」。
            // 这条也是接第二家系统时最容易踩的一脚：查不到不等于不存在。
            var verify = await run.VerifyOnlyAsync(new ActionRequest(
                "live-b4-verify", "wang", OdooHrActionSpecs.DepartmentQueryKey,
                Json(("department_id", int.Parse(created.ExternalId!, System.Globalization.CultureInfo.InvariantCulture))),
                null), default);

            Assert.Equal(ActionStatuses.Succeeded, verify.Status);
            Assert.False(verify.Data.GetProperty("active").GetBoolean());
        }
        finally
        {
            if (!compensated && created is not null && int.TryParse(created.ExternalId, out var id))
            {
                // best-effort 清理：断言失败时也要把探针部门归档，不在对方系统里留活体。
                await odoo.Executor.ExecuteAsync(
                    OdooHrActionSpecs.DepartmentArchive,
                    new ActionRequest("live-b4-cleanup", "wang",
                        OdooHrActionSpecs.DepartmentArchiveKey, Json(("department_id", id)), null),
                    default);
            }
        }
    }

    private static JsonElement Json(params (string Key, object Value)[] fields)
    {
        var dict = fields.ToDictionary(f => f.Key, f => f.Value);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(dict));
        return doc.RootElement.Clone();
    }

    private static string? Str(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
