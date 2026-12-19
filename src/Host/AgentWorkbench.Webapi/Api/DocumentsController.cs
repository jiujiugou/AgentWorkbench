// ── v1 遗留壳体 · 冻结 ────────────────────────────────────────
// 旧版「知识库」的文档摄取与切片。不计进度，前端仍在用。
// 这批代码会让只读它的人以为项目是知识库问答——它不是。
// ─────────────────────────────────────────────────────────────

using System.Diagnostics;
using AgentWorkbench.Documents;
using AgentWorkbench.Domain;
using AgentWorkbench.Knowledge.Abstractions;
using AgentWorkbench.Shared;
using AgentWorkbench.Shared.Options;
using AgentWorkbench.Persistence;
using AgentWorkbench.Webapi.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentWorkbench.Webapi.Api;

/// <summary>
/// 文档摄取与切片查看口：上传、列表、页/块查看、重解析、下载与删除。
/// </summary>
/// <remarks>
/// 这是 v1 冻结的知识库壳体，不计项目进度；写操作（上传/重解析/删除）限 owner、admin。
/// 删除的次序是硬约束：先清索引再删记录——反过来会留下「列表看不见、检索却命中」的幽灵，
/// 且没有入口再清一次。
/// </remarks>
[ApiController]
[Route("api/documents")]
public sealed class DocumentsController : ControllerBase
{
    /// <summary>文档记录仓储：元数据、页、块、向量计数与状态更新。</summary>
    private readonly IDocumentRepository _repository;

    /// <summary>摄取服务：把上传流切片、落库并投递解析队列；返回 Accepted 而非同步完成。</summary>
    private readonly DocumentIngestionService _ingestion;

    /// <summary>解析队列：重解析时把文档重新排入后台处理。</summary>
    private readonly IDocumentParseQueue _queue;

    /// <summary>知识引擎：删除文档时清 FTS 与向量索引。</summary>
    private readonly IKnowledgeEngine _knowledge;

    /// <summary>存储配置快照，这里只读 MaxFileBytes 做上传大小校验。</summary>
    private readonly StorageOptions _options;

    /// <summary>操作日志：拒收原因、开始/完成耗时与删除中止原因；不记文件内容。</summary>
    private readonly ILogger<DocumentsController> _logger;

    /// <summary>注入仓储、摄取服务、解析队列、知识引擎、配置与日志。</summary>
    /// <param name="repository">文档元数据与页/块读写入口。</param>
    /// <param name="ingestion">上传流的摄取服务。</param>
    /// <param name="queue">后台解析队列。</param>
    /// <param name="knowledge">用于删除时清索引的知识引擎。</param>
    /// <param name="options">IOptions 包装的存储配置，构造时取 Value 固定快照。</param>
    /// <param name="logger">日志出口。</param>
    public DocumentsController(
        IDocumentRepository repository,
        DocumentIngestionService ingestion,
        IDocumentParseQueue queue,
        IKnowledgeEngine knowledge,
        IOptions<StorageOptions> options,
        ILogger<DocumentsController> logger)
    {
        _repository = repository;
        _ingestion = ingestion;
        _queue = queue;
        _knowledge = knowledge;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// 上传文档并排入解析队列：四种拒收（无 file 字段 / 空文件 / 格式不支持 / 超限）各有稳定 code，
    /// 判序也是契约——先判有没有文件，再判内容，最后判大小。
    /// </summary>
    /// <param name="file">multipart 文件；PDF/TXT/MD/JSON，上限由 StorageOptions.MaxFileBytes 与 64MB 请求限制共同约束。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给摄取服务。</param>
    /// <returns>202 Accepted + 文档 DTO（此时通常仍是 Pending，解析异步进行）；拒收返回 400 + ApiError。</returns>
    [HttpPost]
    [RequestSizeLimit(64L * 1024 * 1024)]
    [Authorize(Roles = "owner,admin")]
    public async Task<IActionResult> Upload(IFormFile file, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        // 四种拒收必须能分辨：前端要按 code 给不同提示，靠 message 匹配字串会在改文案时断掉。
        // 顺序也是契约的一部分——先判「有没有文件」，再判内容，最后判大小：
        // 空文件同时满足「格式不支持」时，用户该看到的是「文件为空」。
        if (file is null)
        {
            _logger.LogWarning("Upload failed: no file field");
            return this.Result(new ApiError(400, DocumentErrorCodes.NoFile, "请求里没有 file 字段"));
        }
        if (file.Length == 0)
        {
            _logger.LogWarning("Upload failed: empty file - {FileName}", file.FileName);
            return this.Result(new ApiError(400, DocumentErrorCodes.FileEmpty, "文件为空"));
        }

        string[] supported = [".pdf", ".txt", ".md", ".json"];
        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (!supported.Contains(ext))
        {
            _logger.LogWarning("Upload failed: unsupported type - {FileName}", file.FileName);
            return this.Result(new ApiError(
                400, DocumentErrorCodes.FileTypeUnsupported,
                "仅支持 PDF / TXT / MD / JSON（P0 文本层，JSON 约定 content 或 text 字段为正文）"));
        }
        if (file.Length > _options.MaxFileBytes)
        {
            _logger.LogWarning("Upload failed: file too large - {FileName} {SizeBytes} bytes", file.FileName, file.Length);
            return this.Result(new ApiError(
                400, DocumentErrorCodes.FileTooLarge,
                $"文件超过 {_options.MaxFileBytes / 1024 / 1024} MB"));
        }

        _logger.LogInformation("Upload started: {FileName} {SizeBytes} bytes", file.FileName, file.Length);
        await using var stream = file.OpenReadStream();
        var document = await _ingestion.IngestAsync(stream, file.FileName, file.Length, cancellationToken);
        _logger.LogInformation("Upload accepted: {DocumentId} in {ElapsedMs}ms", document.Id, sw.ElapsedMilliseconds);
        return Accepted(ToDto(document));
    }

    /// <summary>列出全部文档，逐条附带块数与向量数；只读。</summary>
    /// <param name="cancellationToken">请求取消令牌，透传给仓储。</param>
    /// <returns>200，文档 DTO 数组（含 indexState 描述）。</returns>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var documents = await _repository.ListAsync();
        var result = new List<object>(documents.Count);
        foreach (var document in documents)
            result.Add(ToDto(
                document,
                await _repository.CountChunksAsync(document.Id),
                await _repository.CountVectorsAsync(document.Id)));
        _logger.LogDebug("List documents: {Count} in {ElapsedMs}ms", result.Count, sw.ElapsedMilliseconds);
        return Ok(result);
    }

