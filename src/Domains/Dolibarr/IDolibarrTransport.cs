namespace AgentWorkbench.Dolibarr;

/// <summary>HTTP 层的最小结果。刻意不返回响应头 —— 头里可能有 Set-Cookie 等不该进审计的东西。</summary>
public sealed record DolibarrResponse(int StatusCode, string Body, string? TransportError = null)
{
    public bool IsTransportFailure => TransportError is not null;
}

/// <summary>
/// 传输抽象（Connector 的可替换半边）。
/// 只发请求、拿回状态码与正文；凭据、重试、超时与失败分类都封装在实现里，
/// 不泄漏给 Adapter，也不写入任何 TraceEvent。
/// </summary>
public interface IDolibarrTransport
{
    /// <param name="method">GET / POST。</param>
    /// <param name="path">相对 <c>ApiPath</c> 的资源路径，如 <c>/supplierorders/5/validate</c>。</param>
    /// <param name="jsonBody">POST 的 JSON 体；无体传 null（注意：空体 + POST 会被 Dolibarr 拒 403）。</param>
    ValueTask<DolibarrResponse> SendAsync(string method, string path, string? jsonBody, CancellationToken ct);
}
