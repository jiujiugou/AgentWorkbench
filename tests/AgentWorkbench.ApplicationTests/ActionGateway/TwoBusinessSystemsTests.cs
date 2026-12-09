using System.Text.Json;
using AgentWorkbench.Dolibarr;
using AgentWorkbench.OdooHr;
using AgentWorkbench.Ports;
using AgentWorkbench.Tools.Builtin;
using AgentWorkbench.Webapi.Action;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentWorkbench.ApplicationTests.ActionGateway;

/// <summary>
/// 两个<b>业务体系</b>同时装进同一个宿主：Dolibarr（采购/ERP）与 Odoo hr（人事组织）。
///
/// 与 <c>TwoLiveDomainsTests</c> 的分工：那一组证的是「两套不同协议的远端能同时在线」，
/// 这一组证的是<b>企业真实组合</b>——一家管采购、一家管人事，一套配置、一张动作键表、
/// 一个模型可见的能力清单。<c>MultiDomainRoutingTests</c> 用假件证路由结构，
/// 这里用真域的清单证「路由结构套上真数据仍然成立」。
///
/// 四件事各自对应一个会红的具体改法，见各用例注释。
/// </summary>
public sealed class TwoBusinessSystemsTests
{
    /// <summary>
    /// 两张真清单合进一张表：键不冲突、归属唯一、没装的域解析不到。
    /// 会红：把 <see cref="ActionSetRegistry.Resolve"/> 改成回退 <c>Sets[0]</c>——
    /// <c>erp.draft</c> 会解析到 Dolibarr 而不是 null，最后一条断言先断。
    /// </summary>
    [Fact]
    public void 两个业务体系的动作键合表不冲突且归属唯一()
    {
        var dolibarr = new DolibarrActionSet(DolibarrOptions.Unconfigured);
        var odoo = new OdooHrActionSet(OdooHrOptions.Unconfigured);

        var registry = new ActionSetRegistry([dolibarr, odoo]);

        Assert.Equal(2, registry.Sets.Count);
        var counts = registry.CountsBySet();
        Assert.Equal(8, counts["Dolibarr"]);
        Assert.Equal(3, counts["OdooHr"]);

        // 归属来自各域自己的 Specs，与键有没有前缀无关（前缀是防冲突手段，不是归属依据）。
        Assert.Same(dolibarr, registry.Resolve(DolibarrActionSpecs.OrderCreateKey));
        Assert.Same(dolibarr, registry.Resolve(DolibarrActionSpecs.SupplierQueryKey));
        Assert.Same(odoo, registry.Resolve(OdooHrActionSpecs.DepartmentCreateKey));
        Assert.Same(odoo, registry.Resolve(OdooHrActionSpecs.DepartmentQueryKey));

        // 没装配的域必须解析不到——否则「以为装了」会被静默掩盖。
        Assert.Null(registry.Resolve("erp.draft"));
        Assert.Null(registry.Resolve("gitea.issue.create"));
    }

    /// <summary>
    /// 未配置凭据不影响「能力可见」：这是 fail-closed 与「丢功能」的分界。
    /// 会红：把 ReadOdooHrOptions 的缺失分支改成 throw——
    /// 宿主在没有隧道的情况下连起都起不来，能力清单一条也发不出去。
    /// </summary>
    [Fact]
    public async Task 未配凭据时两域的能力清单照常可见()
    {
        var odoo = new OdooHrActionSet(OdooHrOptions.Unconfigured);
        Assert.False(odoo.Options.IsConfigured);

        var specs = await odoo.Specs.ListAsync(CancellationToken.None);

        Assert.Equal(3, specs.Count);
        Assert.Contains(specs, s => s.ActionKey == OdooHrActionSpecs.DepartmentCreateKey);
    }

    /// <summary>
    /// 模型看到的是两家的并集。这是「工具在但没人调」的成因防线：
    /// 只列第一个域时，模型不会报错，它只是永远想不到另一家的动作。
    /// 会红：把 <c>ProposeActionTool.GetTools</c> 的 <c>_resolver.Sets.SelectMany</c> 改回 <c>Sets[0]</c>。
    /// </summary>
    [Fact]
    public void 能力清单同时列出采购与人事业两家的动作键()
    {
        var registry = new ActionSetRegistry(
        [
            new DolibarrActionSet(DolibarrOptions.Unconfigured),
            new OdooHrActionSet(OdooHrOptions.Unconfigured),
        ]);
        var tool = new ProposeActionTool(
            registry, new FixedSubject(), new NullSubmitter());

        var function = Assert.IsAssignableFrom<AIFunction>(tool.GetTools()[0]);
        var description = function.Description;

        Assert.Contains(DolibarrActionSpecs.OrderCreateKey, description, StringComparison.Ordinal);
        Assert.Contains(OdooHrActionSpecs.DepartmentCreateKey, description, StringComparison.Ordinal);
        // 两条写动作都要求人工审批，模型必须从清单里看出来，不能靠猜。
        Assert.Contains($"{OdooHrActionSpecs.DepartmentCreateKey}：", description, StringComparison.Ordinal);
    }

