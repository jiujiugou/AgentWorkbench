namespace AgentWorkbench.OdooHr;

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

/// <summary>
/// 真 HttpClient 实现。可注入 HttpMessageHandler 做协议级测试（只换 handler，其余管道全真）。
///
/// 四条实测约束（2026-12-09 云端 Odoo 18 + PG16）：
/// 1. 入口是 <c>/jsonrpc</c>，请求体是 <c>{"jsonrpc":"2.0","method":"call","params":{...}}</c>；
///    不是 REST，路径里没有模型名。
/// 2. 认证走 <c>service=common, method=authenticate, args=[db,login,password,{}]</c>，
///    失败返回 <c>false</c> 而不是抛异常——所以 <c>uid == 0</c> 要自己判。
/// 3. <b>协议错误常以 HTTP 200 返回</b>，结论在 body 的 <c>error.data.name</c>
///    （<c>odoo.exceptions.AccessError</c> 这类）。只看状态码会把它当成功。
/// 4. 明文密码要穿过 HTTP。云端只绑 127.0.0.1、经 SSH 隧道访问，
///    链路加密由隧道负责；**不要把 BaseUrl 指向公网 http**。
/// </summary>
public sealed class HttpOdooHrTransport : IOdooHrTransport, IDisposable
{
    private readonly HttpClient _client;
    private readonly OdooHrOptions _options;
    private readonly SemaphoreSlim _authGate = new(1, 1);
    private int _uid;
    private int _requestId;

    public HttpOdooHrTransport(OdooHrOptions options, HttpMessageHandler? handler = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));

        var primary = handler ?? new HttpClientHandler { AllowAutoRedirect = false };
        _client = new HttpClient(primary, disposeHandler: handler is null)
        {
            BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)),
        };
        _client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <summary>认证调用计数，供「未审批零外呼」「五道不过零外呼」做行为断言。</summary>
    public int AuthCallCount { get; private set; }

    public async ValueTask<int> ResolveUidAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _uid) > 0) return Volatile.Read(ref _uid);

        await _authGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_uid > 0) return _uid;

            AuthCallCount++;
            var body = Envelope(
                service: "common",
                method: "authenticate",
                args: new object?[] { _options.Database, _options.Login, _options.Password, new Dictionary<string, object?>() });

            var response = await PostAsync(body, ct).ConfigureAwait(false);
            if (response.IsTransportFailure) return -1;

            using var doc = JsonDocument.Parse(response.Body);
            if (doc.RootElement.TryGetProperty("error", out _))
                return -2; // 认证阶段的协议错误：数据库名错、服务不可用等，不是「密码不对」

            if (!doc.RootElement.TryGetProperty("result", out var result))
                return -2;

            // authenticate 失败返回 false，成功返回 uid（int）。
            if (result.ValueKind != JsonValueKind.Number || !result.TryGetInt32(out var uid) || uid <= 0)
                return 0;

            Volatile.Write(ref _uid, uid);
            return uid;
        }
        finally
        {
            _authGate.Release();
        }
    }

    public async ValueTask<OdooResponse> ExecuteKwAsync(
        string model,
        string method,
        IReadOnlyList<object?> args,
        IReadOnlyDictionary<string, object?>? kwargs,
        CancellationToken ct)
    {
        // 先拿 uid：没认证就发 execute_kw，Odoo 只会回一个语焉不详的协议错误。
        // 这一层替调用方把这个顺序兜住，省得每个 Adapter 各写一遍。
        var uid = await ResolveUidAsync(ct).ConfigureAwait(false);
        if (uid == 0) return new OdooResponse(0, "", "auth");
        if (uid < 0) return new OdooResponse(0, "", "transport");

        var body = Envelope(
            service: "object",
            method: "execute_kw",
            args: new object?[]
            {
                _options.Database,
                uid,
                _options.Password,
                model,
                method,
                args,
                kwargs ?? new Dictionary<string, object?>(),
            });

        return await PostAsync(body, ct).ConfigureAwait(false);
    }

    private string Envelope(string service, string method, IReadOnlyList<object?> args)
    {
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "call",
            ["id"] = Interlocked.Increment(ref _requestId),
            ["params"] = new JsonObject
            {
                ["service"] = service,
                ["method"] = method,
                ["args"] = JsonSerializer.SerializeToNode(args),
            },
        };
        return payload.ToJsonString();
    }

    private async ValueTask<OdooResponse> PostAsync(string body, CancellationToken ct)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        try
        {
            using var response = await _client.PostAsync("jsonrpc", content, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return new OdooResponse((int)response.StatusCode, text);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 自己的超时 ≠ 调用方取消。前者是「不知道成没成」，后者是「用户不要了」。
            return new OdooResponse(0, "", "timeout");
        }
        catch (HttpRequestException)
        {
            return new OdooResponse(0, "", "transport");
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _authGate.Dispose();
    }
}
