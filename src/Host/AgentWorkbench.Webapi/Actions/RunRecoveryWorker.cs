namespace AgentWorkbench.Webapi.Actions;

using AgentWorkbench.ActionGateway;

/// <summary>
/// 执行中记录的定时扫尾：让「崩溃后查证」从一条规则变成会发生的动作。
///
/// <para>
/// 为什么必须有它：<c>ActionRunService</c> 在执行前写 executing 记录，进程崩在那之后，
/// 库里就留着一条「可能已经发出去了」的单。没有定时触发者，那条规则永远只是文档里的一句话。
/// </para>
///
/// <para>
/// 启动时先扫一次：重启本身就可能带着上一轮崩溃留下的记录，等第一个间隔是白等。
/// <c>StaleAfterSeconds</c> 负责挡住「真的还在执行」的记录，不会抢跑。
/// </para>
/// </summary>
public sealed class RunRecoveryWorker : BackgroundService
{
    /// <summary>扫描间隔（秒）。默认 60。</summary>
    public const string IntervalConfigKey = "Actions:Recovery:IntervalSeconds";

    /// <summary>执行中记录超过多久算「可能已崩」（秒）。默认 300（5 分钟）。</summary>
    public const string StaleAfterConfigKey = "Actions:Recovery:StaleAfterSeconds";

    private readonly RunRecoveryService _recovery;
    private readonly IConfiguration _configuration;
    private readonly ILogger<RunRecoveryWorker> _logger;

    public RunRecoveryWorker(
        RunRecoveryService recovery,
        IConfiguration configuration,
        ILogger<RunRecoveryWorker> logger)
    {
        _recovery = recovery;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(
            ReadPositiveInt(_configuration[IntervalConfigKey], fallback: 60));
        var staleAfter = TimeSpan.FromSeconds(
            ReadPositiveInt(_configuration[StaleAfterConfigKey], fallback: 300));

        // 启动即扫一次：重启往往就是上一轮崩溃的后果。
        await SweepAsync(staleAfter, stoppingToken);

        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                await SweepAsync(staleAfter, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // 停机，正常退出。
        }
    }

    private async Task SweepAsync(TimeSpan staleAfter, CancellationToken stoppingToken)
    {
        try
        {
            var report = await _recovery.RecoverStaleAsync(staleAfter, stoppingToken);
            if (report.Scanned == 0)
                return;

            _logger.LogWarning(
                "执行中记录扫尾：扫描 {Scanned}，补终态 {Verified}，标未知 {Unverified}，" +
                "快照坏 {Undecodable}，域缺失 {Unresolvable}，待重试 {RetryLater}，审计失败 {AuditFailures}",
                report.Scanned, report.Verified, report.Unverified,
                report.Undecodable, report.Unresolvable, report.RetryLater, report.AuditFailures);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 单轮失败不能打死整个后台服务：下一轮还要继续扫。
            // 但必须留下痕迹——否则「扫尾服务悄悄死了」会成为新的无人区。
            _logger.LogError(ex, "执行中记录扫尾失败，下一轮重试");
        }
    }

    private static int ReadPositiveInt(string? raw, int fallback)
        => int.TryParse(raw, out var value) && value > 0 ? value : fallback;
}
