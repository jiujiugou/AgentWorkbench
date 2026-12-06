using System.Text;
using System.Text.Json;
using AgentWorkbench.Documents;
using AgentWorkbench.Domain;
using AgentWorkbench.Knowledge.Abstractions;
using AgentWorkbench.Knowledge.Abstractions.Embedding;
using AgentWorkbench.Persistence;
using AgentWorkbench.Shared.Options;
using AgentWorkbench.Webapi.Knowledge;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;
using AgentWorkbench.Webapi.Api;

namespace AgentWorkbench.UnitTests.Host.Api;

/// <summary>
/// <see cref="DocumentsController"/> 的单元测试：被测单元是上传的<b>四种拒收及其顺序</b>，
/// 以及删除失败时的 409 契约。仓储、队列、知识引擎全部是替身。
/// </summary>
/// <remarks>
/// 拒收顺序是对外契约的一部分：空文件同时也是「格式不支持」时，用户该看到「文件为空」。
/// 反过来的话，一个手滑拖进来的空文件会被解释成「格式不对」，两边都白跑。
/// </remarks>
public sealed class DocumentsControllerTests
{
    private const long MaxBytes = 1024;

    private sealed class FakeFormFile : IFormFile
    {
        public FakeFormFile(string fileName, long length)
        {
            FileName = fileName;
            Length = length;
        }

        public string ContentType => "application/octet-stream";
        public string ContentDisposition => $"form-data; name=\"file\"; filename=\"{FileName}\"";
        public IHeaderDictionary Headers { get; } = new HeaderDictionary();
        public string Name => "file";
        public string FileName { get; }
        public long Length { get; }
        public Stream OpenReadStream() => new MemoryStream(Encoding.UTF8.GetBytes("x"));
        public void CopyTo(Stream target) => OpenReadStream().CopyTo(target);
        public Task CopyToAsync(Stream target, CancellationToken cancellationToken = default)
            => OpenReadStream().CopyToAsync(target, cancellationToken);
    }

    private sealed record Rig(
        DocumentsController Controller,
        Mock<IDocumentRepository> Repository,
        Mock<IKnowledgeEngine> Knowledge);

    private static Rig Build()
    {
        var repository = new Mock<IDocumentRepository>();
        var queue = new Mock<IDocumentParseQueue>();
        var knowledge = new Mock<IKnowledgeEngine>();
        // 四种拒收都发生在调用接入服务之前，所以这里不需要真实例；
        // 传 null! 是有意的——一旦某条路径意外走到它，测试会以 NRE 立刻失败。
        var controller = new DocumentsController(
            repository.Object,
            ingestion: null!,
            queue.Object,
            knowledge.Object,
            Options.Create(new StorageOptions { MaxFileBytes = MaxBytes }),
            NullLogger<DocumentsController>.Instance)
            .InHttp();
        return new Rig(controller, repository, knowledge);
    }

