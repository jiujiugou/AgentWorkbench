// ── v1 遗留壳体 · 冻结 ────────────────────────────────────────
// 旧版「知识库聊天」的会话读写。不计进度，前端仍在用。
// 项目的主体是 Core 的动作闸与动作域，不是这套会话 CRUD。
// ─────────────────────────────────────────────────────────────

using AgentWorkbench.Domain;
using AgentWorkbench.Persistence;
using AgentWorkbench.Webapi.Shared;
using AgentWorkbench.Webapi.Identity;
using Microsoft.AspNetCore.Mvc;

namespace AgentWorkbench.Webapi.Api;

/// <summary>新建会话请求体：只有标题，归属从 Claim 取。</summary>
/// <param name="Title">会话标题，可空；仓储按自己的默认值处理空标题。</param>
public sealed record CreateConversationRequest(string? Title);

/// <summary>会话 CRUD（通用聊天上下文持久化：列表 / 历史 / 新建 / 删除）。</summary>
/// <remarks>
/// 每个动作都带「当前租户 + 当前用户」：会话归属是隔离的最小单元。
/// 归属来自 cookie 里的 claim，不来自请求体——请求体里的 id 只表达「我想接着哪个会话」，
/// 是否真属于我由仓储判定（不属于就当作不存在，既不报错也不泄露存在性）。
/// </remarks>
[ApiController]
[Route("api/conversations")]
public sealed class ConversationsController : ControllerBase
{
    /// <summary>会话仓储：列表、建会话、按归属读历史、删会话都经它。</summary>
    private readonly IConversationRepository _repository;

    /// <summary>注入会话仓储；所有方法都从 ClaimsPrincipal 现取 (tenantId, userId)。</summary>
    /// <param name="repository">会话与消息的持久化读写入口。</param>
    public ConversationsController(IConversationRepository repository) => _repository = repository;

    /// <summary>列出当前租户+用户下的会话摘要（不含消息正文），按仓储顺序返回。</summary>
    /// <param name="cancellationToken">请求取消令牌，透传给仓储。</param>
    /// <returns>200，会话视图数组（id、title、createdAt、updatedAt）。</returns>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var (tenantId, userId) = User.Owner();
        return Ok((await _repository.ListAsync(tenantId, userId)).Select(ToView));
    }

    /// <summary>为当前身份新建会话；body 可为 null，此时按仓储默认标题创建。</summary>
    /// <param name="body">可选的请求体，Title 可空。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给仓储。</param>
    /// <returns>200，新建会话的视图。</returns>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateConversationRequest? body, CancellationToken cancellationToken)
    {
        var (tenantId, userId) = User.Owner();
        var conversation = await _repository.CreateAsync(tenantId, userId, body?.Title);
        return Ok(ToView(conversation));
    }

    /// <summary>按会话 id 读消息历史；先判归属再取消息，不属于当前身份返回 404。</summary>
    /// <param name="id">会话 Id，来自 URL；仓储负责判定归属。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给仓储。</param>
    /// <returns>200，消息数组（id、role、content、createdAt、runId）；会话不存在或不属于当前身份 404。</returns>
    /// <remarks>
    /// runId 必须返回：界面回看历史时靠它找回当时的执行过程（GET /api/harness/runs/{id}）。
    /// 只有 assistant 消息有值；历史数据为 null，界面按「没有过程」显示。
    /// </remarks>
    [HttpGet("{id}/messages")]
    public async Task<IActionResult> Messages(string id, CancellationToken cancellationToken)
    {
        var (tenantId, userId) = User.Owner();
        if (await _repository.GetAsync(id, tenantId, userId) is null)
            return NotFound();
        var messages = await _repository.GetMessagesAsync(id);
        // runId 必须返回：界面回看历史时靠它找回当时的执行过程（GET /api/harness/runs/{id}）。
        // 只有 assistant 消息有值；历史数据为 null，界面按「没有过程」显示。
        return Ok(messages.Select(m => new { m.Id, m.Role, m.Content, m.CreatedAt, m.RunId }));
    }

    /// <summary>删除当前身份名下的会话；删除失败（不存在或不属于自己）按不存在处理。</summary>
    /// <param name="id">会话 Id，来自 URL。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给仓储。</param>
    /// <returns>删除成功 204；不存在或不属于当前身份 404。</returns>
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        var (tenantId, userId) = User.Owner();
        return await _repository.DeleteAsync(id, tenantId, userId) ? NoContent() : NotFound();
    }

    /// <summary>把会话实体裁成列表/新建用的摘要视图，不输出归属等内部字段。</summary>
    /// <param name="c">会话实体。</param>
    /// <returns>含 id、title、createdAt、updatedAt 的匿名对象。</returns>
    private static object ToView(ConversationRecord c) => new { c.Id, c.Title, c.CreatedAt, c.UpdatedAt };
}
