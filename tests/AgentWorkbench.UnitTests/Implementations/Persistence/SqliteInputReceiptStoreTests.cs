using AgentWorkbench.Persistence;
using AgentWorkbench.Persistence.ActionStore;
using AgentWorkbench.Ports;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentWorkbench.UnitTests.Implementations.Persistence;

/// <summary>
/// 输入级回执的 <b>真 SQLite</b> 判据（P17）。
/// 主键（subject, client_message_id）+ INSERT OR IGNORE 是并发唯一约束：
/// 同一（认证主体, 输入号）只能占位一次，且重启（新实例）后仍然记得。
/// </summary>
public sealed class SqliteInputReceiptStoreTests
{
    private sealed class FileConnections : IDbConnectionFactory
    {
        private readonly string _connectionString;

        public FileConnections(string path)
        {
            _connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Cache = SqliteCacheMode.Shared,
                DefaultTimeout = 30,
            }.ToString();
        }

        public SqliteConnection Create()
        {
            var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=30000; PRAGMA foreign_keys=ON;";
            command.ExecuteNonQuery();
            return connection;
        }
    }

    private static (IDbConnectionFactory Connections, Action Cleanup) NewDatabase()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aw-receipt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var connections = new FileConnections(Path.Combine(dir, "receipts.db"));
        return (connections, () =>
        {
            try { Directory.Delete(dir, recursive: true); }
            catch { /* 临时目录清理失败不影响结论 */ }
        });
    }

    /// <summary>
    /// 负控：把 INSERT OR IGNORE 改成无条件 INSERT（或删掉主键）→ 第二条抛错/占位两次，本条红；
    /// 把键里的 subject 去掉 → 不同主体同输入号互相挡住，第二条断言红。
    /// </summary>
    [Fact]
    public async Task P17_R1_同一主体同输入号只占位一次_换主体或输入号各自首次()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var store = new SqliteInputReceiptStore(connections);

            Assert.True(await store.TryAcceptAsync("tenant-a:u1", "msg-1", default));
            Assert.False(await store.TryAcceptAsync("tenant-a:u1", "msg-1", default));

            // 换主体同一编号：不是同一次输入，互不影响。
            Assert.True(await store.TryAcceptAsync("tenant-a:u2", "msg-1", default));
            // 同主体换编号：另一次输入。
            Assert.True(await store.TryAcceptAsync("tenant-a:u1", "msg-2", default));

            // 新实例（模拟重启）读同一库：已占位的仍被拒。
            var reopened = new SqliteInputReceiptStore(connections);
            Assert.False(await reopened.TryAcceptAsync("tenant-a:u1", "msg-1", default));
        }
        finally { cleanup(); }
    }

    /// <summary>并发占位：八个同时到达，只有一个能拿到 true（原子性由主键唯一约束保证）。</summary>
    [Fact]
    public async Task P17_R2_并发占位只有一个成功()
    {
        var (connections, cleanup) = NewDatabase();
        try
        {
            var store = new SqliteInputReceiptStore(connections);
            var results = await Task.WhenAll(
                Enumerable.Range(0, 8).Select(_ => store.TryAcceptAsync("tenant-a:u1", "msg-race", default).AsTask()));

            Assert.Equal(1, results.Count(accepted => accepted));
        }
        finally { cleanup(); }
    }
}
