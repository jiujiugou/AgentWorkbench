namespace AgentWorkbench.ApplicationTests.ActionGateway;

using AgentWorkbench.Dolibarr;

/// <summary>
/// Dolibarr 协议级替身：按方法 + 路径回放，记录每一次调用。
///
/// <para>
/// 为什么要协议级而不是动作级：判据要验的是「真的发出去了哪几次 HTTP、顺序是什么」。
/// 动作级替身只能验「调用了这个方法」，验不出「前像读在写之前」「写动作零重放」。
/// </para>
/// <para>
/// status=0 视为传输超时（带 <c>TransportError</c>，触发 Unknown→查证分支）；
/// 没打桩的路径返回 404，忘打桩表现为拒绝而不是静默通过。
/// </para>
/// </summary>
internal sealed class StubDolibarrTransport : IDolibarrTransport
{
    private readonly Dictionary<string, (int Status, string Body)> _routes = new(StringComparer.Ordinal);

    public List<(string Method, string Path, string? Body)> Calls { get; } = [];

    public void OnGet(string path, int status, string body) => _routes["GET " + path] = (status, body);
    public void OnPost(string path, int status, string body) => _routes["POST " + path] = (status, body);

    public ValueTask<DolibarrResponse> SendAsync(string method, string path, string? jsonBody, CancellationToken ct)
    {
        Calls.Add((method, path, jsonBody));
        (int Status, string Body) routed = _routes.TryGetValue(method + " " + path, out var r)
            ? r : (404, """{"error":{"code":404,"message":"not found"}}""");
        var error = routed.Status == 0 ? "timeout" : null;
        return ValueTask.FromResult(new DolibarrResponse(routed.Status, routed.Body, error));
    }
}
