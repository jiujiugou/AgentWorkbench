using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Dolibarr;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.ApplicationTests.ActionGateway;

/// <summary>
/// 正本 §4.2 / P04：写动作的回查口按动作声明，不按域给。
///
/// 判据三条（P04-1/2/3）：
/// - 动作级 QueryKey 指向本域的只读回查口，且每个写动作声明自己的键（采购单按 order_id、收货单按 reception_id）；
/// - 回查口 404（对方明确说没有）判失败而不是托管；传输超时是「问不出」，落托管；
/// - 查证参数由域提供、底座不猜：底座查证时不重放写动作，只调声明的那个读口一次。
///
/// 负控：把 ReceptionCreate.QueryKey 删掉 → P04_1 红；把 ResolveQuerySpecAsync 改成恒用 set.QuerySpec → P04_1 红。
/// </summary>
public sealed class ActionLevelQueryTests
{
    [Fact]
    public void P04_1_每个写动作声明自己的只读回查口()
    {
        Assert.Equal(DolibarrActionSpecs.OrderQueryKey, DolibarrActionSpecs.OrderCreate.QueryKey);
        Assert.Equal(DolibarrActionSpecs.OrderQueryKey, DolibarrActionSpecs.OrderValidate.QueryKey);
        Assert.Equal(DolibarrActionSpecs.ReceptionQueryKey, DolibarrActionSpecs.ReceptionCreate.QueryKey);
        Assert.Equal(DolibarrActionSpecs.ReceptionQueryKey, DolibarrActionSpecs.ReceptionValidate.QueryKey);

        var query = DolibarrActionSpecs.ReceptionQuery;
        Assert.Equal(ActionPrimitives.Query, query.Primitive);
        Assert.False(query.SideEffecting);
        Assert.Contains(query, DolibarrActionSpecs.All);
    }

    [Fact]
    public async Task P04_2_对方明确说没有时判失败而不是托管()
    {
        var stub = new StubDolibarrTransport();
        stub.OnGet("/receptions/404", 404, """{"error":{"code":404,"message":"Reception not found"}}""");
        var set = new DolibarrActionSet(Options(), stub);

        var result = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.ReceptionQuery,
            Req("p04-404", DolibarrActionSpecs.ReceptionQueryKey, """{"reception_id":404}"""),
            default);

        Assert.Equal(ActionStatuses.Failed, result.Status);
        Assert.Equal(DolibarrErrorCodes.NotFound, result.Code);
        Assert.Null(result.ExternalId);
    }

    [Fact]
    public async Task P04_3_超时后按动作声明的回查口查证且写动作零重放()
    {
        // 走 ActionRunService 真链路：写超时 → 按动作声明的 QueryKey 查一次 → 查到，收口。
        // 传输替身记下每一次 HTTP：POST 只能有一次（零重放），GET 查证也只一次。
        // 校验动作带 order_id，超时后能按它查证——这是真实链路上可查的那一格。
        // 建单超时后对方单号还不知道，那是物理边界（此处不假装能查）。
        var stub = new StubDolibarrTransport();
        stub.OnPost("/supplierorders/1/validate", 0, "");   // 传输超时：对方可能已校验，不知道
        stub.OnGet("/supplierorders/1", 200,
            """{"id":1,"ref":"PO-LIVE","statut":"1","total_ttc":100,"lines":[]}""");
        var set = new DolibarrActionSet(Options(), stub);
        var (service, _, _) = TestHarness.Create(set);

        var result = await service.RunAsync(
            Req("p04-timeout", DolibarrActionSpecs.OrderValidateKey, """{"order_id":1}"""),
            default);

        // 查到了就是 succeeded：用动作自己声明的 order.query 按 order_id 查，而不是重放 validate。
        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal(ActionSuccessCodes.VerifiedByQuery, result.Code);
        var posts = stub.Calls.Where(c => c.Method == "POST" && c.Path == "/supplierorders/1/validate").ToList();
        Assert.Single(posts);  // 写动作零重放
        var gets = stub.Calls.Where(c => c.Method == "GET" && c.Path == "/supplierorders/1").ToList();
        Assert.Single(gets);   // 查证只读一次，用的是动作声明的 QueryKey
    }

    private static DolibarrOptions Options()
        => new("http://127.0.0.1:8090", "test-key", AllowWrites: true);

    private static ActionRequest Req(string id, string actionKey, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new ActionRequest(id, "wang", actionKey, doc.RootElement.Clone(), id);
    }

    /// <summary>
    /// 按方法+路径回放；status=0 视为传输超时（带 TransportError，触发 Unknown→查证分支）；
    /// 没打桩的路径返回 404，忘打桩表现为拒绝而不是静默通过。
    /// </summary>
    private sealed class StubDolibarrTransport : IDolibarrTransport
    {
        private readonly Dictionary<string, (int Status, string Body)> _routes = new(StringComparer.Ordinal);

        public List<(string Method, string Path, string? Body)> Calls { get; } = [];

        public void OnGet(string path, int status, string body) => _routes["GET " + path] = (status, body);
        public void OnPost(string path, int status, string body) => _routes["POST " + path] = (status, body);

        public ValueTask<DolibarrResponse> SendAsync(string method, string path, string? jsonBody, CancellationToken ct)
        {
            Calls.Add((method, path, jsonBody));
            (int Status, string Body) routed = _routes.TryGetValue(method + " " + path, out var r)
                ? r : (404, """{"error":{"code":404,"message":"not found"}}""");
            var error = routed.Status == 0 ? "timeout" : null;
            return ValueTask.FromResult(new DolibarrResponse(routed.Status, routed.Body, error));
        }
    }
}