    /// <summary>按 id 取单个文档，附块数与向量数。</summary>
    /// <param name="id">文档 Id。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给仓储。</param>
    /// <returns>200 文档 DTO；不存在 404。</returns>
    [HttpGet("{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var document = await _repository.GetAsync(id);
        if (document is null)
        {
            _logger.LogWarning("Get document not found: {DocumentId}", id);
            return NotFound();
        }
        _logger.LogDebug("Get document: {DocumentId} in {ElapsedMs}ms", id, sw.ElapsedMilliseconds);
        return Ok(ToDto(document, await _repository.CountChunksAsync(id), await _repository.CountVectorsAsync(id)));
    }

    /// <summary>查看文档的逐页文本：原始文本与清洗后文本并列，供核对切片质量。</summary>
    /// <param name="id">文档 Id。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给仓储。</param>
    /// <returns>200，页数组（pageNo、rawText、cleanedText）；没有页时为空数组。</returns>
    [HttpGet("{id}/pages")]
    public async Task<IActionResult> Pages(string id, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var pages = await _repository.GetPagesAsync(id);
        _logger.LogDebug("Get pages: {DocumentId} Count={Count} in {ElapsedMs}ms", id, pages.Count, sw.ElapsedMilliseconds);
        return Ok(pages.Select(p => new
        {
            pageNo = p.PageNo,
            rawText = p.RawText,
            cleanedText = p.CleanedText
        }));
    }

    /// <summary>查看文档切片：序号、页码范围、标题、正文与字符数。</summary>
    /// <param name="id">文档 Id。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给仓储。</param>
    /// <returns>200，块数组；没有块时为空数组。</returns>
    [HttpGet("{id}/chunks")]
    public async Task<IActionResult> Chunks(string id, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var chunks = await _repository.GetChunksAsync(id);
        _logger.LogDebug("Get chunks: {DocumentId} Count={Count} in {ElapsedMs}ms", id, chunks.Count, sw.ElapsedMilliseconds);
        return Ok(chunks.Select(c => new
        {
            seq = c.Seq,
            pageFrom = c.PageFrom,
            pageTo = c.PageTo,
            heading = c.Heading,
            content = c.Content,
            charCount = c.CharCount
        }));
    }

    /// <summary>把状态重置为 Pending 并重新入队；不在此处同步解析。</summary>
    /// <param name="id">文档 Id。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给队列。</param>
    /// <returns>202 Accepted + 新状态；文档不存在 404。仅 owner/admin。</returns>
    [HttpPost("{id}/reparse")]
    [Authorize(Roles = "owner,admin")]
    public async Task<IActionResult> Reparse(string id, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var document = await _repository.GetAsync(id);
        if (document is null)
        {
            _logger.LogWarning("Reparse document not found: {DocumentId}", id);
            return NotFound();
        }

        await _repository.UpdateStatusAsync(id, DocumentStatus.Pending, null, null, null);
        await _queue.EnqueueAsync(id, cancellationToken);
        _logger.LogInformation("Reparse enqueued: {DocumentId} in {ElapsedMs}ms", id, sw.ElapsedMilliseconds);
        return Accepted(new { id, status = DocumentStatus.Pending });
    }

    /// <summary>
    /// 删除文档：先清索引再删记录，索引没清干净就中止并返回残留计数，保留记录避免幽灵命中。
    /// 最后尝试删磁盘文件，失败只记警告——记录与索引已一致，残留文件只是磁盘垃圾。
    /// </summary>
    /// <param name="id">文档 Id。</param>
    /// <param name="cancellationToken">请求取消令牌，透传给索引清理。</param>
    /// <returns>204 删除成功；不存在 404；索引未清干净 409 + ftsRemaining/vectorsRemaining。仅 owner/admin。</returns>
    [HttpDelete("{id}")]
    [Authorize(Roles = "owner,admin")]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var document = await _repository.GetAsync(id);
        if (document is null)
        {
            _logger.LogWarning("Delete document not found: {DocumentId}", id);
            return NotFound();
        }

        // 先清索引，确认真的没有残留再删记录。
        // 反过来（先删记录）的风险更高：fts / 向量表都没有外键，删不掉时不会报错，
        // 只会留下"列表里看不见、检索却能命中"的幽灵，且用户没有任何入口再清一次。
        var removal = await _knowledge.RemoveDocumentAsync(id, cancellationToken);
        if (!removal.Cleaned)
        {
            _logger.LogError(
                "删除中止：{DocumentId} 索引未清干净 Fts={Fts} Vectors={Vectors} Code={Code} Message={Message}",
                id, removal.FtsRemaining, removal.VectorsRemaining, removal.Failure?.Code, removal.Failure?.Message);
            return this.Result(new ApiError(
                409, removal.Failure?.Code,
                "索引未能完全清理，已保留记录以免检索命中已删内容，请稍后重试。")
            {
                // 这两项属于已发布契约（验证方式.md:361、DocumentDeleteTests.cs:66,90），不能丢。
                Extra = new Dictionary<string, object?>
                {
                    ["ftsRemaining"] = removal.FtsRemaining,
                    ["vectorsRemaining"] = removal.VectorsRemaining,
                },
            });
        }

        await _repository.DeleteAsync(id);

        // 文件删不掉不影响一致性：记录与索引都已清空，残留文件只是磁盘垃圾。
        try
        {
            if (System.IO.File.Exists(document.StoredPath))
                System.IO.File.Delete(document.StoredPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "删除文件失败（记录与索引已清理）：{Path}", document.StoredPath);
        }

        _logger.LogInformation("Delete document: {DocumentId} in {ElapsedMs}ms", id, sw.ElapsedMilliseconds);
        return NoContent();
    }