    /// <summary>
    /// 配置写两个域名，组合根装出两个域，顺序与声明一致，单域兼容槽落在第一个。
    /// 会红：<c>BuildActionSet</c> 漏掉 <c>OdooHrActionSet</c> 分支——
    /// 抛「未知动作域」，第二条断言之前就炸。
    /// </summary>
    [Fact]
    public void 配置写两个域名时组合根装出两个域且顺序与声明一致()
    {
        using var provider = BuildHost(new Dictionary<string, string?>
        {
            ["Actions:ActionSets"] = "DolibarrActionSet,OdooHrActionSet",
            // 故意把「没配置凭据」也写全，证明装配不依赖远端可达。
            ["Actions:Dolibarr:BaseUrl"] = "http://127.0.0.1:8090",
            ["Actions:Odoo:BaseUrl"] = "http://127.0.0.1:8069",
            ["Actions:Odoo:Database"] = "awodoo",
        });

        var resolver = provider.GetRequiredService<IActionSetResolver>();
        Assert.Equal(["Dolibarr", "OdooHr"], resolver.Sets.Select(s => s.Name));

        // 未配 ApiKey / Password → 两域都是 Unconfigured：动作会 fail-closed，但装配成功。
        Assert.Same(resolver.Sets[0], provider.GetRequiredService<IActionSet>());
        Assert.NotNull(resolver.Resolve(OdooHrActionSpecs.DepartmentQueryKey));
        Assert.Null(resolver.Resolve("erp.draft"));
    }