    private static string Code(IActionResult result)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        var problem = Assert.IsType<ProblemDetails>(objectResult.Value);
        return (string)problem.Extensions["code"]!;
    }

    [Fact]
    public async Task 没有_file_字段_回_NO_FILE()
    {
        var rig = Build();

        var result = await rig.Controller.Upload(null!, CancellationToken.None);

        Assert.Equal(DocumentErrorCodes.NoFile, Code(result));
    }

    [Fact]
    public async Task 空文件回_FILE_EMPTY_而不是格式不支持()
    {
        var rig = Build();

        var result = await rig.Controller.Upload(new FakeFormFile("a.exe", 0), CancellationToken.None);

        // 顺序契约：先判空、再判格式。负控点：把长度判断挪到扩展名之后 → 本条变 FILE_TYPE_UNSUPPORTED。
        Assert.Equal(DocumentErrorCodes.FileEmpty, Code(result));
    }

    [Fact]
    public async Task 不支持的扩展名回_FILE_TYPE_UNSUPPORTED()
    {
        var rig = Build();

        var result = await rig.Controller.Upload(new FakeFormFile("a.exe", 10), CancellationToken.None);

        Assert.Equal(DocumentErrorCodes.FileTypeUnsupported, Code(result));
    }

    [Theory]
    [InlineData("a.pdf")]
    [InlineData("a.txt")]
    [InlineData("a.md")]
    [InlineData("a.json")]
    [InlineData("A.PDF")] // 大小写不敏感：Windows 上文件名常带大写扩展名
    public async Task 四种支持的格式都过格式关(string fileName)
    {
        // 过了格式关就会走到接入服务；本装置里它是 null，因此以 NRE 表明「已经放行到下一步」。
        // 这不是断言失败信号，是我们刻意用来证明「格式检查确实放过了它」的方式。
        var rig = Build();

        await Assert.ThrowsAnyAsync<Exception>(
            () => rig.Controller.Upload(new FakeFormFile(fileName, 10), CancellationToken.None));
    }

    [Fact]
    public async Task 超过上限回_FILE_TOO_LARGE()
    {
        var rig = Build();

        var result = await rig.Controller.Upload(new FakeFormFile("a.pdf", MaxBytes + 1), CancellationToken.None);

        Assert.Equal(DocumentErrorCodes.FileTooLarge, Code(result));
    }

    [Fact]
    public async Task 恰好等于上限是允许的()
    {
        // 边界不是「小于」而是「不超过」。负控点：把 > 改成 >= → 本条红。
        var rig = Build();

        await Assert.ThrowsAnyAsync<Exception>(
            () => rig.Controller.Upload(new FakeFormFile("a.pdf", MaxBytes), CancellationToken.None));
    }

    // ── 删除：索引清不干净时不许删记录 ──────────────────────────

    [Fact]
    public async Task 索引没清干净时回_409_并保留残留数()
    {
        // 负控点：把 Cleaned 判断删掉、直接 DeleteAsync → 本条红。
        // 那会留下「列表里看不见、检索却能命中」的幽灵，且用户没有入口再清一次。
        var rig = Build();
        rig.Repository.Setup(r => r.GetAsync("doc-1"))
            .ReturnsAsync(new DocumentRecord { Id = "doc-1", FileName = "a.pdf", StoredPath = "nope" });
        rig.Knowledge.Setup(k => k.RemoveDocumentAsync("doc-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoveResult(FtsRemaining: 2, VectorsRemaining: 1, Failure: null));

        var result = await rig.Controller.Delete("doc-1", CancellationToken.None);

        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(409, objectResult.StatusCode);

        var json = JsonSerializer.Serialize(objectResult.Value);
        Assert.Contains("\"ftsRemaining\":2", json);
        Assert.Contains("\"vectorsRemaining\":1", json);

        rig.Repository.Verify(r => r.DeleteAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task 索引清干净后才删记录()
    {
        var rig = Build();
        rig.Repository.Setup(r => r.GetAsync("doc-1"))
            .ReturnsAsync(new DocumentRecord { Id = "doc-1", FileName = "a.pdf", StoredPath = "nope" });
        rig.Knowledge.Setup(k => k.RemoveDocumentAsync("doc-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoveResult(0, 0, null));

        var result = await rig.Controller.Delete("doc-1", CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
        rig.Repository.Verify(r => r.DeleteAsync("doc-1"), Times.Once);
    }

    [Fact]
    public async Task 删除不存在的文档回_404_且不碰索引()
    {
        var rig = Build();
        rig.Repository.Setup(r => r.GetAsync(It.IsAny<string>())).ReturnsAsync((DocumentRecord?)null);

        var result = await rig.Controller.Delete("missing", CancellationToken.None);

        Assert.IsType<NotFoundResult>(result);
        rig.Knowledge.Verify(k => k.RemoveDocumentAsync(
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
