using AgentWorkbench.OdooHr;
using AgentWorkbench.Ports;
using System.Text.Json;
using Xunit;

namespace AgentWorkbench.ApplicationTests.ActionGateway;

/// <summary>
/// 对真实 Odoo 的只读验收。与假件测试的区别：请求真的打到云端那个 site
/// （经 SSH 隧道到 127.0.0.1:8069），部门数据由对方产生，不由我们编造。
/// <para>
/// 凭据只从环境变量读，绝不写进代码或配置：AW_ODOO_RUN_LIVE=1 加上
/// AW_ODOO_PASSWORD；另有可选的 AW_ODOO_BASE / AW_ODOO_DB / AW_ODOO_LOGIN。
/// 默认不开，缺开关时直接返回——这是「没跑」，不是「通过」。
/// </para>
/// <para>
/// 只放只读。写链路（create / archive 会真改云端数据）等 B4 的跨系统动作再单独开关。
/// </para>
/// </summary>
public sealed class OdooHrLiveReadTests
{
    private static OdooHrOptions? LiveOptions()
    {
        if (Environment.GetEnvironmentVariable("AW_ODOO_RUN_LIVE") != "1") return null;
        var password = Environment.GetEnvironmentVariable("AW_ODOO_PASSWORD");
        if (string.IsNullOrWhiteSpace(password)) return null;

        return new OdooHrOptions(
            BaseUrl: Environment.GetEnvironmentVariable("AW_ODOO_BASE") ?? "http://127.0.0.1:8069",
            Database: Environment.GetEnvironmentVariable("AW_ODOO_DB") ?? "awodoo",
            Login: Environment.GetEnvironmentVariable("AW_ODOO_LOGIN") ?? "admin",
            Password: password,
            AllowWrites: false);
    }

    [Fact]
    public async Task 真连时读到对方的真实部门()
    {
        var options = LiveOptions();
        if (options is null) return;

        using var transport = new HttpOdooHrTransport(options);
        var set = new OdooHrActionSet(options, transport);

        // hr 模块装好之后 site 里至少有一个部门（实测是 id=1 的 Administration）。
        // 这里用 search_read 走「按完整路径查」，命中就说明认证、协议、字段映射三件都对。
        var result = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentQuery,
            Req("live-odoo-1", OdooHrActionSpecs.DepartmentQueryKey, """{"complete_name":"Administration"}"""),
            default);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.False(string.IsNullOrWhiteSpace(result.ExternalId));
        Assert.Equal("Administration", result.Data.GetProperty("complete_name").GetString());
        Assert.True(result.Data.GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task 真连时查不存在的部门_如实报_not_found()
    {
        // 这一条证明的不是「能读到」，而是「读不到时说的是真话」：
        // 六句里第 1 句在第二个体系上也成立。
        // 若 BaseUrl/凭据错了，这里会得到 upstream_error 或 not_authenticated，不会落到 not_found。
        var options = LiveOptions();
        if (options is null) return;

        using var transport = new HttpOdooHrTransport(options);
        var set = new OdooHrActionSet(options, transport);

        var result = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentQuery,
            Req("live-odoo-2", OdooHrActionSpecs.DepartmentQueryKey,
                """{"complete_name":"__no_such_department__"}"""),
            default);

        Assert.Equal(ActionStatuses.Failed, result.Status);
        Assert.Equal(OdooHrErrorCodes.NotFound, result.Code);
    }

    [Fact]
    public async Task 真连时只读边界挡住写动作且零外呼()
    {
        // 线上 site 是共享的：这条确认 AllowWrites=false 时，写动作在发请求之前就被拒，
        // 而不是打到云端再被 AccessError 挡回来。前者是我们守的，后者是对方守的。
        var options = LiveOptions();
        if (options is null) return;

        using var transport = new HttpOdooHrTransport(options);
        var set = new OdooHrActionSet(options, transport);

        var result = await set.Executor.ExecuteAsync(
            OdooHrActionSpecs.DepartmentCreate,
            Req("live-odoo-3", OdooHrActionSpecs.DepartmentCreateKey, """{"name":"__should_not_exist__"}"""),
            default);

        Assert.Equal(OdooHrErrorCodes.WritesDisabled, result.Code);
        Assert.Equal(0, transport.AuthCallCount);
    }

    private static ActionRequest Req(string id, string actionKey, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new ActionRequest(id, "wang", actionKey, doc.RootElement.Clone(), id);
    }
}
