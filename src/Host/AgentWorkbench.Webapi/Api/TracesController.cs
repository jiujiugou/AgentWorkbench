using System.Text;
using System.Text.Json;
using AgentWorkbench.Persistence;
using AgentWorkbench.Ports;
using AgentWorkbench.Webapi.Shared;
using AgentWorkbench.Webapi.Identity;
using Microsoft.AspNetCore.Mvc;

namespace AgentWorkbench.Webapi.Api;

/// <summary>
/// 「一次输入」的合并视图：run 轨迹 + 动作审计 + 动作现场，一份 JSON 取全。
///
/// <para>
/// 与 <c>/api/harness/runs/{id}</c>、<c>/api/actions/{requestId}/audit</c> 的关系是<b>入口不同、证据同源</b>：
/// 那两个口按 runId / requestId 取，前提是你已经知道号码；本口按
/// <c>(conversationId, clientMessageId)</c> 取，前提只是「我知道是哪句话」。
/// 排障时手里通常只有后者。
/// </para>
/// <para>
/// <b>归属先判、再取数</b>：会话不属于当前租户/用户时直接 404，与
/// <c>/api/conversations/{id}/messages</c> 同一约定——既不报错也不泄露存在性。
/// 关联键来自客户端，若先取数再判归属，等于让任何人拿着别人的会话 id 读别人的轨迹。
/// </para>
/// <para>
/// 只读：不启动 run、不执行动作、不写任何表。
/// </para>
/// </summary>
[ApiController]
[Route("api/traces")]
public sealed class TracesController : ControllerBase
{
    /// <summary>导出用的序列化口径：与 HTTP 响应同形（camelCase），但缩进——给人看的文件不是给机器解析的。</summary>
    private static readonly JsonSerializerOptions ExportJson =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly IConversationTraceReader _traces;
    private readonly IConversationRepository _conversations;

    public TracesController(IConversationTraceReader traces, IConversationRepository conversations)
    {
        _traces = traces;
        _conversations = conversations;
    }

    /// <summary>
    /// 按「会话 + 客户端消息」读这一次输入的全部痕迹。
    /// <c>?download=1</c> 时作为附件导出（缩进 JSON），便于贴进问题单或存档。
    /// </summary>
    /// <remarks>
    /// 查不到痕迹不是错误：会话存在但没有 run、也没有动作（比如模型直接拒答），
    /// 返回 <c>runs: []</c> / <c>actions: []</c> 的空视图。404 只表示「这个会话不是你的」。
    /// </remarks>
    [HttpGet("{conversationId}/{clientMessageId}")]
    public async Task<IActionResult> Get(
        string conversationId,
        string clientMessageId,
        [FromQuery] string? download,
        CancellationToken cancellationToken)
    {
        var (tenantId, userId) = User.Owner();
        if (await _conversations.GetAsync(conversationId, tenantId, userId) is null)
            return NotFound(new { code = "not_found" });

        var view = await _traces.ReadAsync(conversationId, clientMessageId, cancellationToken);

        if (download is "1" or "true")
        {
            var json = JsonSerializer.Serialize(view, ExportJson);
            return File(
                Encoding.UTF8.GetBytes(json),
                "application/json; charset=utf-8",
                FileName(conversationId, clientMessageId));
        }

        return Ok(view);
    }

    /// <summary>
    /// 文件名只用 ASCII 安全字符：两个 id 来自 URL 与客户端，直接拼进 <c>Content-Disposition</c>
    /// 会引入引号 / 分号 / 换行等响应头注入面。字符集之外一律替换成 <c>_</c>，长度截断防止超长头。
    /// </summary>
    private static string FileName(string conversationId, string clientMessageId)
        => $"trace-{Slug(conversationId)}-{Slug(clientMessageId)}.json";

    private static string Slug(string value)
    {
        var chars = value
            .Select(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' ? c : '_')
            .ToArray();
        var text = new string(chars);
        return text.Length <= 64 ? text : text[..64];
    }
}
