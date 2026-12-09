namespace AgentWorkbench.OdooHr;

/// <summary>JSON-RPC 层的最小结果。刻意不返回响应头。</summary>
/// <param name="StatusCode">HTTP 状态码。注意 Odoo 的协议错误常以 <b>200</b> 返回，见 remarks。</param>
/// <param name="Body">原始 JSON 文本。<b>不要在这里解析</b>：成功判据在 body 的 <c>result</c>，
/// 失败判据在 <c>error</c>，两者都可能配 200。</param>
/// <param name="TransportError">传输失败（超时/连不上）时的机器可读标记；正常响应为 null。</param>
/// <remarks>
/// 与 Dolibarr 最容易被忽略的差别：Dolibarr 用 HTTP 状态码表达结果（404/403/500），
/// Odoo 几乎<b>永远回 200</b>，把结论放在 <c>result</c> 还是 <c>error</c> 里。
/// 所以「看状态码判成败」这条在 Odoo 上会静默失效——这一条是 2026-12-09 实测的。
/// </remarks>
public sealed record OdooResponse(int StatusCode, string Body, string? TransportError = null)
{
    public bool IsTransportFailure => TransportError is not null;
}

/// <summary>
/// 传输抽象（Connector 的可替换半边）。
/// 只发请求、拿回状态码与正文；凭据、uid 缓存、超时与失败分类都封装在实现里，
/// 不泄漏给 Adapter，也不写入任何 TraceEvent。
/// </summary>
public interface IOdooHrTransport
{
    /// <summary>
    /// 拿 uid。首次调用真的走 <c>common.authenticate</c>，之后复用同一个值。
    /// 返回 <c>0</c> 表示认证失败（Odoo 的 authenticate 用 <c>false</c> 表达失败）。
    /// 返回负数是传输失败，调用方据此判「连不上」而不是「凭据不对」。
    /// </summary>
    ValueTask<int> ResolveUidAsync(CancellationToken ct);

    /// <param name="model">模型名，如 <c>hr.department</c>。</param>
    /// <param name="method">OR 方法名：create / write / read / search_read / unlink。</param>
    /// <param name="args">位置参数。Odoo 的 read 是 <c>[[1,2], ["name"]]</c> 这种嵌套，别摊平。</param>
    /// <param name="kwargs">关键字参数，如 <c>{"fields":[...]}</c>；无则传 null（实现里补 <c>{}</c>）。</param>
    ValueTask<OdooResponse> ExecuteKwAsync(
        string model,
        string method,
        IReadOnlyList<object?> args,
        IReadOnlyDictionary<string, object?>? kwargs,
        CancellationToken ct);
}
