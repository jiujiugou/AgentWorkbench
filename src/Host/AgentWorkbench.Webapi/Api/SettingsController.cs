using System.Diagnostics;
using System.Text.Json;
using AgentWorkbench.Domain;
using AgentWorkbench.Runtime.Model;
using AgentWorkbench.Shared.Options;
using AgentWorkbench.Persistence;
using AgentWorkbench.Webapi.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentWorkbench.Webapi.Api;

/// <summary>供应商新增/编辑请求（PUT 时 ApiKey 留空表示保持不变）。</summary>
/// <param name="Name">供应商显示名；空值在新增时兜底“未命名供应商”，更新时保留原名。</param>
/// <param name="BaseUrl">OpenAI 兼容 API 根地址；必填，更新时会 Trim 掉尾斜杠由下游处理。</param>
/// <param name="ApiKey">API 密钥；新增时为空串，更新时留空表示不覆盖原值。</param>
public sealed record ProviderUpsertRequest(string? Name, string? BaseUrl, string? ApiKey);

/// <summary>新增模型请求。</summary>
/// <param name="Model">模型标识（传给 API 的 model 参数），必填，Trim 后写入。</param>
/// <param name="DisplayName">界面显示名，可空。</param>
public sealed record ModelAddRequest(string? Model, string? DisplayName);

/// <summary>拉取模型列表请求（用于保存前用临时凭据探测）。</summary>
/// <param name="BaseUrl">探测用的 API 根地址，空值返回 400。</param>
/// <param name="ApiKey">探测用的临时密钥；非空时以 Bearer 头发送。</param>
public sealed record FetchModelsRequest(string? BaseUrl, string? ApiKey);

/// <summary>
/// 部署级配置：模型供应商、模型清单、当前生效供应商与 OpenAI 兼容 /models 探测。
/// </summary>
/// <remarks>
/// 类级限 <c>owner,admin</c>：这一页管的是<b>全部署共用</b>的模型供应商与 API 密钥。
/// 普通成员能读模型名没有意义，能改就是事故——一次误删供应商，全公司对话立刻不可用。
/// 这与 <c>MembersController</c> 同级：成员管理与部署配置是同一类权限。
/// </remarks>
[ApiController]
[Route("api/[controller]")]
[Authorize(Roles = "owner,admin")]
public sealed class SettingsController : ControllerBase
{
    /// <summary>供应商仓储：增删改查供应商与模型、激活/默认标记。</summary>
    private readonly IProviderRepository _providers;

    /// <summary>聊天客户端工厂：按当前配置解析出生效端点（含 BaseUrl/Model/ApiKey）。</summary>
    private readonly IChatClientFactory _chatFactory;

    /// <summary>供应商配置快照：这里只读 SystemPrompt，用于设置页预览。</summary>
    private readonly ProviderOptions _options;

    /// <summary>知识配置快照：这里只读 Embedding.Model，用于设置页预览。</summary>
    private readonly KnowledgeOptions _knowledge;

    /// <summary>HTTP 客户端工厂：探测 /models 时用，避免自行管理 HttpClient 生命周期。</summary>
    private readonly IHttpClientFactory _httpFactory;

    /// <summary>操作日志：记录增删改与探测结果，不记录完整密钥。</summary>
    private readonly ILogger<SettingsController> _logger;

