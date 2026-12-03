using System.Text.Json;
using AgentWorkbench.Dolibarr;
using AgentWorkbench.Gitea;
using AgentWorkbench.Ports;
using AgentWorkbench.Webapi.Actions;
using Xunit;

namespace AgentWorkbench.ApplicationTests.ActionGateway;

/// <summary>
/// 多域并存的真实验收：<b>同一个进程里同时装着两套真系统</b>
/// —— gitea.com（远端）与 127.0.0.1:8090 的 Dolibarr（本机）。
///
/// 这是 ACT-MULTIDOMAIN-001 一直挂着的那个缺口：此前多域只用两个假件验过路由结构，
/// 没验过「两套真系统、两套凭据、两张动作键表同时在线」。
///
/// 判据只有一条是硬的：<b>域由动作键解析，执行只打到该去的那一家</b>。
/// 所以这里不去断言「两边都返回 200」这种弱结论，而是分别执行两边各一个只读动作，
/// 用对方返回的字段证明请求确实落在了对应的系统上。
///
/// 开关（任一缺失即返回，属「没跑」不是「通过」）：
///   AW_GITEA_RUN_LIVE=1 + AW_GITEA_TOKEN
///   AW_DOLIBARR_RUN_LIVE=1 + AW_DOLIBARR_APIKEY
/// </summary>
public sealed class TwoLiveDomainsTests
{
    [Fact]
    public void 两套真域能装进同一张动作键表且键不冲突()
    {
        var (gitea, dolibarr) = LiveSets();
        if (gitea is null || dolibarr is null) return;

        var registry = new ActionSetRegistry([gitea, dolibarr]);

        Assert.Equal(2, registry.Sets.Count);
        var counts = registry.CountsBySet();
        Assert.Equal(4, counts["Gitea"]);
        Assert.Equal(7, counts["Dolibarr"]);

        // 归属来自各域自己的清单，不是前缀推断。
        Assert.Same(gitea, registry.Resolve(GiteaActionSpecs.IssueCreateKey));
        Assert.Same(dolibarr, registry.Resolve(DolibarrActionSpecs.OrderCreateKey));
        Assert.Null(registry.Resolve("erp.draft"));   // 没装的域必须解析不到
    }

    [Fact]
    public async Task 同一个进程里两个域的请求各打各的真系统()
    {
        var (gitea, dolibarr) = LiveSets();
        if (gitea is null || dolibarr is null) return;

        var registry = new ActionSetRegistry([gitea, dolibarr]);

        // ① Gitea：查默认仓库，返回的 full_name 必须是 gitea.com 那边的真值。
        var giteaSet = registry.Resolve(GiteaActionSpecs.RepoQueryKey);
        Assert.NotNull(giteaSet);
        var repo = await giteaSet!.Executor.ExecuteAsync(
            GiteaActionSpecs.RepoQuery, Req("two-1", GiteaActionSpecs.RepoQueryKey, """{}"""), default);
        Assert.Equal(ActionStatuses.Succeeded, repo.Status);
        Assert.Contains("/", repo.Data.GetProperty("full_name").GetString()!, StringComparison.Ordinal);

        // ② Dolibarr：查一个真实存在的供应商，名字来自 MariaDB 那边的真值。
        var doliSet = registry.Resolve(DolibarrActionSpecs.SupplierQueryKey);
        Assert.NotNull(doliSet);
        Assert.Same(dolibarr, doliSet);

        ActionResult? supplier = null;
        for (var id = 1; id <= 20 && supplier is null; id++)
        {
            var r = await doliSet!.Executor.ExecuteAsync(
                DolibarrActionSpecs.SupplierQuery,
                Req($"two-2-{id}", DolibarrActionSpecs.SupplierQueryKey, $$"""{"supplier_id":{{id}}}"""), default);
            if (r.Status == ActionStatuses.Succeeded) supplier = r;
        }

        Assert.NotNull(supplier);
        Assert.False(string.IsNullOrWhiteSpace(supplier!.Data.GetProperty("name").GetString()));

        // ③ 两个域各自的调用计数互不串：Gitea 那一次只打在 Gitea 上。
        Assert.Equal(1, ((GiteaAdapter)gitea.Executor).HttpCallCount);
    }

    private static (IActionSet? Gitea, IActionSet? Dolibarr) LiveSets()
    {
        var giteaToken = Environment.GetEnvironmentVariable("AW_GITEA_TOKEN");
        var doliKey = Environment.GetEnvironmentVariable("AW_DOLIBARR_APIKEY");
        if (Environment.GetEnvironmentVariable("AW_GITEA_RUN_LIVE") != "1" || string.IsNullOrWhiteSpace(giteaToken))
            return (null, null);
        if (Environment.GetEnvironmentVariable("AW_DOLIBARR_RUN_LIVE") != "1" || string.IsNullOrWhiteSpace(doliKey))
            return (null, null);

        var gitea = new GiteaActionSet(new GiteaOptions(
            BaseUrl: Environment.GetEnvironmentVariable("AW_GITEA_BASEURL") ?? "https://gitea.com",
            Token: giteaToken,
            DefaultOwner: Environment.GetEnvironmentVariable("AW_GITEA_OWNER") ?? "jiujiugou",
            DefaultRepo: Environment.GetEnvironmentVariable("AW_GITEA_REPO") ?? "test",
            TimeoutSeconds: 30,
            AllowWrites: false));

        var dolibarr = new DolibarrActionSet(new DolibarrOptions(
            BaseUrl: Environment.GetEnvironmentVariable("AW_DOLIBARR_BASEURL") ?? "http://127.0.0.1:8090",
            ApiKey: doliKey,
            TimeoutSeconds: 30,
            AllowWrites: false));

        return (gitea, dolibarr);
    }

    private static ActionRequest Req(string id, string actionKey, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new ActionRequest(id, "wang", actionKey, doc.RootElement.Clone(), id);
    }
}
