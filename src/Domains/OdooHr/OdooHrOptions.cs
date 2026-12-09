namespace AgentWorkbench.OdooHr;

/// <summary>
/// 连接参数。plain record，不引 DI / Options 包（动作域不依赖框架配置体系）。
/// 由组合根从配置/环境变量构造后传入；缺任何一项都必须 fail-closed。
/// </summary>
/// <param name="BaseUrl">站点根地址，如 <c>http://127.0.0.1:8069</c>（云端只绑本地，走 SSH 隧道）。</param>
/// <param name="Database">数据库名，如 <c>awodoo</c>。Odoo 的 JSON-RPC 每个请求都要带它。</param>
/// <param name="Login">
/// 调用账号。**这是凭据，不是身份注入口**：底座不据此判定「谁能做什么」，
/// 权限来自 Odoo 自己的 <c>group_hr_user</c>（见 <see cref="OdooHrPermissionPdp"/> 的边界说明）。
/// </param>
/// <param name="Password">
/// 密码或 API Key。只存在于本对象与 JSON-RPC 请求体，绝不进入 TraceEvent / ActionResult.Data。
/// </param>
/// <param name="TimeoutSeconds">单次 HTTP 超时。与调用方 CancellationToken 分开处理。</param>
/// <param name="AllowWrites">
/// 只读边界开关。false 时写能力在 adapter 内直接拒绝且<b>零 HTTP</b>。
/// 与 Dolibarr 同一个语义：不回落到任何内存假实现。
/// </param>
public sealed record OdooHrOptions(
    string BaseUrl,
    string Database,
    string Login,
    string Password,
    int TimeoutSeconds = 20,
    bool AllowWrites = false,
    int MaxReadRetries = 2)
{
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(BaseUrl) &&
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        !string.IsNullOrWhiteSpace(Database) &&
        !string.IsNullOrWhiteSpace(Login) &&
        !string.IsNullOrWhiteSpace(Password);

    public static OdooHrOptions Unconfigured => new("", "", "", "");
}
