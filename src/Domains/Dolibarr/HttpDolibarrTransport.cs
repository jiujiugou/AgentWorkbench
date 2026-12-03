namespace AgentWorkbench.Dolibarr;

using System.Net.Http.Headers;
using System.Text;

/// <summary>
/// 真 HttpClient 实现。可注入 HttpMessageHandler 做协议级测试（只换 handler，其余管道全真）。
/// 四条实测约束（2026-12-03 本机 Dolibarr 24.0.3 采集）：
/// 1. 认证头是 <c>DOLAPIKEY: &lt;key&gt;</c>，不是 Bearer、不是 token —— 三种写法只有它对。
/// 2. 401（假 key）/403（权限不足）/404 一律不重试；只有 429/5xx/传输失败可重试，且<b>只对 GET</b>。
/// 3. 调用方取消与自己的超时分开：调用方取消必须传播，不能伪装成上游超时。
/// 4. <b>POST 必须带 JSON 体</b>：空体的 validate 会被 Dolibarr 当成 text/plain 直接 403
///    （官方 API 注释里也写了这个坑）。所以下面无体时也补一个 <c>{}</c>。
/// </summary>
public sealed class HttpDolibarrTransport : IDolibarrTransport, IDisposable
{
    private readonly HttpClient _client;
    private readonly int _maxReadRetries;
    private readonly string _apiPath;

    public HttpDolibarrTransport(DolibarrOptions options, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _maxReadRetries = Math.Max(0, options.MaxReadRetries);
        _apiPath = "/" + options.ApiPath.Trim('/');

        var primary = handler ?? new HttpClientHandler { AllowAutoRedirect = false };
        _client = new HttpClient(primary, disposeHandler: handler is null)
        {
            BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)),
        };
        _client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // 凭据只存在于这一个头里。DolibarrResponse 不携带头，TraceEvent 拿不到它。
        _client.DefaultRequestHeaders.TryAddWithoutValidation("DOLAPIKEY", options.ApiKey);
    }

    public async ValueTask<DolibarrResponse> SendAsync(
        string method, string path, string? jsonBody, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var verb = method.ToUpperInvariant();
        var retryableVerb = verb == "GET";
        var attempt = 0;
        var body = jsonBody ?? (verb == "POST" ? "{}" : null);

        while (true)
        {
            using var request = new HttpRequestMessage(new HttpMethod(verb), _apiPath + path);
            if (body is not null)
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            DolibarrResponse response;
            try
            {
                using var httpResponse = await _client.SendAsync(request, ct);
                var text = await httpResponse.Content.ReadAsStringAsync(ct);
                response = new DolibarrResponse((int)httpResponse.StatusCode, text);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                response = new DolibarrResponse(0, "", "timeout");
            }
            catch (HttpRequestException)
            {
                // 不把异常原文带上去：URL 与内部信息都可能含敏感内容。
                response = new DolibarrResponse(0, "", "transport_error");
            }

            var shouldRetry = retryableVerb
                              && attempt < _maxReadRetries
                              && (response.StatusCode is 429 or >= 500 || response.IsTransportFailure);

            if (!shouldRetry)
                return response;

            attempt++;
        }
    }

    public void Dispose() => _client.Dispose();
}
