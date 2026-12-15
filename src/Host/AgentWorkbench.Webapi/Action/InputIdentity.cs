using System.Text.Json;
using AgentWorkbench.Tools.Builtin;

namespace AgentWorkbench.Webapi.Action;

/// <summary>
/// Host 侧的输入身份守卫。<b>web 传输模型带来的必答题，只在本模块内解决，不进 Core。</b>
///
/// 背景：SignalR 是「调用」不是「事件」，超时重试会让同一次意图送达两次。
/// 底座的判重表只认 requestId，所以「哪两次算同一次输入」必须由发起方自报，
/// 且服务端必须在最前面拒绝没有自报的调用（fail-closed），不能自己现编一个号。
///
/// 关键约束：号必须在<b>重试之前</b>就存在。服务端收到请求才生成对重试无效——
/// 那只会给重发那次再编一个新号，判重表仍然认不出。
///
/// <b>范围</b>：动作闸按 requestId 收敛的是「同一动作请求重复送达」。整段对话 run 的输入级去重
/// 由 Host 在 Hub 入口做（P17）：键 =（认证主体, clientMessageId），首次占位返回 true，
/// 重复送达直接拒绝（<see cref="DuplicateCode"/>），回执写入失败也拒绝本次 run
/// （<see cref="ReceiptWriteFailedCode"/>，fail-closed，不降级放行）。
///
/// 边界：Core 里 <c>ActionRequestId.Derive</c> 的「缺省回退随机号」保留不动。
/// 本模块保证从 Hub 进入的请求号齐全，那条回退因此在产品路径上不可达。
/// 绕过 Host 直接调 Core（现存一处：Workflow 的 <c>AgentStepExecutor</c> 自己起 harness run）
/// 仍会触发回退，这是把解决方案留在 Host 的已知代价，见 <c>README.md</c>「输入身份契约」。
/// </summary>
public static class InputIdentity
{
    /// <summary>入口拒绝时返回给调用方的归类码：缺少输入标识。</summary>
    public const string MissingCode = "client_message_id_required";

    /// <summary>同一（认证主体, 输入号）已起过 run 时返回的归类码（P17）。</summary>
    public const string DuplicateCode = "client_message_id_duplicate";

    /// <summary>输入回执写入失败、本次 run 按 fail-closed 拒绝时返回的归类码（P17）。</summary>
    public const string ReceiptWriteFailedCode = "input_receipt_write_failed";

    /// <summary>入口判空规则；空白串也算缺。</summary>
    public static bool IsPresent(string? value) => !string.IsNullOrWhiteSpace(value);

    /// <summary>
    /// Host 侧算号入口：复用 Core 的派生规则，但先挡住「没有身份」这个输入。
    /// <paramref name="scope"/> 是隔离维度——产品路径用真实会话 id。
    /// </summary>
    public static string Derive(string scope, string clientMessageId, string actionKey, JsonElement arguments)
    {
        if (!IsPresent(clientMessageId))
            throw new ArgumentException(MissingCode, nameof(clientMessageId));

        return ActionRequestId.Derive(scope, clientMessageId, actionKey, arguments);
    }
}
