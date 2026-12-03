namespace AgentWorkbench.Webapi.Actions;

using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.Ports;
using AgentWorkbench.Tools.Abstractions;
using AgentWorkbench.Tools.Builtin;
using Microsoft.Extensions.AI;
using System.Text.Json;

/// <summary>
/// 把动作编排接进 run 的工具：模型按名字选一条预定义流程，编排器按定义驱动多步动作闸链。
/// <para>
/// 边界（与 propose_action 同构）：
/// 1. 模型只能选 flowId 与首步参数，<b>不能拼步骤顺序</b>——顺序在 FlowCatalog 里定死；
/// 2. 身份只从宿主作用域取，工具参数里没有身份字段；
/// 3. 请求号由宿主作用域派生、按步序号稳定，不随机、不信任模型；
/// 4. 只回流程终态与每步的 requestId / code，不回业务数据。
/// </para>
/// <para>本工具依赖编排器，但不认识任何业务能力名——流程清单来自 IFlowCatalog 数据。</para>
/// </summary>
public sealed class RunFlowTool : IAgentToolProvider
{
    public const string ToolName = "run_action_flow";

    private readonly ActionOrchestrator _orchestrator;
    private readonly IFlowCatalog _catalog;
    private readonly IActionSubjectProvider _subjects;
    private readonly IActionOriginProvider _origin;

    public RunFlowTool(
        ActionOrchestrator orchestrator,
        IFlowCatalog catalog,
        IActionSubjectProvider subjects,
        IActionOriginProvider origin)
    {
        _orchestrator = orchestrator;
        _catalog = catalog;
        _subjects = subjects;
        _origin = origin;
    }

    public IReadOnlyList<AITool> GetTools()
        => [AIFunctionFactory.Create(RunAsync, ToolName, BuildDescription(_catalog.List()))];

    public async Task<string> RunAsync(string flowId)
    {
        var subject = _subjects.CurrentSubject;
        if (string.IsNullOrWhiteSpace(subject))
            return Reply("rejected", string.Empty, "subject_unavailable", []);

        if (!_catalog.TryGet(flowId, out var flow))
            return Reply("rejected", string.Empty, "flow_not_found", []);

        // 请求号派生只用宿主作用域的会话/输入标识 + 流程名 + 步序号，全部稳定：
        // 同一次输入重放得到同一组号，已完成步骤由动作闸幂等回放，不会重复外呼。
        var conversation = _origin.ConversationId;
        var clientMessage = _origin.ClientMessageId;
        string Id(int i)
        {
            if (string.IsNullOrWhiteSpace(clientMessage))
                return Guid.NewGuid().ToString("N");
            return DeriveFlowStepId(conversation, clientMessage, flowId, i);
        }

        var result = await _orchestrator.SubmitAsync(flow, subject, Id, CancellationToken.None);

        var state = result.State switch
        {
            FlowStates.Completed => "completed",
            FlowStates.Suspended => "suspended",
            FlowStates.Failed => "failed",
            _ => "failed",
        };

        var steps = result.Completed.Select(s => new FlowStepView(
            s.Index, s.ActionKey, s.Result.RequestId, s.Result.Status)).ToList();
        if (result.Stopped is not null)
        {
            steps.Add(new FlowStepView(
                result.Stopped.Index, result.Stopped.ActionKey,
                result.Stopped.Result.RequestId, result.Stopped.Result.Status));
        }

        return Reply(state, flow.FlowId, result.Stopped?.Result.Code ?? "ok", steps);
    }

    private static string DeriveFlowStepId(string? conversation, string clientMessage, string flowId, int index)
    {
        // 复用与 propose_action 相同的稳定派生规则，但显式带上流程名与步序号，
        // 保证不同流程、不同步骤的请求号互不相同且可复现。
        var argument = JsonSerializer.SerializeToElement(new { flow = flowId, step = index });
        return ActionRequestId.Derive(conversation, clientMessage, "flow:" + flowId, argument);
    }

    private static string BuildDescription(IReadOnlyList<FlowDescriptor> flows)
    {
        var lines = new List<string>
        {
            "提交一条预定义的多步业务流程。用于「一次业务要串多个动作」的场景；单条动作用 propose_action。",
            "flowId 只能从下面的清单里选，不要自己发明；本工具不接受步骤列表，顺序由系统定义、不可更改。",
            "每一条步骤仍走完整的动作闸（权限 / 规则 / 审批 / 审计）；某步挂起则整条链停在该步。",
            "返回值只有 state、flowId、code 和每步的 requestId / status，不含业务数据。",
            "state=suspended 表示某步等待人工审批：不要重试、不要换流程绕过；审批后再按同一句话重试即可从断点续跑。",
            "可用流程：",
        };

        if (flows.Count == 0)
            lines.Add("（当前动作域没有预定义流程。）");
        foreach (var flow in flows)
            lines.Add($"- {flow.FlowId}：{flow.Description} | 步数：{flow.StepCount}");

        return string.Join("\n", lines);
    }

    private sealed record FlowStepView(int Step, string Action, string RequestId, string Status);

    private static string Reply(string state, string flowId, string code, IReadOnlyList<FlowStepView> steps)
        => JsonSerializer.Serialize(new { state, flowId, code, steps });
}
