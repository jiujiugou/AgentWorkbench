using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.ActionSettlement;
using AgentWorkbench.Dolibarr;
using AgentWorkbench.OdooHr;
using AgentWorkbench.Persistence;
using AgentWorkbench.Persistence.ActionStore;
using AgentWorkbench.Ports;
using AgentWorkbench.Webapi.Action;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentWorkbench.EndToEndTests;

/// <summary>
/// 第三条链：**跨系统链**——挂起 → 批准 → 续跑 → 第二步被对方拒绝 → 链级记录 → 收场 → 补偿 → 归档。
///
/// 为什么需要它：前两条链（ChainA/ChainB）走的是一个域、一张单、一次 run。12-10 真跑暴露的一整类
/// 问题**都在这两条链之外**：链级记录写不进去（400）、读不回来（500）、续跑后停在挂起态、
/// 收场入口连带 500。原因是那批用例全用内存实现，而内存实现的 <c>TryAdd</c> 与 SQLite 的
/// <c>INSERT OR IGNORE</c> 是同一个「首次写赢」——两边同错，测试一片绿。
///
/// 所以这条链第一条规矩：**存储必须是真的**。SQLite 临时库，真 <c>SqliteActionRunStore</c> /
/// <c>SqliteTraceStore</c> / <c>SqliteFlowAuditStore</c>，不用内存替身。
/// 第二条规矩：编排、收场、五道闸、动作域都是生产类，只有两个域的**协议层**是替身——
/// 因为「对方被调了几次、顺序是什么」必须数得出来（P04 的「零重放」靠数）。
///
/// 一条链同时钉住四格：
/// <list type="bullet">
/// <item>P03：终态落库、续跑后覆盖而不是停在首次、按任一请求号可反查；</item>
/// <item>P01：非本人拒绝且零提交；本人把抵消作为独立动作提交、过五道闸后挂起等审批；</item>
/// <item>P04：对方明确拒绝时不触发查证，写动作零重放；</item>
/// <item>P05：新建类动作落「之前不存在」；归档类动作写之前真读一次，并与结局同批落库。</item>
/// </list>
/// </summary>
public sealed class CrossSystemFlowChainTests : IDisposable
{
    private const string FlowId = "hr.department.provision";
    private const string ChainId = "chainc-chain";
    private const string Subject = "wang";

    private readonly string _dir;
    private readonly FileConnections _connections;
    private readonly StubOdooTransport _odoo = new();
    private readonly StubDolibarrTransport _dolibarr = new();

    private readonly ActionRunService _run;
    private readonly SqliteActionRunStore _store;
    private readonly IFlowAuditStore _flowAudit;
    private readonly ActionOrchestrator _orchestrator;
    private readonly FlowSettlementGate _gate;
    private readonly FlowCatalog _catalog;