    /// <summary>注入仓储、聊天客户端工厂、配置快照、HTTP 工厂与日志。</summary>
    /// <param name="providers">供应商与模型的持久化读写入口。</param>
    /// <param name="chatFactory">解析当前生效模型端点的工厂。</param>
    /// <param name="options">IOptions 包装的供应商配置，构造时取 Value。</param>
    /// <param name="knowledge">IOptions 包装的知识配置，构造时取 Value。</param>
    /// <param name="httpFactory">用于 /models 探测的 HttpClient 工厂。</param>
    /// <param name="logger">日志出口。</param>
    public SettingsController(
        IProviderRepository providers,
        IChatClientFactory chatFactory,
        IOptions<ProviderOptions> options,
        IOptions<KnowledgeOptions> knowledge,
        IHttpClientFactory httpFactory,
        ILogger<SettingsController> logger)
    {
        _providers = providers;
        _chatFactory = chatFactory;
        _options = options.Value;
        _knowledge = knowledge.Value;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    /// <summary>非敏感的当前模型配置预览（兼容旧设置页）。</summary>
    /// <remarks>只回“是否已配密钥”（apiKeyConfigured）而不回密钥本身；BaseUrl/Model 取生效端点。</remarks>
    /// <param name="cancellationToken">请求取消令牌，透传给端点解析。</param>
    /// <returns>200，含 baseUrl、model、embeddingModel、systemPrompt、apiKeyConfigured、configured、activeProviderId。</returns>
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var active = await _providers.GetActiveProviderAsync();
        var endpoint = await _chatFactory.ResolveAsync(null, cancellationToken);
        _logger.LogDebug("Get settings: {ElapsedMs}ms", sw.ElapsedMilliseconds);
        return Ok(new
        {
            baseUrl = endpoint?.BaseUrl,
            model = endpoint?.Model,
            embeddingModel = _knowledge.Embedding.Model,
            systemPrompt = _options.SystemPrompt,
            apiKeyConfigured = !string.IsNullOrWhiteSpace(endpoint?.ApiKey),
            configured = endpoint is not null,
            activeProviderId = active?.Id
        });
    }

    // ---------------- 供应商 ----------------

    /// <summary>列出所有供应商及其模型清单；密钥只回掩码。</summary>
    /// <param name="cancellationToken">请求取消令牌，透传给模型清单查询。</param>
    /// <returns>200，供应商 DTO 数组，每个含 models 列表。</returns>
    [HttpGet("providers")]
    public async Task<IActionResult> ListProviders(CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var providers = await _providers.ListProvidersAsync();
        var result = new List<object>(providers.Count);
        foreach (var provider in providers)
            result.Add(ToDto(provider, await _providers.ListModelsAsync(provider.Id)));
        _logger.LogDebug("List providers: {Count} in {ElapsedMs}ms", result.Count, sw.ElapsedMilliseconds);
        return Ok(result);
    }

