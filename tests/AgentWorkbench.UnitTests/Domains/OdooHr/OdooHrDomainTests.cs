using System.Text.Json;
using AgentWorkbench.OdooHr;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.UnitTests.Domains.OdooHr;

/// <summary>
/// Odoo hr 动作域（云端 18 + PG16，三能力）的单元测试。
///
/// 这一组守的是「域自己声明的语义」，不是「HTTP 能不能通」：
/// - 每种拒绝都必须在<b>发出请求之前</b>发生（CallCount == 0），否则「五道闸不过零外呼」是空话；
/// - Odoo 的错误是 <c>error.data.name</c> 里的异常类名，分类只看类名不看 message（后者走 i18n）；
/// - <b>写完必须回读</b>：create 只给 id、write 返回 true 只代表 ORM 没抛，
///   审计里「对方变成什么」只能是读出来的。
/// 真连测试走环境变量开关，不在这里。
/// </summary>
public sealed class OdooHrDomainTests
{
    // ── ① 规格目录 ────────────────────────────────────────────────

    [Fact]
    public async Task 规格目录三条且都带_odoo_前缀()
    {
        var all = await new OdooHrActionSpecRegistry().ListAsync(default);

        Assert.Equal(3, all.Count);
        Assert.Equal(3, all.Select(s => s.ActionKey).Distinct(StringComparer.Ordinal).Count());
        // 前缀不是洁癖：多域联用时 ActionSetRegistry 遇到同名键会直接抛、让宿主起不来。
        Assert.All(all, s => Assert.StartsWith("odoo.", s.ActionKey, StringComparison.Ordinal));
        Assert.All(all, s => Assert.StartsWith("odoo.schema.", s.SchemaId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task 写能力都要审批而读能力不要()
    {
        var registry = new OdooHrActionSpecRegistry();

        foreach (var key in new[] { OdooHrActionSpecs.DepartmentCreateKey, OdooHrActionSpecs.DepartmentArchiveKey })
        {
            var spec = await registry.FindAsync(key, default);
            Assert.NotNull(spec);
            Assert.True(spec!.RequiresApproval, $"{key} 有外部副作用，必须审批");
            Assert.True(spec.SideEffecting, $"{key} 必须声明 SideEffecting");
        }

        var query = await registry.FindAsync(OdooHrActionSpecs.DepartmentQueryKey, default);
        Assert.False(query!.RequiresApproval);
        Assert.False(query.SideEffecting);
    }

    [Fact]
    public async Task 两个写动作都声明了只能人工收回()
    {
        // automatic 的意思是「有逆动作且允许自动执行」。Odoo 这边两个写动作都不是：
        // 有子部门时不能归档、恢复已归档部门要走另一次审批。声明 automatic 会是空头承诺，
        // 而装配期校验会把它揪出来（automatic 要求 SideEffecting，那条只挡住了「无副作用却声称能收回」）。
        var registry = new OdooHrActionSpecRegistry();
        foreach (var key in new[] { OdooHrActionSpecs.DepartmentCreateKey, OdooHrActionSpecs.DepartmentArchiveKey })
        {
            var spec = await registry.FindAsync(key, default);
            Assert.Equal(RecallModes.ManualOnly, spec!.RecallMode);
        }

        var query = await registry.FindAsync(OdooHrActionSpecs.DepartmentQueryKey, default);
        Assert.Equal(RecallModes.Unspecified, query!.RecallMode);
    }

    // ── ② 零外呼 ──────────────────────────────────────────────────

    [Fact]
    public async Task 未配置时执行被拒且零调用()
    {
        var stub = new StubTransport();
        var set = new OdooHrActionSet(OdooHrOptions.Unconfigured, stub);

        var result = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentCreate,
            Req("o1", OdooHrActionSpecs.DepartmentCreateKey, """{"name":"研发"}"""), default);

        Assert.Equal(ActionStatuses.Failed, result.Status);
        Assert.Equal(OdooHrErrorCodes.NotConfigured, result.Code);
        Assert.Empty(stub.Calls);
    }

    [Fact]
    public async Task 只读边界下写动作被拒且零调用()
    {
        var stub = new StubTransport();
        var set = new OdooHrActionSet(Options(writes: false), stub);

        var create = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentCreate,
            Req("o2", OdooHrActionSpecs.DepartmentCreateKey, """{"name":"研发"}"""), default);
        var archive = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentArchive,
            Req("o3", OdooHrActionSpecs.DepartmentArchiveKey, """{"department_id":7}"""), default);

        Assert.Equal(OdooHrErrorCodes.WritesDisabled, create.Code);
        Assert.Equal(OdooHrErrorCodes.WritesDisabled, archive.Code);
        Assert.Empty(stub.Calls);
    }