    public CrossSystemFlowChainTests()
    {
        _dir = Path.Combine(AppContext.BaseDirectory, "aw-tmp", "chainc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _connections = new FileConnections(Path.Combine(_dir, "flow.db"));

        var odoo = new OdooHrActionSet(
            new OdooHrOptions(
                BaseUrl: "http://127.0.0.1:8069", Database: "awodoo", Login: "admin", Password: "admin",
                TimeoutSeconds: 20, AllowWrites: true, MaxReadRetries: 0),
            _odoo);
        var dolibarr = new DolibarrActionSet(
            new DolibarrOptions(
                BaseUrl: "http://127.0.0.1:8090", ApiKey: "test-key",
                ApiPath: "/api/index.php", TimeoutSeconds: 15, AllowWrites: true),
            _dolibarr);

        // 与生产组合根同一个类：动作键归属由各域自己的 Specs 在构造期建表，冲突即抛。
        var registry = new ActionSetRegistry([odoo, dolibarr]);

        _store = new SqliteActionRunStore(_connections);
        var trace = new SqliteTraceStore(_connections);
        _flowAudit = new SqliteFlowAuditStore(_connections);

        // 生产构造：域解析器 + 真轨迹 + 真存储。制度闸不接（本链的动作都没声明依据，走 skip）。
        _run = new ActionRunService(registry, trace, _store, trace);

        _orchestrator = new ActionOrchestrator(_run, _flowAudit);
        _catalog = new FlowCatalog(
            [odoo, dolibarr], owner: "o", repo: "r",
            new FlowSettings(DepartmentName: "AW 链 C 部门", SupplierId: 4, ProductId: 4));

        var settler = new FlowSettlementService(_run, registry);
        _gate = new FlowSettlementGate(
            _flowAudit,
            settler,
            (_, id) => _catalog.TryGet(id, out var flow) ? flow : throw new KeyNotFoundException(id),
            // 生产装配未注入时默认放行（`?? true`）。这里按「必须本人」注入，
            // 顺带把 P01 的拒绝臂——那条默认值会让它失效的臂——钉在链上。
            (subject, _) => string.Equals(subject, Subject, StringComparison.Ordinal));
    }

    /// <summary>同一份流程定义重复提交时，每一步的请求号必须稳定；否则续跑拿不到回放，会重复建单。</summary>
    private static string StepId(int index) => $"chainc-step-{index}";

    /// <summary>收场派生的请求号：同一个 (链, 收场类型) 每次都必须相同，重复点只产生一条补偿。</summary>
    private static string SettleId(string kind) => $"chainc-settle-{kind}";

    [Fact]
    public async Task ChainC_跨系统链_挂起批准续跑失败收场补偿归档()
    {
        Assert.True(_catalog.TryGet(FlowId, out var flow), "流程目录里没有这条链——FlowSettings 不完整时它不会注册");

        // ── 第 1 步（Odoo 建部门）要审批 → 链停在挂起，外部零调用 ──
        var r1 = await _orchestrator.SubmitAsync(flow, Subject, ChainId, StepId, default);
        Assert.Equal(FlowStates.Suspended, r1.State);
        Assert.NotNull(r1.Stopped);
        Assert.Equal("odoo.hr.department.create", r1.Stopped!.ActionKey);
        Assert.Equal(ActionStatuses.Pending, r1.Stopped.Result.Status);
        Assert.Empty(_odoo.Calls);
        Assert.Empty(_dolibarr.Calls);

        // ── 批准第 1 步：真建部门。前像声明「之前不存在」，所以不该为了读前像去问对方 ──
        _odoo.EnqueueCreate();
        var approved1 = await _run.ApproveAsync(r1.Stopped.Request.RequestId, "王工", default);
        Assert.NotNull(approved1);
        Assert.Equal(ActionStatuses.Succeeded, approved1!.Status);
        Assert.Equal("42", approved1.ExternalId);

        // P05 前半：新建类动作落「之前不存在」，而不是去读一个还不存在的对象。
        Assert.NotNull(approved1.BeforeImage);
        Assert.Equal(JsonValueKind.Object, approved1.BeforeImage!.Value.ValueKind);
        Assert.False(approved1.BeforeImage.Value.GetProperty("exists").GetBoolean());
        // create + 回读各一次，没有为了前像多出来的一次读。
        Assert.Equal(2, _odoo.Calls.Count);

        // ── 续跑：第 1 步幂等回放，第 2 步（Dolibarr 建采购单）挂起等审批 ──
        var r2 = await _orchestrator.SubmitAsync(flow, Subject, ChainId, StepId, default);
        Assert.Equal(FlowStates.Suspended, r2.State);
        Assert.Single(r2.Completed);
        Assert.Equal("dolibarr.supplierorder.create", r2.Stopped!.ActionKey);

        // P03：链级记录随续跑推进——两步都在，第 1 步不再是 pending。
        var afterR2 = await _flowAudit.LoadAsync(ChainId, default);
        Assert.NotNull(afterR2);
        Assert.Equal(FlowId, afterR2!.FlowId);
        Assert.Equal(2, afterR2!.Steps.Count);
        Assert.Equal(ActionStatuses.Succeeded, afterR2.Steps[0].Status);
        Assert.Equal("42", afterR2.Steps[0].ExternalId);
        Assert.Equal(ActionStatuses.Pending, afterR2.Steps[1].Status);

        // ── 批准第 2 步：对方明确拒绝（供应商不存在，外键失败） ──
        _dolibarr.OnPost("/supplierorders", 500,
            """{"error":{"code":500,"message":"Cannot add or update a child row: a foreign key constraint fails"}}""");
        var approved2 = await _run.ApproveAsync(r2.Stopped.Request.RequestId, "王工", default);
        Assert.NotNull(approved2);
        Assert.Equal(ActionStatuses.Failed, approved2!.Status);

        // P04：对方明确说没做成 → 不许猜参数去查证，只发过一次写。
        Assert.Single(_dolibarr.Calls);
        Assert.Equal("POST", _dolibarr.Calls[0].Method);
        Assert.Equal("/supplierorders", _dolibarr.Calls[0].Path);

        // ── 再续跑：第 2 步的失败被观察到 → 链终态 failed ──
        var r3 = await _orchestrator.SubmitAsync(flow, Subject, ChainId, StepId, default);
        Assert.Equal(FlowStates.Failed, r3.State);
        Assert.Equal(ActionStatuses.Failed, r3.Stopped!.Result.Status);

        var record = await _flowAudit.LoadAsync(ChainId, default);
        Assert.NotNull(record);
        Assert.Equal(FlowStates.Failed, record!.State);
        Assert.Equal(2, record.Steps.Count);
        Assert.Equal(ActionStatuses.Failed, record.Steps[1].Status);
        Assert.Equal("chainc-step-1", record.Steps[1].RequestId);

        // P03 反查：按任一请求号都能找回同一条链。
        foreach (var step in record.Steps)
        {
            var found = await _flowAudit.FindByRequestIdAsync(step.RequestId, default);
            Assert.NotNull(found);
            Assert.Equal(ChainId, found!.ChainId);
            Assert.Equal(FlowId, found.FlowId);
        }

        // ── P01 拒绝臂：不是本人 → 拒绝，零补偿提交 ──
        var claimedBefore = Scalar("select count(*) from action_idempotency");
        var denied = await _gate.SettleAsync(ChainId, "stranger", SettleId, default);
        Assert.Equal(FlowSettlementGate.Forbidden, denied.RejectionCode);
        Assert.Null(denied.Settled);
        Assert.Equal(claimedBefore, Scalar("select count(*) from action_idempotency"));

        // ── P01 允许臂：抵消作为一条独立动作提交，过五道闸后挂起等审批 ──
        var settled = await _gate.SettleAsync(ChainId, Subject, SettleId, default);
        Assert.Null(settled.RejectionCode);
        Assert.NotNull(settled.Settled);
        Assert.Equal(SettlementDecisions.Compensate, settled.Settled!.Decision);

        var compensation = settled.Settled.Compensation;
        Assert.NotNull(compensation);
        Assert.Equal("odoo.hr.department.archive", compensation!.ActionKey);
        Assert.Equal(ActionStatuses.Pending, compensation.Result.Status);
        Assert.Equal(SettleId("compensate"), compensation.Request.RequestId);

        // 收场决定落进链级记录，且终态不被改写。
        var withDecision = await _flowAudit.LoadAsync(ChainId, default);
        Assert.Equal(SettlementDecisions.Compensate, withDecision!.SettlementDecision);
        Assert.Equal(FlowStates.Failed, withDecision.State);

        // ── 批准补偿：真归档。P05 后半在这里——归档声明了读口，写之前必须真读一次 ──
        _odoo.EnqueueArchive();
        var callsBefore = _odoo.Calls.Count;
        var archived = await _run.ApproveAsync(compensation.Request.RequestId, "王工", default);
        Assert.NotNull(archived);
        Assert.Equal(ActionStatuses.Succeeded, archived!.Status);
        Assert.Equal("42", archived.ExternalId);

        // 前像与结局同批落库：这一行现在既有「改之前」也有「改之后」。
        Assert.NotNull(archived.BeforeImage);
        Assert.Equal(JsonValueKind.Object, archived.BeforeImage!.Value.ValueKind);
        Assert.True(archived.BeforeImage.Value.TryGetProperty("active", out var beforeActive));
        Assert.Equal(JsonValueKind.True, beforeActive.ValueKind);

        var archiveCalls = _odoo.Calls.Skip(callsBefore).ToList();
        var firstWrite = archiveCalls.FindIndex(c => c.Method == "write");
        Assert.True(firstWrite > 0, "归档的第一次调用必须是读（前像），不能是写");
        Assert.Equal(1, archiveCalls.Count(c => c.Method == "write"));
        Assert.True(archiveCalls.Skip(firstWrite + 1).Any(c => c.Method == "read"),
            "写完必须回读确认：Odoo 的 write 返回 true 只代表 ORM 没抛");

        // 补偿走的仍是那五道闸：轨迹里能看到两次过闸（提交时 + 批准后复查）与一次执行。
        var stages = await StagesAsync(compensation.Request.RequestId);
        Assert.Equal(2, stages.Count(s => s == "schema"));
        Assert.Equal(2, stages.Count(s => s == "permission"));
        Assert.Equal(2, stages.Count(s => s == "approval"));
        Assert.Equal(1, stages.Count(s => s == "execute"));
    }

    // ── 观察 ──────────────────────────────────────────────────────

    private int Scalar(string sql)
    {
        using var connection = _connections.Create();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private async Task<List<string>> StagesAsync(string requestId)
    {
        using var connection = _connections.Create();
        using var command = connection.CreateCommand();
        command.CommandText = "select stage from action_trace where request_id=@id order by seq";
        command.Parameters.AddWithValue("@id", requestId);
        var stages = new List<string>();
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) stages.Add(reader.GetString(0));
        return stages;
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* 临时目录清理失败不影响结论 */ }
    }

