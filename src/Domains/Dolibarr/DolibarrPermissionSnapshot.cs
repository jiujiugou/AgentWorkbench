namespace AgentWorkbench.Dolibarr;

using System.Collections.Concurrent;

/// <summary>
/// 从 Dolibarr 读回的一个主体的权限快照。只保留判定需要的字段，
/// 不保存口令、邮箱等无关信息；<see cref="Flags"/> 是 <c>rights</c> 树压平后的
/// 点路径（如 <c>fournisseur.commande.creer</c>），只保留显式为真的项。
/// </summary>
public sealed record DolibarrSubjectRights(
    int UserId,
    string Login,
    bool IsActive,
    bool IsAdmin,
    IReadOnlySet<string> Flags)
{
    public bool Has(string flag) => Flags.Contains(flag);
}

/// <summary>
/// 主体 → 对方权限位的内存快照。由后台刷新任务写，由第 2 道闸读；
/// <b>闸内不发起任何外部调用</b>——这是它与「在 PDP 里同步读对方」的分界。
///
/// <para>
/// 失效语义全部指向拒绝：没有条目、条目过期、刷新失败被清除，结果都是
/// <see cref="TryGet"/> 返回 false，由 PDP 判 <c>permission_snapshot_unavailable</c>。
/// 不保留「上一次的旧值」兜底，否则对方撤权后旧权限会在进程里继续生效。
/// </para>
/// </summary>
public sealed class DolibarrPermissionSnapshot
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>发布一次成功读取。发布时刻由调用方传入，便于测试控制时钟。</summary>
    public void Publish(string subject, DolibarrSubjectRights rights, DateTimeOffset fetchedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentNullException.ThrowIfNull(rights);
        _entries[subject] = new Entry(rights, fetchedAt);
    }

    /// <summary>读取未过期的快照。过期、缺失、时钟倒退都返回 false。</summary>
    public bool TryGet(string subject, DateTimeOffset now, TimeSpan ttl, out DolibarrSubjectRights rights)
    {
        if (_entries.TryGetValue(subject, out var entry))
        {
            var age = now - entry.FetchedAt;
            if (age >= TimeSpan.Zero && age <= ttl)
            {
                rights = entry.Rights;
                return true;
            }
        }

        rights = null!;
        return false;
    }

    /// <summary>刷新失败时清除该主体——读不到就拒绝，不拿旧值继续放行。</summary>
    public void Clear(string subject) => _entries.TryRemove(subject, out _);

    /// <summary>当前已发布的主体集合（诊断用）。</summary>
    public IReadOnlyCollection<string> Subjects => _entries.Keys.ToArray();

    private sealed record Entry(DolibarrSubjectRights Rights, DateTimeOffset FetchedAt);
}
