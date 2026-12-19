using AgentWorkbench.Observability;
using AgentWorkbench.Runtime.Harness;
using Microsoft.AspNetCore.Mvc;

namespace AgentWorkbench.Webapi.Api;

/// <summary>
/// Harness 的只读观察口：能力位与单次 run 的结果。
///
/// <para>
/// <b>这里没有「起 run」的端点，而且不该有。</b> 起 run 的唯一产品入口是 SignalR
/// <c>/hubs/agent</c>（<c>Send</c> / <c>Stop</c>）：它带流式增量、工具完成事件、
/// 会话复用与停止能力；而一个 HTTP <c>POST .../run</c> 两者都没有，一旦存在就会长出第二条
/// 对话路径——客户端绕过输入级去重、界面拿不到增量、<c>Stop</c> 找不到目标，
/// 同时还要单独维护一份身份作用域的建立与校验。
/// 这条约束由 <c>tests/AgentWorkbench.ArchitectureTests/起run入口门禁.cs</c> 扫源码守着。
/// </para>
/// <para>
/// 需要程序化起一次 run（脚本、验收、探针）时：产品路径走 Hub；
/// 测试内直接调 <see cref="IAgentHarness.RunAsync"/>，别再加 HTTP 壳。
/// </para>
/// </summary>
[ApiController]
[Route("api/harness")]
public sealed class HarnessController : ControllerBase
{
    /// <summary>Harness 门面，只用来取能力位；本控制器不调用 RunAsync。</summary>
    private readonly IAgentHarness _harness;

    /// <summary>执行轨迹读口；回放是应用层用途，所以走读口而不是 Harness 门面。</summary>
    private readonly IExecutionTraceReader _traces;

    /// <summary>注入 Harness 门面与轨迹读口；所有端点只读无副作用。</summary>
    /// <param name="harness">能力位来源。</param>
    /// <param name="traces">按 run id 取回执行轨迹的读口。</param>
    public HarnessController(IAgentHarness harness, IExecutionTraceReader traces)
    {
        _harness = harness;
        _traces = traces;
    }

    /// <summary>能力位：loop / llm / context / memory 是否就绪，以及当前可见的工具清单。</summary>
    /// <param name="cancellationToken">请求取消令牌，透传给能力位查询。</param>
    /// <returns>200，直接返回 <see cref="IAgentHarness.GetCapabilitiesAsync"/> 的能力位对象。</returns>
    [HttpGet("health")]
    public async Task<IActionResult> Health(CancellationToken cancellationToken)
        => Ok(await _harness.GetCapabilitiesAsync(cancellationToken));

    /// <summary>按 run id 读单次运行结果（状态、迭代数、耗时、步骤）。</summary>
    /// <param name="id">run id；路由约束为 long，非数字不会进到方法。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给轨迹读口。</param>
    /// <returns>200 映射后的结果视图；没有该 run 时 404。</returns>
    /// <remarks>
    /// 走读口（<see cref="IExecutionTraceReader"/>）而不是 Harness 门面：回放是应用层用途，
    /// 内核只依赖写口。路由与响应形状保持不变。
    /// </remarks>
    [HttpGet("runs/{id:long}")]
    public async Task<IActionResult> Get(long id, CancellationToken cancellationToken)
    {
        var trace = await _traces.GetAsync(id, cancellationToken);
        return trace is null ? NotFound() : Ok(HarnessTraceMapping.ToResult(id, trace));
    }
}
