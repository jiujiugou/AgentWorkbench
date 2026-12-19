using System.Text.Json;
using AgentWorkbench.Dolibarr;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.UnitTests.Domains.Dolibarr;

/// <summary>
/// Dolibarr 权限快照模式（remote）的判据：
/// 快照里有且未过期的权限位才放行；缺失、过期、刷新失败、主体停用一律拒绝；
/// 第 2 道闸只读内存快照，不发起任何外部调用。
/// </summary>
public sealed class DolibarrPermissionSnapshotTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task 按快照里的权限位判定_有权限放行无权限拒绝()
    {
        var clock = new FakeClock();
        var snapshot = new DolibarrPermissionSnapshot();
        snapshot.Publish("wang", Rights("wang", flags: ["produit.lire"]), clock.GetUtcNow());
        var pdp = new DolibarrPermissionPdp(snapshot, Ttl, clock);

        var read = await pdp.QueryAsync(Query("wang", DolibarrActionSpecs.ProductQueryKey), default);
        var write = await pdp.QueryAsync(Query("wang", DolibarrActionSpecs.OrderCreateKey), default);

        Assert.True(read.Allow);
        Assert.Contains("produit.lire", read.Reason);
        Assert.False(write.Allow);
        Assert.Contains("fournisseur.commande.creer", write.Reason);
    }

    [Fact]
    public async Task 管理员按管理员放行_停用主体一律拒绝()
    {
        var clock = new FakeClock();
        var snapshot = new DolibarrPermissionSnapshot();
        snapshot.Publish("admin", Rights("admin", isAdmin: true), clock.GetUtcNow());
        snapshot.Publish("zhao", Rights("zhao", isActive: false, isAdmin: true), clock.GetUtcNow());
        var pdp = new DolibarrPermissionPdp(snapshot, Ttl, clock);

        var admin = await pdp.QueryAsync(Query("admin", DolibarrActionSpecs.OrderCreateKey), default);
        var inactive = await pdp.QueryAsync(Query("zhao", DolibarrActionSpecs.ProductQueryKey), default);

        Assert.True(admin.Allow);
        Assert.False(inactive.Allow);
        Assert.Equal("subject inactive in dolibarr", inactive.Reason);
    }

    [Fact]
    public async Task 快照缺失或过期都拒绝_不回落本地白名单()
    {
        var clock = new FakeClock();
        var snapshot = new DolibarrPermissionSnapshot();
        var pdp = new DolibarrPermissionPdp(snapshot, Ttl, clock);

        // 即使主体在本地白名单 wang 里，快照缺失也必须拒绝。
        var missing = await pdp.QueryAsync(Query("wang", DolibarrActionSpecs.ProductQueryKey), default);
        Assert.False(missing.Allow);
        Assert.Equal(DolibarrPermissionPdp.SnapshotUnavailableReason, missing.Reason);

        snapshot.Publish("wang", Rights("wang", flags: ["produit.lire"]), clock.GetUtcNow());
        Assert.True((await pdp.QueryAsync(Query("wang", DolibarrActionSpecs.ProductQueryKey), default)).Allow);

        clock.Advance(Ttl + TimeSpan.FromSeconds(1));
        var expired = await pdp.QueryAsync(Query("wang", DolibarrActionSpecs.ProductQueryKey), default);
        Assert.False(expired.Allow);
        Assert.Equal(DolibarrPermissionPdp.SnapshotUnavailableReason, expired.Reason);
    }

    [Fact]
    public async Task 刷新失败清除快照后从放行变拒绝()
    {
        var clock = new FakeClock();
        var snapshot = new DolibarrPermissionSnapshot();
        snapshot.Publish("wang", Rights("wang", flags: ["reception.creer"]), clock.GetUtcNow());
        var pdp = new DolibarrPermissionPdp(snapshot, Ttl, clock);

        Assert.True((await pdp.QueryAsync(Query("wang", DolibarrActionSpecs.ReceptionCreateKey), default)).Allow);

        snapshot.Clear("wang");

        var after = await pdp.QueryAsync(Query("wang", DolibarrActionSpecs.ReceptionCreateKey), default);
        Assert.False(after.Allow);
        Assert.Equal(DolibarrPermissionPdp.SnapshotUnavailableReason, after.Reason);
    }

    [Fact]
    public async Task 未知动作键在快照模式下拒绝()
    {
        var clock = new FakeClock();
        var snapshot = new DolibarrPermissionSnapshot();
        snapshot.Publish("wang", Rights("wang", isAdmin: true), clock.GetUtcNow());
        var pdp = new DolibarrPermissionPdp(snapshot, Ttl, clock);

        var decision = await pdp.QueryAsync(Query("wang", "dolibarr.unknown.action"), default);

        Assert.False(decision.Allow);
        Assert.Contains("unknown capability", decision.Reason);
    }

    [Fact]
    public async Task 第2道闸读快照零外部调用_不碰执行体计数()
    {
        var snapshot = new DolibarrPermissionSnapshot();
        snapshot.Publish("wang", Rights("wang", flags: ["fournisseur.commande.creer"]), DateTimeOffset.UtcNow);
        var stub = new CountingTransport();
        var set = new DolibarrActionSet(
            new DolibarrOptions("http://127.0.0.1:8090", "test-key", AllowWrites: true),
            stub, snapshot, Ttl);

        var decision = await set.Permissions.QueryAsync(
            Query("wang", DolibarrActionSpecs.OrderCreateKey), default);

        Assert.True(decision.Allow);
        Assert.Empty(stub.Calls);
        Assert.Equal(0, set.Adapter.HttpCallCount);
    }

    [Fact]
    public async Task 默认构造仍是本地白名单_原有行为不变()
    {
        var pdp = new DolibarrPermissionPdp();

        Assert.True((await pdp.QueryAsync(Query("wang", DolibarrActionSpecs.OrderCreateKey), default)).Allow);
        Assert.False((await pdp.QueryAsync(Query("zhao", DolibarrActionSpecs.ProductQueryKey), default)).Allow);
    }

    [Fact]
    public async Task 权限读取器用真实响应字段压平权限树()
    {
        var transport = new CountingTransport
        {
            Status = 200,
            Body = """
            {
              "id": "1", "login": "admin", "admin": "1", "statut": "1",
              "rights": {
                "produit": { "lire": 1, "creer": 1 },
                "societe": { "lire": "1" },
                "fournisseur": {
                  "lire": 1,
                  "commande": { "lire": 1, "creer": "1", "approuver": 1 }
                },
                "reception": { "lire": 1, "creer": 1, "supprimer": 0 }
              }
            }
            """,
        };
        var reader = new DolibarrRightsReader(transport);

        var rights = await reader.ReadAsync("admin", default);

        Assert.NotNull(rights);
        Assert.Equal(1, rights!.UserId);
        Assert.Equal("admin", rights.Login);
        Assert.True(rights.IsActive);
        Assert.True(rights.IsAdmin);
        Assert.True(rights.Has("produit.lire"));
        Assert.True(rights.Has("societe.lire"));
        Assert.True(rights.Has("fournisseur.commande.creer"));
        Assert.True(rights.Has("reception.creer"));
        Assert.False(rights.Has("reception.supprimer"));
        Assert.Equal("GET /users/login/admin?includepermissions=1", transport.Calls.Single());
    }

    [Fact]
    public async Task 权限读取失败一律返回空_不猜权限()
    {
        var notFound = new CountingTransport { Status = 404, Body = """{"error":{"code":404}}""" };
        var malformed = new CountingTransport { Status = 200, Body = "not json" };
        var transportError = new CountingTransport { Status = 0, Body = "", TransportError = "timeout" };

        Assert.Null(await new DolibarrRightsReader(notFound).ReadAsync("zhao", default));
        Assert.Null(await new DolibarrRightsReader(malformed).ReadAsync("wang", default));
        Assert.Null(await new DolibarrRightsReader(transportError).ReadAsync("wang", default));
        Assert.Null(await new DolibarrRightsReader(null).ReadAsync("wang", default));
    }

    [Fact]
    public async Task 登录名做URL转义_防止路径注入()
    {
        var transport = new CountingTransport { Status = 404, Body = "{}" };
        var reader = new DolibarrRightsReader(transport);

        _ = await reader.ReadAsync("a/../admin", default);

        Assert.Equal("GET /users/login/a%2F..%2Fadmin?includepermissions=1", transport.Calls.Single());
    }

    // ── 装置 ──────────────────────────────────────────────────────

    private static PermissionQuery Query(string subject, string actionKey)
        => new(subject, actionKey, actionKey);

    private static DolibarrSubjectRights Rights(
        string login, bool isActive = true, bool isAdmin = false, string[]? flags = null)
        => new(1, login, isActive, isAdmin, new HashSet<string>(flags ?? [], StringComparer.Ordinal));

    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class CountingTransport : IDolibarrTransport
    {
        public int Status { get; set; } = 200;
        public string Body { get; set; } = "{}";
        public string? TransportError { get; set; }
        public List<string> Calls { get; } = [];

        public ValueTask<DolibarrResponse> SendAsync(string method, string path, string? jsonBody, CancellationToken ct)
        {
            Calls.Add($"{method} {path}");
            return ValueTask.FromResult(new DolibarrResponse(Status, Body, TransportError));
        }
    }
}
