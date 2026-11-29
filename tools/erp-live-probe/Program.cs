using System.Diagnostics;
using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Erp;
using AgentWorkbench.Ports;
using AgentWorkbench.Tools.Mcp;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

// ERPNext 只读系统验证探针（对照表：docs/系统验证-ERPNext.md §1–§3、§5）。
//
// 判定全走我们自己的链路：
//   ActionRunService → 四道闸 → ErpActionSet → McpActionExecutor
//   → McpToolInvoker → stdio → frappe_mcp/server.py → 真 ERPNext
//
// 不经过 Host 的 HTTP 层（那需要起整个服务 + 登录 cookie）；这是本轮唯一的边界，
// 如实记在结论里，不当成「HTTP 200」那一条已验。
//
// 凭据只从进程环境读（FRAPPE_URL / FRAPPE_API_KEY / FRAPPE_API_SECRET），不落盘、不打印。

var url = Env("FRAPPE_URL", "https://erpnext-eei-ilm.s.frappe.cloud");
var key = Env("FRAPPE_API_KEY");
var secret = Env("FRAPPE_API_SECRET");
if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(secret))
{
    // 回落本地凭据文件（不进版本库、不打印）。
    const string credPath = @"D:\DownLoad\frappe_api_keys (2).csv";
    if (File.Exists(credPath))
    {
        var rows = File.ReadAllLines(credPath)[1].Split(',');
        // 文件是带引号的 CSV；Split 不会替我们剥引号，带引号送过去会被对方判成认证失败。
        key = rows[0].Trim().Trim('"');
        secret = rows[1].Trim().Trim('"');
    }
}

if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(secret))
{
    Console.Error.WriteLine("缺 FRAPPE_URL / FRAPPE_API_KEY / FRAPPE_API_SECRET");
    return 2;
}

var docName = Env("ERP_LIVE_DOC", "PUR-ORD-2026-00001");
var passed = 0;
var failed = 0;
var skipped = 0;

void Check(string id, string label, bool ok, string detail)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {id} {label} — {detail}");
}

void Skip(string id, string label, string why)
{
    skipped++;
    Console.WriteLine($"[SKIP] {id} {label} — {why}");
}

// ── 装配：真 MCP 链路 ────────────────────────────────────────
var options = new McpOptions
{
    Enabled = true,
    Servers =
    [
        new McpServerOptions
        {
            Name = "erpnext",
            Enabled = true,
            Transport = "stdio",
            Command = Env("ERP_LIVE_PY", @"D:\Code\AgentWorkbench\tools\mcp-erpnext\.venv\Scripts\python.exe"),
            Arguments = [Env("ERP_LIVE_SERVER", @"D:\Code\AgentWorkbench\tools\mcp-erpnext\.venv\Lib\site-packages\frappe_mcp\server.py")],
            InheritEnvironment = true,
            Environment = new Dictionary<string, string>
            {
                ["FRAPPE_URL"] = url,
                ["FRAPPE_API_KEY"] = key,
                ["FRAPPE_API_SECRET"] = secret,
                ["FRAPPE_TIMEOUT"] = "30",
            },
            // 与 appsettings.json 一致：三个工具放行，且都不进模型目录（全部只能由动作闸调用）。
            AllowTools = ["frappe_get_doc", "frappe_create_doc", "frappe_update_doc"],
            TrustedReadOnly = ["frappe_get_doc"],
            ExposeToModel = false,
        },
    ],
};

var registry = new McpToolRegistry(
    new StaticMonitor(options), NullLoggerFactory.Instance, NullLogger<McpToolRegistry>.Instance);

var clock = Stopwatch.StartNew();
await registry.InitializeAsync();
clock.Stop();
Console.WriteLine($"[INFO] MCP 建连 {clock.Elapsed.TotalSeconds:F1}s，工具 {registry.Tools.Count} 个");
foreach (var cap in registry.Capabilities.Values)
    Console.WriteLine($"       {cap.FullName} → {cap.Describe()}");

if (registry.Tools.Count == 0)
{
    Console.Error.WriteLine("MCP 没拉到任何工具，后续判定无意义");
    return 2;
}

var counting = new CountingInvoker(new McpToolInvoker(registry));
var bindings = ErpMcpBindings.All();
var set = new ErpActionSet(new McpActionExecutor(counting, bindings), counting);
var trace = new InMemoryTraceStore();
var service = new ActionRunService(set, trace, new InMemoryActionRunStore(), trace);

static ActionRequest Req(string key, string args, string id)
    => new(id, "wang", key, JsonDocument.Parse(args).RootElement.Clone(), id);

// ── §1 接口与链路 ────────────────────────────────────────────
var q = await service.RunAsync(Req(ErpActionSpecs.QueryKey, $"{{\"document_id\":\"{docName}\"}}", "erp-1-query"), default);
var qData = q.Data.GetRawText();
Check("1.1", "链路真通到真站",
    q.Status == ActionStatuses.Succeeded && !string.IsNullOrWhiteSpace(q.ExternalId) && counting.Calls == 1,
    $"status={q.Status} code={q.Code} external={q.ExternalId} toolCalls={counting.Calls} data={Truncate(qData, 300)}");

Check("1.2", "业务键来自对方 data.name",
    q.ExternalId == docName && ReadString(q.Data, "name") == docName,
    $"external={q.ExternalId} data.name={ReadString(q.Data, "name")}");

// 返回体字段齐全（docstatus / status / supplier / modified / grand_total）
var fieldHits = new[] { "docstatus", "status", "supplier", "modified", "grand_total" }
    .Count(f => qData.Contains($"\"{f}\"", StringComparison.Ordinal));
Check("1.3", "返回真单全字段",
    fieldHits == 5,
    $"命中 {fieldHits}/5 字段");

// 外部核对（curl）由调用方单独做；这里只打印对方单号，供核对用。
Console.WriteLine($"[INFO] 外部核对：curl GET /api/resource/Purchase Order/{q.ExternalId}");

var notFound = await service.RunAsync(
    Req(ErpActionSpecs.QueryKey, "{\"document_id\":\"PUR-ORD-9999-99999\"}", "erp-1-404"), default);
Check("1.4", "不存在单不冒充成功",
    notFound.Status == ActionStatuses.Failed && !string.IsNullOrWhiteSpace(notFound.ErrorCode),
    $"status={notFound.Status} error={notFound.ErrorCode}");

var before = counting.Calls;
var overrideCall = await service.RunAsync(
    Req(ErpActionSpecs.QueryKey, $"{{\"document_id\":\"{docName}\",\"doctype\":\"User\"}}", "erp-1-override"), default);
