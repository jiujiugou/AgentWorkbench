namespace AgentWorkbench.Dolibarr;

/// <summary>
/// 错误码按 2026-12-03 对 Dolibarr 24.0.3 的实测映射。
/// 这些字符串是动作域语义，底座只透传 ActionResult.ErrorCode，不参与决策。
/// </summary>
public static class DolibarrErrorCodes
{
    /// <summary>配置缺失：零 HTTP 直接拒绝（fail-closed）。</summary>
    public const string NotConfigured = "dolibarr_not_configured";

    /// <summary>401：API 密钥无效或用户不可用。不可重试。</summary>
    public const string NotAuthenticated = "not_authenticated";

    /// <summary>403：密钥有效但该用户没有这个权限（或 POST 空体被拒）。不可重试。</summary>
    public const string ScopeDenied = "scope_denied";

    /// <summary>404：资源不存在。</summary>
    public const string NotFound = "not_found";

    /// <summary>400：必填字段缺失（实测 <c>socid field missing</c>）。</summary>
    public const string InvalidPayload = "invalid_payload";

    /// <summary>上游业务拒绝：Dolibarr 用 500 表达「业务规则不过」，报文里有具体原因。</summary>
    public const string UpstreamRejected = "upstream_rejected";

    public const string UpstreamError = "upstream_error";
    public const string RateLimited = "rate_limited";
    public const string Timeout = "timeout";

    /// <summary>只读边界：写能力在目录里可见，但执行被显式拒绝且零 HTTP。</summary>
    public const string WritesDisabled = "not_supported_in_m2";
}

/// <summary>成功码。同样是动作域语义。</summary>
public static class DolibarrSuccessCodes
{
    public const string Read = "dolibarr_read";
    public const string Created = "dolibarr_created";
    public const string Validated = "dolibarr_validated";
}
