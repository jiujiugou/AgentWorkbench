using AgentWorkbench.Runtime.Harness;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AgentWorkbench.Webapi.Api;

/// <summary>
/// 匿名可用的进程探活端点：返回存活状态、服务器时间与“模型是否配置好”一位能力位。
/// </summary>
/// <remarks>
/// 健康检查是唯一匿名端点：探活/编排器在登录前就要能问「你活着吗」。
/// <para>
/// 模型可用性取自 <see cref="IAgentHarness.GetCapabilitiesAsync"/> 的 <c>Llm</c> 位——
/// 它问的是同一件事（有没有可解析的模型端点）。此前这里另有一个只做这一件事的
/// <c>IChatService</c>，那是 v1 第二条生成路径拆掉后剩下的 24 行空壳，已并入能力位。
/// </para>
/// <para>
/// <c>status</c> 恒为 "ok"：能执行到返回语句就证明进程活着，它不表示数据库、模型、
/// 外部系统都健康；那些由各自的检查口回答。 GET 无副作用，不写任何表。
/// </para>
/// </remarks>
[ApiController]
[Route("api/[controller]")]
public sealed class HealthController : ControllerBase
{
    /// <summary>Harness 门面，仅取其能力位；不在此端点起 run。</summary>
    private readonly IAgentHarness _harness;

    /// <summary>注入能力位提供方，由容器解析；控制器本身无可变状态。</summary>
    /// <param name="harness">能力位来源，不能为 null。</param>
    public HealthController(IAgentHarness harness) => _harness = harness;

    /// <summary>
    /// 返回 <c>{ status: "ok", time: UTC, modelConfigured: bool }</c>。
    /// <c>modelConfigured</c> 只表示“有可解析的模型端点”，不代表模型此刻真能应答——本端点不实际发请求。
    /// </summary>
    /// <param name="cancellationToken">请求取消令牌，透传给能力位查询；客户端断开时中止查询。</param>
    /// <returns>HTTP 200。匿名可访问，不泄露租户、用户或身份信息。</returns>
    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        var capabilities = await _harness.GetCapabilitiesAsync(cancellationToken);
        return Ok(new
        {
            status = "ok",
            time = DateTimeOffset.UtcNow,
            modelConfigured = capabilities.Llm
        });
    }
}