    /// <summary>新建供应商；BaseUrl 必填，Name 留空兜底“未命名供应商”。</summary>
    /// <param name="body">供应商名、根地址与 API 密钥；密钥为空时存空串。</param>
    /// <returns>200 新建供应商 DTO（无模型）；BaseUrl 为空返回 400。</returns>
    [HttpPost("providers")]
    public async Task<IActionResult> CreateProvider([FromBody] ProviderUpsertRequest body)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(body.BaseUrl))
        {
            _logger.LogWarning("CreateProvider failed: BaseUrl empty");
            return this.Result(new ApiError(400, null, "BaseUrl 不能为空。"));
        }

        var name = string.IsNullOrWhiteSpace(body.Name) ? "未命名供应商" : body.Name!.Trim();
        var provider = await _providers.CreateProviderAsync(name, body.BaseUrl!.Trim(), body.ApiKey?.Trim() ?? "");
        _logger.LogInformation("CreateProvider: {Name} (id={Id}) in {ElapsedMs}ms", name, provider.Id, sw.ElapsedMilliseconds);
        return Ok(ToDto(provider, []));
    }

    /// <summary>编辑供应商；ApiKey 留空表示保留原密钥，不覆盖。</summary>
    /// <param name="id">供应商 Id，路由约束为 long。</param>
    /// <param name="body">新名称、新 BaseUrl 与可选密钥；BaseUrl 必填。</param>
    /// <returns>200 更新后的供应商 DTO；不存在 404；BaseUrl 为空 400。</returns>
    [HttpPut("providers/{id:long}")]
    public async Task<IActionResult> UpdateProvider(long id, [FromBody] ProviderUpsertRequest body)
    {
        var sw = Stopwatch.StartNew();
        var existing = await _providers.GetProviderAsync(id);
        if (existing is null)
        {
            _logger.LogWarning("UpdateProvider not found: {Id}", id);
            return NotFound();
        }

        if (string.IsNullOrWhiteSpace(body.BaseUrl))
        {
            _logger.LogWarning("UpdateProvider failed: BaseUrl empty");
            return this.Result(new ApiError(400, null, "BaseUrl 不能为空。"));
        }

        var name = string.IsNullOrWhiteSpace(body.Name) ? existing.Name : body.Name!.Trim();
        var apiKey = string.IsNullOrWhiteSpace(body.ApiKey) ? null : body.ApiKey!.Trim();
        await _providers.UpdateProviderAsync(id, name, body.BaseUrl!.Trim(), apiKey);

        var updated = await _providers.GetProviderAsync(id);
        _logger.LogInformation("UpdateProvider: {Id} in {ElapsedMs}ms", id, sw.ElapsedMilliseconds);
        return Ok(ToDto(updated!, await _providers.ListModelsAsync(id)));
    }

    /// <summary>删除供应商；仓储层决定有模型/为激活态时能否删。</summary>
    /// <param name="id">供应商 Id。</param>
    /// <returns>204 删除成功；不存在或不可删 404。</returns>
    [HttpDelete("providers/{id:long}")]
    public async Task<IActionResult> DeleteProvider(long id)
    {
        var sw = Stopwatch.StartNew();
        var deleted = await _providers.DeleteProviderAsync(id);
        _logger.LogInformation("DeleteProvider: {Id} Deleted={Deleted} in {ElapsedMs}ms", id, deleted, sw.ElapsedMilliseconds);
        return deleted ? NoContent() : NotFound();
    }

    /// <summary>把某供应商设为全部署生效的供应商。</summary>
    /// <param name="id">要激活的供应商 Id。</param>
    /// <returns>200 + activeProviderId；不存在 404。</returns>
    [HttpPost("providers/{id:long}/activate")]
    public async Task<IActionResult> ActivateProvider(long id)
    {
        var sw = Stopwatch.StartNew();
        var activated = await _providers.ActivateProviderAsync(id);
        _logger.LogInformation("ActivateProvider: {Id} Activated={Activated} in {ElapsedMs}ms", id, activated, sw.ElapsedMilliseconds);
        return activated ? Ok(new { activeProviderId = id }) : NotFound();
    }

    // ---------------- 模型 ----------------

    /// <summary>给指定供应商添加一个模型；供应商不存在或模型名为空时不添加。</summary>
    /// <param name="id">所属供应商 Id。</param>
    /// <param name="body">模型标识与可选显示名。</param>
    /// <returns>200 新模型 DTO；供应商不存在 404；模型名为空 400。</returns>
    [HttpPost("providers/{id:long}/models")]
    public async Task<IActionResult> AddModel(long id, [FromBody] ModelAddRequest body)
    {
        var sw = Stopwatch.StartNew();
        if (await _providers.GetProviderAsync(id) is null)
        {
            _logger.LogWarning("AddModel provider not found: {Id}", id);
            return NotFound();
        }
        if (string.IsNullOrWhiteSpace(body.Model))
        {
            _logger.LogWarning("AddModel failed: empty model name");
            return this.Result(new ApiError(400, null, "模型名不能为空。"));
        }

        var record = await _providers.AddModelAsync(id, body.Model!.Trim(), body.DisplayName?.Trim());
        _logger.LogInformation("AddModel: {Model} (id={Id}) for provider {ProviderId} in {ElapsedMs}ms", record.Model, record.Id, id, sw.ElapsedMilliseconds);
        return Ok(ToModelDto(record));
    }

    /// <summary>删除一个模型记录。</summary>
    /// <param name="id">模型记录 Id（不是供应商 Id）。</param>
    /// <returns>204 删除成功；不存在 404。</returns>
    [HttpDelete("models/{id:long}")]
    public async Task<IActionResult> DeleteModel(long id)
    {
        var sw = Stopwatch.StartNew();
        var deleted = await _providers.DeleteModelAsync(id);
        _logger.LogInformation("DeleteModel: {Id} Deleted={Deleted} in {ElapsedMs}ms", id, deleted, sw.ElapsedMilliseconds);
        return deleted ? NoContent() : NotFound();
    }

    /// <summary>把某模型设为该供应商的默认模型。</summary>
    /// <param name="providerId">供应商 Id。</param>
    /// <param name="modelId">要设为默认的模型记录 Id。</param>
    /// <returns>204 设置成功；供应商/模型不存在 404。</returns>
    [HttpPut("providers/{providerId:long}/models/{modelId:long}/default")]
    public async Task<IActionResult> SetDefaultModel(long providerId, long modelId)
    {
        var sw = Stopwatch.StartNew();
        var updated = await _providers.SetDefaultModelAsync(providerId, modelId);
        _logger.LogInformation("SetDefaultModel: provider={ProviderId} model={ModelId} Updated={Updated} in {ElapsedMs}ms", providerId, modelId, updated, sw.ElapsedMilliseconds);
        return updated ? NoContent() : NotFound();
    }

    // ---------------- 探测 ----------------

    /// <summary>用已保存供应商的凭据探测其 /models，用于配置页刷新可选模型。</summary>
    /// <param name="id">供应商 Id。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给 HTTP 请求。</param>
    /// <returns>200 + models 数组；供应商不存在 404；探测失败 400 + 错误文案。</returns>
    [HttpPost("providers/{id:long}/fetch-models")]
    public async Task<IActionResult> FetchModelsForProvider(long id, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var provider = await _providers.GetProviderAsync(id);
        if (provider is null)
        {
            _logger.LogWarning("FetchModelsForProvider not found: {Id}", id);
            return NotFound();
        }
        var result = await FetchModelsAsync(provider.BaseUrl, provider.ApiKey, cancellationToken);
        _logger.LogDebug("FetchModelsForProvider: {Id} in {ElapsedMs}ms", id, sw.ElapsedMilliseconds);
        return result;
    }

    /// <summary>用请求体里的临时凭据探测 /models，不落库。</summary>
    /// <param name="body">临时 BaseUrl 与 ApiKey；空值最终由 FetchModelsAsync 判 400。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给 HTTP 请求。</param>
    /// <returns>200 + models 数组；BaseUrl 为空或探测失败 400。</returns>
    [HttpPost("fetch-models")]
    public Task<IActionResult> FetchModels([FromBody] FetchModelsRequest body, CancellationToken cancellationToken)
        => FetchModelsAsync(body.BaseUrl ?? "", body.ApiKey ?? "", cancellationToken);

    /// <summary>连通性测试：返回成功与否、耗时和模型数；失败也回 200，靠 ok 字段区分。</summary>
    /// <param name="id">供应商 Id。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给 HTTP 请求。</param>
    /// <returns>200 + { ok, latencyMs, count } 或 { ok:false, latencyMs, error }；供应商不存在 404。</returns>
    [HttpPost("providers/{id:long}/test")]
    public async Task<IActionResult> TestProvider(long id, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var provider = await _providers.GetProviderAsync(id);
        if (provider is null)
        {
            _logger.LogWarning("TestProvider not found: {Id}", id);
            return NotFound();
        }

        try
        {
            var models = await QueryModelsAsync(provider.BaseUrl, provider.ApiKey, cancellationToken);
            sw.Stop();
            _logger.LogInformation("TestProvider: {Id} OK Latency={LatencyMs}ms Count={Count}", id, sw.ElapsedMilliseconds, models.Count);
            return Ok(new { ok = true, latencyMs = sw.ElapsedMilliseconds, count = models.Count });
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(ex, "TestProvider: {Id} Failed Latency={LatencyMs}ms Error={Error}", id, sw.ElapsedMilliseconds, ex.Message);
            return Ok(new { ok = false, latencyMs = sw.ElapsedMilliseconds, error = ex.Message });
        }
    }

    // ---------------- 辅助 ----------------

    /// <summary>探测 /models 的统一包装：把异常翻成 400 + 文案，不把异常原样抛给前端。</summary>
    /// <param name="baseUrl">API 根地址；空白直接 400。</param>
    /// <param name="apiKey">可选密钥，非空时以 Bearer 头发送。</param>
    /// <param name="cancellationToken">请求取消令牌。</param>
    /// <returns>200 + models 数组，或 400 + ApiError。</returns>
    private async Task<IActionResult> FetchModelsAsync(string baseUrl, string apiKey, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            return this.Result(new ApiError(400, null, "BaseUrl 不能为空。"));
        try
        {
            var models = await QueryModelsAsync(baseUrl, apiKey, cancellationToken);
            return Ok(new { models });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FetchModels failed: {BaseUrl}", baseUrl);
            return this.Result(new ApiError(400, null, $"拉取模型失败：{ex.Message}"));
        }
    }

    /// <summary>
    /// GET {baseUrl}/models，兼容两种常见响应：顶层数组或含 data 数组的对象；元素是字符串或带 id 的对象。
    /// 15 秒超时，结果去重并按忽略大小写排序。
    /// </summary>
    /// <param name="baseUrl">API 根地址，方法内 TrimEnd('/') 后拼 /models。</param>
    /// <param name="apiKey">非空时加 Bearer 授权头。</param>
    /// <param name="cancellationToken">请求取消令牌。</param>
    /// <returns>模型标识列表；非 2xx 抛 InvalidOperationException，由上层翻成 400。</returns>
    private async Task<List<string>> QueryModelsAsync(string baseUrl, string apiKey, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var url = baseUrl.TrimEnd('/') + "/models";
        var client = _httpFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(15);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

        using var response = await client.SendAsync(request, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"HTTP {(int)response.StatusCode}");

        var models = new List<string>();
        using var document = JsonDocument.Parse(payload);

        if (document.RootElement.ValueKind == JsonValueKind.Array)
        {
            CollectIdArray(document.RootElement, models);
        }
        else if (document.RootElement.ValueKind == JsonValueKind.Object
                 && document.RootElement.TryGetProperty("data", out var data)
                 && data.ValueKind == JsonValueKind.Array)
        {
            CollectIdArray(data, models);
        }

        _logger.LogDebug("QueryModels: {BaseUrl} Count={Count} ElapsedMs={ElapsedMs}", baseUrl, models.Count, sw.ElapsedMilliseconds);
        return models.Distinct().OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>从一个 JSON 数组里收集模型标识：接受字符串元素或带字符串 id 字段的对象。</summary>
    /// <param name="array">已确认为 Array 的 JsonElement。</param>
    /// <param name="models">收集结果的列表，原地追加。</param>
    private static void CollectIdArray(JsonElement array, List<string> models)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                models.Add(item.GetString()!);
            }
            else if (item.ValueKind == JsonValueKind.Object
                     && item.TryGetProperty("id", out var id)
                     && id.ValueKind == JsonValueKind.String)
            {
                models.Add(id.GetString()!);
            }
        }
    }

    /// <summary>把供应商实体与模型列表拼成配置页 DTO；密钥只回掩码与是否已配置。</summary>
    /// <param name="provider">供应商实体。</param>
    /// <param name="models">该供应商下的模型列表。</param>
    /// <returns>供应商 DTO 匿名对象。</returns>
    private static object ToDto(ProviderRecord provider, IReadOnlyList<ProviderModelRecord> models) => new
    {
        id = provider.Id,
        name = provider.Name,
        baseUrl = provider.BaseUrl,
        apiKeyMasked = Mask(provider.ApiKey),
        hasApiKey = !string.IsNullOrWhiteSpace(provider.ApiKey),
        isActive = provider.IsActive == 1,
        updatedAt = provider.UpdatedAt,
        models = models.Select(ToModelDto).ToList()
    };

    /// <summary>把模型记录裁成配置页 DTO；isDefault 由 0/1 标志转成 bool。</summary>
    /// <param name="model">模型记录实体。</param>
    /// <returns>模型 DTO 匿名对象。</returns>
    private static object ToModelDto(ProviderModelRecord model) => new
    {
        id = model.Id,
        providerId = model.ProviderId,
        model = model.Model,
        displayName = model.DisplayName,
        isDefault = model.IsDefault == 1
    };

    /// <summary>密钥掩码：只露后四位；空值回空串，不超过四位时全遮。</summary>
    /// <param name="apiKey">原始密钥，绝不直接回给前端。</param>
    /// <returns>掩码串。</returns>
    private static string Mask(string apiKey) =>
        string.IsNullOrWhiteSpace(apiKey) ? "" : apiKey.Length <= 4 ? "****" : "****" + apiKey[^4..];
}