Check("1.5", "doctype 不可被请求覆盖",
    overrideCall.Status == ActionStatuses.Failed
    && overrideCall.ErrorCode == McpActionCodes.InvalidArguments
    && counting.Calls == before,
    $"status={overrideCall.Status} error={overrideCall.ErrorCode} 新增外呼={counting.Calls - before}");

// ── §3 未审批零外呼（不产生写）───────────────────────────────
// Approved=false + RequiresApproval=true → 挂起，执行体一次都不该被调用。
var beforeNoApproval = counting.Calls;
set.ApprovalGate.Approved = false;
var unapproved = await service.RunAsync(
    Req(ErpActionSpecs.SubmitKey, $"{{\"document_id\":\"{docName}\",\"amount\":51}}", "erp-3-noapproval"), default);
Check("3.2", "未审批零外呼",
    unapproved.Status == ActionStatuses.Rejected
    && unapproved.ErrorCode == ActionRejectionCodes.ApprovalDenied
    && counting.Calls == beforeNoApproval,
    $"status={unapproved.Status} code={unapproved.ErrorCode} 新增外呼={counting.Calls - beforeNoApproval}");
set.ApprovalGate.Approved = true;

// ── §3 审计（只读动作的轨迹四字段）───────────────────────────
var trail = await trace.AuditTrailAsync("erp-1-query", default);
var fourOk = trail.Count > 0 && trail.All(e =>
    !string.IsNullOrWhiteSpace(e.RequestId)
    && !string.IsNullOrWhiteSpace(e.Stage)
    && !string.IsNullOrWhiteSpace(e.Outcome)
    && !string.IsNullOrWhiteSpace(e.Arguments));
Check("3.5a", "审计四字段齐全",
    fourOk,
    $"轨迹 {trail.Count} 条：{string.Join(" / ", trail.Select(e => $"{e.Stage}:{e.Outcome}"))}");
Skip("3.5b", "审计五字段（依据哪条规则 / approver / externalId）",
    "只读动作不触发业务规则与审批；approver 与 EvidenceRef 需写动作才产生");

// ── 写链路：我们的层在真站建单 → 提交 → 取消 ────────────────
// 只有显式打开才跑；每步都走绑定与字段闸，不直连 REST。
if (Env("ERP_LIVE_ALLOW_WRITES") == "true")
{
    var stamp = DateTime.Now.ToString("HHmmss");
    var draftId = $"erp-live-draft-{stamp}";

    // supplier + items 由绑定放行，行内只允许 item_code/qty/rate/warehouse/uom/schedule_date/conversion_factor。
    var draftArgs = $$"""
        {"document_id":"{{draftId}}","amount":50,"supplier":"AW Test Supplier",
         "items":[{"item_code":"AW-PART-001","qty":10,"rate":5,"warehouse":"Stores - 1",
                   "schedule_date":"2026-11-28","uom":"Nos","conversion_factor":1}]}
        """;
    var draft = await service.RunAsync(Req(ErpActionSpecs.DraftKey, draftArgs, draftId), default);
    var newPo = draft.ExternalId;
    Check("2.1", "erp.draft 经绑定建真草稿",
        draft.Status == ActionStatuses.Succeeded && !string.IsNullOrWhiteSpace(newPo),
        $"status={draft.Status} code={draft.Code} external={newPo}");

    if (newPo is null)
    {
        Console.WriteLine($"       draft.Data={Truncate(draft.Data.GetRawText(), 300)}");
    }
    else
    {
        var back0 = await service.RunAsync(
            Req(ErpActionSpecs.QueryKey, $"{{\"document_id\":\"{newPo}\"}}", $"erp-2-q0-{stamp}"), default);
        Check("2.2", "草稿 docstatus=0",
            back0.Status == ActionStatuses.Succeeded && ReadInt(back0.Data, "docstatus") == 0,
            $"docstatus={ReadInt(back0.Data, "docstatus")}");

        var submitted = await service.RunAsync(
            Req(ErpActionSpecs.SubmitKey, $"{{\"document_id\":\"{newPo}\",\"amount\":50}}", $"erp-2-submit-{stamp}"), default);
        Check("2.3", "erp.submit 提交成功", submitted.Status == ActionStatuses.Succeeded,
            $"status={submitted.Status} code={submitted.Code}");

        var back1 = await service.RunAsync(
            Req(ErpActionSpecs.QueryKey, $"{{\"document_id\":\"{newPo}\"}}", $"erp-2-q1-{stamp}"), default);
        Check("2.4", "提交后 docstatus=1",
            back1.Status == ActionStatuses.Succeeded && ReadInt(back1.Data, "docstatus") == 1,
            $"docstatus={ReadInt(back1.Data, "docstatus")} status={ReadString(back1.Data, "status")}");

        var cancelled = await service.RunAsync(
            Req(ErpActionSpecs.CancelKey, $"{{\"document_id\":\"{newPo}\",\"reason\":\"探针验证后取消\"}}", $"erp-2-cancel-{stamp}"), default);
        Check("2.5", "erp.cancel 取消成功", cancelled.Status == ActionStatuses.Succeeded,
            $"status={cancelled.Status} code={cancelled.Code}");

        var back2 = await service.RunAsync(
            Req(ErpActionSpecs.QueryKey, $"{{\"document_id\":\"{newPo}\"}}", $"erp-2-q2-{stamp}"), default);
        Check("2.6", "取消后 docstatus=2",
            back2.Status == ActionStatuses.Succeeded && ReadInt(back2.Data, "docstatus") == 2,
            $"docstatus={ReadInt(back2.Data, "docstatus")} status={ReadString(back2.Data, "status")}");

        // ── 8. 同 request_id 两次：只有一张单、第二次不外呼 ──────
        var idemId = $"erp-live-idem-{stamp}";
        var idemArgs = $$"""
            {"document_id":"{{idemId}}","amount":7,"supplier":"AW Test Supplier",
             "items":[{"item_code":"AW-PART-001","qty":7,"rate":1,"warehouse":"Stores - 1",
                       "schedule_date":"2026-11-28","uom":"Nos","conversion_factor":1}]}
            """;
        var first = await service.RunAsync(Req(ErpActionSpecs.DraftKey, idemArgs, idemId), default);
        var callsAfterFirst = counting.Calls;
        var second = await service.RunAsync(Req(ErpActionSpecs.DraftKey, idemArgs, idemId), default);
        Check("2.8", "同 request_id 只一条（第二次零外呼）",
            first.Status == ActionStatuses.Succeeded
            && second.Status == first.Status
            && second.ExternalId == first.ExternalId
            && counting.Calls == callsAfterFirst,
            $"first={first.Status}/{first.ExternalId} second={second.Status}/{second.ExternalId} "
            + $"新增外呼={counting.Calls - callsAfterFirst}");

        if (first.ExternalId is { } idemPo)
        {
            // 草稿不能直接取消（Frappe 要求先提交），所以先提交再取消，别留一张半成品在站上。
            await service.RunAsync(Req(ErpActionSpecs.SubmitKey,
                $$"""{"document_id":"{{idemPo}}","amount":7}""", $"erp-2-idem-submit-{stamp}"), default);
            var idemCancel = await service.RunAsync(Req(ErpActionSpecs.CancelKey,
                $$"""{"document_id":"{{idemPo}}","reason":"幂等探针清理"}""", $"erp-2-idem-cancel-{stamp}"), default);
            Console.WriteLine($"[INFO] 幂等探针建的单 {idemPo} 收口：{idemCancel.Status}");
        }

        // ── 9. 审计：这条写链路产生的轨迹必须四字段齐 ────────────
        var writeTrail = await trace.AuditTrailAsync(draftId, default);
        var writeOk = writeTrail.Count > 0 && writeTrail.All(e =>
            !string.IsNullOrWhiteSpace(e.RequestId)
            && !string.IsNullOrWhiteSpace(e.Stage)
            && !string.IsNullOrWhiteSpace(e.Outcome)
            && !string.IsNullOrWhiteSpace(e.Arguments));
        Check("2.7", "写链路审计四字段齐", writeOk,
            $"轨迹 {writeTrail.Count} 条：{string.Join(" / ", writeTrail.Select(e => $"{e.Stage}:{e.Outcome}"))}");
        Console.WriteLine($"[INFO] 本次建的单：{newPo}（已取消，记录留在站上）");
    }
}
else
{
    Skip("2.x", "draft / submit / cancel", "未设 ERP_LIVE_ALLOW_WRITES=true（共享站不默认写）");
}

