using AgentWorkbench.Runtime.ExecutionControl;
using AgentWorkbench.Runtime.Harness;
using AgentWorkbench.Runtime.Context;
using AgentWorkbench.Documents;
using AgentWorkbench.Knowledge.Local;
using AgentWorkbench.Runtime.Session;
using AgentWorkbench.Memory.Persistence;
using AgentWorkbench.Runtime.Model;
using AgentWorkbench.Persistence;
using AgentWorkbench.Runtime.Tools;
using AgentWorkbench.Tools.Builtin;
using AgentWorkbench.Tools.Mcp;
using AgentWorkbench.Webapi.Action;
using AgentWorkbench.Webapi.Api;
using AgentWorkbench.Webapi.Shared;
using AgentWorkbench.Webapi.Identity;
using AgentWorkbench.Webapi.Conversation;
using AgentWorkbench.Webapi.Knowledge;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Http.Features;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

// 本机凭据放 appsettings.Local.json，不进仓库（.gitignore 里有这条）。
// 存在的理由：真连一个外部系统要 API key，把它写进 appsettings.json 就是提交机密，
// 只靠环境变量又会让「启动一次看界面」变得需要记一串 export。
// optional: true —— 文件不存在时行为与从前完全一致，CI 与容器里都不受影响。
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);

// 日志分两层：控制台给人当场看，文件给事后查。两处用同一个模板，
// **必须带 {Properties:j}**：业务字段（conversationId / clientMessageId / requestId）
// 是通过 BeginScope 推上去的，模板里不渲染 Properties 就等于白推——
// 日志看起来「有」，grep 一次输入却什么都串不起来。
//
// flushToDiskInterval 与 retainedFileCountLimit 是两件不同的事：
// 前者决定崩溃时最后几秒的日志还在不在（默认缓冲会丢），后者决定磁盘会不会无限涨。
const string logTemplate =
    "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}";

builder.Host.UseSerilog((context, config) => config
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Application", "AgentWorkbench.Webapi")
    .WriteTo.Console(outputTemplate: logTemplate)
    .WriteTo.File(
        "logs/agentworkbench-.log",
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14,
        flushToDiskInterval: TimeSpan.FromSeconds(1),
        outputTemplate: logTemplate));

// 上传体积上限
const long maxUploadBytes = 64L * 1024 * 1024;
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = maxUploadBytes);
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = maxUploadBytes);

// ── 模块注册（新增能力 = 新增一行 AddNitroXxx）──
builder.Services.AddNitroPersistence(builder.Configuration, builder.Environment);
builder.Services.AddNitroProviders(builder.Configuration);
builder.Services.AddNitroModelRuntime(builder.Configuration);
builder.Services.AddNitroContext(builder.Configuration);
builder.Services.AddNitroToolExecution(builder.Configuration);
builder.Services.AddNitroBuiltinTools();
// 外部工具来源：MCP server。默认关闭（Mcp:Enabled=false 时启动期不连任何 server）。
builder.Services.AddNitroMcp(builder.Configuration);
builder.Services.AddNitroKnowledge(builder.Configuration);
// 检索工具与证据作用域：走 function call 的普通工具，不经 MCP。
builder.Services.AddNitroKnowledgeHost();
builder.Services.AddNitroDocuments(builder.Configuration);
builder.Services.AddNitroMemory(builder.Configuration);
builder.Services.AddNitroMemoryPersistence(builder.Configuration);
builder.Services.AddNitroObservability();
builder.Services.AddNitroExecutionControl(builder.Configuration);
builder.Services.AddNitroAgentHarness(builder.Configuration);
// M1 受控动作链：五道校验 → 挂起审批 → 执行 → 审计。
// 换域改 Actions:ActionSets（多域清单）；只在单域形态下才改 Actions:ActionSet。src/Core 一行不动。
builder.Services.AddNitroActions(builder.Configuration);

// MaximumParallelInvocationsPerClient 默认 1：同一连接上的 Hub 方法是串行的。
// 串行意味着「生成中」时 Stop() 排在 Send() 后面永远轮不到——停止按钮成了摆设
// （实测：Stop 在 2s 发出，run 仍跑满 4.4s 才结束）。放宽到 4 让 Stop 与 Send 并行。
builder.Services.AddSignalR(o => o.MaximumParallelInvocationsPerClient = 4);
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// ── 身份（多租户的「谁」）──
// Cookie 而非 Bearer：前端与后端同源（vite 代理 /api 与 /hubs），cookie 天然随请求走，SignalR 握手也带得上。
// FallbackPolicy = 默认拒：所有端点未显式 [AllowAnonymous] 的一律要求登录。
// 默认放行是「漏一个控制器就裸奔」，默认拒绝是「漏一个就 401」——后者坏了当场看得见。
builder.Services.Configure<DemoIdentityOptions>(builder.Configuration.GetSection(DemoIdentityOptions.SectionName));

