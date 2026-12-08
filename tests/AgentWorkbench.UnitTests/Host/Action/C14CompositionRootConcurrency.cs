using AgentWorkbench.ActionGateway;
using AgentWorkbench.Persistence.ActionStore;
using AgentWorkbench.Ports;
using AgentWorkbench.Webapi.Action;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace AgentWorkbench.UnitTests.Host.Action;

/// <summary>
/// C14 · 组合根（装配）的并发判据。
///
/// 场景：多个客户端同时到达，容器里所有单例在同一瞬间被首次解析。
/// 判据三条：解析不抛、提交面与处置面是同一实例、去重表与提交面共用一份。
///
/// 为什么这条非要有：去重表如果在并发首解析时被造出两份，<c>request_id</c> 判重就失效，
/// 「同一请求只出一张单」在两人同时点的时候直接不成立——而平时的单线程测试全绿。
///
/// 负控（改哪里会红）：把 <c>AddNitroActions</c> 里 <c>IActionRunSubmitter</c> 的注册
/// 从单例改成 <c>AddTransient</c>，<c>Assert.Same</c> 立刻红。
/// </summary>
public sealed class C14CompositionRootConcurrency
{
    private sealed class NoHttpContext : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private static IConfiguration Config(params (string Key, string Value)[] pairs)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value)))
            .Build();

    private static ServiceProvider Provider(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHttpContextAccessor>(new NoHttpContext());
        services.AddSingleton(Mock.Of<IActionSubjectProvider>());
        services.AddNitroActions(configuration);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task C14_并发首次解析单例_同一实例且不抛()
    {
        using var provider = Provider(Config(
            ("Actions:ActionSet", "FakeActionSet"),
            ("Actions:Store", "InMemory")));

        // 不预热：让八个线程真的在同一瞬间抢首次构造。
        var tasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => provider.GetRequiredService<IActionRunSubmitter>()))
            .ToArray();

        var submitters = await Task.WhenAll(tasks);

        // 提交面只有一个实例——去重表、校验、挂起都挂在它身上。
        Assert.All(submitters, s => Assert.Same(submitters[0], s));

        // 提交面与处置面必须同源：审批与提交共用同一套去重与闸，分开就出现"批了的单没被领取"。
        Assert.Same(submitters[0], provider.GetRequiredService<IActionRunAdmin>());

        // 去重表本身也必须只有一份。
        var store = provider.GetRequiredService<IActionRunStore>();
        Assert.Same(store, provider.GetRequiredService<IActionRunStore>());
    }
}
