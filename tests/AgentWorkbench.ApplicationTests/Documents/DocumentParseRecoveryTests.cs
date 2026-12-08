using AgentWorkbench.Documents;
using AgentWorkbench.Documents.Parsing;
using AgentWorkbench.Domain;
using AgentWorkbench.Knowledge.Abstractions;
using AgentWorkbench.Persistence;
using AgentWorkbench.Shared.Options;
using AgentWorkbench.Persistence.Migrations;
using AgentWorkbench.Shared;
using FluentMigrator.Runner;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace AgentWorkbench.ApplicationTests.Documents;

/// <summary>
/// 文档解析的启动恢复：队列（内存）与状态（库）在重启后必须重新对齐。
///
/// <para>
/// 判据只有一条：<b>进程死在解析中途，重启后这篇文档不需要人点「重新解析」也能走到终态</b>。
/// 恢复本身只做「按状态读 id 再入队」，不判断内容——所以测试也分两层：
/// 装配层用假仓储验「谁被入队、顺序如何」，持久层用真迁移库验「pending 与 parsing 都被取到」。
/// </para>
/// <para>
/// 负控均已实跑：把 <c>ListUnfinishedAsync</c> 的 <c>parsing</c> 条件删掉 → R3 红；
/// 恢复里改成只入队一条 → R1 红；把 Worker 的恢复调用删掉 → 只能靠 R1/R2 之外的集成路径发现（已写在注释里）。
/// </para>
/// </summary>
public sealed class DocumentParseRecoveryTests
{
    private sealed class StubDocuments(IReadOnlyList<string> unfinished) : IDocumentRepository
    {
        public Task<IReadOnlyList<string>> ListUnfinishedAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(unfinished);

        public Task InsertAsync(DocumentRecord document) => throw new NotSupportedException();
        public Task<bool> UpdateStatusAsync(
            string id, string status, string? error, int? pageCount, string? parsedAt,
            string? expectedStatus = null)
            => throw new NotSupportedException();
        public Task<DocumentRecord?> GetAsync(string id) => throw new NotSupportedException();
        public Task<IReadOnlyList<DocumentRecord>> ListAsync() => throw new NotSupportedException();
        public Task<bool> DeleteAsync(string id) => throw new NotSupportedException();
        public Task ReplacePagesAsync(string documentId, IReadOnlyList<DocumentPageRecord> pages)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<DocumentPageRecord>> GetPagesAsync(string documentId)
            => throw new NotSupportedException();
        public Task ReplaceChunksAsync(string documentId, IReadOnlyList<ChunkRecord> chunks)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<ChunkRecord>> GetChunksAsync(string documentId)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<ChunkRecord>> GetChunksByIdsAsync(IReadOnlyList<long> ids)
            => throw new NotSupportedException();
        public Task<int> CountChunksAsync(string documentId) => throw new NotSupportedException();
        public Task<int> CountVectorsAsync(string documentId) => throw new NotSupportedException();
    }

    private sealed class RecordingQueue : IDocumentParseQueue
    {
        public List<string> Enqueued { get; } = [];

        public ValueTask EnqueueAsync(string documentId, CancellationToken cancellationToken = default)
        {
            Enqueued.Add(documentId);
            return ValueTask.CompletedTask;
        }

        public async IAsyncEnumerable<string> ReadAllAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    [Fact]
    public async Task R1_未完成的文档按顺序重新入队()
    {
        // 负控：RecoverAsync 只入队第一条 → Enqueued.Count 断言红。
        var queue = new RecordingQueue();
        var recovery = new DocumentParseRecovery(
            new StubDocuments(["doc-a", "doc-b", "doc-c"]), queue,
            NullLogger<DocumentParseRecovery>.Instance);

        var count = await recovery.RecoverAsync();

        Assert.Equal(3, count);
        Assert.Equal(["doc-a", "doc-b", "doc-c"], queue.Enqueued);
    }