// ── 3. 第二个业务对象：收货单（PO → PR 跨对象）──────────────
string? chainPo = null;
string? chainPr = null;
string? chainPe = null;
decimal? chainPaid = null;
if (Env("ERP_LIVE_ALLOW_WRITES") == "true")
{
    var stamp2 = DateTime.Now.ToString("HHmmss");

    // 先建一张属于本次运行的采购单。
    // 为什么不再借用站上的固定单：链上四环都是消耗性的（收货吃待收量、开票吃已收未开、
    // 付款吃未结），借一张历史单跑第二次就会被自己的守卫拒掉 —— 探针必须可重跑，
    // 否则「上次跑过」会变成一种隐形的失败原因。
    var poIntent = $"erp-3-po-intent-{stamp2}";
    const decimal chainQty = 10m;
    const decimal chainRate = 4.5m;
    var chainAmount = chainQty * chainRate;

    // schedule_date 是 Frappe 对采购明细的必填项（交期），不是我们的业务字段；
    // 缺它会被对方拒绝，而拒绝原因只出现在返回体里 —— 所以下面把返回体打出来。
    var scheduleDate = DateTime.Now.ToString("yyyy-MM-dd");
    var poDraftArgs = $$"""
        {"document_id":"{{poIntent}}","amount":{{chainAmount}},"supplier":"AW Test Supplier",
         "items":[{"item_code":"AW-PART-001","qty":{{chainQty}},"rate":{{chainRate}},
                   "warehouse":"Stores - 1","schedule_date":"{{scheduleDate}}"}]}
        """;
    var poDraft = await service.RunAsync(Req(ErpActionSpecs.DraftKey, poDraftArgs, poIntent), default);
    // 提交要的是对方的单号，不是我们的意图编号 —— 草稿返回的 data.name 才是业务键。
    var draftedPo = poDraft.ExternalId;
    var poSubmit = draftedPo is null
        ? poDraft
        : await service.RunAsync(
            Req(ErpActionSpecs.SubmitKey, $"{{\"document_id\":\"{draftedPo}\",\"amount\":{chainAmount}}}",
                $"{poIntent}-submit"), default);
    chainPo = poSubmit.ExternalId;
    Check("3.0", "链上起点：本次自建采购单",
        poDraft.Status == ActionStatuses.Succeeded && poSubmit.Status == ActionStatuses.Succeeded
        && chainPo is not null,
        $"draft={poDraft.Status}/{poDraft.Code} submit={poSubmit.Status}/{poSubmit.Code} po={chainPo} "
        + $"draftMsg={Truncate(poDraft.Data.GetRawText(), 300)} submitMsg={Truncate(poSubmit.Data.GetRawText(), 300)}");

    if (chainPo is null)
    {
        Skip("3.1", "收货单链路", "自建采购单没成功，后续四环无从开始");
    }
    else
    {
        var poResp = await service.RunAsync(
            Req(ErpActionSpecs.QueryKey, $"{{\"document_id\":\"{chainPo}\"}}", $"erp-3-q-{stamp2}"), default);
        var row = FirstItemRow(poResp.Data);

        if (row is null)
        {
            Skip("3.1", "收货单链路", "刚建的采购单取不到明细行 ID");
        }
        else
        {
            var (rowId, itemCode, rate, warehouse) = row.Value;
            Console.WriteLine($"[INFO] 本次采购单 {chainPo} 行 ID：{rowId}（{itemCode} @ {rate}，仓 {warehouse}）");

            var intentId = $"erp-3-pr-intent-{stamp2}";
            var prArgs = $$"""
                {"document_id":"{{intentId}}","supplier":"AW Test Supplier",
                 "items":[{"item_code":"{{itemCode}}","qty":{{chainQty}},"rate":{{rate}},"warehouse":"{{warehouse}}",
                           "purchase_order":"{{chainPo}}","purchase_order_item":"{{rowId}}"}]}
                """;
            var pr = await service.RunAsync(Req(ErpActionSpecs.ReceiptCreateKey, prArgs, intentId), default);
            var prName = pr.ExternalId;
            chainPr = prName;
            Check("3.1", "erp.pr.create 建收货单",
                pr.Status == ActionStatuses.Succeeded && prName is not null,
                $"status={pr.Status} code={pr.Code} external={prName} msg={Truncate(pr.Data.GetRawText(), 220)}");

            // 负控：收超过订购量，必须被我们自己的守卫拒
            var overIntent = $"{intentId}-over";
            var overArgs = $$"""
                {"document_id":"{{overIntent}}","supplier":"AW Test Supplier",
                 "items":[{"item_code":"{{itemCode}}","qty":{{chainQty + 1000m}},"rate":{{rate}},
                           "purchase_order":"{{chainPo}}","purchase_order_item":"{{rowId}}"}]}
                """;
            var over = await service.RunAsync(
                Req(ErpActionSpecs.ReceiptCreateKey, overArgs, overIntent), default);
            Check("3.4", "超收被上游守卫拒（负控）",
                over.Status == ActionStatuses.Rejected && over.Code == ErpLimitCodes.ReceiptExceedsPending,
                $"status={over.Status} code={over.Code} msg={Truncate(over.Data.GetRawText(), 200)}");

            if (prName is not null)
            {
                var prSubmit = await service.RunAsync(
                    Req(ErpActionSpecs.ReceiptSubmitKey, $"{{\"document_id\":\"{prName}\"}}",
                        $"erp-3-pr-submit-{stamp2}"), default);
            Check("3.2", "erp.pr.submit 提交收货单", prSubmit.Status == ActionStatuses.Succeeded,
                $"status={prSubmit.Status} code={prSubmit.Code}");

            // 跨对象核对：本次采购单的 per_received 应该被刚刚的收货推进（10/10 = 100%）。
            var after = await service.RunAsync(
                Req(ErpActionSpecs.QueryKey, $"{{\"document_id\":\"{chainPo}\"}}", $"erp-3-q2-{stamp2}"), default);
            var perReceived = ReadDecimal(after.Data, "per_received");
            var status = ReadString(after.Data, "status");
            Check("3.3", "采购单 per_received 被收货推进", perReceived > 0,
                $"per_received={perReceived} status={status}");

                Console.WriteLine($"[INFO] 本次建的收货单：{prName}（已提交，留在站上）");
            }
        }
    }
}

