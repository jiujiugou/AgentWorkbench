using System.Text.Json;
using AgentWorkbench.Dolibarr;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.ApplicationTests.ActionGateway;

/// <summary>
/// Dolibarr 动作域对<b>本机真系统</b>的验收（127.0.0.1:8090，24.0.3 + MariaDB）。
///
/// 与 UnitTests 里的 DolibarrDomainTests 的分工：
/// - 那边用替身传输测「域自己声明的语义对不对」；
/// - 这边打真 HTTP，测「我们的翻译是否与对方真实字段、真实状态机对得上」。
///
/// 开关（缺任一项都直接返回，这是「没跑」不是「通过」）：
///   AW_DOLIBARR_RUN_LIVE=1
///   AW_DOLIBARR_APIKEY=&lt;密钥&gt;
/// 可调：
///   AW_DOLIBARR_BASEURL（默认 http://127.0.0.1:8090）
///   AW_DOLIBARR_ALLOW_WRITES=1（开启建单/校验/收货那条写链，会在对方库里留下单据）
///   AW_DOLIBARR_WAREHOUSE_ID（默认 1）
/// </summary>
public sealed class DolibarrLiveTests
{
    private static DolibarrOptions? LiveOptions(bool allowWrites)
    {
        if (Environment.GetEnvironmentVariable("AW_DOLIBARR_RUN_LIVE") != "1")
            return null;
        var key = Environment.GetEnvironmentVariable("AW_DOLIBARR_APIKEY");
        if (string.IsNullOrWhiteSpace(key))
            return null;

        return new DolibarrOptions(
            BaseUrl: Environment.GetEnvironmentVariable("AW_DOLIBARR_BASEURL") ?? "http://127.0.0.1:8090",
            ApiKey: key,
            TimeoutSeconds: 30,
            AllowWrites: allowWrites);
    }

    [Fact]
    public async Task 真系统上能查到供应商与产品()
    {
        var options = LiveOptions(allowWrites: false);
        if (options is null) return;

        var set = new DolibarrActionSet(options);

        // 不硬编码 id：从 1 往上探，找到第一个真实存在的供应商。
        // 这本身也是一次判据——「对方能报出这个对象」比「我们知道 id」更重要。
        ActionResult? supplier = null;
        for (var id = 1; id <= 20 && supplier is null; id++)
        {
            var r = await set.Executor.ExecuteAsync(
                DolibarrActionSpecs.SupplierQuery,
                Req($"live-sup-{id}", DolibarrActionSpecs.SupplierQueryKey, $$"""{"supplier_id":{{id}}}"""),
                default);
            if (r.Status == ActionStatuses.Succeeded) supplier = r;
        }

        Assert.NotNull(supplier);
        Assert.Equal(ActionStatuses.Succeeded, supplier!.Status);
        Assert.False(string.IsNullOrWhiteSpace(supplier.Data.GetProperty("name").GetString()));

        ActionResult? product = null;
        for (var id = 1; id <= 20 && product is null; id++)
        {
            var r = await set.Executor.ExecuteAsync(
                DolibarrActionSpecs.ProductQuery,
                Req($"live-prod-{id}", DolibarrActionSpecs.ProductQueryKey, $$"""{"product_id":{{id}}}"""),
                default);
            if (r.Status == ActionStatuses.Succeeded) product = r;
        }

        Assert.NotNull(product);
        Assert.False(string.IsNullOrWhiteSpace(product!.Data.GetProperty("ref").GetString()));
        // 库存是第二个 HTTP 口子；它读到了，才说明产品与库存两条资源都通。
        Assert.True(product.Data.GetProperty("stock_readable").GetBoolean());
    }

    [Fact]
    public async Task 真系统上查采购单能拿到对方单号与行号()
    {
        var options = LiveOptions(allowWrites: false);
        if (options is null) return;

        var set = new DolibarrActionSet(options);

        // 实测：草稿单的 ref 是临时号 "(PROV1)"，真正单号 PO2612-xxxx 只在「校验」之后才生成。
        // 所以这里要找一张已校验的单；找不到就说明这套库里还没有走过校验，属于环境问题而不是代码问题。
        ActionResult? order = null;
        for (var id = 1; id <= 40 && order is null; id++)
        {
            var r = await set.Executor.ExecuteAsync(
                DolibarrActionSpecs.OrderQuery,
                Req($"live-po-{id}", DolibarrActionSpecs.OrderQueryKey, $$"""{"order_id":{{id}}}"""),
                default);
            if (r.Status == ActionStatuses.Succeeded && r.Data.GetProperty("status").GetString() == "1")
                order = r;
        }

        Assert.NotNull(order);
        var data = order!.Data;
        var reference = data.GetProperty("ref").GetString();
        Assert.False(string.IsNullOrWhiteSpace(reference));
        Assert.StartsWith("PO", reference, StringComparison.Ordinal);
        Assert.NotEmpty(data.GetProperty("lines").EnumerateArray());
    }

