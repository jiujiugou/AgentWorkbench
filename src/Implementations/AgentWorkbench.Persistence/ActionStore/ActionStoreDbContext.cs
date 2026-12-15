using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentWorkbench.Persistence.ActionStore;

/// <summary>
/// 动作存储的 EF Core 上下文：<b>只映射 6 张动作表，不建表、不迁移</b>。
///
/// <para>
/// 为什么不并进 <see cref="AppDbContext"/>：那一个挂 Identity 与对话/文档/供应商，
/// 动作存储是另一件事。分开之后，动作侧的映射改动碰不到登录与对话，
/// 两套模型的缓存也各自独立。
/// </para>
/// <para>
/// <b>schema 真相仍在 FluentMigrator</b>（DDL 单源是 <see cref="ActionStoreSchema"/>，M030 回放它；M036 把旧表的流程键重建成链实例键）。
/// 这里只声明「哪张表、哪几列、主键是谁」，列名由 snake_case 约定推导。
/// </para>
/// </summary>
public sealed class ActionStoreDbContext(DbContextOptions<ActionStoreDbContext> options) : DbContext(options)
{
    public DbSet<ActionCheckpointRow> Checkpoints => Set<ActionCheckpointRow>();
    public DbSet<ActionRunResultRow> Results => Set<ActionRunResultRow>();
    public DbSet<ActionIdempotencyRow> Idempotency => Set<ActionIdempotencyRow>();
    public DbSet<ActionTraceRow> Traces => Set<ActionTraceRow>();
    public DbSet<ActionFlowRow> Flows => Set<ActionFlowRow>();
    public DbSet<ActionFlowStepRow> FlowSteps => Set<ActionFlowStepRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<ActionCheckpointRow>(e =>
        {
            e.ToTable("action_checkpoints");
            e.HasKey(x => x.RequestId);
        });

        modelBuilder.Entity<ActionRunResultRow>(e =>
        {
            e.ToTable("action_results");
            e.HasKey(x => x.RequestId);
        });

        modelBuilder.Entity<ActionIdempotencyRow>(e =>
        {
            e.ToTable("action_idempotency");
            e.HasKey(x => x.RequestId);
        });

        modelBuilder.Entity<ActionTraceRow>(e =>
        {
            e.ToTable("action_trace");
            e.HasKey(x => x.Seq);
            // SQLite 的 INTEGER PRIMARY KEY AUTOINCREMENT：由库给值，不由调用方给。
            e.Property(x => x.Seq).ValueGeneratedOnAdd();
        });

        modelBuilder.Entity<ActionFlowRow>(e =>
        {
            e.ToTable("action_flows");
            e.HasKey(x => x.ChainId);
        });

        modelBuilder.Entity<ActionFlowStepRow>(e =>
        {
            e.ToTable("action_flow_steps");
            e.HasKey(x => new { x.ChainId, x.StepIndex });
        });
    }
}

/// <summary>
/// 从既有的 <see cref="IDbConnectionFactory"/> 派生上下文工厂。
///
/// <para>
/// 这样做而不是注入 <c>AddDbContextFactory</c> 的那一份，是为了让「上下文连的库」
/// 与「存储连的库」<b>必然同一个</b>：测试给的是临时库，上下文跟着走；
/// 生产给的是 StoragePaths 那个文件，上下文也跟。两个真值来源是这类代码最容易漂的地方。
/// </para>
/// <para>
/// 连接串沿用传入的那一份（含 DefaultTimeout），并显式兜底 <c>DefaultTimeout</c>——
/// SQLite 的等待语义挂在命令超时上，缺了它并发写会直接 SQLITE_BUSY，
/// 而动作存储的「并发八次只领取一次」正靠这个等待。
/// </para>
/// </summary>
public sealed class ActionStoreDbContextFactory : IDbContextFactory<ActionStoreDbContext>
{
    private static readonly ActionStoreDbContextOptionsCache Cache = new();

    private readonly DbContextOptions<ActionStoreDbContext> _options;

    public ActionStoreDbContextFactory(IDbConnectionFactory connections)
    {
        string connectionString;
        using (var probe = connections.Create())
            connectionString = probe.ConnectionString;

        _options = Cache.GetOrAdd(connectionString);
    }

    public ActionStoreDbContext CreateDbContext() => new(_options);
}

/// <summary>
/// 每个连接串只建一次模型：EF 的模型构建（含约定扫描）很贵，
/// 而这里的连接串在进程内是固定的（一个库一个工厂）。
/// </summary>
internal sealed class ActionStoreDbContextOptionsCache
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DbContextOptions<ActionStoreDbContext>> _byConnection =
        new(StringComparer.Ordinal);

    public DbContextOptions<ActionStoreDbContext> GetOrAdd(string connectionString)
        => _byConnection.GetOrAdd(connectionString, Build);

    private static DbContextOptions<ActionStoreDbContext> Build(string connectionString)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (builder.DefaultTimeout <= 0)
            builder.DefaultTimeout = 30;

        return new DbContextOptionsBuilder<ActionStoreDbContext>()
            .UseSqlite(builder.ToString())
            .UseSnakeCaseNamingConvention()
            .Options;
    }
}
