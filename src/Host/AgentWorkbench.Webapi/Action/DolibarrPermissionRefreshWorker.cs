namespace AgentWorkbench.Webapi.Action;

using AgentWorkbench.Dolibarr;

/// <summary>
/// Dolibarr 权限快照的后台刷新任务：把「读对方权限位」从动作闸路径里移出来，
/// 使第 2 道闸只读内存快照、零外部调用。
///
/// <para>
/// 只有配置 <c>Actions:Dolibarr:Permissions:Mode=remote</c> 时才注册。
/// 启动先刷一次（不等第一个周期）；每轮按 TTL 的一半刷新，
/// 保证快照不会在两次刷新交界处出现「明明还有效却已过期」的空窗。
/// 单个主体读取失败立即清除其快照并记日志——下一次判定按无权限拒绝，不拿旧值兜底。
/// </para>
/// </summary>
public sealed class DolibarrPermissionRefreshWorker : BackgroundService
{
    /// <summary>权限判据来源：<c>local</c>（默认白名单）/ <c>remote</c>（读 Dolibarr 用户权限位）。</summary>
    public const string ModeConfigKey = "Actions:Dolibarr:Permissions:Mode";

    /// <summary>快照有效期（秒），默认 60。PDP 超过该时长未刷新即判快照不可用。</summary>
    public const string TtlConfigKey = "Actions:Dolibarr:Permissions:TtlSeconds";

    /// <summary>需要跟踪的应用主体（逗号分隔，如 <c>wang,zhao</c>）。为空时不做任何放行。</summary>
    public const string SubjectsConfigKey = "Actions:Dolibarr:Permissions:Subjects";

    /// <summary>可选的 主体→Dolibarr 登录名 覆盖，如 <c>Actions:Dolibarr:Permissions:LoginMap:wang=admin</c>。</summary>
    public const string LoginMapPrefix = "Actions:Dolibarr:Permissions:LoginMap:";

    private readonly DolibarrPermissionSnapshot _snapshot;
    private readonly DolibarrRightsReader _reader;
    private readonly IConfiguration _configuration;
    private readonly ILogger<DolibarrPermissionRefreshWorker> _logger;

    public DolibarrPermissionRefreshWorker(
        DolibarrPermissionSnapshot snapshot,
        DolibarrRightsReader reader,
        IConfiguration configuration,
        ILogger<DolibarrPermissionRefreshWorker> logger)
    {
        _snapshot = snapshot;
        _reader = reader;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var ttlSeconds = ReadPositiveInt(_configuration[TtlConfigKey], fallback: 60);
        var subjects = ParseSubjects(_configuration[SubjectsConfigKey]);
        if (subjects.Count == 0)
        {
            // 不是启动失败：进程照常起，但远程模式下没有任何主体会被放行（fail-closed）。
            _logger.LogWarning(
                "Dolibarr 权限为 remote 模式但未配置 {Key}；所有主体在第 2 道闸都会被拒绝",
                SubjectsConfigKey);
        }

        var refreshInterval = TimeSpan.FromSeconds(Math.Max(1, ttlSeconds / 2.0));
        await RefreshAsync(subjects, stoppingToken);

        using var timer = new PeriodicTimer(refreshInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                await RefreshAsync(subjects, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // 停机，正常退出。
        }
    }

    private async Task RefreshAsync(IReadOnlyList<string> subjects, CancellationToken ct)
    {
        foreach (var subject in subjects)
        {
            ct.ThrowIfCancellationRequested();
            var login = _configuration[LoginMapPrefix + subject];
            if (string.IsNullOrWhiteSpace(login))
                login = subject;

            DolibarrSubjectRights? rights;
            try
            {
                rights = await _reader.ReadAsync(login, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "读取 Dolibarr 权限异常：subject={Subject} login={Login}", subject, login);
                rights = null;
            }

            if (rights is null)
            {
                _snapshot.Clear(subject);
                _logger.LogWarning(
                    "读取 Dolibarr 权限失败：subject={Subject} login={Login}，该主体按无权限处理",
                    subject, login);
                continue;
            }

            _snapshot.Publish(subject, rights, DateTimeOffset.UtcNow);
        }
    }

    private static List<string> ParseSubjects(string? raw)
        => (raw ?? "")
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static int ReadPositiveInt(string? raw, int fallback)
        => int.TryParse(raw, out var value) && value > 0 ? value : fallback;
}