    // ── 装置 ──────────────────────────────────────────────────────

    private sealed class FileConnections(string path) : IDbConnectionFactory
    {
        private readonly string _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = 30,
        }.ToString();

        public SqliteConnection Create()
        {
            var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=30000; PRAGMA foreign_keys=ON;";
            command.ExecuteNonQuery();
            return connection;
        }
    }

    /// <summary>
    /// Odoo 协议级替身：按 <c>model|method</c> 排队回放，并记下每次调用。
    ///
    /// 排队而不是路由，是因为同一个方法会被连着调三次且期望不同：
    /// 归档那条路是 read(前像) → read(适配器自己再看一次) → write → read(回读)。
    /// 队列能把顺序钉住——「前像读在写之前」这句话只有数顺序才验得出来。
    /// </summary>
    private sealed class StubOdooTransport : IOdooHrTransport
    {
        private readonly Dictionary<string, Queue<string>> _routes = new(StringComparer.Ordinal);

        public List<(string Model, string Method)> Calls { get; } = [];

        private static string Record(bool active) => $$"""
            {"jsonrpc":"2.0","id":1,"result":[{"id":42,"name":"AW 链 C 部门","complete_name":"AW 链 C 部门",
             "parent_id":false,"manager_id":false,"active":{{(active ? "true" : "false")}},"company_id":[1,"AW"]}]}
            """;

        /// <summary>建部门：create 给 id，回读给一条 active=true 的记录。</summary>
        public void EnqueueCreate()
        {
            Enqueue("hr.department", "create", """{"jsonrpc":"2.0","id":1,"result":42}""");
            Enqueue("hr.department", "read", Record(active: true));
        }

        /// <summary>
        /// 归档：三次读 + 一次写。
        /// 第 1 次是底座读前像，第 2 次是适配器自己确认当前状态，第 3 次是写完回读。
        /// </summary>
        public void EnqueueArchive()
        {
            Enqueue("hr.department", "read", Record(active: true));
            Enqueue("hr.department", "read", Record(active: true));
            Enqueue("hr.department", "write", """{"jsonrpc":"2.0","id":2,"result":true}""");
            Enqueue("hr.department", "read", Record(active: false));
        }

        private void Enqueue(string model, string method, string body)
        {
            var key = model + "|" + method;
            if (!_routes.TryGetValue(key, out var queue)) _routes[key] = queue = new Queue<string>();
            queue.Enqueue(body);
        }

        public ValueTask<int> ResolveUidAsync(CancellationToken ct) => ValueTask.FromResult(2);

        public ValueTask<OdooResponse> ExecuteKwAsync(
            string model, string method, IReadOnlyList<object?> args,
            IReadOnlyDictionary<string, object?>? kwargs, CancellationToken ct)
        {
            Calls.Add((model, method));
            var key = model + "|" + method;
            if (_routes.TryGetValue(key, out var queue) && queue.Count > 0)
                return ValueTask.FromResult(new OdooResponse(200, queue.Dequeue()));

            // 没打桩的调用当作对方协议错误：忘配路由表现为失败，不表现为静默通过。
            return ValueTask.FromResult(new OdooResponse(200, """
                {"jsonrpc":"2.0","id":0,"error":{"code":200,"message":"no stub",
                 "data":{"name":"odoo.exceptions.UserError","message":"no stub route"}}}
                """));
        }
    }

    /// <summary>Dolibarr 协议级替身：按方法 + 路径回放，记录每一次调用。没打桩的路径返回 404。</summary>
    private sealed class StubDolibarrTransport : IDolibarrTransport
    {
        private readonly Dictionary<string, (int Status, string Body)> _routes = new(StringComparer.Ordinal);

        public List<(string Method, string Path)> Calls { get; } = [];

        public void OnPost(string path, int status, string body) => _routes["POST " + path] = (status, body);

        public ValueTask<DolibarrResponse> SendAsync(string method, string path, string? jsonBody, CancellationToken ct)
        {
            Calls.Add((method, path));
            var routed = _routes.TryGetValue(method + " " + path, out var r)
                ? r
                : (404, """{"error":{"code":404,"message":"not found"}}""");
            return ValueTask.FromResult(new DolibarrResponse(routed.Item1, routed.Item2, null));
        }
    }
}
