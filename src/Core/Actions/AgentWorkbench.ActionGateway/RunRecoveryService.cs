namespace AgentWorkbench.ActionGateway;

using AgentWorkbench.Ports;

/// <summary>
/// 一次扫尾的归宿统计。每个字段对应一种「执行中记录最终去哪了」，
/// 供宿主日志和测试断言——数字对不上就说明有分支没被覆盖。
/// </summary>
/// <param name="Scanned">超过阈值、被真正处理的记录数（未超阈值的不计）。</param>
/// <param name="AlreadyCompleted">已有终态、只差清记录的（执行成功但没来得及收尾）。</param>
/// <param name="Verified">查证确认成功、补成 verified 的。</param>
/// <param name="Unverified">查了但没有结论、标成 unknown 的。</param>
/// <param name="Undecodable">记录里的请求快照坏了，不能猜参数，直接标 unknown 的。</param>
/// <param name="Unresolvable">动作域已下线，不能猜一个域去查，直接标 unknown 的。</param>
/// <param name="RetryLater">查证本身失败（网络/对方不可达），保留记录等下次的。</param>
/// <param name="AuditFailures">收口时轨迹写入失败次数。失败不阻塞收口，但必须被看见。</param>
public sealed record RunRecoveryReport(
    int Scanned,
    int AlreadyCompleted,
    int Verified,
    int Unverified,
    int Undecodable,
    int Unresolvable,
    int RetryLater,
    int AuditFailures);

/// <summary>
/// 执行中记录的扫尾：进程崩在「动作已发出、终态未落」之间时，把这一单查证收口。
///
/// <para>
/// 为什么需要它：<c>ActionRunService</c> 在执行前写 <see cref="ActionRunStates.Executing"/> 记录，
/// 正常路径执行完会清掉。进程如果死在这中间，库里就留下一条「可能已经发出去了」的记录。
/// 没有这个服务，「超时只查证不重放」的规则就只是规则——没有任何东西去执行它。
/// </para>
///
/// <para>
/// <b>只查证，绝不重放。</b> 恢复时只调用动作域的 <see cref="IActionSet.QuerySpec"/>，
/// 写动作的执行体一次都不会被调用。这是本类唯一不能破的约束：
/// 崩溃后最危险的错误不是「没查」，是「以为没做，又做了一遍」。
/// </para>
///
/// <para>
/// 并发安全靠存储的「取出即删」：两个实例同时扫到同一条，<c>ResumeAsync</c> 只有一个拿到，
/// 另一个读不到行。所以多实例同时扫不会重复收口——但这也意味着本服务本身不解决多实例部署，
/// 只是不因多扫一遍而做错事。
/// </para>
/// </summary>
public sealed class RunRecoveryService
{
    private readonly IActionRunStore _store;
    private readonly ActionRunService _runs;
    private readonly ITraceSink _trace;
    private readonly TimeProvider _time;

    public RunRecoveryService(
        IActionRunStore store,
        ActionRunService runs,
        ITraceSink trace,
        TimeProvider time)
    {
        _store = store;
        _runs = runs;
        _trace = trace;
        _time = time;
    }