// ── §4 采购发票（第三个业务对象）─────────────────────────────
string? invoicedDoc = null;
string? invoiceSupplier = null;
if (chainPo is null)
{
    Skip("4.1", "采购发票链路", "§3 没产出本次采购单");
    Skip("5.1", "付款链路", "同上");
}
else
{
    var poName = chainPo;
    var stamp4 = DateTime.Now.ToString("HHmmss");
    var poResp4 = await service.RunAsync(
        Req(ErpActionSpecs.QueryKey, $"{{\"document_id\":\"{poName}\"}}", $"erp-4-q-{stamp4}"), default);
    var row4 = FirstItemRow(poResp4.Data);

    if (row4 is null)
    {
        Skip("4.1", "采购发票链路", "采购单没有明细行，无法取行 ID");
    }
    else
    {
        var (rowId, itemCode, rate, warehouse) = row4.Value;
        var (receivedQty, billedAmt) = RowProgress(poResp4.Data);
        var billable = rate > 0 ? receivedQty - billedAmt / rate : 0m;
        Console.WriteLine(
            $"[INFO] 行 {rowId}：已收 {receivedQty}，已开票金额 {billedAmt}（rate={rate}）→ 可开 {billable}");

        if (billable <= 0)
        {
            Skip("4.1", "采购发票链路", "该行没有可开票数量，先跑 §3 收货");
        }
        else
        {
            // 4.1 建发票：行 ID 字段叫 po_detail（与收货单的 purchase_order_item 不同）
            var intentId = $"erp-4-pi-intent-{stamp4}";
            var piArgs = $$"""
                {"document_id":"{{intentId}}","supplier":"AW Test Supplier",
                 "items":[{"item_code":"{{itemCode}}","qty":{{billable}},"rate":{{rate}},"warehouse":"{{warehouse}}",
                           "purchase_order":"{{poName}}","po_detail":"{{rowId}}"}]}
                """;
            var pi = await service.RunAsync(Req(ErpActionSpecs.InvoiceCreateKey, piArgs, intentId), default);
            var piName = pi.ExternalId;
            Check("4.1", "erp.pi.create 建采购发票",
                pi.Status == ActionStatuses.Succeeded && piName is not null,
                $"status={pi.Status} code={pi.Code} external={piName} msg={Truncate(pi.Data.GetRawText(), 220)}");

            // 4.2 负控：开票量远超可开量，必须被我们自己的上游守卫拒（不是靠对方兜底）
            var overQty = billable + 1000m;
            var overIntent = $"{intentId}-over";
            var overArgs = $$"""
                {"document_id":"{{overIntent}}","supplier":"AW Test Supplier",
                 "items":[{"item_code":"{{itemCode}}","qty":{{overQty}},"rate":{{rate}},
                           "purchase_order":"{{poName}}","po_detail":"{{rowId}}"}]}
                """;
            var over = await service.RunAsync(
                Req(ErpActionSpecs.InvoiceCreateKey, overArgs, overIntent), default);
            Check("4.2", "超开票被上游守卫拒（负控）",
                over.Status == ActionStatuses.Rejected && over.Code == ErpLimitCodes.InvoiceExceedsReceived,
                $"status={over.Status} code={over.Code} msg={Truncate(over.Data.GetRawText(), 200)}");

            if (piName is not null)
            {
                var piSubmit = await service.RunAsync(
                    Req(ErpActionSpecs.InvoiceSubmitKey, $"{{\"document_id\":\"{piName}\"}}",
                        $"erp-4-pi-submit-{stamp4}"), default);
                Check("4.3", "erp.pi.submit 提交发票", piSubmit.Status == ActionStatuses.Succeeded,
                    $"status={piSubmit.Status} code={piSubmit.Code}");

                var afterPi = await service.RunAsync(
                    Req(ErpActionSpecs.InvoiceQueryKey, $"{{\"document_id\":\"{piName}\"}}", $"erp-4-q2-{stamp4}"), default);
                var docStatus = ReadInt(afterPi.Data, "docstatus");
                var outstanding = ReadDecimal(afterPi.Data, "outstanding_amount");
                Check("4.4", "发票提交后形成应付（outstanding > 0）",
                    docStatus == 1 && outstanding > 0,
                    $"docstatus={docStatus} outstanding={outstanding}");

                // 跨对象核对：采购单的 per_billed 应该被推进
                var poAfter = await service.RunAsync(
                    Req(ErpActionSpecs.QueryKey, $"{{\"document_id\":\"{poName}\"}}", $"erp-4-q3-{stamp4}"), default);
                Check("4.5", "采购单 per_billed 被开票推进",
                    ReadDecimal(poAfter.Data, "per_billed") > 0,
                    $"per_billed={ReadDecimal(poAfter.Data, "per_billed")} status={ReadString(poAfter.Data, "status")}");

                invoicedDoc = piName;
                invoiceSupplier = ReadString(afterPi.Data, "supplier");
                Console.WriteLine($"[INFO] 本次建的发票：{piName}（供应商 {invoiceSupplier}，已提交，留在站上）");
            }
        }
    }
}

