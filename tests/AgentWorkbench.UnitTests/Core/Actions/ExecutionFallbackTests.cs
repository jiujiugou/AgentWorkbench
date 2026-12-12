using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Ports;
using Xunit;
using AgentWorkbench.TestKit;

namespace AgentWorkbench.UnitTests.Core.Actions;

/// <summary>
/// 变异测试查出的两处执行期分叉补测：幂等领取失败后的回退，与参数为「未定义」时的落痕。
///
/// 两条都是「改坏了不会有人发现」的位置——前者会退化成一律报重复领取，
/// 后者会让整条链在写轨迹时抛异常。不属于 S 系列流程验收。
/// </summary>
public sealed class ExecutionFallbackTests
{
    /// <summary>
    /// 让「终态回放」与「幂等领取」两条路分叉的存储替身。
    ///
    /// Gate 阶段的第一次 <see cref="LoadResultAsync"/> 返回 null（假装终态缓存里没有），
    /// 领取失败后的第二次才返回既有终态——这正是「终态还在、去重表里也有这一单」的中间态。
    /// 若两次都返回终态，请求会在 Gate 处被回放挡住，永远走不到领取那一步。
    /// </summary>
    private sealed class PriorResultStore : IActionRunStore
    {
        private readonly ActionResult _prior;
        private int _loads;

        public PriorResultStore(ActionResult prior) => _prior = prior;

        public int ClaimCalls { get; private set; }

        public ValueTask<RunCheckpoint?> LoadCheckpointAsync(string requestId, CancellationToken ct)
            => ValueTask.FromResult<RunCheckpoint?>(null);

        public ValueTask<IReadOnlyList<RunCheckpoint>> ListCheckpointsAsync(string state, CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<RunCheckpoint>>([]);

        public ValueTask<RunCheckpoint> SuspendAsync(
            string requestId,
            string state,
            string progressBlob,
            CancellationToken ct)
            => ValueTask.FromResult(new RunCheckpoint(requestId, state, progressBlob, DateTimeOffset.UtcNow));

        public ValueTask<RunCheckpoint?> ResumeAsync(string requestId, CancellationToken ct)
            => ValueTask.FromResult<RunCheckpoint?>(null);

        public ValueTask<bool> TryBeginExecutionAsync(
            string requestId, string? idempotencyKey, string progressBlob, CancellationToken ct)
        {
            ClaimCalls++;
            return ValueTask.FromResult(false); // 去重表里已经有这一单
        }

        public ValueTask<ActionResult?> LoadResultAsync(string requestId, CancellationToken ct)
        {
            _loads++;
            return ValueTask.FromResult<ActionResult?>(_loads == 1 ? null : _prior);
        }

        public ValueTask SaveResultAsync(ActionResult result, CancellationToken ct, bool auditComplete = true)
            => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task E1_领取失败时回退到既有终态而不是报重复领取()
    {
        // 负控：把 ActionRunService.ExecuteAsync 里 `existing ?? ActionResults.Reject(DuplicateClaim)`
        //       的 `existing ??` 去掉 → 返回 duplicate_claim，本条红。
        var set = new TestActionSet();
        var trace = new InMemoryTraceStore();
        var prior = new ActionResult(
            "req-claim",
            ActionStatuses.Succeeded,
            "completed",
            "EXT-PRIOR",
            null,
            JsonSerializer.SerializeToElement(new { ok = true }));
        var store = new PriorResultStore(prior);
        var service = new ActionRunService(set, trace, store, trace);
        var request = TestRequests.Create(requestId: "req-claim", actionKey: set.Spec.ActionKey);

        var result = await service.RunAsync(request, CancellationToken.None);

        Assert.Equal(1, store.ClaimCalls);
        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal("completed", result.Code);
        Assert.Equal("EXT-PRIOR", result.ExternalId);
        // 领取既已失败，就没有第二次副作用，执行体一次都不该被调用。
        Assert.Equal(0, set.ExecutorStub.CallCount);
    }

    [Fact]
    public async Task E2_参数为未定义时仍能落痕并执行()
    {
        // 负控：把 TraceEvents.RawArguments 的 `Undefined ? "{}" :` 去掉
        //       → 对 Undefined 的元素调 GetRawText() 抛 InvalidOperationException，本条红。
        var set = new TestActionSet();
        var (service, trace, _) = TestHarness.Create(set);
        var request = new ActionRequest("req-undef", "wang", set.Spec.ActionKey, default, "req-undef");

        var result = await service.RunAsync(request, CancellationToken.None);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.NotEmpty(trace.Events);
        // 不能记成空串，也不能让链路抛异常：参数快照统一落成空对象。
        Assert.All(trace.Events, e => Assert.Equal("{}", e.Arguments));
    }
}
