namespace AgentWorkbench.ApplicationTests.ActionGateway;

using System.Text.Json;
using AgentWorkbench.Erp;
using AgentWorkbench.Ports;
using Xunit;

/// <summary>
/// 税务模板解析的判据：调用方只给模板名，税率行必须来自对方的模板。
/// </summary>
/// <remarks>
/// 这一组回答的不是「税额算得对不对」（那是 Frappe 的事），
/// 而是「税率从哪来」—— 答案必须是对方系统里的模板，不是请求，也不是我们代码里的常量。
/// </remarks>
public sealed class ErpTaxTemplateResolverTests
{
    private const string TemplateWithRows = """
        {"data":{"name":"Singapore Tax - 1","taxes":[
          {"charge_type":"On Net Total","account_head":"GST - 1","rate":7,"description":"GST @ 7.0","category":"Total"}
        ]}}
        """;

    [Fact]
    public async Task 带模板名时从对方模板取税率行_注入到请求()
    {
        var invoker = new StubInvoker(TemplateWithRows);
        var inner = new CapturingExecutor();
        var resolver = new ErpTaxTemplateResolver(inner, invoker);

        var result = await resolver.ExecuteAsync(
            ErpActionSpecs.Draft,
            Request("""{"document_id":"PO-T1","amount":45,"taxes_and_charges":"Singapore Tax - 1"}"""),
            CancellationToken.None);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        var args = Assert.Single(inner.Seen).Arguments;
        Assert.Equal("Singapore Tax - 1", args.GetProperty("taxes_and_charges").GetString());
        var row = Assert.Single(args.GetProperty("taxes").EnumerateArray());
        Assert.Equal(7, row.GetProperty("rate").GetInt32());
        Assert.Equal("GST - 1", row.GetProperty("account_head").GetString());
        Assert.Equal(1, invoker.Calls.Count); // 只读模板一次
    }

    [Fact]
    public async Task 税额仍由对方算_我们不写grand_total也不算税()
    {
        var invoker = new StubInvoker(TemplateWithRows);
        var inner = new CapturingExecutor();
        var resolver = new ErpTaxTemplateResolver(inner, invoker);

        await resolver.ExecuteAsync(
            ErpActionSpecs.Draft,
            Request("""{"document_id":"PO-T2","amount":45,"taxes_and_charges":"Singapore Tax - 1"}"""),
            CancellationToken.None);

        var args = Assert.Single(inner.Seen).Arguments;
        Assert.False(args.TryGetProperty("grand_total", out _));
        Assert.False(args.TryGetProperty("total_taxes_and_charges", out _));
    }

    [Fact]
    public async Task 请求自带税额行被拒_税率不能有两个来源()
    {
        // 负控点：删掉「请求自带 taxes 就拒」那一段 → 本条红
        //（请求写 rate=0，模板写 rate=7，到底按谁算就没人判定了）。
        var invoker = new StubInvoker(TemplateWithRows);
        var inner = new CapturingExecutor();
        var resolver = new ErpTaxTemplateResolver(inner, invoker);

        var result = await resolver.ExecuteAsync(
            ErpActionSpecs.Draft,
            Request("""
                {"document_id":"PO-T3","amount":45,"taxes_and_charges":"Singapore Tax - 1",
                 "taxes":[{"charge_type":"On Net Total","account_head":"GST - 1","rate":0}]}
                """),
            CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ErpTaxCodes.TaxRowsNotAllowed, result.Code);
        Assert.Empty(inner.Seen);
    }

    [Fact]
    public async Task 读不到模板直接拒_不猜税率()
    {
        // fail-closed：模板读不到，就不许建这张带税的单。
        var invoker = new StubInvoker("""{"data":{}}"""); // 没有 taxes
        var inner = new CapturingExecutor();
        var resolver = new ErpTaxTemplateResolver(inner, invoker);

        var result = await resolver.ExecuteAsync(
            ErpActionSpecs.Draft,
            Request("""{"document_id":"PO-T4","amount":45,"taxes_and_charges":"No Such Template"}"""),
            CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ErpTaxCodes.TaxTemplateUnreadable, result.Code);
        Assert.Empty(inner.Seen);
    }