// ── §5 付款单（第四个业务对象）───────────────────────────────
if (invoicedDoc is null || invoiceSupplier is null)
{
    Skip("5.1", "超付负控", "上一节没有产出已提交的发票");
    Skip("5.2", "对象不一致负控", "同上");
    Skip("5.3", "erp.pe.create 建付款单", "同上");
    Skip("5.4", "erp.pe.submit 提交付款单", "同上");
    Skip("5.5", "付款后发票未结归零", "同上");
}
else
{
    var stamp5 = DateTime.Now.ToString("HHmmss");
    var piResp5 = await service.RunAsync(
        Req(ErpActionSpecs.InvoiceQueryKey, $"{{\"document_id\":\"{invoicedDoc}\"}}", $"erp-5-q-{stamp5}"), default);
    var outstanding = ReadDecimal(piResp5.Data, "outstanding_amount");
    Console.WriteLine($"[INFO] 发票 {invoicedDoc} 未结 {outstanding}（供应商 {invoiceSupplier}）");

    if (outstanding <= 0)
    {
        Skip("5.1", "超付负控", "发票已无未结金额");
        Skip("5.2", "对象不一致负控", "同上");
        Skip("5.3", "erp.pe.create 建付款单", "同上");
        Skip("5.4", "erp.pe.submit 提交付款单", "同上");
        Skip("5.5", "付款后发票未结归零", "同上");
    }
    else
    {
        // 5.1 负控：核销额超过未结，必须被我们自己的守卫拒
        var overAmount = outstanding + 1000m;
        var overIntent = $"erp-5-pe-over-{stamp5}";
        var overArgs = $$"""
            {"document_id":"{{overIntent}}","party":"{{invoiceSupplier}}","paid_amount":{{overAmount}},
             "received_amount":{{overAmount}},
             "references":[{"reference_doctype":"Purchase Invoice","reference_name":"{{invoicedDoc}}",
                            "allocated_amount":{{overAmount}}}]}
            """;
        var over = await service.RunAsync(
            Req(ErpActionSpecs.PaymentCreateKey, overArgs, overIntent), default);
        Check("5.1", "超付被上游守卫拒（负控）",
            over.Status == ActionStatuses.Rejected && over.Code == ErpLimitCodes.PaymentExceedsOutstanding,
            $"status={over.Status} code={over.Code} msg={Truncate(over.Data.GetRawText(), 200)}");

        // 5.2 负控：核销别家的发票，必须被「付款对象与供应商一致」这条拒
        var mismatchIntent = $"erp-5-pe-mismatch-{stamp5}";
        var mismatchArgs = $$"""
            {"document_id":"{{mismatchIntent}}","party":"AW Supplier Hardware","paid_amount":{{outstanding}},
             "received_amount":{{outstanding}},
             "references":[{"reference_doctype":"Purchase Invoice","reference_name":"{{invoicedDoc}}",
                            "allocated_amount":{{outstanding}}}]}
            """;
        var mismatch = await service.RunAsync(
            Req(ErpActionSpecs.PaymentCreateKey, mismatchArgs, mismatchIntent), default);
        Check("5.2", "付给别家却核销本单被拒（负控）",
            mismatch.Status == ActionStatuses.Rejected && mismatch.Code == ErpLimitCodes.PaymentPartyMismatch,
            $"status={mismatch.Status} code={mismatch.Code} msg={Truncate(mismatch.Data.GetRawText(), 200)}");

        // 5.3 付款：金额正好等于未结
        var payIntent = $"erp-5-pe-intent-{stamp5}";
        var payArgs = $$"""
            {"document_id":"{{payIntent}}","party":"{{invoiceSupplier}}","paid_amount":{{outstanding}},
             "received_amount":{{outstanding}},
             "references":[{"reference_doctype":"Purchase Invoice","reference_name":"{{invoicedDoc}}",
                            "allocated_amount":{{outstanding}}}]}
            """;
        var pay = await service.RunAsync(Req(ErpActionSpecs.PaymentCreateKey, payArgs, payIntent), default);
        var payName = pay.ExternalId;
        chainPe = payName;
        chainPaid = outstanding;
        Check("5.3", "erp.pe.create 建付款单",
            pay.Status == ActionStatuses.Succeeded && payName is not null,
            $"status={pay.Status} code={pay.Code} external={payName} msg={Truncate(pay.Data.GetRawText(), 1200)}");

        if (payName is not null)
        {
            var paySubmit = await service.RunAsync(
                Req(ErpActionSpecs.PaymentSubmitKey,
                    $"{{\"document_id\":\"{payName}\",\"paid_amount\":{outstanding}}}",
                    $"erp-5-pe-submit-{stamp5}"), default);
            Check("5.4", "erp.pe.submit 提交付款单", paySubmit.Status == ActionStatuses.Succeeded,
                $"status={paySubmit.Status} code={paySubmit.Code} msg={Truncate(paySubmit.Data.GetRawText(), 200)}");

            // 跨对象核对：发票未结应该归零
            var piAfter = await service.RunAsync(
                Req(ErpActionSpecs.InvoiceQueryKey, $"{{\"document_id\":\"{invoicedDoc}\"}}", $"erp-5-q2-{stamp5}"), default);
            var after = ReadDecimal(piAfter.Data, "outstanding_amount");
            Check("5.5", "付款后发票未结归零",
                Math.Abs(after) < 0.01m,
                $"outstanding {outstanding} → {after}");

            Console.WriteLine($"[INFO] 本次建的付款单：{payName}（已提交，留在站上）");
        }
    }
}

