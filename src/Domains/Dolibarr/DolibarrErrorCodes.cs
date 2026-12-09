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

    /// <summary>
    /// 参数不合形状。实测有两条来源，都在 500 上：
    /// API 层校验（<c>error.message = "login field missing"</c>，无 <c>error["0"]</c>）
    /// 与业务层拒绝（原因在 <c>error["0"]</c>，归 <see cref="UpstreamRejected"/>）。
    /// 文档写的 400 在 24.0.3 上没见到。
    /// </summary>
    public const string InvalidPayload = "invalid_payload";

    /// <summary>
    /// 上游业务拒绝：Dolibarr 用 500 表达「业务规则不过」，真正原因在 <c>error["0"]</c>，
    /// 而 <c>error.message</c> 永远是同一句 "Internal Server Error: Error creating"。
    /// 适配器把 <c>error["0"]</c> 的原话写进审计的 reason，不翻译、不归类成更细的码——
    /// 那段文案走 i18n，按文本匹配分类会在换语言时静默失效。
    /// </summary>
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
