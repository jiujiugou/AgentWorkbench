namespace AgentWorkbench.Ports;

/// <summary>
/// 输入级回执（P17）：一次用户输入只允许起一次 run。
/// <para>
/// 键是（认证主体, clientMessageId）——会话号此刻尚未确定，不能进键；
/// 动作闸的 <c>action_idempotency</c> 只护单条动作请求，护不住整段 run
/// （会话消息落库、模型调用、工具环）。两者层级不同，不能互相替代。
/// </para>
/// <para>
/// 写入失败不得降级：调用方必须拒绝本次 run（fail-closed）。吞掉异常继续跑，
/// 等于同一输入再次送达时又找不到回执，去重形同虚设。
/// </para>
/// </summary>
public interface IInputReceiptStore
{
    /// <summary>
    /// 首次占位返回 true；同一（主体, 输入号）重复送达返回 false（不覆盖、不执行）。
    /// 存储异常直接抛出，由入口按 fail-closed 拒绝本次 run。
    /// </summary>
    ValueTask<bool> TryAcceptAsync(string subject, string clientMessageId, CancellationToken ct);
}