    /// <summary>
    /// 扫描所有超过 <paramref name="staleAfter"/> 的执行中记录并逐条收口。
    /// 未超阈值的一条不动：它可能真的还在执行，抢跑会把「正在做」误判成「做了一半」。
    /// </summary>
    public async ValueTask<RunRecoveryReport> RecoverStaleAsync(TimeSpan staleAfter, CancellationToken ct)
    {
        var checkpoints = await _store.ListCheckpointsAsync(ActionRunStates.Executing, ct);
        var now = _time.GetUtcNow();

        var scanned = 0;
        var alreadyCompleted = 0;
        var verified = 0;
        var unverified = 0;
        var undecodable = 0;
        var unresolvable = 0;
        var retryLater = 0;
        var auditFailures = 0;

        foreach (var checkpoint in checkpoints)
        {
            ct.ThrowIfCancellationRequested();

            if (now - checkpoint.At < staleAfter)
                continue;

            scanned++;

            // 1. 终态已经落库：执行成功，只是没来得及清记录。直接清，不查证。
            //    这一支同时兜住「写结果成功、清记录失败」——那是事务边界之外唯一剩下的窗口。
            var existing = await _store.LoadResultAsync(checkpoint.RequestId, ct);
            if (existing is not null)
            {
                await _store.ResumeAsync(checkpoint.RequestId, ct);
                alreadyCompleted++;
                continue;
            }

            // 2. 请求快照坏了：不能猜参数，只能交给人工。猜参数去查，等于用编造的单号问对方。
            //    注意这里落的是托管而不是「未知」：副作用可能已经发生，而「未知」以前是个
            //    被清掉记录的终点——人再也看不到它，也就没人能收场。
            var request = PendingRequestCodec.TryDecode(checkpoint.ProgressBlob);
            if (request is null)
            {
                await SaveUndeterminedAsync(
                    checkpoint.RequestId, "checkpoint_unreadable", checkpoint.ProgressBlob, ct);
                undecodable++;
                continue;
            }

            // 3. 只查证，不重放。写动作的执行体在这里一次都不会被调用。
            //    走 ActionRunService.VerifyOnlyAsync 而不是自己拿执行体，是为了守住
            //    「执行体只有动作闸一个出口」——架构门禁也在守同一条。
            ActionResult probe;
            try
            {
                probe = await _runs.VerifyOnlyAsync(request, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // 查证本身没成（网络断了、对方不可达）：不能据此断言「对方没做」。
                // 保留记录，下一轮再查——宁可多查几次，不可把未知当没发生。
                retryLater++;
                continue;
            }

            // 域已下线（配置改了）：VerifyOnlyAsync 回 unknown_action，不能猜一个默认域去查。
            if (probe.Status == ActionStatuses.Rejected
                && string.Equals(probe.Code, ActionRejectionCodes.UnknownAction, StringComparison.Ordinal))
            {
                if (!await WriteAsync(
                        request, "recovery", "unresolvable", ActionRejectionCodes.UnknownAction, null, ct))
                    auditFailures++;

                await SaveUndeterminedAsync(
                    request.RequestId, "action_set_missing", PendingRequestCodec.Encode(request), ct);
                unresolvable++;
                continue;
            }

            // 查证同样是三态，不是两态：查到算成，对方明确说没有算没成，其余一律交人。
            // 以前这里把后两种都写成「未知」并清掉记录——「明确说没有」被记成了不知道，
            // 而「不知道」又是个没人看得见的终点，两个错叠在一起。
            var recovered = probe.Status switch
            {
                ActionStatuses.Succeeded => new ActionResult(
                    request.RequestId,
                    ActionStatuses.Succeeded,
                    ActionSuccessCodes.VerifiedByQuery,
                    probe.ExternalId,
                    null,
                    probe.Data),

                ActionStatuses.Failed => ActionResults.Fail(request.RequestId, ActionRejectionCodes.Timeout),

                _ => ActionResults.Escrow(request.RequestId, ActionRejectionCodes.VerificationUnavailable),
            };

            if (!await WriteAsync(request, "recovery", recovered.Status, recovered.Code, recovered.ExternalId, ct))
                auditFailures++;

            await _store.SaveResultAsync(recovered, ct);

            // 托管留在待处置队列里，其余清记录。与动作闸执行段同一条规矩：
            // 托管不是结论，是等人收场；把记录清掉就等于让它从人眼前消失。
            if (string.Equals(recovered.Status, ActionStatuses.Escrowed, StringComparison.Ordinal))
                await _store.SuspendAsync(
                    request.RequestId,
                    ActionStatuses.Escrowed,
                    PendingRequestCodec.Encode(request),
                    ct);
            else
                await _store.ResumeAsync(request.RequestId, ct);

            if (recovered.Status == ActionStatuses.Succeeded)
                verified++;
            else
                unverified++;
        }

        return new RunRecoveryReport(
            scanned, alreadyCompleted, verified, unverified, undecodable, unresolvable, retryLater, auditFailures);
    }

    /// <summary>
    /// 查不下去时落托管：副作用可能已经发生，而系统问不出结论，只能交人。
    ///
    /// <paramref name="progressBlob"/> 用已有快照（坏了也照样存）：列表要靠它显示这是哪件事。
    /// 存不下时宁可显示得难看，也不能让一条已经碰过对方系统的单子从队列里消失。
    /// </summary>
    private async ValueTask SaveUndeterminedAsync(
        string requestId, string reason, string progressBlob, CancellationToken ct)
    {
        var escrowed = ActionResults.Escrow(requestId, ActionRejectionCodes.VerificationUnavailable);
        await _store.SaveResultAsync(escrowed with { ErrorCode = reason }, ct);
        await _store.SuspendAsync(requestId, ActionStatuses.Escrowed, progressBlob, ct);
    }

    private async ValueTask<bool> WriteAsync(
        ActionRequest request,
        string stage,
        string outcome,
        string? result,
        string? externalId,
        CancellationToken ct)
    {
        var specVersion = await _runs.FindSpecVersionAsync(request.ActionKey, ct);
        var written = await _trace.WriteAsync(
            TraceEvents.Create(request, stage, outcome, result, null, externalId, specVersion), ct);
        return written.Written;
    }
}
