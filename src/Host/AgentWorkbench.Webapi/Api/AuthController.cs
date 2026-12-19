using AgentWorkbench.Persistence;
using AgentWorkbench.Webapi.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace AgentWorkbench.Webapi.Api;

/// <summary>登录请求体：前端提交的登录名与明文密码。</summary>
/// <param name="UserName">登录名，方法内会 Trim；空白直接判 401，不进 Identity。</param>
/// <param name="Password">明文密码，只在 PasswordSignInAsync 校验时使用；不写日志、不回传。</param>
public sealed record LoginRequest(string UserName, string Password);

/// <summary>登录 / 登出 / 当前身份。全部走 ASP.NET Core Identity，不再手写查库验密。</summary>
/// <remarks>
/// <para>用 Cookie 而不是 Bearer：前端与后端同源（vite 代理 /api 与 /hubs），cookie 天然随请求走，
/// SignalR 握手也带得上；省掉一套 token 刷新逻辑。</para>
/// <para>登录由 <see cref="SignInManager{TUser}.PasswordSignInAsync"/> 完成：用户名规范化、密码哈希校验、
/// 失败计数与锁定、Cookie 签发都在框架内。控制器只负责「把结果翻成 HTTP 语义」。</para>
/// </remarks>
[ApiController]
[Route("api/auth")]
public sealed class AuthController : ControllerBase
{
    /// <summary>登录/登出与 Cookie 签发的入口；停用账号的撤销也经它。</summary>
    private readonly SignInManager<AppUser> _signIn;

    /// <summary>按用户名或 ClaimsPrincipal 查用户、读角色；不直接写库。</summary>
    private readonly UserManager<AppUser> _users;

    /// <summary>按用户 TenantId 取租户显示名，只用于返回视图里的 tenantName。</summary>
    private readonly ITenantRepository _tenants;

    /// <summary>只记用户名与结果（成功/失败/锁定），不记密码或明文输入。</summary>
    private readonly ILogger<AuthController> _logger;

    /// <summary>注入 Identity 管理器、租户读口与日志；控制器不持有会话状态。</summary>
    /// <param name="signIn">负责密码校验、失败锁定与 Cookie 签发/撤销。</param>
    /// <param name="users">负责用户查找与角色读取。</param>
    /// <param name="tenants">租户显示名读口；查不到时视图里 tenantName 为 null。</param>
    /// <param name="logger">认证结果日志，绝不写入密码。</param>
    public AuthController(
        SignInManager<AppUser> signIn,
        UserManager<AppUser> users,
        ITenantRepository tenants,
        ILogger<AuthController> logger)
    {
        _signIn = signIn;
        _users = users;
        _tenants = tenants;
        _logger = logger;
    }

    /// <summary>
    /// 校验用户名密码并签发持久 Cookie；按「空输入 / 锁定 / 密码错 / 停用」给出不同的 status code 与文案。
    /// </summary>
    /// <param name="body">登录名与明文密码；空白用户名或空密码直接返回 401，不进 Identity。</param>
    /// <returns>成功时为身份视图（见 <see cref="ToViewAsync"/>）；失败时为带 code 的 ApiError。</returns>
    /// <remarks>
    /// 顺序是契约：先判空，再交给 Identity（它管规范化、哈希校验与锁定），再查用户，最后单独判 IsActive。
    /// 停用与 Identity 的锁定是两件事：密码对了也要挡回去，并 SignOut 撤销刚签发的 Cookie。
    /// </remarks>
    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login([FromBody] LoginRequest body)
    {
        if (string.IsNullOrWhiteSpace(body.UserName) || string.IsNullOrEmpty(body.Password))
            return this.Result(new ApiError(401, null, "用户名和密码都不能为空。"));

        var userName = body.UserName.Trim();
        var signIn = await _signIn.PasswordSignInAsync(userName, body.Password, isPersistent: true, lockoutOnFailure: true);

        // 锁定与「密码错」必须给不同提示，否则用户不知道是等一会儿还是找管理员。
        if (signIn.IsLockedOut)
        {
            _logger.LogWarning("登录被拒（账号锁定）：{UserName}", userName);
            return this.Result(new ApiError(423, null, "账号因多次登录失败已临时锁定，请稍后再试。"));
        }

        if (!signIn.Succeeded)
        {
            _logger.LogWarning("登录失败：{UserName}", userName);
            return this.Result(new ApiError(401, null, "用户名或密码不正确。"));
        }

        var user = await _users.FindByNameAsync(userName);
        if (user is null)
            return this.Result(new ApiError(401, null, "用户名或密码不正确。"));

        // 行政停用与 Identity 的锁定是两件事：密码对了也要挡回去，并撤销刚签发的 cookie。
        if (!user.IsActive)
        {
            await _signIn.SignOutAsync();
            return this.Result(new ApiError(401, null, "账号已停用。"));
        }

        var tenant = await _tenants.GetTenantAsync(user.TenantId);
        _logger.LogInformation("登录成功：{UserName}（租户 {TenantId}）", user.UserName, user.TenantId);
        return Ok(await ToViewAsync(user, tenant?.Name));
    }

    /// <summary>撤销当前 Cookie 并返回 204；不查库、不校验身份，重复登出是幂等的成功。</summary>
    /// <returns>HTTP 204 NoContent。</returns>
    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        await _signIn.SignOutAsync();
        return NoContent();
    }

    /// <summary>
    /// 按 Cookie 里的当前身份回显用户视图；身份只从 ClaimsPrincipal 取，不接受请求体或查询参数。
    /// </summary>
    /// <returns>身份视图；未登录返回 401。</returns>
    [HttpGet("me")]
    public async Task<IActionResult> Me()
    {
        var user = await _users.GetUserAsync(User);
        if (user is null)
            return Unauthorized();

        var tenant = await _tenants.GetTenantAsync(user.TenantId);
        return Ok(await ToViewAsync(user, tenant?.Name));
    }

    /// <summary>把用户实体与角色拼成前端要的单一身份视图。</summary>
    /// <param name="user">已认证（或刚通过密码校验）的用户实体。</param>
    /// <param name="tenantName">租户显示名；查不到租户时为 null，界面按 Id 显示。</param>
    /// <returns>含 userId、userName、displayName、role、tenantId、tenantName 的匿名对象。</returns>
    /// <remarks>前端只读一个角色字段；多角色时取 FirstOrDefault 并兜底 "member"，顺序稳定性是已知取舍。</remarks>
    private async Task<object> ToViewAsync(AppUser user, string? tenantName)
    {
        var roles = await _users.GetRolesAsync(user);
        return new
        {
            userId = user.Id,
            userName = user.UserName,
            displayName = user.DisplayName,
            // 前端只读一个角色字段；多角色时取主角色。
            role = roles.FirstOrDefault() ?? "member",
            tenantId = user.TenantId,
            tenantName
        };
    }
}