    /// <summary>按 id 下载已存的 PDF 文件；只认磁盘上真实存在的路径。</summary>
    /// <param name="id">文档 Id。</param>
    /// <param name="cancellationToken">请求取消令牌，此处仅保留签名一致性。</param>
    /// <returns>200 文件流（application/pdf，文件名为原始名）；记录或文件不存在 404。</returns>
    /// <remarks>响应 Content-Type 固定为 application/pdf，即使上传的是 TXT/MD/JSON。</remarks>
    [HttpGet("{id}/file")]
    public async Task<IActionResult> Download(string id, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var document = await _repository.GetAsync(id);
        if (document is null || !System.IO.File.Exists(document.StoredPath))
        {
            _logger.LogWarning("Download not found: {DocumentId}", id);
            return NotFound();
        }
        _logger.LogDebug("Download: {DocumentId} in {ElapsedMs}ms", id, sw.ElapsedMilliseconds);
        return PhysicalFile(document.StoredPath, "application/pdf", document.FileName);
    }

    /// <summary>把文档实体统一裁成列表/详情用的 DTO；indexState 由状态 + 块数 + 向量数派生。</summary>
    /// <param name="document">文档实体。</param>
    /// <param name="chunkCount">块数；列表与详情才传，上传响应留空。</param>
    /// <param name="vectorCount">向量数；默认 0。</param>
    /// <returns>文档 DTO 匿名对象，含 apiKey 之外的全部展示字段。</returns>
    private static object ToDto(DocumentRecord document, int? chunkCount = null, int vectorCount = 0) => new
    {
        id = document.Id,
        fileName = document.FileName,
        status = document.Status,
        pageCount = document.PageCount,
        sizeBytes = document.SizeBytes,
        sha256 = document.Sha256,
        error = document.Error,
        createdAt = document.CreatedAt,
        parsedAt = document.ParsedAt,
        chunkCount,
        vectorCount,
        indexState = IndexStates.Describe(document.Status, chunkCount ?? 0, vectorCount)
    };
}
