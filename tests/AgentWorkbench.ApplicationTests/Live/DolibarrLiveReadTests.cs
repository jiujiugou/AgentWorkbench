using AgentWorkbench.Dolibarr;
using AgentWorkbench.Ports;
using System.Text.Json;
using Xunit;

namespace AgentWorkbench.ApplicationTests.Live;

/// <summary>
/// 对真实 Dolibarr 的只读验收。与假件测试的区别：这里的请求真的发到本机 8090，
/// 状态码与拒绝理由由对方产生，不由我们编造。
/// <para>
/// 凭据只从环境变量读，绝不写进代码或配置：AW_DOLIBARR_RUN_LIVE=1 + AW_DOLIBARR_KEY，
/// 另有可选的 AW_DOLIBARR_BASE（默认 http://127.0.0.1:8090）。默认不开，缺开关时直接返回——
/// 这是「没跑」，不是「通过」。它不进默认口径，只有显式开启才算数。
/// </para>
/// <para>
/// 只放只读：写链路会真改数据库，等 B2 的跨系统动作再单独开关。
/// </para>
/// </summary>
public sealed class DolibarrLiveReadTests
{
    private static DolibarrOptions? LiveOptions()
    {
        if (Environment.GetEnvironmentVariable("AW_DOLIBARR_RUN_LIVE") != "1") return null;
        var key = Environment.GetEnvironmentVariable("AW_DOLIBARR_KEY");
        if (string.IsNullOrWhiteSpace(key)) return null;
        var baseUrl = Environment.GetEnvironmentVariable("AW_DOLIBARR_BASE") ?? "http://127.0.0.1:8090";
        return new DolibarrOptions(baseUrl, key, "/api/index.php", 15, AllowWrites: false);
    }

    [Fact]
    public async Task 真连时凭据有效且对方自报版本()
    {
        var options = LiveOptions();
        if (options is null) return;

        using var transport = new HttpDolibarrTransport(options);
        var response = await transport.SendAsync("GET", "/status", null, default);

        Assert.Equal(200, response.StatusCode);
        using var doc = JsonDocument.Parse(response.Body);
        var success = doc.RootElement.GetProperty("success");
        // 版本号由对方给，不是我们写死的常量——这条是「真的连上了」最省事的证据。
        Assert.False(string.IsNullOrWhiteSpace(success.GetProperty("dolibarr_version").GetString()));
        // access_locked 是字符串 "0"，不是数字 0 —— Dolibarr 把 PHP 的标量原样吐出来，
        // 这里顺手钉住这个形状，免得以后有人按 int 读然后炸在运行期。
        Assert.Equal("0", success.GetProperty("access_locked").GetString());
    }

    [Fact]
    public async Task 真连时查不存在的供应商_如实报查不到()
    {
        // 这一步不证明「能读到数据」，证明的是三件更基础的事：
        //   我们的 adapter 真的发出了请求、对方真的回了 404、我们把它翻成了 not_found。
        // 六句里第 1 句「查不到就明说查不到」在这个端点上落地。
        var options = LiveOptions();
        if (options is null) return;

        using var transport = new HttpDolibarrTransport(options);
        var set = new DolibarrActionSet(options, transport);

        var result = await set.Executor.ExecuteAsync(
            DolibarrActionSpecs.SupplierQuery,
            new ActionRequest(
                "live-supplier-404",
                "live",
                DolibarrActionSpecs.SupplierQueryKey,
                JsonSerializer.SerializeToElement(new { supplier_id = 999999 }),
                "live-idem"),
            default);

        Assert.Equal(DolibarrErrorCodes.NotFound, result.Code);
        Assert.Equal(ActionStatuses.Failed, result.Status);
    }

    [Fact]
    public async Task 真连时读回对方权限位_管理员按管理员判_不存在的登录名判拒绝()
    {
        var options = LiveOptions();
        if (options is null) return;

        using var transport = new HttpDolibarrTransport(options);
        var reader = new DolibarrRightsReader(transport);

        var admin = await reader.ReadAsync("admin", default);
        Assert.NotNull(admin);
        Assert.True(admin!.IsActive);
        Assert.True(admin.IsAdmin);
        // 实测响应的 rights 树里这四个模块位都存在（见 DolibarrRights 映射）。
        Assert.True(admin.Has("societe.lire"));
        Assert.True(admin.Has("produit.lire"));
        Assert.True(admin.Has("fournisseur.commande.creer"));
        Assert.True(admin.Has("reception.creer"));

        var missing = await reader.ReadAsync("no-such-login-aw", default);
        Assert.Null(missing);

        var snapshot = new DolibarrPermissionSnapshot();
        snapshot.Publish("wang", admin, DateTimeOffset.UtcNow);
        var pdp = new DolibarrPermissionPdp(snapshot, TimeSpan.FromSeconds(60));

        Assert.True((await pdp.QueryAsync(
            new PermissionQuery("wang", DolibarrActionSpecs.OrderCreateKey, DolibarrActionSpecs.OrderCreateKey),
            default)).Allow);
        Assert.False((await pdp.QueryAsync(
            new PermissionQuery("zhao", DolibarrActionSpecs.OrderCreateKey, DolibarrActionSpecs.OrderCreateKey),
            default)).Allow);
    }
}