    // ── ③ 参数与业务判据 ──────────────────────────────────────────

    [Theory]
    [InlineData("""{}""", "缺 name")]
    [InlineData("""{"name":""}""", "name 是空串")]
    [InlineData("""{"name":"x","parent_id":0}""", "parent_id 不是正数")]
    public async Task 建部门参数不合形状时不发请求(string json, string why)
    {
        var stub = new StubTransport();
        var set = new OdooHrActionSet(Options(writes: true), stub);

        var decision = await set.Schema.ValidateAsync(
            OdooHrActionSpecs.DepartmentCreate, Req("o4", OdooHrActionSpecs.DepartmentCreateKey, json), default);

        Assert.False(decision.Valid, why);
        Assert.Empty(stub.Calls);
    }

    [Fact]
    public async Task 部门名含斜杠被业务判据拒绝()
    {
        // Odoo 用 '/' 拼 complete_name（"R&D / Backend"），名字里带斜杠会让路径解析错位，
        // 而 ORM 不拦。这条只能由我们判。
        var set = new OdooHrActionSet(Options(writes: true), new StubTransport());

        var decision = await set.Rules.EvaluateAsync(
            Req("o5", OdooHrActionSpecs.DepartmentCreateKey, """{"name":"研发/后端"}"""), default);

        Assert.False(decision.Allow);
        Assert.Contains("complete_name", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 业务判据不查对方()
    {
        // 规则闸一旦查对方，「五道闸不过零外呼」这条判据就被它自己破坏了。
        // 父子成环这类对方拦得住的，不在这一层重复实现。
        var stub = new StubTransport();
        var set = new OdooHrActionSet(Options(writes: true), stub);

        await set.Rules.EvaluateAsync(
            Req("o6", OdooHrActionSpecs.DepartmentCreateKey, """{"name":"研发","parent_id":3}"""), default);

        Assert.Empty(stub.Calls);
    }

    // ── ④ 写：新建必须回读 ────────────────────────────────────────

    [Fact]
    public async Task 建部门成功后必须回读一次()
    {
        var stub = new StubTransport();
        stub.Enqueue("hr.department", "create", """{"jsonrpc":"2.0","id":1,"result":42}""");
        stub.Enqueue("hr.department", "read", """
            {"jsonrpc":"2.0","id":2,"result":[
              {"id":42,"name":"研发","complete_name":"研发","parent_id":false,
               "manager_id":[7,"张三"],"active":true}]}
            """);
        var set = new OdooHrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentCreate,
            Req("o7", OdooHrActionSpecs.DepartmentCreateKey, """{"name":"研发","manager_id":7}"""), default);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal(OdooHrSuccessCodes.Created, result.Code);
        Assert.Equal("42", result.ExternalId);

        // create 会给 id，但不给记录。审计要写「对方变成什么」，那必须是读出来的。
        Assert.Equal(2, stub.Calls.Count);
        Assert.Equal("create", stub.Calls[0].Method);
        Assert.Equal("read", stub.Calls[1].Method);

        var data = result.Data;
        Assert.Equal("研发", data.GetProperty("complete_name").GetString());
        Assert.Equal(7, data.GetProperty("manager_id").GetInt32());
        Assert.True(data.GetProperty("created").GetBoolean());
    }

    [Fact]
    public async Task 建成了但回读不到时判未知而不是失败()
    {
        // 「建成了但读不回来」不是「没建成」。判失败会让人重做，而副作用可能已经发生。
        var stub = new StubTransport();
        stub.Enqueue("hr.department", "create", """{"jsonrpc":"2.0","id":1,"result":42}""");
        stub.Enqueue("hr.department", "read", """{"jsonrpc":"2.0","id":2,"result":[]}""");
        var set = new OdooHrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentCreate,
            Req("o8", OdooHrActionSpecs.DepartmentCreateKey, """{"name":"研发"}"""), default);

        Assert.Equal(ActionStatuses.Unknown, result.Status);
        Assert.Contains("42", result.Data.GetProperty("reason").GetString()!, StringComparison.Ordinal);
    }