    [Fact]
    public async Task 真系统上跑完整采购链_建单到收货()
    {
        if (Environment.GetEnvironmentVariable("AW_DOLIBARR_ALLOW_WRITES") != "1") return;
        var options = LiveOptions(allowWrites: true);
        if (options is null) return;

        var set = new DolibarrActionSet(options);
        var warehouse = int.TryParse(Environment.GetEnvironmentVariable("AW_DOLIBARR_WAREHOUSE_ID"), out var w) ? w : 1;

        var supplierId = await FirstSupplierAsync(set);
        var productId = await FirstBuyableProductAsync(set);
        Assert.True(supplierId > 0, "本机 Dolibarr 里没有可用的供应商");
        Assert.True(productId > 0, "本机 Dolibarr 里没有可采产品（status_buy=1）");

        // 1) 建单
        var created = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.OrderCreate,
            Req("live-chain-1", DolibarrActionSpecs.OrderCreateKey, $$"""
                {"supplier_id":{{supplierId}},"ref_supplier":"AW-LIVE","lines":[{"product_id":{{productId}},"qty":2,"unit_price":10}]}
                """),
            default);
        Assert.Equal(ActionStatuses.Succeeded, created.Status);
        var orderId = int.Parse(created.ExternalId!);

        // 2) 校验：单号由对方生成，状态由回查确认
        var validated = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.OrderValidate,
            Req("live-chain-2", DolibarrActionSpecs.OrderValidateKey, $$"""{"order_id":{{orderId}}}"""),
            default);
        Assert.Equal(ActionStatuses.Succeeded, validated.Status);
        Assert.StartsWith("PO", validated.ExternalId, StringComparison.Ordinal);
        Assert.True(validated.Data.GetProperty("verified").GetBoolean());
        Assert.Equal("1", validated.Data.GetProperty("status").GetString());

        // 3) 查单拿行号（参数交接物）
        var queried = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.OrderQuery,
            Req("live-chain-3", DolibarrActionSpecs.OrderQueryKey, $$"""{"order_id":{{orderId}}}"""),
            default);
        var lineId = int.Parse(queried.Data.GetProperty("lines")[0].GetProperty("id").GetString()!);
        Assert.True(lineId > 0);

        // 4) 建收货：只传行号，产品与供应商由执行体从采购单里读
        var reception = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.ReceptionCreate,
            Req("live-chain-4", DolibarrActionSpecs.ReceptionCreateKey,
                $$"""{"order_id":{{orderId}},"order_line_id":{{lineId}},"qty":2,"warehouse_id":{{warehouse}}}"""),
            default);
        Assert.Equal(ActionStatuses.Succeeded, reception.Status);
        var receptionId = int.Parse(reception.ExternalId!);

        // 5) 校验收货：回查后的状态才是事实
        var received = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.ReceptionValidate,
            Req("live-chain-5", DolibarrActionSpecs.ReceptionValidateKey, $$"""{"reception_id":{{receptionId}}}"""),
            default);
        Assert.Equal(ActionStatuses.Succeeded, received.Status);
        Assert.StartsWith("RCP", received.ExternalId, StringComparison.Ordinal);
        Assert.True(received.Data.GetProperty("verified").GetBoolean());
        Assert.Equal("1", received.Data.GetProperty("status").GetString());
    }

    // ── 发现可用对象（不硬编码 id）────────────────────────────────

    private static async Task<int> FirstSupplierAsync(IActionSet set)
    {
        for (var id = 1; id <= 20; id++)
        {
            var r = await set.Executor.ExecuteAsync(
                DolibarrActionSpecs.SupplierQuery,
                Req($"find-sup-{id}", DolibarrActionSpecs.SupplierQueryKey, $$"""{"supplier_id":{{id}}}"""), default);
            if (r.Status == ActionStatuses.Succeeded) return id;
        }
        return 0;
    }

    private static async Task<int> FirstBuyableProductAsync(IActionSet set)
    {
        for (var id = 1; id <= 20; id++)
        {
            var r = await set.Executor.ExecuteAsync(
                DolibarrActionSpecs.ProductQuery,
                Req($"find-prod-{id}", DolibarrActionSpecs.ProductQueryKey, $$"""{"product_id":{{id}}}"""), default);
            if (r.Status != ActionStatuses.Succeeded) continue;
            var buy = r.Data.GetProperty("status_buy");
            if (buy.ValueKind == JsonValueKind.True) return id;
        }
        return 0;
    }

    private static ActionRequest Req(string id, string actionKey, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new ActionRequest(id, "wang", actionKey, doc.RootElement.Clone(), id);
    }
}