    [Fact]
    public async Task R2_没有未完成文档时不入队也不报错()
    {
        var queue = new RecordingQueue();
        var recovery = new DocumentParseRecovery(
            new StubDocuments([]), queue, NullLogger<DocumentParseRecovery>.Instance);

        Assert.Equal(0, await recovery.RecoverAsync());
        Assert.Empty(queue.Enqueued);
    }

    /// <summary>
    /// R4：Worker 启动时确实调用了恢复——一个恢复服务写好却没接上，是这类机制最典型的失败方式，
    /// 而且它不会在编译期暴露（构造函数有参数 ≠ 有人调用它）。
    ///
    /// 负控：把 ExecuteAsync 开头那段 try/catch 删掉 → Verify 失败，本条红。
    /// </summary>
    [Fact]
    public async Task R4_Worker启动时调用恢复()
    {
        var recovery = new Mock<IDocumentParseRecovery>();
        recovery.Setup(r => r.RecoverAsync(It.IsAny<CancellationToken>())).ReturnsAsync(2);

        var environment = new Mock<IHostEnvironment>();
        environment.SetupGet(e => e.ContentRootPath).Returns(Path.GetTempPath());
        environment.SetupGet(e => e.EnvironmentName).Returns("Test");
        var options = Options.Create(new StorageOptions
        {
            DataDir = "data",
            UploadsDir = "data/uploads",
            DbPath = "data/test.db",
        });

        var worker = new DocumentParseWorker(
            new DocumentParseQueue(NullLogger<DocumentParseQueue>.Instance),
            recovery.Object,
            new Mock<IDocumentRepository>().Object,
            new Mock<IPdfTextExtractor>().Object,
            new Mock<ITextFileExtractor>().Object,
            new Mock<ITextCleaner>().Object,
            new Mock<IChunker>().Object,
            new Mock<IKnowledgeEngine>().Object,
            new StoragePaths(environment.Object, options),
            options,
            NullLogger<DocumentParseWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        recovery.Verify(r => r.RecoverAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task R3_真库里pending与parsing都被取到而终态不会被重跑()
    {
        // 负控：ListUnfinishedAsync 只取 pending → parsing 那篇取不到，本条红。
        // 只取 parsing 同理。终态（parsed / failed）绝不能进来——那会把已完成的工作重做一遍。
        var dir = Path.Combine(Path.GetTempPath(), "aw-docrec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "doc.db");
        try
        {
            var services = new ServiceCollection();
            services.AddFluentMigratorCore()
                .ConfigureRunner(runner => runner
                    .AddSQLite()
                    .WithGlobalConnectionString($"Data Source={dbPath}")
                    .ScanIn(typeof(M035_TraceCorrelation).Assembly)
                    .For.Migrations());
            services.AddDbContextFactory<AppDbContext>(options => options
                .UseSqlite($"Data Source={dbPath}")
                .UseSnakeCaseNamingConvention());

            using var provider = services.BuildServiceProvider();
            using (var scope = provider.CreateScope())
                scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();

            var contexts = provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using (var db = await contexts.CreateDbContextAsync())
            {
                foreach (var (id, status, created) in new[]
                         {
                             ("doc-parsing", DocumentStatus.Parsing, "2026-12-05T10:00:00.0000000+00:00"),
                             ("doc-pending", DocumentStatus.Pending, "2026-12-05T09:00:00.0000000+00:00"),
                             ("doc-parsed", DocumentStatus.Parsed, "2026-12-05T08:00:00.0000000+00:00"),
                             ("doc-failed", DocumentStatus.Failed, "2026-12-05T07:00:00.0000000+00:00"),
                         })
                {
                    db.Documents.Add(new DocumentRecord
                    {
                        Id = id,
                        FileName = id + ".txt",
                        Sha256 = id,
                        SizeBytes = 1,
                        Status = status,
                        CreatedAt = created,
                        StoredPath = string.Empty,
                    });
                }

                await db.SaveChangesAsync();
            }

            var repository = new DocumentRepository(contexts, NullLogger<DocumentRepository>.Instance);
            var ids = await repository.ListUnfinishedAsync();

            // 按创建时间升序：先排队的先恢复，不因为状态不同而插队。
            Assert.Equal(["doc-pending", "doc-parsing"], ids);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
