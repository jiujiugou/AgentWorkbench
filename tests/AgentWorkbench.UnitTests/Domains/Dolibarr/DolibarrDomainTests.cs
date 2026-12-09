using System.Text.Json;
using AgentWorkbench.Dolibarr;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.UnitTests.Domains.Dolibarr;

/// <summary>
/// Dolibarr 动作域（本机 24.0.3 采购链七能力）的单元测试。
///
/// 这一组测试守的是「域自己声明的语义」，不是「HTTP 能不能通」：
/// - 每种拒绝都必须在<b>发出请求之前</b>发生（HttpCallCount == 0），否则「五道闸不过零外呼」是空话；
/// - 参数翻译按对方真实字段名（subprice / fk_product / origin_line_id）逐字断言；
/// - 校验动作必须回查，否则 Data 里的 status 是对方回执而不是事实。
/// 真连测试在 ApplicationTests 的 DolibarrLiveTests 里，走环境变量开关，不在这里。
/// </summary>
public sealed class DolibarrDomainTests
{
    // ── ① 规格目录 ────────────────────────────────────────────────

    [Fact]
    public async Task 规格目录七条且键互不重复()
    {
        var all = await new DolibarrActionSpecRegistry().ListAsync(default);

        Assert.Equal(7, all.Count);
        Assert.Equal(7, all.Select(s => s.ActionKey).Distinct(StringComparer.Ordinal).Count());
        Assert.All(all, s => Assert.StartsWith("dolibarr", s.SchemaId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task 写能力都要审批而读能力都不要()
    {
        var registry = new DolibarrActionSpecRegistry();

        foreach (var key in new[]
                 {
                     DolibarrActionSpecs.OrderCreateKey, DolibarrActionSpecs.OrderValidateKey,
                     DolibarrActionSpecs.ReceptionCreateKey, DolibarrActionSpecs.ReceptionValidateKey,
                 })
        {
            var spec = await registry.FindAsync(key, default);
            Assert.NotNull(spec);
            Assert.True(spec!.RequiresApproval, $"{key} 有外部副作用，必须审批");
            Assert.True(spec.SideEffecting, $"{key} 必须声明 SideEffecting");
        }

        foreach (var key in new[]
                 {
                     DolibarrActionSpecs.SupplierQueryKey, DolibarrActionSpecs.ProductQueryKey,
                     DolibarrActionSpecs.OrderQueryKey,
                 })
        {
            var spec = await registry.FindAsync(key, default);
            Assert.False(spec!.RequiresApproval, $"{key} 只读，不该要审批");
            Assert.False(spec.SideEffecting, $"{key} 只读，不该声明副作用");
        }
    }

    [Fact]
    public void 超时查证用的是只读的采购单查询()
    {
        var set = new DolibarrActionSet(Options(writes: true), new StubTransport());

        Assert.Equal(DolibarrActionSpecs.OrderQueryKey, set.QuerySpec.ActionKey);
        Assert.False(set.QuerySpec.SideEffecting);
    }

    // ── ② 两条 fail-closed 前置（都必须零 HTTP）─────────────────────

    [Fact]
    public async Task 未配置时执行被拒且零调用()
    {
        var stub = new StubTransport();
        var set = new DolibarrActionSet(DolibarrOptions.Unconfigured, stub);

        var result = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.SupplierQuery, Req("r1", DolibarrActionSpecs.SupplierQueryKey, """{"supplier_id":1}"""), default);

        Assert.Equal(ActionStatuses.Failed, result.Status);
        Assert.Equal(DolibarrErrorCodes.NotConfigured, result.Code);
        Assert.Equal(0, stub.Calls.Count);
    }

    [Fact]
    public async Task 只读边界下写动作被拒且零调用()
    {
        var stub = new StubTransport();
        var set = new DolibarrActionSet(Options(writes: false), stub);

        var result = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.OrderCreate,
            Req("r2", DolibarrActionSpecs.OrderCreateKey, """{"supplier_id":1,"lines":[{"product_id":1,"qty":1,"unit_price":10}]}"""),
            default);

        Assert.Equal(ActionStatuses.Failed, result.Status);
        Assert.Equal(DolibarrErrorCodes.WritesDisabled, result.Code);
        Assert.Equal(0, stub.Calls.Count);
    }

    // ── ③ 第 1 道：参数校验 ────────────────────────────────────────

    [Theory]
    [InlineData("""{"supplier_id":1,"lines":[]}""", "空行")]
    [InlineData("""{"supplier_id":1,"lines":[{"product_id":1,"qty":0,"unit_price":10}]}""", "零数量")]
    [InlineData("""{"supplier_id":1,"lines":[{"product_id":1,"qty":-5,"unit_price":10}]}""", "负数量")]
    [InlineData("""{"supplier_id":1,"lines":[{"product_id":1,"qty":1}]}""", "缺单价")]
    [InlineData("""{"supplier_id":0,"lines":[{"product_id":1,"qty":1,"unit_price":10}]}""", "供应商编号为 0")]
    public async Task 建单参数非法时不发请求(string json, string why)
    {
        var stub = new StubTransport();
        var set = new DolibarrActionSet(Options(writes: true), stub);

        var decision = await set.Schema.ValidateAsync(
            DolibarrActionSpecs.OrderCreate, Req("r3", DolibarrActionSpecs.OrderCreateKey, json), default);

        Assert.False(decision.Valid, why);
        Assert.Equal(0, stub.Calls.Count);
    }

    [Fact]
    public async Task 建收货缺行号时不发请求()
    {
        var stub = new StubTransport();
        var set = new DolibarrActionSet(Options(writes: true), stub);

        var decision = await set.Schema.ValidateAsync(
            DolibarrActionSpecs.ReceptionCreate,
            Req("r4", DolibarrActionSpecs.ReceptionCreateKey, """{"order_id":1,"qty":1,"warehouse_id":1}"""), default);

        Assert.False(decision.Valid);
        Assert.Contains("order_line_id", decision.Reason, StringComparison.Ordinal);
        Assert.Equal(0, stub.Calls.Count);
    }

    // ── ④ 第 3 道：对方不判、只能我们判的那几条 ──────────────────────

    [Fact]
    public async Task 空采购单被业务判据拒绝_因为对方允许保存空单()
    {
        var set = new DolibarrActionSet(Options(writes: true), new StubTransport());

        var rule = await set.Rules.EvaluateAsync(
            Req("r5", DolibarrActionSpecs.OrderCreateKey, """{"supplier_id":1,"lines":[]}"""), default);

        Assert.False(rule.Allow);
        Assert.NotNull(rule.Evidence);
        Assert.NotEmpty(rule.Evidence!);
    }

    [Fact]
    public async Task 负数收货被业务判据拒绝_因为对方不拦负数()
    {
        var set = new DolibarrActionSet(Options(writes: true), new StubTransport());

        var rule = await set.Rules.EvaluateAsync(
            Req("r6", DolibarrActionSpecs.ReceptionCreateKey,
                """{"order_id":1,"order_line_id":2,"qty":-3,"warehouse_id":1}"""), default);

        Assert.False(rule.Allow);
        Assert.Contains("大于 0", rule.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 正常的建单与收货能过业务判据()
    {
        var set = new DolibarrActionSet(Options(writes: true), new StubTransport());

        var create = await set.Rules.EvaluateAsync(
            Req("r7", DolibarrActionSpecs.OrderCreateKey,
                """{"supplier_id":1,"lines":[{"product_id":2,"qty":10,"unit_price":100}]}"""), default);
        var receive = await set.Rules.EvaluateAsync(
            Req("r8", DolibarrActionSpecs.ReceptionCreateKey,
                """{"order_id":1,"order_line_id":2,"qty":10,"warehouse_id":1}"""), default);

        Assert.True(create.Allow);
        Assert.True(receive.Allow);
    }

    // ── ⑤ 执行体：参数翻译 ─────────────────────────────────────────

    [Fact]
    public async Task 建单把参数翻成对方的字段名()
    {
        var stub = new StubTransport();
        stub.OnPost("/supplierorders", 200, "1");
        var set = new DolibarrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.OrderCreate,
            Req("r9", DolibarrActionSpecs.OrderCreateKey,
                """{"supplier_id":7,"ref_supplier":"S-1","lines":[{"product_id":3,"qty":10,"unit_price":100,"vat_rate":13}]}"""),
            default);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal("1", result.ExternalId);

        var body = stub.Calls.Single().Body!;
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("7", root.GetProperty("socid").GetString());
        Assert.Equal("S-1", root.GetProperty("ref_supplier").GetString());

        var line = root.GetProperty("lines")[0];
        Assert.Equal("3", line.GetProperty("fk_product").GetString());
        Assert.Equal("10", line.GetProperty("qty").GetString());
        // 单价字段在采购单行上叫 subprice，不是 unit_price —— 传错对方会静默按 0 存。
        Assert.Equal("100.00", line.GetProperty("subprice").GetString());
        Assert.Equal("13", line.GetProperty("tva_tx").GetString());
    }

    [Fact]
    public async Task 查采购单透出行号_这是后面的交接物()
    {
        var stub = new StubTransport();
        stub.OnGet("/supplierorders/5", 200, """
            {"id":"5","ref":"PO2612-0003","socid":"7","status":"1","billed":"0","total_ttc":"1130.00000000",
             "lines":[{"id":"9","fk_product":"3","qty":"10","subprice":"100.00000000","total_ht":"1000.00000000"}]}
            """);
        var set = new DolibarrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.OrderQuery, Req("r10", DolibarrActionSpecs.OrderQueryKey, """{"order_id":5}"""), default);

        Assert.Equal("PO2612-0003", result.ExternalId);
        var data = result.Data;
        Assert.Equal("1", data.GetProperty("status").GetString());
        var line = data.GetProperty("lines")[0];
        Assert.Equal("9", line.GetProperty("id").GetString());
        Assert.Equal("3", line.GetProperty("product_id").GetString());
    }

    [Fact]
    public async Task 建收货从采购单里自己取产品和供应商()
    {
        var stub = new StubTransport();
        stub.OnGet("/supplierorders/5", 200, """
            {"id":"5","ref":"PO2612-0003","socid":"7","status":"1",
             "lines":[{"id":"9","fk_product":"3","qty":"10","subprice":"100.00000000"}]}
            """);
        stub.OnPost("/receptions", 200, "4");
        var set = new DolibarrActionSet(Options(writes: true), stub);

        // 注意：调用方没有传 supplier_id 与 product_id，两个都由执行体从采购单里读出来。
        var result = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.ReceptionCreate,
            Req("r11", DolibarrActionSpecs.ReceptionCreateKey,
                """{"order_id":5,"order_line_id":9,"qty":10,"warehouse_id":1}"""), default);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal("4", result.ExternalId);

        var body = stub.Calls.Last().Body!;
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("7", root.GetProperty("socid").GetString());
        Assert.Equal("supplier_order", root.GetProperty("origin_type").GetString());
        var line = root.GetProperty("lines")[0];
        Assert.Equal("3", line.GetProperty("fk_product").GetString());
        Assert.Equal("1", line.GetProperty("fk_entrepot").GetString());
        // 收货行不带 origin_line_id 就变成孤立收货：单能建、库存不动。
        Assert.Equal("9", line.GetProperty("origin_line_id").GetString());
        Assert.Equal("supplier_order", line.GetProperty("element_type").GetString());
    }

