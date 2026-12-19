namespace AgentWorkbench.Webapi.Action;

using AgentWorkbench.ActionGateway;
using AgentWorkbench.ActionOrchestration;
using AgentWorkbench.ActionSettlement;
using AgentWorkbench.Dolibarr;
using AgentWorkbench.Erp;
using AgentWorkbench.Gitea;
using AgentWorkbench.LabBooking;
using AgentWorkbench.OdooHr;
using AgentWorkbench.Persistence;
using AgentWorkbench.Persistence.ActionStore;
using AgentWorkbench.Ports;
using AgentWorkbench.Tools.Abstractions;
using AgentWorkbench.Tools.Builtin;
using AgentWorkbench.Tools.Mcp;

/// <summary>
/// M1 动作链装配（组合根）。这是全仓唯一同时认识底座端口与动作域的地方（M1 设计 §7）。
///
/// 本文件只做「把哪个实例插进哪个槽」的决定，不含任何机制或业务判断：
/// 换动作域改 <c>Actions:ActionSet</c>，换存储介质改 <c>Actions:Store</c>，
/// <c>src/Core</c> 一行不动。
/// </summary>
public static class ActionServiceCollectionExtensions
{
    /// <summary>换域开关。AC-01 的验收动作就是改这一个配置，src/Core 一行不动。</summary>
    public const string ActionSetConfigKey = "Actions:ActionSet";

    /// <summary>
    /// 多域开关：逗号分隔的域名列表（企业同时接多套业务系统时用）。
    /// 非空时优先于 <see cref="ActionSetConfigKey"/>；为空则退回单域，行为与从前一致。
    ///
    /// <b>本项只决定「装哪几个域」，不决定「哪个动作属于谁」。</b>
    /// 后者由各域自己声明的 Specs 在装配期建表得出（见 <see cref="ActionSetRegistry"/>）。
    /// </summary>
    public const string ActionSetsConfigKey = "Actions:ActionSets";

    /// <summary>存储开关：Sqlite（默认，重启不丢）/ InMemory（仅本地演练与诊断）。</summary>
    public const string StoreConfigKey = "Actions:Store";

    /// <summary>查 ERP 单据用的工具全名。</summary>
    public const string ErpMcpToolConfigKey = "Actions:ErpNext:McpTool";

    /// <summary>登记 ERP 草稿用的工具全名。</summary>
    public const string ErpMcpDraftToolConfigKey = "Actions:ErpNext:McpDraftTool";

    /// <summary>提交 ERP 单据用的工具全名。</summary>
    public const string ErpMcpSubmitToolConfigKey = "Actions:ErpNext:McpSubmitTool";

    /// <summary>取消 ERP 单据用的工具全名。</summary>
    public const string ErpMcpCancelToolConfigKey = "Actions:ErpNext:McpCancelTool";

    /// <summary>
    /// 三个域名的唯一来源。写成常量而不是散落的字符串，
    /// 是为了让「换域只改配置」这句话可被测试直接引用。
    /// </summary>
    public const string ErpActionSetName = "ErpActionSet";
    public const string FakeActionSetName = "FakeActionSet";
    public const string GiteaActionSetName = "GiteaActionSet";
    public const string DolibarrActionSetName = "DolibarrActionSet";
    public const string OdooHrActionSetName = "OdooHrActionSet";

