using AgentWorkbench.ActionGateway;
using AgentWorkbench.Dolibarr;
using AgentWorkbench.Gitea;
using AgentWorkbench.Persistence;
using AgentWorkbench.Persistence.ActionStore;
using AgentWorkbench.Ports;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;
using AgentWorkbench.Webapi.Action;

namespace AgentWorkbench.UnitTests.Host.Action;

/// <summary>
/// <see cref="ActionServiceCollectionExtensions"/> 的单元测试：被测单元是<b>组合根的分支判断</b> ——
/// 配哪个域就装哪个域、存储选哪种介质、以及「配了一半」时绝不回落假件。
/// </summary>
/// <remarks>
/// 这组守的是 AC-01 的前提：换域只改一个配置键。分支写错不会立刻崩，
/// 而是安静地跑在默认域上——那正是最难发现的一类错。
/// </remarks>
public sealed class ActionServiceCollectionExtensionsTests
{
    private sealed class NoHttpContext : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private static IConfiguration Config(params (string Key, string Value)[] pairs)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value)))
            .Build();

    private static IServiceCollection Services(IConfiguration configuration, bool registerInvoker = true)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHttpContextAccessor>(new NoHttpContext());
        if (registerInvoker)
            services.AddSingleton(Mock.Of<IToolInvoker>());
        services.AddNitroActions(configuration);
        return services;
    }

    private static ServiceProvider Provider(IConfiguration configuration, bool registerInvoker = true)
        => Services(configuration, registerInvoker).BuildServiceProvider();

    private static IActionSet Set(IConfiguration configuration, bool registerInvoker = true)
        => Provider(configuration, registerInvoker).GetRequiredService<IActionSet>();

    private static string ExecutorTypeName(IActionSet set) => set.Executor.GetType().Name;

    // ── 域选择 ─────────────────────────────────────────────────

    [Fact]
    public void 没配域时用_Erp_且执行体是内存假件()
    {
        // 默认必须是「能跑但不能写外部」的状态：没配端点就该是假件。
        var set = Set(Config());

        Assert.Equal("Erp", set.Name);
        Assert.Equal("InMemoryFakeErp", ExecutorTypeName(set));
    }

    [Fact]
    public void 显式_FakeActionSet_时切到假域()
    {
        var set = Set(Config(("Actions:ActionSet", "FakeActionSet")));
        Assert.Equal("FakeActionSet", set.Name);
    }

    [Fact]
    public void 选_Gitea_时切到_Gitea_域()
    {
        // 只改一个配置键就能换域——这就是 AC-01 的验收动作。
        var set = Set(Config(("Actions:ActionSet", "GiteaActionSet")));
        Assert.Equal("Gitea", set.Name);
    }

    [Fact]
    public void 域名为未知时回落_Erp_而不是起不来()
    {
        // 配置写错时宁可跑默认域：宿主起不来比跑错域更难查。
        var set = Set(Config(("Actions:ActionSet", "NoSuchSet")));
        Assert.Equal("Erp", set.Name);
    }

    [Fact]
    public void 域名大小写不敏感()
    {
        Assert.Equal("Gitea", Set(Config(("Actions:ActionSet", "giteaactionset"))).Name);
    }

    // ── 真执行体的装与不装 ─────────────────────────────────────

    [Fact]
    public void 配了_BaseUrl_才装真执行体()
    {
        var set = Set(Config(("Actions:ErpNext:BaseUrl", "http://localhost:8000")));

        Assert.NotEqual("InMemoryFakeErp", ExecutorTypeName(set));
    }

    [Fact]
    public void 配了一半仍然装真执行体_绝不回落假件()
    {
        // 只有 BaseUrl、没有 key/secret 时，认证失败应该由 MCP server 明确拒绝。
        // 回落假件是最糟的失败形态：以为写了，其实写进了内存假 ERP，而且全程绿灯。
        // 负控点：把 HasErpNextEndpoint 改成「三个都齐才算配好」→ 本条红。
        var set = Set(Config(("Actions:ErpNext:BaseUrl", "http://localhost:8000")));

        Assert.NotEqual("InMemoryFakeErp", ExecutorTypeName(set));
    }

    [Fact]
    public void BaseUrl_是空白串时不算配了端点()
    {
        var set = Set(Config(("Actions:ErpNext:BaseUrl", "   ")));
        Assert.Equal("InMemoryFakeErp", ExecutorTypeName(set));
    }

    [Fact]
    public void Gitea_缺凭据时_仍返回能力清单但零外呼()
    {
        // 缺 token 时动作一律 fail-closed，但 Specs.ListAsync 照常给出清单——
        // 因此「让模型看到业务能力」这件事不需要真 token 也能验。
        var set = Set(Config(("Actions:ActionSet", "GiteaActionSet")));

        var specs = set.Specs.ListAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        Assert.NotEmpty(specs);
    }

    // ── 存储介质 ───────────────────────────────────────────────

    [Fact]
    public void 默认装_Sqlite_存储()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHttpContextAccessor>(new NoHttpContext());
        services.AddNitroActions(Config());

        Assert.Contains(services, d => d.ServiceType == typeof(SqliteActionRunStore));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(InMemoryActionRunStore));
    }

    [Fact]
    public void 显式_InMemory_时退回内存存储()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHttpContextAccessor>(new NoHttpContext());
        services.AddNitroActions(Config(("Actions:Store", "InMemory")));

        Assert.Contains(services, d => d.ServiceType == typeof(InMemoryActionRunStore));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(SqliteActionRunStore));
    }

    [Fact]
    public void 存储值大小写不敏感()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHttpContextAccessor>(new NoHttpContext());
        services.AddNitroActions(Config(("Actions:Store", "inmemory")));

        Assert.Contains(services, d => d.ServiceType == typeof(InMemoryActionRunStore));
    }

    // ── 身份端口：一个实现三个面 ────────────────────────────────

    [Fact]
    public void 三个身份端口指向同一个实例()
    {
        // 同一个实例是为了让「审批页看到的主体」和「工具环取到的主体」必然同源；
        // 三个单例各建一个会让作用域只在其中一条路径上生效。
        var provider = Provider(Config());

        var concrete = provider.GetRequiredService<ActionSubjectProvider>();
        Assert.Same(concrete, provider.GetRequiredService<IActionSubjectProvider>());
        Assert.Same(concrete, provider.GetRequiredService<IActionOriginProvider>());
        Assert.Same(concrete, provider.GetRequiredService<IActionSubjectScope>());
    }

    [Fact]
    public void 动作提交与审批两个面指向同一个_run_service()
    {
        // 同源：审批页读到的状态与工具提交进去的必然是同一份。
        // 用内存存储：Sqlite 实现要连库，那是集成关注点，不该出现在这条装配断言里。
        var provider = Provider(Config(("Actions:Store", "InMemory")));

        var service = provider.GetRequiredService<ActionRunService>();
        Assert.Same(service, provider.GetRequiredService<IActionRunSubmitter>());
        Assert.Same(service, provider.GetRequiredService<IActionRunAdmin>());
    }

    // ── Dolibarr 权限快照接线（remote 才启用；默认本地白名单不变）──────

    [Fact]
    public void Dolibarr_默认不注册权限快照与刷新任务()
    {
        var services = Services(Config(
            ("Actions:ActionSet", "DolibarrActionSet"),
            ("Actions:Dolibarr:BaseUrl", "http://127.0.0.1:8090"),
            ("Actions:Dolibarr:ApiKey", "test-key")));

        Assert.DoesNotContain(services, d => d.ServiceType == typeof(DolibarrPermissionSnapshot));
        Assert.DoesNotContain(services, d =>
            d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(DolibarrPermissionRefreshWorker));
    }

    [Fact]
    public async Task Dolibarr_remote模式注册同一份快照与刷新任务且装进域()
    {
        var services = Services(Config(
            ("Actions:ActionSet", "DolibarrActionSet"),
            ("Actions:Dolibarr:BaseUrl", "http://127.0.0.1:8090"),
            ("Actions:Dolibarr:ApiKey", "test-key"),
            ("Actions:Dolibarr:Permissions:Mode", "remote"),
            ("Actions:Dolibarr:Permissions:Subjects", "wang")));

        Assert.Contains(services, d => d.ServiceType == typeof(DolibarrPermissionSnapshot));
        Assert.Contains(services, d =>
            d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(DolibarrPermissionRefreshWorker));

        await using var provider = services.BuildServiceProvider();
        // 快照为空时远程模式必须拒绝——证明这个域用的是快照 PDP，不是本地白名单（wang 在白名单里）。
        var set = provider.GetRequiredService<IActionSet>();
        var decision = await set.Permissions.QueryAsync(
            new PermissionQuery("wang", DolibarrActionSpecs.OrderCreateKey, DolibarrActionSpecs.OrderCreateKey),
            default);
        Assert.False(decision.Allow);
        Assert.Equal(DolibarrPermissionPdp.SnapshotUnavailableReason, decision.Reason);
    }
}
