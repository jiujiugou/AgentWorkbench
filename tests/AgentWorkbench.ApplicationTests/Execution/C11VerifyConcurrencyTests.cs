namespace AgentWorkbench.ApplicationTests.Execution;

using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Erp;
using AgentWorkbench.Ports;
using AgentWorkbench.Tools.Mcp;
using Xunit;
using AgentWorkbench.TestKit;

/// <summary>
/// C11 · 执行与查证的并发判据。
///
/// 场景：传输故障已经发生，同一张单的终态判定被两个线程同时触发
/// （真实成因：重试按钮被连点、回放与对账同时跑）。
/// 判据：写只外呼一次、查证只读一次、两边拿到的终态一致。
///
/// 为什么这条非要有：单线程版的「只查证不重放」已由 <see cref="TimeoutReconciliationTests"/> 钉住；
/// 但两个人同时点的时候，如果判重不在外呼之前，就会「查证被跑两遍」甚至「写被重放一次」——
/// 而那时两条线程各自的日志都是对的，只有把两次调用数加起来才看得出。
///
/// 负控（改哪里会红）：把去重从「外呼前占位」改成「外呼后记录」，
/// 两条线程都能进到写那一步 → <c>Equal(1, writes.CallCount)</c> 红。
/// </summary>
public sealed class C11VerifyConcurrencyTests
{
    [Fact]
    public async Task C11_两线程同时收口同一张单_外呼各只一次()
    {
        var writes = new CountingInvoker(
            ErpMcpBindings.DefaultCancelTool,
            ToolInvocationResult.Failure(ToolInvocationCodes.Unavailable, "Cannot reach Frappe"));
        var reads = new CountingInvoker(
            ErpMcpBindings.DefaultQueryTool,
            ToolInvocationResult.Success("""{"data":{"name":"PUR-ORD-2026-00042","docstatus":2}}"""));

        var set = new ReconcileActionSet(writes, reads);
        var (service, _, _) = TestHarness.Create(set);

        var request = new ActionRequest(
            "req-c11", "wang", ErpActionSpecs.CancelKey,
            JsonDocument.Parse("""{"document_id":"PUR-ORD-2026-00042"}""").RootElement.Clone(),
            "idem-c11");

        // 同一张单，两条线程同时收口。RunAsync 是 async 方法，调用即执行到第一个 await，
        // 所以第二次调用进入闸门时第一次已经挂在 IO 上——这正是要造的竞争窗口。
        var first = service.RunAsync(request, CancellationToken.None).AsTask();
        var second = service.RunAsync(request, CancellationToken.None).AsTask();
        var results = await Task.WhenAll(first, second);

        // 两个线程都必须拿到成功终态，且指向同一个对方单号——
        // 「同一张单」在并发下不能变成两张单的依据，就是这两条一起成立。
        Assert.All(results, r => Assert.Equal(ActionStatuses.Succeeded, r.Status));
        Assert.All(results, r => Assert.Equal("PUR-ORD-2026-00042", r.ExternalId));

        // 恰好一条真执行（verified_by_query），另一条被去重拦下并回放同一终态。
        // 这不是缺陷，是设计：第二个人不该再看一次对方系统，也不该被报错。
        Assert.Equal(1, results.Count(r => r.Code == ActionSuccessCodes.VerifiedByQuery));
        Assert.Equal(1, results.Count(r => r.Code != ActionSuccessCodes.VerifiedByQuery));

        // 断言的核心：外部各只被碰一次。写不重放、查证不重复。
        Assert.Equal(1, writes.CallCount);
        Assert.Equal(1, reads.CallCount);
    }

    private sealed class ReconcileActionSet : IActionSet
    {
        public ReconcileActionSet(IToolInvoker writes, IToolInvoker reads)
            => Executor = new DispatchingExecutor(writes, reads);

        public string Name => "Reconcile";
        public IActionSpecRegistry Specs => new ErpActionSpecRegistry();
        public ISchemaValidator Schema => new ErpSchemaValidator();
        public IPermissionQuery Permissions => new ErpPermissionPdp();
        public IBusinessRule Rules => new ErpBusinessRule();
        public IActionExecutor Executor { get; }
        public IApprovalGate Approvals => new ErpApprovalGate();
        public ActionSpec QuerySpec => ErpActionSpecs.Query;

        private sealed class DispatchingExecutor : IActionExecutor
        {
            private readonly McpActionExecutor _write;
            private readonly McpActionExecutor _read;

            public DispatchingExecutor(IToolInvoker writes, IToolInvoker reads)
            {
                _write = new McpActionExecutor(writes, [ErpMcpBindings.Cancel()]);
                _read = new McpActionExecutor(reads, [ErpMcpBindings.Query()]);
            }

            public ValueTask<ActionResult> ExecuteAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
                => spec.ActionKey == ErpActionSpecs.QueryKey
                    ? _read.ExecuteAsync(spec, request, ct)
                    : _write.ExecuteAsync(spec, request, ct);
        }
    }

    /// <summary>并发安全的计数器：这条判据要断言「恰好一次」，计数本身不能丢。</summary>
    private sealed class CountingInvoker : IToolInvoker
    {
        private readonly string _toolName;
        private readonly ToolInvocationResult _reply;
        private int _calls;

        public CountingInvoker(string toolName, ToolInvocationResult reply)
        {
            _toolName = toolName;
            _reply = reply;
        }

        public int CallCount => Volatile.Read(ref _calls);

        public bool Has(string toolName) => toolName == _toolName;

        public ValueTask<ToolInvocationResult> InvokeAsync(
            string toolName, JsonElement arguments, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return ValueTask.FromResult(_reply);
        }
    }
}