// ── ASP.NET Core Identity：用户、密码哈希、锁定、角色全部交给框架 ──
// 存储走 EF Core（IdentityDbContext<AppUser>），建表仍由 FluentMigrator M029 负责。
builder.Services.AddHttpContextAccessor();
builder.Services
    .AddIdentityCore<AppUser>(options =>
    {
        options.Password.RequiredLength = 8;
        options.Password.RequireNonAlphanumeric = false;
        options.User.RequireUniqueEmail = false;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        options.SignIn.RequireConfirmedAccount = false;
    })
    .AddRoles<IdentityRole>()
    .AddSignInManager()
    .AddClaimsPrincipalFactory<AppUserClaimsPrincipalFactory>()
    .AddDefaultTokenProviders()
    .AddEntityFrameworkStores<AppDbContext>();

builder.Services
    .AddAuthentication(IdentityConstants.ApplicationScheme)
    .AddCookie(IdentityConstants.ApplicationScheme, options =>
    {
        options.Cookie.Name = "aw.auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.ExpireTimeSpan = TimeSpan.FromDays(7);
        options.SlidingExpiration = true;
        // API 不重定向到登录页：未登录的 XHR 应拿到 401，前端据此跳转。
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
});

builder.Services.AddCors(options => options.AddPolicy("spa", policy => policy
    .WithOrigins("http://localhost:5173")
    .AllowAnyHeader()
    .AllowAnyMethod()
    .AllowCredentials()));

var app = builder.Build();

// 迁移 + 演示账号种子。供应商不再从配置播种：端点只由设置页写入数据库。
app.InitializeDatabase();
await app.Services.SeedDemoIdentityAsync();

app.UseSerilogRequestLogging();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseCors("spa");

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapHub<AgentHub>("/hubs/agent");

// SPA 深链接（/approvals、/actions/{id}）刷新时不能 404：那是前端路由，不是后端接口。
// 不配这一段的话，`localhost:8080` 能打开首页，但只要刷新任何一页就变成空白——
// 而「首页好看、一刷新就炸」是最容易被当成偶发问题放过去的一种。
//
// /api 与 /hubs 刻意不参与回退：它们的 404 必须如实返回。若被 index.html 盖掉，
// 调试时看到的是「接口 200 + 一页 HTML」，那是最难查的形态。
//
// **必须 AllowAnonymous**：全局 FallbackPolicy 是「默认拒」（见下方 Identity 配置），
// 不加这句的话，未登录的人连登录页都打不开——`GET /` 直接 401，而前端路由守卫
// 根本没机会跑起来。SPA 的静态入口本来就是匿名的：权限由 API 那侧判。
app.MapFallback(async context =>
{
    if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/hubs"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    var webRoot = app.Environment.WebRootPath;
    var indexPath = string.IsNullOrEmpty(webRoot) ? null : Path.Combine(webRoot, "index.html");
    if (indexPath is null || !File.Exists(indexPath))
    {
        // 明确说「没构建过」，不要回一页空白让人去翻浏览器控制台。
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync("前端未构建：先执行 cd web && npm run build");
        return;
    }

    context.Response.ContentType = "text/html; charset=utf-8";
    await context.Response.SendFileAsync(indexPath);
}).AllowAnonymous();

// 启动摘要：出事时第一个要确认的是「跑的是哪份配置」，而不是先翻代码。
// 这里只打「会影响行为」的几项：库在哪、<b>实际装进了哪几个动作域</b>、迭代上限。
// 不打印任何密钥与连接串原文（ApiKey 只报「有没有配」）。
//
// 域清单取自装配结果（IActionSetResolver），不是取自配置项：配置项只说明「想装什么」，
// 装配结果才是「实际装了什么」。两者不一致时（配置写了域名但分支漏了、或退回单域）
// 只有后者能看见——2026-12-09 实测过一次：默认配置已改为多域，日志仍打印旧的单域开关
// actionSet=ErpActionSet，与实际装配的 Dolibarr + OdooHr 完全不符。
var actionDomains = string.Join(", ", app.Services
    .GetRequiredService<AgentWorkbench.Ports.IActionSetResolver>()
    .Sets
    .Select(s => $"{s.Name}({s.Specs.ListAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult().Count})"));

// 端点唯一来源是数据库激活供应商（上一轮起 Provider 配置节不再有 BaseUrl/ApiKey），
// 所以「配没配模型」也只能问 IModelEndpointSource，不能读 json——读 json 会恒为 false。
// 启动期同步取一次：InitializeDatabase 已在上面跑过，表一定在；异常照常冒出，不吞。
var llmConfigured = app.Services.GetRequiredService<IModelEndpointSource>()
    .GetActiveAsync(CancellationToken.None).GetAwaiter().GetResult() is not null;

app.Services.GetRequiredService<ILoggerFactory>()
    .CreateLogger("Startup")
    .LogInformation(
        "启动 environment={Environment} db={DbPath} domains={Domains} " +
        "maxIterations={MaxIterations} llmConfigured={LlmConfigured}",
        app.Environment.EnvironmentName,
        builder.Configuration["Storage:DbPath"],
        actionDomains,
        builder.Configuration["Harness:ExecutionControl:MaxIterations"] ?? "默认",
        llmConfigured);

app.Run();

/// <summary>
/// 顶层语句生成的 Program 默认是 internal，<c>WebApplicationFactory&lt;Program&gt;</c> 需要能找到它。
/// 只加这一个公开声明，不承载任何代码。
/// </summary>
public partial class Program { }