// ── §7 逆序取消：付款 → 发票 → 收货 → 采购单 ────────────────
if (chainPe is null || chainPr is null || invoicedDoc is null || chainPaid is null)
{
    Skip("7.1", "取消链", "本轮没有走完四环，没有可取消的单据");
}
else
{
    var stamp7 = DateTime.Now.ToString("HHmmss");
    string Reason(string what) => $"系统验证-逆序取消-{what}-{stamp7}";

    // 7.1 取消付款单：docstatus 必须从 1 变 2
    var peCancel = await service.RunAsync(
        Req(ErpActionSpecs.PaymentCancelKey,
            $"{{\"document_id\":\"{chainPe}\",\"reason\":\"{Reason("付款")}\"}}",
            $"erp-7-pe-cancel-{stamp7}"), default);
    Check("7.1", "erp.pe.cancel 取消付款单",
        peCancel.Status == ActionStatuses.Succeeded,
        $"status={peCancel.Status} code={peCancel.Code} msg={Truncate(peCancel.Data.GetRawText(), 250)}");

    // 7.2 关键核对：单子上 docstatus=2 不算完成，发票未结必须真的回去
    var piAfterPeCancel = await service.RunAsync(
        Req(ErpActionSpecs.InvoiceQueryKey,
            $"{{\"document_id\":\"{invoicedDoc}\"}}", $"erp-7-q-pi-{stamp7}"), default);
    var restored = ReadDecimal(piAfterPeCancel.Data, "outstanding_amount");
    Check("7.2", "取消付款后发票未结还原（不只是改状态）",
        Math.Abs(restored - chainPaid.Value) < 0.01m,
        $"outstanding {0m} → {restored}，期望回到 {chainPaid}");

    // 7.3 取消发票
    var piCancel = await service.RunAsync(
        Req(ErpActionSpecs.InvoiceCancelKey,
            $"{{\"document_id\":\"{invoicedDoc}\",\"reason\":\"{Reason("发票")}\"}}",
            $"erp-7-pi-cancel-{stamp7}"), default);
    Check("7.3", "erp.pi.cancel 取消发票",
        piCancel.Status == ActionStatuses.Succeeded,
        $"status={piCancel.Status} code={piCancel.Code} msg={Truncate(piCancel.Data.GetRawText(), 250)}");

    // 7.4 回查采购单：per_billed 应回退
    var poAfterPiCancel = await service.RunAsync(
        Req(ErpActionSpecs.QueryKey, $"{{\"document_id\":\"{chainPo}\"}}", $"erp-7-q-po1-{stamp7}"), default);
    var perBilledAfter = ReadDecimal(poAfterPiCancel.Data, "per_billed");
    Check("7.4", "取消发票后采购单 per_billed 回退",
        perBilledAfter < 0.01m,
        $"per_billed={perBilledAfter}");

    // 7.5 取消收货单
    var prCancel = await service.RunAsync(
        Req(ErpActionSpecs.ReceiptCancelKey,
            $"{{\"document_id\":\"{chainPr}\",\"reason\":\"{Reason("收货")}\"}}",
            $"erp-7-pr-cancel-{stamp7}"), default);
    Check("7.5", "erp.pr.cancel 取消收货单",
        prCancel.Status == ActionStatuses.Succeeded,
        $"status={prCancel.Status} code={prCancel.Code} msg={Truncate(prCancel.Data.GetRawText(), 250)}");

    // 7.6 回查采购单：per_received 应回退
    var poAfterPrCancel = await service.RunAsync(
        Req(ErpActionSpecs.QueryKey, $"{{\"document_id\":\"{chainPo}\"}}", $"erp-7-q-po2-{stamp7}"), default);
    var perReceivedAfter = ReadDecimal(poAfterPrCancel.Data, "per_received");
    Check("7.6", "取消收货后采购单 per_received 回退",
        perReceivedAfter < 0.01m,
        $"per_received={perReceivedAfter}");

    // 7.7 最后取消采购单
    var poCancel = await service.RunAsync(
        Req(ErpActionSpecs.CancelKey,
            $"{{\"document_id\":\"{chainPo}\",\"reason\":\"{Reason("采购单")}\"}}",
            $"erp-7-po-cancel-{stamp7}"), default);
    Check("7.7", "erp.cancel 取消采购单",
        poCancel.Status == ActionStatuses.Succeeded,
        $"status={poCancel.Status} code={poCancel.Code}");

    var poFinal = await service.RunAsync(
        Req(ErpActionSpecs.QueryKey, $"{{\"document_id\":\"{chainPo}\"}}", $"erp-7-q-po3-{stamp7}"), default);
    Check("7.8", "采购单最终 docstatus=2",
        ReadInt(poFinal.Data, "docstatus") == 2,
        $"docstatus={ReadInt(poFinal.Data, "docstatus")}");
}

