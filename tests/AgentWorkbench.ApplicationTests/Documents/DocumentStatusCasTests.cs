using AgentWorkbench.Domain;
using AgentWorkbench.Persistence;
using AgentWorkbench.Persistence.Migrations;
using AgentWorkbench.Shared;
using FluentMigrator.Runner;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentWorkbench.ApplicationTests.Documents;

/// <summary>
/// 文档状态的条件更新（CAS）：解析 Worker 与 HTTP 重解析/删除之间的竞态。
///
/// <para>
/// 判据：<b>在途 Worker 的终态不能覆盖用户的新意图</b>。具体两件事——
/// 用户重解析把状态改回 pending 后，旧 Worker 写 parsed 必须落空；
/// 用户删除文档后，Worker 写终态必须落空且不复活记录。
/// </para>
/// <para>
/// 负控实测（2026-12-08）：
/// ① 把 Where 里的 expectedStatus 条件删掉 → C1 红（旧 Worker 会覆盖 pending）。
///    C2 不会红——删除后 id 已不存在，无条件 UPDATE 一样影响 0 行。
/// ② 把落空分支的返回值改成 true → C1 与 C2 都红（Worker 会误记「已解析」）。
/// 两条均实跑后恢复。
/// </para>
/// </summary>
public sealed class DocumentStatusCasTests
{
    [Fact]
    public async Task C1_状态被改成pending后旧Worker的parsed写落空()
    {
        // 负控：Where 去掉 expectedStatus → 无条件写 parsed，本条红。
        var (repo, cleanup) = NewRepository();
        try
        {
            await Insert(repo, "doc-1", DocumentStatus.Parsing);

            // 用户点重解析：状态被改回 pending，新一次解析已排队。
            var reparse = await repo.UpdateStatusAsync(
                "doc-1", DocumentStatus.Pending, null, null, null,
                expectedStatus: DocumentStatus.Parsing);
            Assert.True(reparse);

            // 旧 Worker 这时才解析完，试图写 parsed。
            var stale = await repo.UpdateStatusAsync(
                "doc-1", DocumentStatus.Parsed, null, 3, "2026-12-08T10:00:00Z",
                expectedStatus: DocumentStatus.Parsing);

            Assert.False(stale);
            var doc = await repo.GetAsync("doc-1");
            Assert.NotNull(doc);
            Assert.Equal(DocumentStatus.Pending, doc.Status);
            Assert.Null(doc.ParsedAt); // 旧 Worker 的解析时间不能混进新这一轮
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task C2_删除后Worker写终态落空且不复活文档()
    {
        // 负控：落空分支改成 return true → 本条红（实测 2026-12-08）。
        // 本条守的是「写入结果必须如实上报」：Worker 靠这个返回值决定要不要记「已解析」。
        var (repo, cleanup) = NewRepository();
        try
        {
            await Insert(repo, "doc-2", DocumentStatus.Parsing);

            var deleted = await repo.DeleteAsync("doc-2");
            Assert.True(deleted);

            var written = await repo.UpdateStatusAsync(
                "doc-2", DocumentStatus.Parsed, null, 1, "2026-12-08T10:00:00Z",
                expectedStatus: DocumentStatus.Parsing);

            Assert.False(written);
            Assert.Null(await repo.GetAsync("doc-2"));
        }
        finally { cleanup(); }
    }

    [Fact]
    public async Task C3_状态符合期望时写入成功且null字段不动()
    {
        // 正向对照：防止「条件更新写成永远落空」也能让 C1/C2 绿。
        var (repo, cleanup) = NewRepository();
        try
        {
            await Insert(repo, "doc-3", DocumentStatus.Parsing, pageCount: 7, parsedAt: "old");

            var written = await repo.UpdateStatusAsync(
                "doc-3", DocumentStatus.Parsed, null, null, null, // 两个 null：字段不动
                expectedStatus: DocumentStatus.Parsing);

            Assert.True(written);
            var doc = await repo.GetAsync("doc-3");
            Assert.NotNull(doc);
            Assert.Equal(DocumentStatus.Parsed, doc.Status);
            Assert.Equal(7, doc.PageCount);
            Assert.Equal("old", doc.ParsedAt);
        }
        finally { cleanup(); }
    }

    private static async Task Insert(
        DocumentRepository repo, string id, string status, int pageCount = 0, string? parsedAt = null)
    {
        await repo.InsertAsync(new DocumentRecord
        {
            Id = id,
            FileName = id + ".txt",
            Sha256 = id,
            SizeBytes = 1,
            Status = status,
            CreatedAt = "2026-12-08T09:00:00.0000000+00:00",
            StoredPath = string.Empty,
            PageCount = pageCount,
            ParsedAt = parsedAt,
        });
    }

    private static (DocumentRepository, Action) NewRepository()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aw-doccas-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "doc.db");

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

        var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
            scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();

        var repo = new DocumentRepository(
            provider.GetRequiredService<IDbContextFactory<AppDbContext>>(),
            NullLogger<DocumentRepository>.Instance);

        return (repo, () =>
        {
            provider.Dispose();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { }
        });
    }
}