    /// <summary>
    /// 域名写错时宿主<b>起不来</b>，且消息里点名错值与可选值。
    /// 会红：把 <c>BuildActionSet</c> 末尾的 throw 改成「回退 Erp」——
    /// 进程照常起来，所有属于那家系统的动作在运行时返回 unknown_action，
    /// 看起来像权限问题，实际是配置写错。
    /// </summary>
    [Fact]
    public void 配置里写不认识域名时宿主当场起不来并列出可选值()
    {
        var services = NewServices(new Dictionary<string, string?>
        {
            ["Actions:ActionSets"] = "DolibarrActionSet,OdoHrActionSet",
        });

        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<InvalidOperationException>(
            () => provider.GetRequiredService<IActionSetResolver>());

        Assert.Contains("OdoHrActionSet", ex.Message, StringComparison.Ordinal);
        Assert.Contains("OdooHrActionSet", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// 不写 ActionSets 时退回单域，行为与多域之前完全一致。
    /// 会红：把 <c>ResolveActionSets</c> 改成「ActionSets 为空就用 Erp」之类的默认——
    /// 单域部署会静默换成另一家系统的能力目录。
    /// </summary>
    [Fact]
    public void 不写ActionSets时退回单域配置()
    {
        using var provider = BuildHost(new Dictionary<string, string?>
        {
            ["Actions:ActionSet"] = "DolibarrActionSet",
        });

        var resolver = provider.GetRequiredService<IActionSetResolver>();
        Assert.Single(resolver.Sets);
        Assert.Equal("Dolibarr", resolver.Sets[0].Name);
    }

    /// <summary>
    /// 「没配置」与「写了但没开」是两种拒绝，码必须分开，且都零外呼。
    /// 会红：把 OdooHrAdapter 里 <c>IsConfigured</c> 那一段删掉——
    /// 未配置会先撞上 WritesDisabled（或直接打 HTTP 超时），两种成因混成一个码。
    /// </summary>
    [Fact]
    public async Task 未配凭据时两个域的写动作都零外呼且码可区分()
    {
        var dolibarr = new DolibarrActionSet(DolibarrOptions.Unconfigured);
        var odoo = new OdooHrActionSet(OdooHrOptions.Unconfigured);

        var rd = await dolibarr.Executor.ExecuteAsync(
            DolibarrActionSpecs.OrderCreate,
            Req(DolibarrActionSpecs.OrderCreateKey, """{"supplier_id":1,"lines":[]}"""), default);
        var ro = await odoo.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentCreate,
            Req(OdooHrActionSpecs.DepartmentCreateKey, """{"name":"X"}"""), default);

        Assert.Equal(DolibarrErrorCodes.NotConfigured, rd.Code);
        Assert.Equal(OdooHrErrorCodes.NotConfigured, ro.Code);
        Assert.NotEqual(rd.Code, ro.Code);          // 各说各家的「没配置」，但都是拒绝
        Assert.Equal(0, dolibarr.Adapter.HttpCallCount);
        Assert.Equal(0, odoo.Adapter.CallCount);
    }

    /// <summary>
    /// 两套真系统同时在线，各打各的，用对方返回的字段证明请求确实落在对应系统上。
    /// 只读：不写云端数据。开关缺一即返回——「没跑」不是「通过」。
    ///
    /// 开关：AW_DOLIBARR_RUN_LIVE=1 + AW_DOLIBARR_APIKEY；AW_ODOO_RUN_LIVE=1 + AW_ODOO_PASSWORD。
    /// </summary>
    [Fact]
    public async Task 两套真业务系统同时在线时请求各落各家()
    {
        var doliKey = Environment.GetEnvironmentVariable("AW_DOLIBARR_APIKEY");
        var odooPassword = Environment.GetEnvironmentVariable("AW_ODOO_PASSWORD");
        if (Environment.GetEnvironmentVariable("AW_DOLIBARR_RUN_LIVE") != "1" || string.IsNullOrWhiteSpace(doliKey)) return;
        if (Environment.GetEnvironmentVariable("AW_ODOO_RUN_LIVE") != "1" || string.IsNullOrWhiteSpace(odooPassword)) return;

        var dolibarr = new DolibarrActionSet(new DolibarrOptions(
            BaseUrl: Environment.GetEnvironmentVariable("AW_DOLIBARR_BASEURL") ?? "http://127.0.0.1:8090",
            ApiKey: doliKey,
            TimeoutSeconds: 30,
            AllowWrites: false));
        var odoo = new OdooHrActionSet(new OdooHrOptions(
            BaseUrl: Environment.GetEnvironmentVariable("AW_ODOO_BASE") ?? "http://127.0.0.1:8069",
            Database: Environment.GetEnvironmentVariable("AW_ODOO_DB") ?? "awodoo",
            Login: Environment.GetEnvironmentVariable("AW_ODOO_LOGIN") ?? "admin",
            Password: odooPassword,
            AllowWrites: false));

        var registry = new ActionSetRegistry([dolibarr, odoo]);
        Assert.Equal(2, registry.Sets.Count);

        // ① Odoo：按完整路径查 Administration（hr 模块自带的根部门），字段由对方产生。
        var oSet = registry.Resolve(OdooHrActionSpecs.DepartmentQueryKey);
        Assert.Same(odoo, oSet);
        var oResult = await oSet!.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentQuery,
            Req(OdooHrActionSpecs.DepartmentQueryKey, """{"complete_name":"Administration"}"""), default);
        Assert.Equal(ActionStatuses.Succeeded, oResult.Status);
        Assert.Equal("Administration", oResult.Data.GetProperty("complete_name").GetString());

        // ② Dolibarr：查一个真实存在的供应商，名字来自 MariaDB 那边的真值。
        var dSet = registry.Resolve(DolibarrActionSpecs.SupplierQueryKey);
        Assert.Same(dolibarr, dSet);
        ActionResult? supplier = null;
        for (var id = 1; id <= 20 && supplier is null; id++)
        {
            var r = await dSet!.Executor.ExecuteAsync(
                DolibarrActionSpecs.SupplierQuery,
                Req(DolibarrActionSpecs.SupplierQueryKey, $$"""{"supplier_id":{{id}}}"""), default);
            if (r.Status == ActionStatuses.Succeeded) supplier = r;
        }
        Assert.NotNull(supplier);

        // ③ 两边都只各打了一次自己的系统：域解析没有把请求送到另一家。
        Assert.Equal(1, odoo.Adapter.CallCount);
    }

    // ---------- 宿主装配 ----------

    private static ServiceProvider BuildHost(Dictionary<string, string?> settings)
        => NewServices(settings).BuildServiceProvider();

    private static ServiceCollection NewServices(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        // 唯一的组合根：装两个域只需要这一行配置，src/Core 一行不动。
        services.AddNitroActions(configuration);
        return services;
    }

    private static ActionRequest Req(string actionKey, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new ActionRequest(Guid.NewGuid().ToString("N"), "wang", actionKey, doc.RootElement.Clone(), null);
    }

    private sealed class FixedSubject : IActionSubjectProvider
    {
        public string? CurrentSubject => "wang";
    }

    /// <summary>只用于拿工具描述：这条路径不提交，落空实现即可。</summary>
    private sealed class NullSubmitter : IActionRunSubmitter
    {
        public ValueTask<ActionResult> SubmitDeferredAsync(ActionRequest request, CancellationToken ct)
            => throw new NotSupportedException("描述生成不应触发提交");
    }
}