    [Fact]
    public async Task 行号不属于该采购单时拒绝且不建单()
    {
        var stub = new StubTransport();
        stub.OnGet("/supplierorders/5", 200, """
            {"id":"5","socid":"7","lines":[{"id":"9","fk_product":"3","qty":"10"}]}
            """);
        var set = new DolibarrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.ReceptionCreate,
            Req("r12", DolibarrActionSpecs.ReceptionCreateKey,
                """{"order_id":5,"order_line_id":999,"qty":1,"warehouse_id":1}"""), default);

        Assert.Equal(ActionStatuses.Failed, result.Status);
        Assert.Equal(DolibarrErrorCodes.InvalidPayload, result.Code);
        Assert.Single(stub.Calls);                 // 只读了采购单
        Assert.All(stub.Calls, c => Assert.Equal("GET", c.Method));
    }

    // ── ⑥ 校验动作必须回查 ────────────────────────────────────────

    [Fact]
    public async Task 校验收货后回查_状态来自对方当前值而不是回执()
    {
        var stub = new StubTransport();
        stub.OnPost("/receptions/4/validate", 200, """
            {"success":{"code":200,"message":"Reception validated"}}
            """);
        stub.OnGet("/receptions/4", 200, """{"id":"4","ref":"RCP2612-0004","status":"1"}""");
        var set = new DolibarrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.ReceptionValidate,
            Req("r13", DolibarrActionSpecs.ReceptionValidateKey, """{"reception_id":4}"""), default);

        Assert.Equal("RCP2612-0004", result.ExternalId);
        Assert.Equal("1", result.Data.GetProperty("status").GetString());
        Assert.True(result.Data.GetProperty("verified").GetBoolean());
        Assert.Equal(2, stub.Calls.Count);          // POST validate + GET 回查
    }

    [Fact]
    public async Task 校验采购单回查失败时如实标注未核实()
    {
        var stub = new StubTransport();
        stub.OnPost("/supplierorders/5/validate", 200, """{"success":{"code":200,"message":"Order validated"}}""");
        stub.OnGet("/supplierorders/5", 500, """{"error":{"code":500,"message":"boom"}}""");
        var set = new DolibarrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.OrderValidate,
            Req("r14", DolibarrActionSpecs.OrderValidateKey, """{"order_id":5}"""), default);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.False(result.Data.GetProperty("verified").GetBoolean());
    }

    // ── ⑦ 失败分类 ────────────────────────────────────────────────

    [Fact]
    public async Task 对方业务拒绝时把原话带进审计()
    {
        var stub = new StubTransport();
        stub.OnPost("/supplierorders/5/validate", 500, """
            {"error":{"code":500,"message":"Error when validating Order: ErrorOneLineContainsADisactivatedProduct"}}
            """);
        var set = new DolibarrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.OrderValidate,
            Req("r15", DolibarrActionSpecs.OrderValidateKey, """{"order_id":5}"""), default);

        Assert.Equal(ActionStatuses.Failed, result.Status);
        Assert.Equal(DolibarrErrorCodes.UpstreamRejected, result.Code);
        var reason = result.Data.GetProperty("reason").GetString()!;
        Assert.Contains("ErrorOneLineContainsADisactivatedProduct", reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 业务拒绝的真原因在_error_0_里而不是那句通用_message()
    {
        // 2026-12-09 对 Dolibarr 24.0.3 实测：走 Users::create 这类业务层时，
        // error.message 永远是一句通用的 "Internal Server Error: Error creating"，
        // 真正原因被塞在数字键 error["0"] 里（PHP 数组直接 json_encode 的结果）。
        // 负控：把 ErrorParts 的 detail 改成只读 message → 本条红，
        // 审计的 reason 会退化成那句通用废话，人看不出到底为什么被拒。
        var stub = new StubTransport();
        stub.OnPost("/supplierorders/5/validate", 500, """
            {"error":{"code":500,
                      "message":"Internal Server Error: Error creating",
                      "0":"ErrorOneLineContainsADisactivatedProduct"}}
            """);
        var set = new DolibarrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.OrderValidate,
            Req("r15b", DolibarrActionSpecs.OrderValidateKey, """{"order_id":5}"""), default);

        Assert.Equal(DolibarrErrorCodes.UpstreamRejected, result.Code);
        var reason = result.Data.GetProperty("reason").GetString()!;
        Assert.Contains("ErrorOneLineContainsADisactivatedProduct", reason, StringComparison.Ordinal);
        Assert.DoesNotContain("Error creating", reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 字段缺失归参数不合法_而不是业务拒绝()
    {
        // API 层的校验失败也是 500，但它是「你少传了字段」，不是「对方业务不允许」。
        // 归错会让人去翻制度，而真正的原因是调用方漏了参数。
        // 负控：删掉 "field missing" 那条分支 → 本条红，落到 UpstreamRejected。
        var stub = new StubTransport();
        stub.OnPost("/supplierorders", 500,
            """{"error":{"code":500,"message":"Internal Server Error: socid field missing"}}""");
        var set = new DolibarrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.OrderCreate,
            Req("r15c", DolibarrActionSpecs.OrderCreateKey, """{"socid":3,"lines":[]}"""), default);

        Assert.Equal(DolibarrErrorCodes.InvalidPayload, result.Code);
    }

    [Fact]
    public async Task 超时判未知而不是失败_否则永远不会去查证()
    {
        var stub = new StubTransport();
        stub.TimeoutOn("/supplierorders/5/validate");
        var set = new DolibarrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.OrderValidate,
            Req("r16", DolibarrActionSpecs.OrderValidateKey, """{"order_id":5}"""), default);

        Assert.Equal(ActionStatuses.Unknown, result.Status);
        Assert.Equal(DolibarrErrorCodes.Timeout, result.Code);
    }

    [Fact]
    public async Task 假密钥被对方拒时归类为未认证()
    {
        var stub = new StubTransport();
        stub.OnGet("/thirdparties/1", 401, """{"error":{"code":401,"message":"Unauthorized"}}""");
        var set = new DolibarrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.SupplierQuery, Req("r17", DolibarrActionSpecs.SupplierQueryKey, """{"supplier_id":1}"""), default);

        Assert.Equal(ActionStatuses.Failed, result.Status);
        Assert.Equal(DolibarrErrorCodes.NotAuthenticated, result.Code);
    }

    // ── 装置 ──────────────────────────────────────────────────────

    private static DolibarrOptions Options(bool writes)
        => new("http://127.0.0.1:8090", "test-key", AllowWrites: writes);

    private static ActionRequest Req(string id, string actionKey, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new ActionRequest(id, "wang", actionKey, doc.RootElement.Clone(), id);
    }

    /// <summary>替身传输：按方法 + 路径前缀回放，并记下每一次调用（含请求体）。</summary>
    private sealed class StubTransport : IDolibarrTransport
    {
        private readonly Dictionary<string, (int Status, string Body)> _routes = new(StringComparer.Ordinal);
        private readonly HashSet<string> _timeouts = new(StringComparer.Ordinal);

        public List<(string Method, string Path, string? Body)> Calls { get; } = [];

        public void OnGet(string path, int status, string body) => _routes["GET " + path] = (status, body);
        public void OnPost(string path, int status, string body) => _routes["POST " + path] = (status, body);
        public void TimeoutOn(string path) => _timeouts.Add(path);

        public ValueTask<DolibarrResponse> SendAsync(string method, string path, string? jsonBody, CancellationToken ct)
        {
            Calls.Add((method, path, jsonBody));
            if (_timeouts.Contains(path))
                return ValueTask.FromResult(new DolibarrResponse(0, "", "timeout"));

            if (_routes.TryGetValue(method + " " + path, out var routed))
                return ValueTask.FromResult(new DolibarrResponse(routed.Status, routed.Body));

            // 没配的路由当作对方 404：让「忘了打桩」表现为失败而不是静默通过。
            return ValueTask.FromResult(new DolibarrResponse(404, """{"error":{"code":404,"message":"not found"}}"""));
        }
    }
}