// ── §8 部分收货：待收量随每次收货递减 ───────────────────────
if (Env("ERP_LIVE_ALLOW_WRITES") != "true")
{
    Skip("8.1", "部分收货", "未设 ERP_LIVE_ALLOW_WRITES=true");
}
else
{
    var stamp8 = DateTime.Now.ToString("HHmmss");
    var poIntent = $"erp-8-po-intent-{stamp8}";
    const decimal totalQty = 10m;
    const decimal rate8 = 4.5m;
    var amount8 = totalQty * rate8;
    var date8 = DateTime.Now.ToString("yyyy-MM-dd");

    // 8.1 新建一张只用于部分收货的采购单（10 件）
    var draft8 = await service.RunAsync(
        Req(ErpActionSpecs.DraftKey, $$"""
            {"document_id":"{{poIntent}}","amount":{{amount8}},"supplier":"AW Test Supplier",
             "items":[{"item_code":"AW-PART-001","qty":{{totalQty}},"rate":{{rate8}},
                       "warehouse":"Stores - 1","schedule_date":"{{date8}}"}]}
            """, poIntent), default);
    var po8 = draft8.ExternalId;
    var submit8 = po8 is null ? draft8 : await service.RunAsync(
        Req(ErpActionSpecs.SubmitKey, $"{{\"document_id\":\"{po8}\",\"amount\":{amount8}}}",
            $"{poIntent}-submit"), default);
    Check("8.1", "部分收货起点：建 10 件采购单",
        submit8.Status == ActionStatuses.Succeeded && po8 is not null,
        $"po={po8} status={submit8.Status} code={submit8.Code}");

    if (po8 is null)
    {
        Skip("8.2", "部分收货", "采购单没建成");
    }
    else
    {
        var q8 = await service.RunAsync(
            Req(ErpActionSpecs.QueryKey, $"{{\"document_id\":\"{po8}\"}}", $"erp-8-q-{stamp8}"), default);
        var row8 = FirstItemRow(q8.Data);
        if (row8 is null)
        {
            Skip("8.2", "部分收货", "取不到行 ID");
        }
        else
        {
            var (rowId, itemCode, rate, warehouse) = row8.Value;

            // 8.2 先收 4 —— 待收 10，应该通过
            async Task<ActionResult> Receive(string idx, decimal qty)
            {
                var intent = $"erp-8-pr-{idx}-{stamp8}";
                return await service.RunAsync(
                    Req(ErpActionSpecs.ReceiptCreateKey, $$"""
                        {"document_id":"{{intent}}","supplier":"AW Test Supplier",
                         "items":[{"item_code":"{{itemCode}}","qty":{{qty}},"rate":{{rate}},
                                   "warehouse":"{{warehouse}}","purchase_order":"{{po8}}",
                                   "purchase_order_item":"{{rowId}}"}]}
                        """, intent), default);
            }

            var first = await Receive("a", 4m);
            Check("8.2", "第一次收 4（待收 10）通过", first.Status == ActionStatuses.Succeeded,
                $"status={first.Status} code={first.Code} external={first.ExternalId}");

            if (first.ExternalId is not null)
            {
                var s1 = await service.RunAsync(
                    Req(ErpActionSpecs.ReceiptSubmitKey,
                        $"{{\"document_id\":\"{first.ExternalId}\"}}", $"erp-8-pr-a-submit-{stamp8}"), default);
                Check("8.3", "第一次收货提交", s1.Status == ActionStatuses.Succeeded,
                    $"status={s1.Status} code={s1.Code}");

                var qAfterFirst = await service.RunAsync(
                    Req(ErpActionSpecs.QueryKey, $"{{\"document_id\":\"{po8}\"}}", $"erp-8-q2-{stamp8}"), default);
                var per1 = ReadDecimal(qAfterFirst.Data, "per_received");
                Check("8.4", "收 4 后 per_received=40%", Math.Abs(per1 - 40m) < 0.01m,
                    $"per_received={per1}");

                // 8.5 再收 6 —— 待收已从 10 降到 6，正好通过
                var second = await Receive("b", 6m);
                Check("8.5", "第二次收 6（待收已降到 6）仍通过",
                    second.Status == ActionStatuses.Succeeded,
                    $"status={second.Status} code={second.Code} external={second.ExternalId} "
                    + $"msg={Truncate(second.Data.GetRawText(), 200)}");

                if (second.ExternalId is not null)
                {
                    var s2 = await service.RunAsync(
                        Req(ErpActionSpecs.ReceiptSubmitKey,
                            $"{{\"document_id\":\"{second.ExternalId}\"}}",
                            $"erp-8-pr-b-submit-{stamp8}"), default);
                    Check("8.6", "第二次收货提交", s2.Status == ActionStatuses.Succeeded,
                        $"status={s2.Status} code={s2.Code}");
                }

                var qAfterSecond = await service.RunAsync(
                    Req(ErpActionSpecs.QueryKey, $"{{\"document_id\":\"{po8}\"}}", $"erp-8-q3-{stamp8}"), default);
                var per2 = ReadDecimal(qAfterSecond.Data, "per_received");
                Check("8.7", "两次合计收 10 后 per_received=100%", Math.Abs(per2 - 100m) < 0.01m,
                    $"per_received={per2}");

                // 8.8 再收 1 —— 待收已经归零，必须被我们的守卫拒
                var third = await Receive("c", 1m);
                Check("8.8", "第三次超收被拒（待收已归零）",
                    third.Status == ActionStatuses.Rejected && third.Code == ErpLimitCodes.ReceiptExceedsPending,
                    $"status={third.Status} code={third.Code} msg={Truncate(third.Data.GetRawText(), 200)}");

                Console.WriteLine($"[INFO] 部分收货采购单 {po8}：4 + 6 = 10，第三次超收被拒");
            }
        }
    }
}

// ── §9 带税单：让 6.2 那条判据真正触发非零税 ────────────────
if (Env("ERP_LIVE_ALLOW_WRITES") != "true")
{
    Skip("9.1", "带税单", "未设 ERP_LIVE_ALLOW_WRITES=true");
}
else
{
    var stamp9 = DateTime.Now.ToString("HHmmss");
    const string taxTemplate = "Singapore Tax - 1";
    var intent9 = $"erp-9-po-intent-{stamp9}";
    const decimal qty9 = 10m;
    const decimal rate9 = 4.5m;
    var amount9 = qty9 * rate9;
    var date9 = DateTime.Now.ToString("yyyy-MM-dd");

    // 9.1 只传模板名，不传税额 —— 税额由对方按模板算
    var draft9 = await service.RunAsync(
        Req(ErpActionSpecs.DraftKey, $$"""
            {"document_id":"{{intent9}}","amount":{{amount9}},"supplier":"AW Test Supplier",
             "taxes_and_charges":"{{taxTemplate}}",
             "items":[{"item_code":"AW-PART-001","qty":{{qty9}},"rate":{{rate9}},
                       "warehouse":"Stores - 1","schedule_date":"{{date9}}"}]}
            """, intent9), default);
    var po9 = draft9.ExternalId;
    Check("9.1", "erp.draft 带税务模板建单",
        draft9.Status == ActionStatuses.Succeeded && po9 is not null,
        $"status={draft9.Status} code={draft9.Code} po={po9} msg={Truncate(draft9.Data.GetRawText(), 250)}");

    if (po9 is not null)
    {
        var taxSubmit = await service.RunAsync(
            Req(ErpActionSpecs.SubmitKey, $"{{\"document_id\":\"{po9}\",\"amount\":{amount9}}}",
                $"{intent9}-submit"), default);
        Check("9.2", "带税采购单提交", taxSubmit.Status == ActionStatuses.Succeeded,
            $"status={taxSubmit.Status} code={taxSubmit.Code}");

        var q9 = await service.RunAsync(
            Req(ErpActionSpecs.QueryKey, $"{{\"document_id\":\"{po9}\"}}", $"erp-9-q-{stamp9}"), default);
        var net9 = ReadDecimal(q9.Data, "net_total");
        var tax9 = ReadDecimal(q9.Data, "total_taxes_and_charges");
        var grand9 = ReadDecimal(q9.Data, "grand_total");
        var taxRows = ParseTaxes(q9.Data);

        Check("9.3", "税率真的生效（tax != 0）",
            tax9 > 0 && taxRows.Count > 0,
            $"tax={tax9} 模板={taxTemplate} 子表行数={taxRows.Count}");
        Check("9.4", "net_total 仍由明细算出",
            Math.Abs(net9 - qty9 * rate9) < 0.01m,
            $"net_total={net9}, 期望 {qty9 * rate9}");
        Check("9.5", "grand_total = net_total + 税（非零税）",
            Math.Abs(net9 + tax9 - grand9) < 0.01m,
            $"net={net9} tax={tax9} grand={grand9} 差={Math.Abs(net9 + tax9 - grand9):F4}");

        Console.WriteLine($"[INFO] 带税采购单：{po9}，net={net9} tax={tax9} grand={grand9}");
    }
}

