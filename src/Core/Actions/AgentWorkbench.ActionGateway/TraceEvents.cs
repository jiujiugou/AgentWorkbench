namespace AgentWorkbench.ActionGateway;

using AgentWorkbench.Ports;

/// <summary>
/// TraceEvent 的统一构造点。审计五字段由流程各步产出，这里只负责结构，不产生业务内容。
/// <para>
/// 发起人只取 <see cref="ActionRequest.Subject"/>（宿主确认的主体）；依据版本由调用方传入
/// 当次判定所用的 <see cref="ActionSpec.Version"/>，拿不到规格时传 null——不猜版本号。
/// </para>
/// </summary>
public static class TraceEvents
{
    public static TraceEvent Create(
        ActionRequest request,
        string stage,
        string outcome,
        string? result,
        string? approver,
        string? externalId,
        string? specVersion)
        => new(
            request.RequestId,
            request.Subject,
            stage,
            outcome,
            request.ActionKey,
            RawArguments(request),
            approver,
            result,
            externalId,
            specVersion,
            DateTimeOffset.UtcNow);

    public static string RawArguments(ActionRequest request)
        => request.Arguments.ValueKind == JsonValueKind.Undefined
            ? "{}"
            : request.Arguments.GetRawText();
}
