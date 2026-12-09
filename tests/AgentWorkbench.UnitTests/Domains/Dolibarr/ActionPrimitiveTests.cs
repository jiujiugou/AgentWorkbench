using System.Text.Json;
using AgentWorkbench.Dolibarr;
using AgentWorkbench.Erp;
using AgentWorkbench.LabBooking;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.UnitTests.Domains.Dolibarr;

/// <summary>
/// 正本 §4.9 的原语判据：本地提案（Draft）与外部草稿（Stage）必须是两种东西。
///
/// 这一组不验「文档怎么写」，验两件可观察的事：
/// - Draft 执行后对方系统里没有记录（假 ERP / 假实验室的 ExternalId 为空、单据数为零）；
/// - Stage 执行后对方系统里真的多一条草稿单（协议级替身记下 POST，并拿到对方回的单号）。
///
/// 负控：把 DolibarrActionSpecs.OrderCreate 的 Primitive 从 Stage 改回 Draft → P06_2 红；
/// 把 InMemoryFakeErp.DoDraft 改成生成单号 → P06_1 红。
/// </summary>
public sealed class ActionPrimitiveTests
{
    [Fact]
    public async Task P06_1_本地提案零外部记录()
    {
        var erp = new ErpActionSet();
        var request = new ActionRequest(
            "p06-draft-1", "wang", ErpActionSpecs.DraftKey,
            JsonDocument.Parse("""{"document_id":"PO-1","amount":10}""").RootElement.Clone(), null);

        // 直接打执行体：Draft 是提案，过闸之前就该能判「碰没碰对方」。
        var result = await erp.FakeErp.ExecuteAsync(ErpActionSpecs.Draft, request, default);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Null(result.ExternalId);
        Assert.Equal(0, erp.FakeErp.DocumentCount);
        Assert.Equal(1, erp.FakeErp.DraftCallCount);
        Assert.Equal(ActionPrimitives.Draft, ErpActionSpecs.Draft.Primitive);
        Assert.False(ErpActionSpecs.Draft.SideEffecting);
    }

    [Fact]
    public async Task P06_2_外部草稿在对方系统留下单据()
    {
        var stub = new StubTransport();
        stub.OnPost("/supplierorders", 200, "88");
        var set = new DolibarrActionSet(Options(writes: true), stub);

        Assert.Equal(ActionPrimitives.Stage, DolibarrActionSpecs.OrderCreate.Primitive);
        Assert.Equal(ActionPrimitives.Stage, DolibarrActionSpecs.ReceptionCreate.Primitive);
        Assert.True(DolibarrActionSpecs.OrderCreate.SideEffecting);

        var result = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.OrderCreate,
            Req("p06-stage-1", DolibarrActionSpecs.OrderCreateKey,
                """{"supplier_id":1,"lines":[{"product_id":1,"qty":1,"unit_price":10}]}"""),
            default);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal("88", result.ExternalId);
        // 对方的草稿单真发出去了：不是靠 spec 声明推断，是看传输层记下的那次 POST。
        var call = Assert.Single(stub.Calls);
        Assert.Equal("POST", call.Method);
        Assert.Equal("/supplierorders", call.Path);
    }

    [Fact]
    public void P06_3_五原语名单本身不混同()
    {
        Assert.Equal(["Query", "Draft", "Stage", "Submit", "Cancel"], ActionPrimitives.All);
        Assert.Equal(5, ActionPrimitives.All.Distinct(StringComparer.Ordinal).Count());
        // 假域的提案仍叫 Draft；真域的外部草稿叫 Stage。两处声明都必须按名可取。
        Assert.Equal(ActionPrimitives.Draft, LabActionSpecs.Draft.Primitive);
        Assert.Equal(ActionPrimitives.Stage, DolibarrActionSpecs.ReceptionCreate.Primitive);
    }

    private static DolibarrOptions Options(bool writes)
        => new("http://127.0.0.1:8090", "test-key", AllowWrites: writes);

    private static ActionRequest Req(string id, string actionKey, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new ActionRequest(id, "wang", actionKey, doc.RootElement.Clone(), id);
    }

    private sealed class StubTransport : IDolibarrTransport
    {
        private readonly Dictionary<string, (int Status, string Body)> _routes = new(StringComparer.Ordinal);

        public List<(string Method, string Path, string? Body)> Calls { get; } = [];

        public void OnPost(string path, int status, string body) => _routes["POST " + path] = (status, body);

        public ValueTask<DolibarrResponse> SendAsync(string method, string path, string? jsonBody, CancellationToken ct)
        {
            Calls.Add((method, path, jsonBody));
            return _routes.TryGetValue(method + " " + path, out var routed)
                ? ValueTask.FromResult(new DolibarrResponse(routed.Status, routed.Body))
                : ValueTask.FromResult(new DolibarrResponse(404, """{"error":{"code":404,"message":"not found"}}"""));
        }
    }
}