// ── §6 主子表：金额是算出来的 ────────────────────────────────
var items = ParseItems(q.Data);
if (items.Count == 0)
{
    Skip("6.1", "主子表算术", "返回体里没有 items，无法验算");
}
else
{
    var sum = items.Sum(i => i.Amount);
    var net = ReadDecimal(q.Data, "net_total");
    var grand = ReadDecimal(q.Data, "grand_total");
    var tax = ReadDecimal(q.Data, "total_taxes_and_charges");
    Check("6.1", "主子表：net_total 由明细算出",
        sum > 0 && Math.Abs(sum - net) < 0.01m,
        $"Σ(items.amount)={sum} net_total={net} 差={Math.Abs(sum - net):F4}");
    Check("6.2", "grand_total = net_total + 税",
        Math.Abs(net + tax - grand) < 0.01m,
        $"net={net} tax={tax} grand={grand}");
}

// ── 范围外：如实标 SKIP，不冒充 ──────────────────────────────
Skip("2.x", "超时只查证不重放", "要真写 + 真实超时");
Skip("5.x", "docstatus 不可逆", "要尝试写回，共享站上不做");
Skip("5.x", "naming_series / 工作流 / 制度条文 / 行级权限",
    "要建单、要站点配置、要第二个受限用户");
Skip("6", "换体系零改动（AC-01）", "写相关判据未验，拿不到空 diff 证据");

Console.WriteLine($"\n合计 PASS={passed} FAIL={failed} SKIP={skipped}（工具调用 {counting.Calls} 次）");
return failed == 0 ? 0 : 1;

static string Env(string name, string fallback = "") => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

static decimal ReadDecimal(JsonElement data, string name)
{
    if (data.ValueKind != JsonValueKind.Object) return 0m;
    if (data.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object)
        data = inner;
    if (!data.TryGetProperty(name, out var node)) return 0m;
    return node.ValueKind == JsonValueKind.Number && node.TryGetDecimal(out var d) ? d : 0m;
}

static string? ReadString(JsonElement data, string name)
{
    if (data.ValueKind != JsonValueKind.Object) return null;
    if (data.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object)
        data = inner;
    return data.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
        ? node.GetString()
        : null;
}

static int? ReadInt(JsonElement data, string name)
{
    if (data.ValueKind != JsonValueKind.Object) return null;
    if (data.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object)
        data = inner;
    return data.TryGetProperty(name, out var node) && node.TryGetInt32(out var v) ? v : null;
}

static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";

/// <summary>从采购单返回体里取第一行明细的行 ID、物料、单价、仓库。取不到返回 null。</summary>
static (string RowId, string ItemCode, decimal Rate, string Warehouse)? FirstItemRow(JsonElement data)
{
    if (data.ValueKind != JsonValueKind.Object) return null;
    if (data.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object)
        data = inner;
    if (!data.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        return null;

    foreach (var row in items.EnumerateArray())
    {
        var id = row.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        var code = row.TryGetProperty("item_code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(code)) continue;

        var rate = row.TryGetProperty("rate", out var r) && r.TryGetDecimal(out var rv) ? rv : 0m;
        var wh = row.TryGetProperty("warehouse", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
        return (id!, code!, rate, string.IsNullOrWhiteSpace(wh) ? "Stores - 1" : wh!);
    }

    return null;
}

/// <summary>取采购单第一行的已收量与已开票金额。取不到返回 (0,0)。</summary>
static (decimal ReceivedQty, decimal BilledAmt) RowProgress(JsonElement data)
{
    if (data.ValueKind != JsonValueKind.Object) return (0m, 0m);
    if (data.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object)
        data = inner;
    if (!data.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        return (0m, 0m);

    foreach (var row in items.EnumerateArray())
    {
        var received = row.TryGetProperty("received_qty", out var rv) && rv.TryGetDecimal(out var rd) ? rd : 0m;
        var billed = row.TryGetProperty("billed_amt", out var bv) && bv.TryGetDecimal(out var bd) ? bd : 0m;
        return (received, billed);
    }

    return (0m, 0m);
}

/// <summary>取 taxes 子表行数。只用来证明「税额不是凭空写在总额上的」。</summary>
static List<(string Account, decimal Rate)> ParseTaxes(JsonElement data)
{
    var result = new List<(string, decimal)>();
    if (data.ValueKind != JsonValueKind.Object) return result;
    if (data.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object)
        data = inner;
    if (!data.TryGetProperty("taxes", out var taxes) || taxes.ValueKind != JsonValueKind.Array)
        return result;

    foreach (var row in taxes.EnumerateArray())
    {
        var account = row.TryGetProperty("account_head", out var a) && a.ValueKind == JsonValueKind.String
            ? a.GetString() ?? "?" : "?";
        var rate = row.TryGetProperty("rate", out var r) && r.TryGetDecimal(out var rv) ? rv : 0m;
        result.Add((account, rate));
    }
    return result;
}

static List<(string Code, decimal Qty, decimal Rate, decimal Amount)> ParseItems(JsonElement data)
{
    var result = new List<(string, decimal, decimal, decimal)>();
    if (data.ValueKind != JsonValueKind.Object) return result;
    if (data.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object)
        data = inner;
    if (!data.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        return result;

    foreach (var it in items.EnumerateArray())
    {
        result.Add((
            it.TryGetProperty("item_code", out var c) ? c.GetString() ?? "?" : "?",
            it.TryGetProperty("qty", out var qy) && qy.TryGetDecimal(out var qv) ? qv : 0m,
            it.TryGetProperty("rate", out var rt) && rt.TryGetDecimal(out var rv) ? rv : 0m,
            it.TryGetProperty("amount", out var am) && am.TryGetDecimal(out var av) ? av : 0m));
    }
    return result;
}

/// <summary>记一次工具调用：判「零外呼」用它数，不靠日志。</summary>
internal sealed class CountingInvoker(IToolInvoker inner) : IToolInvoker
{
    public int Calls { get; private set; }

    public bool Has(string toolName) => inner.Has(toolName);

    public ValueTask<ToolInvocationResult> InvokeAsync(string toolName, JsonElement arguments, CancellationToken ct)
    {
        Calls++;
        return inner.InvokeAsync(toolName, arguments, ct);
    }
}

/// <summary>固定值的 IOptionsMonitor：探针不需要热重载。</summary>
internal sealed class StaticMonitor(McpOptions value) : IOptionsMonitor<McpOptions>
{
    public McpOptions CurrentValue => value;

    public McpOptions Get(string? name) => value;

    public IDisposable? OnChange(Action<McpOptions, string?> listener) => null;
}