    public static IServiceCollection AddNitroActions(this IServiceCollection services, IConfiguration configuration)
    {
        // 身份委托：HTTP 入口、Hub 链路与翻译工具共用同一个只读端口。
        // 端口不含写入语义，宿主负责把当前认证主体放进调用作用域。
        services.AddSingleton<ActionSubjectProvider>();
        services.AddSingleton<IActionSubjectProvider>(sp => sp.GetRequiredService<ActionSubjectProvider>());
        services.AddSingleton<IActionOriginProvider>(sp => sp.GetRequiredService<ActionSubjectProvider>());
        services.AddSingleton<IActionSubjectScope>(sp => sp.GetRequiredService<ActionSubjectProvider>());

        // Dolibarr 权限快照（仅显式 remote 模式）：后台读对方权限位，第 2 道闸只读内存快照。
        // 默认不注册 → DolibarrActionSet 走原有本地白名单，运行时行为不变。
        if (IsDolibarrRemotePermissions(configuration))
        {
            services.AddSingleton<DolibarrPermissionSnapshot>();
            services.AddSingleton<DolibarrRightsReader>(_ =>
            {
                var options = ReadDolibarrOptions(configuration);
                return new DolibarrRightsReader(options.IsConfigured ? new HttpDolibarrTransport(options) : null);
            });
            services.AddHostedService<DolibarrPermissionRefreshWorker>();
        }

        if (UseSqliteStore(configuration))
        {
            // 只换存储介质：五道网关、ActionRunService 的顺序与失败默认一概不动。
            // 幂等领取由 action_idempotency 的主键唯一约束保证，不再依赖进程内字典。
            services.AddSingleton<SqliteActionRunStore>();
            // 来源端口可选：取得到就把「哪一次输入」写进 action_trace，取不到留 NULL。
            services.AddSingleton<SqliteTraceStore>(sp => new SqliteTraceStore(
                sp.GetRequiredService<IDbConnectionFactory>(),
                sp.GetService<IActionOriginProvider>()));
            services.AddSingleton<IActionRunStore>(sp => sp.GetRequiredService<SqliteActionRunStore>());
            // 托管标注与结果行同一张表：注册成同一个实例，不产生第二份状态。
            services.AddSingleton<IEscrowStore>(sp => sp.GetRequiredService<SqliteActionRunStore>());
            services.AddSingleton<ITraceSink>(sp => sp.GetRequiredService<SqliteTraceStore>());
            services.AddSingleton<IAuditQuery>(sp => sp.GetRequiredService<SqliteTraceStore>());
            // 追溯页的列表入口：只读，与 IAuditQuery 同源（都读 action_trace），不启动任何东西。
            services.AddSingleton<IActionHistoryQuery>(sp => sp.GetRequiredService<SqliteTraceStore>());
            // 链级审计：与动作审计同库，但单独一类——只读索引，不进执行状态机。
            services.AddSingleton<SqliteFlowAuditStore>();
            services.AddSingleton<IFlowAuditStore>(sp => sp.GetRequiredService<SqliteFlowAuditStore>());
            // 输入级回执（P17）：同一（认证主体, clientMessageId）只允许起一次 run；写失败由入口拒绝。
            services.AddSingleton<IInputReceiptStore, SqliteInputReceiptStore>();
        }
        else
        {
            services.AddSingleton<InMemoryActionRunStore>();
            services.AddSingleton<InMemoryTraceStore>();
            services.AddSingleton<IActionRunStore>(sp => sp.GetRequiredService<InMemoryActionRunStore>());
            services.AddSingleton<IEscrowStore>(sp => sp.GetRequiredService<InMemoryActionRunStore>());
            services.AddSingleton<ITraceSink>(sp => sp.GetRequiredService<InMemoryTraceStore>());
            services.AddSingleton<IAuditQuery>(sp => sp.GetRequiredService<InMemoryTraceStore>());
            services.AddSingleton<IActionHistoryQuery>(sp => sp.GetRequiredService<InMemoryTraceStore>());
            services.AddSingleton<IFlowAuditStore, InMemoryFlowAuditStore>();
            // 输入级回执（P17）：无持久化分支用内存同一语义实现。
            services.AddSingleton<IInputReceiptStore, InMemoryInputReceiptStore>();
        }

        // 域解析表：装配期从各域自己的 Specs 建 actionKey → 域 的映射。
        // 这是「域从哪来」的唯一来源，判定路径（五道闸、执行、查证）全部经它解析。
        // 动作键冲突在此直接抛出，宿主起不来——宁可启动失败，也不要运行时按装配顺序静默覆盖。
        services.AddSingleton<IActionSetResolver>(sp => new ActionSetRegistry(ResolveActionSets(configuration, sp)));

        // 主域（装配列表的第一个）：只为「只读一个域」的既有调用方保留（测试夹具、诊断）。
        // 判定路径一律走 IActionSetResolver，不经这里——否则又会出现「域有两个真值来源」。
        services.AddSingleton<IActionSet>(sp => sp.GetRequiredService<IActionSetResolver>().Sets[0]);

        // 一个实现，两个面：工具面只要提交（IActionRunSubmitter），宿主审批页要处置（IActionRunAdmin）。
        // 注册成同一个实例，是为了让「审批页看到的状态」和「工具提交进去的状态」必然同源；
        // 分面只是收窄可见范围，不产生第二份状态。
        //
        // 显式走解析器构造：ActionRunService 有一个「单个域」的兼容构造，
        // 而 IActionSet 与 IActionSetResolver 都已注册，容器无法在两者间选择（会报构造歧义）。
        // 这里点名用解析器，等于把「生产路径必须经域解析」写成装配事实，而不是靠默认行为。
        // 制度闸（注入口 4）用 GetService：知识库模块没装配时为 null，
        // 声明了依据的动作会被 policy_unavailable 拒绝——没资格判不是放行。
        services.AddSingleton<ActionRunService>(sp => new ActionRunService(
            sp.GetRequiredService<IActionSetResolver>(),
            sp.GetRequiredService<ITraceSink>(),
            sp.GetRequiredService<IActionRunStore>(),
            sp.GetService<IAuditQuery>(),
            sp.GetService<IPolicyBasisGate>(),
            // 日志是可选依赖：容器里没有 ILogger 时照常装配，只少了入口拒绝的痕迹。
            sp.GetService<ILogger<ActionRunService>>()));
        services.AddSingleton<IActionRunSubmitter>(sp => sp.GetRequiredService<ActionRunService>());
        services.AddSingleton<IActionRunAdmin>(sp => sp.GetRequiredService<ActionRunService>());

        // 托管出口：让「不知道该怎么办」那一格能被看见、被结束。
        // 它不发起任何外部调用——收场是人在对方系统里做的，这里只记录。
        // 若这里也去调对方系统，托管出口就成了第二条执行路径，而执行必须只有一条（动作闸）。
        services.AddSingleton<EscrowExitService>(sp => new EscrowExitService(
            sp.GetRequiredService<IActionRunStore>(),
            sp.GetRequiredService<IEscrowStore>(),
            sp.GetRequiredService<IActionSetResolver>(),
            sp.GetRequiredService<ITraceSink>(),
            sp.GetService<ILogger<EscrowExitService>>()));
        services.AddSingleton<IEscrowExit>(sp => sp.GetRequiredService<EscrowExitService>());

        // 执行中记录的扫尾：崩溃后「只查证不重放」的触发者。
        // 与 ActionRunService 共用同一个 IActionRunStore——它扫的正是执行前写下的那条记录。
        // 没有这个 HostedService，规则就只是规则；有了它，「崩溃后没人查」这个洞才真正闭上。
        services.AddSingleton<RunRecoveryService>(sp => new RunRecoveryService(
            sp.GetRequiredService<IActionRunStore>(),
            sp.GetRequiredService<ActionRunService>(),
            sp.GetRequiredService<ITraceSink>(),
            TimeProvider.System));
        services.AddHostedService<RunRecoveryWorker>();

        // 方案第 4 步：一个「填单工具」。能力清单来自全部已装配域汇总，
        // 工具本身业务无关，装几个域就把几家的能力都写进描述。
        //
        // 显式工厂而非类型注册：ProposeActionTool 保留了「单个域」的兼容构造，
        // 而 IActionSet 与 IActionSetResolver 都已注册，容器会在两个构造之间报歧义。
        // 教训记在这儿——凡是走 DI 装配的类型，不要再给它加同参数个数的可选构造；
        // 兼容构造只该给「测试与单域调用方直接 new」用。
        services.AddSingleton<IAgentToolProvider>(sp => new ProposeActionTool(
            sp.GetRequiredService<IActionSetResolver>(),
            sp.GetRequiredService<IActionSubjectProvider>(),
            sp.GetRequiredService<IActionRunSubmitter>(),
            sp.GetService<IActionOriginProvider>(),
            sp.GetService<ILogger<ProposeActionTool>>()));

        // 链外第二格：动作编排。与填单工具共用同一个 ActionRunService 实例——
        // 编排的每一步就是一次完整的动作闸链，不另起判定、审批、幂等或审计。
        services.AddSingleton<ActionOrchestrator>(sp => new ActionOrchestrator(
            sp.GetRequiredService<IActionRunSubmitter>(),
            sp.GetRequiredService<IFlowAuditStore>()));
        // 收场：跨系统链停下之后的「先问还是先抵」。它不发起外部调用，
        // 只把查证 / 补偿翻成一条普通动作请求，交给同一个 IActionRunSubmitter——
        // 于是补偿也要过五道闸，而不是编排内部的一段隐藏代码。
        services.AddSingleton<FlowSettlementService>(sp => new FlowSettlementService(
            sp.GetRequiredService<IActionRunSubmitter>(),
            sp.GetRequiredService<IActionSetResolver>()));
        // 收场入口（P01）：从链级审计取回一条链，按权限委托决定是否允许发起；
        // 补偿与查证仍由 FlowSettlementService 走同一个动作闸，这里不新增执行路径。
        services.AddSingleton<FlowSettlementGate>(sp => new FlowSettlementGate(
            sp.GetRequiredService<IFlowAuditStore>(),
            sp.GetRequiredService<FlowSettlementService>(),
            (_, flowId) =>
            {
                var catalog = sp.GetRequiredService<IFlowCatalog>();
                if (!catalog.TryGet(flowId, out var flow))
                    throw new KeyNotFoundException(flowId);
                return flow;
            }));

        services.AddSingleton<IFlowCatalog>(sp => new FlowCatalog(
            sp.GetRequiredService<IActionSetResolver>().Sets,
            configuration["Actions:Gitea:DefaultOwner"] ?? "",
            configuration["Actions:Gitea:DefaultRepo"] ?? "",
            ReadFlowSettings(configuration)));
        // 审批后的确定性续跑（P17）：从链级记录重建同一组输入标识与请求号，直接驱动编排；
        // 不经过模型、不经过自然语言，也不新增第二条执行路径。
        services.AddSingleton<FlowContinuationService>(sp => new FlowContinuationService(
            sp.GetRequiredService<IFlowAuditStore>(),
            sp.GetRequiredService<IFlowCatalog>(),
            sp.GetRequiredService<ActionOrchestrator>(),
            sp.GetService<ILogger<FlowContinuationService>>()));
        services.AddSingleton<IFlowContinuation>(sp => sp.GetRequiredService<FlowContinuationService>());
        services.AddSingleton<IAgentToolProvider, RunFlowTool>();
        return services;
    }

