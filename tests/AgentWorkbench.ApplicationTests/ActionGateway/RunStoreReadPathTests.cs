using AgentWorkbench.ActionGateway;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.ApplicationTests.ActionGateway;

/// <summary>
/// 内存 run 存储的两处观测点补测：挂起/恢复计数器，与「取出即删」。
///
/// 后半条是审批幂等的前提——重复恢复必须拿不到，否则同一条待办会被执行两次。
/// 此前只有「某条用例顺带断言计数等于 0」，从没验过它会长。
/// </summary>
public sealed class RunStoreReadPathTests
{
    [Fact]
    public async Task T5_挂起恢复各自计数且取出即删()
    {
        // 负控：把 InMemoryActionRunStore.ResumeAsync 里的 ResumeCount++ 删掉或改成 --
        //       → 计数断言红；把 Remove 改成只读 GetValueOrDefault（取出不删）
        //       → 第二次恢复仍拿到值，末尾断言红。
        var store = new InMemoryActionRunStore();

        await store.SuspendAsync("req-1", ActionRunStates.PendingApproval, "blob", CancellationToken.None);
        Assert.Equal(1, store.SuspendCount);

        var first = await store.ResumeAsync("req-1", CancellationToken.None);
        Assert.NotNull(first);
        Assert.Equal(ActionRunStates.PendingApproval, first!.State);
        Assert.Equal(1, store.ResumeCount);

        // 取出即删：第二次恢复拿不到，宿主重复点击「批准」才不会重复执行。
        Assert.Null(await store.ResumeAsync("req-1", CancellationToken.None));
        Assert.Equal(2, store.ResumeCount);
    }
}