    // ── ⑤ 写：归档要前像 + 回读 ──────────────────────────────────

    [Fact]
    public async Task 归档先读前像再写再回读确认()
    {
        var stub = new StubTransport();
        stub.Enqueue("hr.department", "read", """
            {"jsonrpc":"2.0","id":1,"result":[
              {"id":7,"name":"研发","complete_name":"研发 / 平台","parent_id":[3,"总部"],
               "manager_id":false,"active":true}]}
            """);
        stub.Enqueue("hr.department", "write", """{"jsonrpc":"2.0","id":2,"result":true}""");
        stub.Enqueue("hr.department", "read", """
            {"jsonrpc":"2.0","id":3,"result":[
              {"id":7,"name":"研发","complete_name":"研发 / 平台","parent_id":[3,"总部"],
               "manager_id":false,"active":false}]}
            """);
        var set = new OdooHrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentArchive,
            Req("o9", OdooHrActionSpecs.DepartmentArchiveKey, """{"department_id":7}"""), default);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal(OdooHrSuccessCodes.Archived, result.Code);
        Assert.Equal(3, stub.Calls.Count);
        Assert.Equal(["read", "write", "read"], stub.Calls.Select(c => c.Method));

        // 前像里的父部门必须是摊平后的 id，不是 [3,"总部"] 那个二元组——
        // 后者直接进 JSON，前端会看到一个没有标签的数组。
        Assert.Equal(3, result.Data.GetProperty("parent_id").GetInt32());
        Assert.True(result.Data.GetProperty("archived_from_active").GetBoolean());
    }

    [Fact]
    public async Task 已经归档的部门再归档是幂等成功而不是失败()
    {
        // 目的已经达成。判失败会让人以为要重做，还可能触发一次多余的写。
        var stub = new StubTransport();
        stub.Enqueue("hr.department", "read", """
            {"jsonrpc":"2.0","id":1,"result":[
              {"id":7,"name":"研发","complete_name":"研发","parent_id":false,
               "manager_id":false,"active":false}]}
            """);
        var set = new OdooHrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentArchive,
            Req("o10", OdooHrActionSpecs.DepartmentArchiveKey, """{"department_id":7}"""), default);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.True(result.Data.GetProperty("already_archived").GetBoolean());
        // 只读了前像，没有写。已经归档就不该产生副作用。
        Assert.Single(stub.Calls);
        Assert.Equal("read", stub.Calls[0].Method);
    }

    [Fact]
    public async Task 写归档返回成功但回读仍是启用时判未知()
    {
        // Odoo 的 write 返回 true 只代表 ORM 没抛，不代表状态真的变了。
        var stub = new StubTransport();
        stub.Enqueue("hr.department", "read", """
            {"jsonrpc":"2.0","id":1,"result":[
              {"id":7,"name":"研发","complete_name":"研发","parent_id":false,
               "manager_id":false,"active":true}]}
            """);
        stub.Enqueue("hr.department", "write", """{"jsonrpc":"2.0","id":2,"result":true}""");
        stub.Enqueue("hr.department", "read", """
            {"jsonrpc":"2.0","id":3,"result":[
              {"id":7,"name":"研发","complete_name":"研发","parent_id":false,
               "manager_id":false,"active":true}]}
            """);
        var set = new OdooHrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentArchive,
            Req("o11", OdooHrActionSpecs.DepartmentArchiveKey, """{"department_id":7}"""), default);

        Assert.Equal(ActionStatuses.Unknown, result.Status);
    }

    // ── ⑥ 读 ──────────────────────────────────────────────────────

    [Fact]
    public async Task 按完整路径查询命中一条()
    {
        var stub = new StubTransport();
        stub.Enqueue("hr.department", "search_read", """
            {"jsonrpc":"2.0","id":1,"result":[
              {"id":9,"name":"Backend","complete_name":"R&D / Backend","parent_id":[3,"R&D"],
               "manager_id":false,"active":true}]}
            """);
        var set = new OdooHrActionSet(Options(writes: false), stub);

        var result = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentQuery,
            Req("o12", OdooHrActionSpecs.DepartmentQueryKey, """{"complete_name":"R&D / Backend"}"""), default);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal("9", result.ExternalId);
        Assert.Equal("R&D / Backend", result.Data.GetProperty("complete_name").GetString());

        // search_read 的 args 是 [[domain], fields] 两层嵌套，摊平会变成语法错。
        // 断言要解码后再看值：JsonSerializer 会把 & 转成 \u0026，直接比对原始文本会假红。
        Assert.Equal("search_read", stub.Calls[0].Method);
        using var sent = JsonDocument.Parse(stub.Calls[0].Args);
        var domain = sent.RootElement[0][0];
        Assert.Equal("complete_name", domain[0].GetString());
        Assert.Equal("=", domain[1].GetString());
        Assert.Equal("R&D / Backend", domain[2].GetString());
    }

    [Fact]
    public async Task 查不到时如实报_not_found()
    {
        var stub = new StubTransport();
        stub.Enqueue("hr.department", "read", """{"jsonrpc":"2.0","id":1,"result":[]}""");
        var set = new OdooHrActionSet(Options(writes: false), stub);

        var result = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentQuery,
            Req("o13", OdooHrActionSpecs.DepartmentQueryKey, """{"department_id":999}"""), default);

        Assert.Equal(ActionStatuses.Failed, result.Status);
        Assert.Equal(OdooHrErrorCodes.NotFound, result.Code);
    }

    // ── ⑦ 失败分类：只看类名，不看 message ────────────────────────

    [Theory]
    [InlineData("odoo.exceptions.AccessError", OdooHrErrorCodes.ScopeDenied)]
    [InlineData("odoo.exceptions.ValidationError", OdooHrErrorCodes.InvalidPayload)]
    [InlineData("odoo.exceptions.UserError", OdooHrErrorCodes.UpstreamRejected)]
    [InlineData("odoo.exceptions.MissingError", OdooHrErrorCodes.NotFound)]
    [InlineData("odoo.exceptions.SomeFutureError", OdooHrErrorCodes.UpstreamError)]
    public async Task 错误按异常类名分类_不看_message(string exception, string expectedCode)
    {
        // message 走 i18n，换语言就变；类名是 Odoo 的协议常量。
        var stub = new StubTransport();
        stub.Enqueue("hr.department", "create", """
            {"jsonrpc":"2.0","id":1,"error":{"code":200,"message":"Odoo Server Error",
             "data":{"name":"EXCEPTION_NAME","message":"一句话的业务措辞"}}}
            """.Replace("EXCEPTION_NAME", exception, StringComparison.Ordinal));
        var set = new OdooHrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentCreate,
            Req("o14", OdooHrActionSpecs.DepartmentCreateKey, """{"name":"研发"}"""), default);

        Assert.Equal(ActionStatuses.Failed, result.Status);
        Assert.Equal(expectedCode, result.Code);
        var reason = result.Data.GetProperty("reason").GetString()!;
        Assert.Contains(exception, reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 父子成环的拒绝带出对方原话()
    {
        // 实测：成环抛的是 UserError "Recursion Detected."，来自 _parent_store 的环检测，
        // 轮不到源码里那条 @api.constrains 的 ValidationError。照源码推会推错。
        var stub = new StubTransport();
        stub.Enqueue("hr.department", "create", """
            {"jsonrpc":"2.0","id":1,"error":{"code":200,"message":"Odoo Server Error",
             "data":{"name":"odoo.exceptions.UserError","message":"Recursion Detected."}}}
            """);
        var set = new OdooHrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentCreate,
            Req("o15", OdooHrActionSpecs.DepartmentCreateKey, """{"name":"研发","parent_id":9}"""), default);

        Assert.Equal(OdooHrErrorCodes.UpstreamRejected, result.Code);
        Assert.Contains("Recursion Detected", result.Data.GetProperty("reason").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 认证失败归未认证而不是上游错误()
    {
        var stub = new StubTransport { Uid = 0 };
        var set = new OdooHrActionSet(Options(writes: false), stub);

        var result = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentQuery,
            Req("o16", OdooHrActionSpecs.DepartmentQueryKey, """{"department_id":1}"""), default);

        Assert.Equal(OdooHrErrorCodes.NotAuthenticated, result.Code);
        Assert.Empty(stub.Calls);
    }

    [Fact]
    public async Task 超时判未知而不是失败_否则永远不会去查证()
    {
        // 认证成功、写请求发出去之后超时：这才是「不知道成没成」。
        // 认证阶段就连不上是另一回事——那时写动作零外呼，确定没做，应判 Failed 而不是 Unknown。
        var stub = new StubTransport { ExecuteTimeout = true };
        var set = new OdooHrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentArchive,
            Req("o17", OdooHrActionSpecs.DepartmentArchiveKey, """{"department_id":7}"""), default);

        Assert.Equal(ActionStatuses.Unknown, result.Status);
        Assert.Equal(OdooHrErrorCodes.Timeout, result.Code);
    }

    [Fact]
    public async Task 认证阶段就连不上时判失败而不是未知()
    {
        // 写请求根本没发出去，确定没做。判 Unknown 会让上层拿着一个不存在的外部单号去查证，
        // 而查证会问对方「这条在不在」——问的是一条从未发出的请求。
        var stub = new StubTransport { Timeout = true };
        var set = new OdooHrActionSet(Options(writes: true), stub);

        var result = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentArchive,
            Req("o18", OdooHrActionSpecs.DepartmentArchiveKey, """{"department_id":7}"""), default);

        Assert.Equal(ActionStatuses.Failed, result.Status);
        Assert.Equal(OdooHrErrorCodes.UpstreamError, result.Code);
        Assert.Empty(stub.Calls);
    }

    // ── 装置 ──────────────────────────────────────────────────────

    private static OdooHrOptions Options(bool writes)
        => new("http://127.0.0.1:8069", "awodoo", "admin", "secret", AllowWrites: writes);

    private static ActionRequest Req(string id, string actionKey, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new ActionRequest(id, "wang", actionKey, doc.RootElement.Clone(), id);
    }

    /// <summary>
    /// 替身传输：按 <c>model|method</c> 排队回放，并记下每次调用。
    /// 用队列而不是固定路由，是因为同一个方法会被连续调用两次且期望不同——
    /// 归档那条路径就是 read(前像) → write → read(回读)。
    /// </summary>
    private sealed class StubTransport : IOdooHrTransport
    {
        private readonly Dictionary<string, Queue<string>> _routes = new(StringComparer.Ordinal);

        public List<(string Model, string Method, string Args)> Calls { get; } = [];

        /// <summary>authenticate 的返回值：正数是 uid，0 是凭据不对。</summary>
        public int Uid { get; init; } = 2;

        /// <summary>认证阶段就连不上：写动作<b>零外呼</b>，那是确定没做，不是「不知道成没成」。</summary>
        public bool Timeout { get; init; }

        /// <summary>认证成功、但 execute_kw 超时：写请求已经发出去，结果不知道。这一种才该判 Unknown。</summary>
        public bool ExecuteTimeout { get; init; }

        public void Enqueue(string model, string method, string body)
        {
            var key = $"{model}|{method}";
            if (!_routes.TryGetValue(key, out var queue))
                _routes[key] = queue = new Queue<string>();
            queue.Enqueue(body);
        }

        public ValueTask<int> ResolveUidAsync(CancellationToken ct)
            => ValueTask.FromResult(Timeout ? -1 : Uid);

        public async ValueTask<OdooResponse> ExecuteKwAsync(
            string model, string method, IReadOnlyList<object?> args,
            IReadOnlyDictionary<string, object?>? kwargs, CancellationToken ct)
        {
            // 与 HttpOdooHrTransport 同序：先拿 uid，拿不到就不发 execute_kw。
            // 替身少了这一步，测出来的「零外呼」就是假的。
            var uid = await ResolveUidAsync(ct);
            if (uid == 0) return new OdooResponse(0, "", "auth");
            if (uid < 0) return new OdooResponse(0, "", "transport");

            Calls.Add((model, method, JsonSerializer.Serialize(args)));

            if (ExecuteTimeout)
                return new OdooResponse(0, "", "timeout");

            var key = $"{model}|{method}";
            if (_routes.TryGetValue(key, out var queue) && queue.Count > 0)
                return new OdooResponse(200, queue.Dequeue());

            // 没打桩的调用当作对方协议错误：让「忘了配路由」表现为失败而不是静默通过。
            return new OdooResponse(200, """
                {"jsonrpc":"2.0","id":0,"error":{"code":200,"message":"no stub",
                 "data":{"name":"odoo.exceptions.UserError","message":"no stub route"}}}
                """);
        }
    }
}