    /// <summary>默认落库；只有显式写 InMemory 才退回内存实现。</summary>
    private static bool UseSqliteStore(IConfiguration configuration)
        => !string.Equals(configuration[StoreConfigKey], "InMemory", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 装配哪几个域。<c>Actions:ActionSets</c> 非空时按列表装（多域）；
    /// 为空时退回 <c>Actions:ActionSet</c> 单域，行为与从前完全一致。
    /// </summary>
    private static IReadOnlyList<IActionSet> ResolveActionSets(IConfiguration configuration, IServiceProvider services)
    {
        var multi = configuration[ActionSetsConfigKey];
        if (!string.IsNullOrWhiteSpace(multi))
        {
            var names = multi.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var built = new List<IActionSet>(names.Length);
            foreach (var name in names)
                built.Add(BuildActionSet(name, configuration, services));

            if (built.Count > 0)
                return built;
        }

        return [ResolveSingleActionSet(configuration, services)];
    }

    /// <summary>
    /// 按名字建一个域，<b>名字不认识就抛异常</b>。
    ///
    /// 这是多域用的严格版本：列表是人手写的显式清单，出现不认识的名字只能是配错了。
    /// 此时静默退回 Erp 会造成「以为装了两个域，实际只有一个」——
    /// 进程照常起来、日志无异常，但所有属于那家系统的动作都会返回 unknown_action。
    /// 多域场景下这是丢功能，不是降级，所以必须当场失败。
    /// </summary>
    private static IActionSet BuildActionSet(string name, IConfiguration configuration, IServiceProvider services)
    {
        if (string.Equals(name, FakeActionSetName, StringComparison.OrdinalIgnoreCase))
            return new FakeActionSet();

        if (string.Equals(name, GiteaActionSetName, StringComparison.OrdinalIgnoreCase))
            return new GiteaActionSet(ReadGiteaOptions(configuration));

        if (string.Equals(name, DolibarrActionSetName, StringComparison.OrdinalIgnoreCase))
            return CreateDolibarrActionSet(configuration, services);

        if (string.Equals(name, OdooHrActionSetName, StringComparison.OrdinalIgnoreCase))
            return new OdooHrActionSet(ReadOdooHrOptions(configuration));

        if (string.Equals(name, ErpActionSetName, StringComparison.OrdinalIgnoreCase))
            return ErpActionSetWithRealTransport(configuration, services);

        throw new InvalidOperationException(
            $"未知动作域 '{name}'（来自 {ActionSetsConfigKey}）。" +
            $"可选：{ErpActionSetName} / {FakeActionSetName} / {GiteaActionSetName} / " +
            $"{DolibarrActionSetName} / {OdooHrActionSetName}。");
    }

    /// <summary>
    /// 单域分支。三个域都实现同一个 <see cref="IActionSet"/>，
    /// 而翻译工具只按接口读清单 —— 所以这里换成谁，模型看到的能力清单就变成谁的，<c>src/Core</c> 不动。
    /// 未知名字退回 Erp（默认域）而不抛异常：只有一个域时静默降级不会丢功能，
    /// 宁可跑默认域，也不要宿主起不来。多域不适用这条——见 <see cref="BuildActionSet"/>。
    /// </summary>
    private static IActionSet ResolveSingleActionSet(IConfiguration configuration, IServiceProvider services)
    {
        var name = configuration[ActionSetConfigKey];

        if (string.Equals(name, FakeActionSetName, StringComparison.OrdinalIgnoreCase))
            return new FakeActionSet();

        if (string.Equals(name, GiteaActionSetName, StringComparison.OrdinalIgnoreCase))
            return new GiteaActionSet(ReadGiteaOptions(configuration));

        if (string.Equals(name, DolibarrActionSetName, StringComparison.OrdinalIgnoreCase))
            return CreateDolibarrActionSet(configuration, services);

        if (string.Equals(name, OdooHrActionSetName, StringComparison.OrdinalIgnoreCase))
            return new OdooHrActionSet(ReadOdooHrOptions(configuration));

        return ErpActionSetWithRealTransport(configuration, services);
    }

    /// <summary>
    /// ERP 域的执行体装配。<c>Actions:ErpNext:BaseUrl</c> 有值才走真执行体，没配就是内存假件。
    /// 真执行体只有一条：<see cref="McpActionExecutor"/> → <c>IToolInvoker</c> → 外部 MCP server。
    /// 判定仍在五道闸与审批，执行体只负责把动作翻译成工具调用。
    /// <para>
    /// 配了一半（缺 key / secret / 时区）仍然装配真执行体，由 MCP server 侧认证失败明确拒绝 ——
    /// 不回落假件。最糟的不是「不能写」，而是「以为写了，其实写进了内存假 ERP」。
    /// </para>
    /// </summary>
    private static IActionSet ErpActionSetWithRealTransport(IConfiguration configuration, IServiceProvider services)
    {
        if (!HasErpNextEndpoint(configuration))
            return new ErpActionSet();

        var invoker = services.GetRequiredService<IToolInvoker>();
        var bindings = ErpMcpBindings.All(
            configuration[ErpMcpToolConfigKey],
            configuration[ErpMcpDraftToolConfigKey],
            configuration[ErpMcpSubmitToolConfigKey],
            configuration[ErpMcpCancelToolConfigKey]);
        return new ErpActionSet(new McpActionExecutor(invoker, bindings), invoker);
    }

    /// <summary>
    /// 真连判据：<c>Actions:ErpNext:BaseUrl</c> 有值才装真执行体，否则内存假件。
    /// 凭据与站点参数由 MCP server 侧从 <c>FRAPPE_*</c> 环境变量读，C# 侧不再持有。
    /// </summary>
    private static bool HasErpNextEndpoint(IConfiguration configuration)
        => !string.IsNullOrWhiteSpace(configuration["Actions:ErpNext:BaseUrl"]);

    /// <summary>
    /// Gitea 连接参数。缺 BaseUrl / Token 时返回 <see cref="GiteaOptions.Unconfigured"/>：
    /// 动作一律 fail-closed 且<b>零 HTTP</b>，但 <c>Specs.ListAsync()</c> 照常返回清单 ——
    /// 所以「让模型看到业务能力清单」这件事不需要真 token 也能验证。
    /// </summary>
    private static GiteaOptions ReadGiteaOptions(IConfiguration configuration)
    {
        var baseUrl = configuration["Actions:Gitea:BaseUrl"];
        var token = configuration["Actions:Gitea:Token"];
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
            return GiteaOptions.Unconfigured;

        return new GiteaOptions(
            BaseUrl: baseUrl,
            Token: token,
            DefaultOwner: configuration["Actions:Gitea:DefaultOwner"] ?? "",
            DefaultRepo: configuration["Actions:Gitea:DefaultRepo"] ?? "",
            TimeoutSeconds: ReadInt(configuration["Actions:Gitea:TimeoutSeconds"], 15),
            // 写能力默认关闭（M2 只读边界）：显式配 true 才开，且开了仍要人工审批。
            AllowWrites: ReadBool(configuration["Actions:Gitea:AllowWrites"]));
    }

    /// <summary>
    /// Dolibarr 连接参数。缺 BaseUrl / ApiKey 时返回 <see cref="DolibarrOptions.Unconfigured"/>：
    /// 动作一律 fail-closed 且<b>零 HTTP</b>，但 <c>Specs.ListAsync()</c> 照常返回清单 ——
    /// 所以「让模型看到业务能力清单」这件事不需要真密钥也能验证。
    /// <para>
    /// 密钥优先读环境变量 <c>Actions__Dolibarr__ApiKey</c>（配置系统自身就会合并），
    /// 不写进 appsettings.json —— 那份文件是 git 跟踪的。
    /// </para>
    /// </summary>
    private static DolibarrOptions ReadDolibarrOptions(IConfiguration configuration)
    {
        var baseUrl = configuration["Actions:Dolibarr:BaseUrl"];
        var apiKey = configuration["Actions:Dolibarr:ApiKey"];
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey))
            return DolibarrOptions.Unconfigured;