    [Fact]
    public async Task 模板里的行只透传白名单列_不把owner之类塞给对方()
    {
        // 负控点：把 RowFields 改成「整行原样透传」→ 本条红
        //（owner / modified / parent 这类元数据会被当成业务字段写回去）。
        var invoker = new StubInvoker("""
            {"data":{"taxes":[{"charge_type":"On Net Total","account_head":"GST - 1","rate":7,
                               "owner":"someone@x.com","parent":"Singapore Tax - 1","idx":1}]}}
            """);
        var inner = new CapturingExecutor();
        var resolver = new ErpTaxTemplateResolver(inner, invoker);

        await resolver.ExecuteAsync(
            ErpActionSpecs.Draft,
            Request("""{"document_id":"PO-T5","amount":45,"taxes_and_charges":"Singapore Tax - 1"}"""),
            CancellationToken.None);

        var row = Assert.Single(Assert.Single(inner.Seen).Arguments.GetProperty("taxes").EnumerateArray());
        Assert.True(row.TryGetProperty("rate", out _));
        Assert.False(row.TryGetProperty("owner", out _));
        Assert.False(row.TryGetProperty("parent", out _));
        Assert.False(row.TryGetProperty("idx", out _));
    }

    [Fact]
    public async Task 没带模板名的草稿原样透传_不产生额外只读调用()
    {
        var invoker = new StubInvoker(TemplateWithRows);
        var inner = new CapturingExecutor();
        var resolver = new ErpTaxTemplateResolver(inner, invoker);

        await resolver.ExecuteAsync(
            ErpActionSpecs.Draft,
            Request("""{"document_id":"PO-T6","amount":45}"""),
            CancellationToken.None);

        Assert.Empty(invoker.Calls);
        Assert.False(Assert.Single(inner.Seen).Arguments.TryGetProperty("taxes", out _));
    }

    [Fact]
    public async Task 非草稿动作不碰模板_取消动作不会去读税()
    {
        var invoker = new StubInvoker(TemplateWithRows);
        var inner = new CapturingExecutor();
        var resolver = new ErpTaxTemplateResolver(inner, invoker);

        await resolver.ExecuteAsync(
            ErpActionSpecs.PaymentCancel,
            Request("""{"document_id":"ACC-PAY-1"}"""),
            CancellationToken.None);

        Assert.Empty(invoker.Calls);
        Assert.Single(inner.Seen);
    }

    private static ActionRequest Request(string json)
        => new("req-tax", "wang", ErpActionSpecs.DraftKey,
            JsonDocument.Parse(json).RootElement.Clone(), "idem-tax");

    private sealed class CapturingExecutor : IActionExecutor
    {
        public List<ActionRequest> Seen { get; } = [];

        public ValueTask<ActionResult> ExecuteAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
        {
            Seen.Add(request);
            return ValueTask.FromResult(new ActionResult(
                request.RequestId, ActionStatuses.Succeeded, "ok", "EXT-1", null,
                JsonSerializer.SerializeToElement(new { ok = true })));
        }
    }

    /// <summary>只有只读工具桩：任何 doctype 都回放同一段模板 JSON。</summary>
    private sealed class StubInvoker : IToolInvoker
    {
        private readonly string _reply;

        public StubInvoker(string reply) => _reply = reply;

        public List<string> Calls { get; } = [];

        public bool Has(string toolName) => true;

        public ValueTask<ToolInvocationResult> InvokeAsync(
            string toolName, JsonElement arguments, CancellationToken ct)
        {
            Calls.Add(arguments.TryGetProperty("doctype", out var d) ? d.GetString() ?? "" : "");
            return ValueTask.FromResult(ToolInvocationResult.Success(_reply));
        }
    }
}
