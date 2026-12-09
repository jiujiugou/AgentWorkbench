namespace AgentWorkbench.OdooHr;

/// <summary>
/// 错误码按 2026-12-09 对 Odoo 18 + hr 模块的实测映射。
/// 这些字符串是动作域语义，底座只透传 <c>ActionResult.ErrorCode</c>，不参与决策。
///
/// <para>
/// 刻意与 Dolibarr 用<b>同一套</b>码：底座、前端与审计不该认识两套词汇。
/// 差别留在 reason 里——Odoo 的 <c>error.data.name</c> 是带命名空间的异常类名
/// （<c>odoo.exceptions.AccessError</c>），Dolibarr 只在 <c>error["0"]</c> 里给一句自然语言。
/// 「同一个语义、不同的原话」正是接第二个体系要证明的事。
/// </para>
/// </summary>
public static class OdooHrErrorCodes
{
    /// <summary>配置缺失：零 HTTP 直接拒绝（fail-closed）。</summary>
    public const string NotConfigured = "odoo_not_configured";

    /// <summary>认证失败：用户名/密码错，或数据库名不存在。不可重试。</summary>
    public const string NotAuthenticated = "not_authenticated";

    /// <summary>
    /// 权限拒绝。实测来源：<c>AccessError</c>，措辞形如
    /// "You are not allowed to create 'Department' (hr.department) records."。
    /// <b>这条判定来自对方</b>，我们只翻译。
    /// </summary>
    public const string ScopeDenied = "scope_denied";

    /// <summary>对象不存在：<c>MissingError</c>，或 read 返回空数组。</summary>
    public const string NotFound = "not_found";

    /// <summary>
    /// 参数/约束不合形状：<c>ValidationError</c>。
    /// 注意与 <see cref="UpstreamRejected"/> 的区别——前者是「你给的输入不合法」，
    /// 后者是「输入合法但业务上不允许」。归错会让人去改参数而不是去查业务。
    /// </summary>
    public const string InvalidPayload = "invalid_payload";

    /// <summary>
    /// 业务拒绝：<c>UserError</c>。实测最典型的一条是父子成环，
    /// 原话 "Recursion Detected."，从 <c>_parent_store</c> 的环检测抛出来，
    /// 轮不到源码里那条 <c>@api.constrains</c> 的 ValidationError——
    /// 这条只有真跑才知道，照源码推会推错。
    /// </summary>
    public const string UpstreamRejected = "upstream_rejected";

    public const string UpstreamError = "upstream_error";
    public const string RateLimited = "rate_limited";
    public const string Timeout = "timeout";

    /// <summary>只读边界：写能力在目录里可见，但执行被显式拒绝且零 HTTP。</summary>
    public const string WritesDisabled = "not_supported_in_m2";
}

/// <summary>成功码。同样是动作域语义。</summary>
public static class OdooHrSuccessCodes
{
    public const string Read = "odoo_read";
    public const string Created = "odoo_created";
    public const string Archived = "odoo_archived";
}