        return new DolibarrOptions(
            BaseUrl: baseUrl,
            ApiKey: apiKey,
            ApiPath: configuration["Actions:Dolibarr:ApiPath"] is { Length: > 0 } path ? path : "/api/index.php",
            TimeoutSeconds: ReadInt(configuration["Actions:Dolibarr:TimeoutSeconds"], 15),
            // 写能力默认关闭：显式配 true 才开，且开了仍要人工审批。
            AllowWrites: ReadBool(configuration["Actions:Dolibarr:AllowWrites"]));
    }

    /// <summary>Dolibarr 权限判据是否来自对方系统（显式 remote 才开；默认本地白名单）。</summary>
    private static bool IsDolibarrRemotePermissions(IConfiguration configuration)
        => string.Equals(
            configuration[DolibarrPermissionRefreshWorker.ModeConfigKey],
            "remote",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 创建一个 Dolibarr 域。remote 模式下把绑定在 DI 里的同一份权限快照装进 PDP；
    /// 其余情况（未注册快照 / 本地模式）构造与从前完全一致。
    /// </summary>
    private static IActionSet CreateDolibarrActionSet(IConfiguration configuration, IServiceProvider services)
    {
        var snapshot = services.GetService<DolibarrPermissionSnapshot>();
        var ttl = TimeSpan.FromSeconds(ReadInt(
            configuration[DolibarrPermissionRefreshWorker.TtlConfigKey], 60));
        return new DolibarrActionSet(ReadDolibarrOptions(configuration), null, snapshot, ttl);
    }

    /// <summary>
    /// Odoo 人事域连接参数。四件（站点 / 库名 / 账号 / 密码）缺任一项即 <see cref="OdooHrOptions.Unconfigured"/>：
    /// 动作 fail-closed 且<b>零 HTTP</b>，但 <c>Specs.ListAsync()</c> 照常返回三个能力键 ——
    /// 「模型看得见这家系统的能力」与「这家系统现在连得上」是两件事。
    /// <para>
    /// JSON-RPC 的每个请求都要带库名，所以 <c>Database</c> 与站点同属身份的一部分，不设默认值。
    /// 密码只走环境变量 <c>Actions__Odoo__Password</c> 或未跟踪的 <c>appsettings.Local.json</c>。
    /// </para>
    /// </summary>
    private static OdooHrOptions ReadOdooHrOptions(IConfiguration configuration)
    {
        var baseUrl = configuration["Actions:Odoo:BaseUrl"];
        var database = configuration["Actions:Odoo:Database"];
        var login = configuration["Actions:Odoo:Login"];
        var password = configuration["Actions:Odoo:Password"];
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(database)
            || string.IsNullOrWhiteSpace(login) || string.IsNullOrWhiteSpace(password))
            return OdooHrOptions.Unconfigured;

        return new OdooHrOptions(
            BaseUrl: baseUrl,
            Database: database,
            Login: login,
            Password: password,
            TimeoutSeconds: ReadInt(configuration["Actions:Odoo:TimeoutSeconds"], 20),
            // 写能力默认关闭：显式配 true 才开，且开了仍要人工审批。
            AllowWrites: ReadBool(configuration["Actions:Odoo:AllowWrites"]),
            MaxReadRetries: ReadInt(configuration["Actions:Odoo:MaxReadRetries"], 2));
    }

    /// <summary>
    /// 跨系统流程的业务参数。缺任何一项，那条流程不进目录——宁可目录里没有，
    /// 也不要注册一条注定建不出单的流程，让模型选到它再被对方拒。
    /// </summary>
    private static FlowSettings? ReadFlowSettings(IConfiguration configuration)
    {
        var name = configuration["Flows:HrProvision:DepartmentName"];
        if (string.IsNullOrWhiteSpace(name))
            return null;

        return new FlowSettings(
            DepartmentName: name,
            SupplierId: ReadInt(configuration["Flows:HrProvision:SupplierId"], 0),
            ProductId: ReadInt(configuration["Flows:HrProvision:ProductId"], 0));
    }

    private static int ReadInt(string? raw, int fallback)
        => int.TryParse(raw, out var value) && value > 0 ? value : fallback;

    private static bool ReadBool(string? raw)
        => bool.TryParse(raw, out var value) && value;
}
