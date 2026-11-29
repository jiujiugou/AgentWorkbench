using AgentWorkbench.Runtime.Session;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Session;

/// <summary>
/// 记忆作用域的构造口径：<see cref="MemoryScope.Type"/> 决定隔离维度、
/// <see cref="MemoryScope.Id"/> 决定维度内的实例。
///
/// 召回查询直接拿这两个字段当过滤条件（见 <c>SqliteMemoryItemRepository</c>），
/// 构造时写错一个字段，隔离就在库层被绕过——这类错误编译期看不出来，只能靠这里钉住。
/// </summary>
public sealed class MemoryScopeTests
{
    // 负控：把 User 工厂写成 new(MemoryScopeTypes.Agent, userId)（任一工厂交叉都算），
    //       对应那条 (Type, Id) 断言红——A 用户的记忆会落到 agent 维度，人人可见。
    [Fact]
    public void 三种具名作用域各自落到自己的维度_且Id原样保留()
    {
        var session = MemoryScope.Session("s-1");
        var user = MemoryScope.User("u-1");
        var agent = MemoryScope.Agent("a-1");

        Assert.Equal((MemoryScopeTypes.Session, "s-1"), (session.Type, session.Id));
        Assert.Equal((MemoryScopeTypes.User, "u-1"), (user.Type, user.Id));
        Assert.Equal((MemoryScopeTypes.Agent, "a-1"), (agent.Type, agent.Id));
    }

    // 负控：给 Global 填一个非空 Id（例如 "global"）→ 第一条断言红；
    //       让 Session 在 id 为空白时回落到 MemoryScope.Global（「没 id 就当全局」的常见写法）→ 后两条红：
    //       那样一次没带 id 的 run 会把记忆写成所有人都能召回的全局记忆。
    [Fact]
    public void 全局哨兵不与非空具名作用域重合()
    {
        Assert.Equal(string.Empty, MemoryScope.Global.Id);
        Assert.Equal(MemoryScopeTypes.Global, MemoryScope.Global.Type);

        Assert.NotEqual(MemoryScope.Global, MemoryScope.Session(string.Empty));
        Assert.NotEqual(MemoryScope.Global, MemoryScope.Session("   "));
    }
}
