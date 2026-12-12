namespace AgentWorkbench.ApplicationTests.Execution;

using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Dolibarr;
using AgentWorkbench.Ports;
using Xunit;
using AgentWorkbench.ApplicationTests.Support;
using AgentWorkbench.TestKit;

/// <summary>
/// 正本 §4.3 / P05：写动作执行前落一份对方状态快照。
///
/// <para>
/// 命题：<b>「改之前是什么」不能只靠域自己记得读。</b>这是审计的半条证据，
/// 而域漏读不会报错——只在事后有人问「这次写造成了多大变化」时才发现答不出来。
/// 所以底座自己读、自己落，域只声明「用哪个读口读」。
/// </para>
///
/// <para>
/// 判据三条（P05-1 / P05-2 / P05-3，P05-3 在装配期那份文件里）：
/// 写之前先读、读在写之前、结果里带前像；前像读不到就不写；声明可收回却没前像 → 装配失败。
/// </para>
///
/// <para>
/// 负控（改哪里会红）：
/// <list type="bullet">
/// <item>把 <c>ExecuteAsync</c> 里的前像读取整段删掉 → P05_1 红（前像为空、GET 只一次）。</item>
/// <item>把前像读取挪到 <c>TryBeginExecutionAsync</c> 之后 → P05_1 红（顺序对了但领取在前，
///       断言「第一次调用是 GET」仍然成立，故这条专门断言调用序列首位——挪位后领取先跑，
///       前像读不再是首调）。见下方断言。</item>
/// <item>把 <c>ReadBeforeImageAsync</c> 的失败分支改成「读不到也照写」→ P05_2 红。</item>
/// </list>
/// </para>
/// </summary>
public sealed class BeforeImageTests
{
    [Fact]
    public async Task P05_1_写之前先读前像_读在写之前且随结果落库()
    {
        // 走 ActionRunService 真链路：校验采购单前读一次现状，校验后再回读一次确认。
        // 传输替身记下每一次 HTTP，「前像读在写之前」只能靠调用顺序证明。
        var stub = new StubDolibarrTransport();
        stub.OnGet("/supplierorders/1", 200,
            """{"id":1,"ref":"PO-DRAFT","statut":"0","total_ttc":100,"lines":[]}""");
        stub.OnPost("/supplierorders/1/validate", 200, "");
        var set = new DolibarrActionSet(Options(), stub);
        var (service, _, store) = TestHarness.Create(set);

        var result = await service.RunAsync(
            Req("p05-before", DolibarrActionSpecs.OrderValidateKey, """{"order_id":1}"""), default);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);

        // ① 前像真的读到了：内容来自对方，不是我们自己编的。
        Assert.NotNull(result.BeforeImage);
        Assert.Equal("0", result.BeforeImage!.Value.GetProperty("status").GetString());

        // ② 顺序：「改之前」必须早于「改」。第一次出网是读，不是写。
        Assert.Equal("GET", stub.Calls[0].Method);
        Assert.Equal("/supplierorders/1", stub.Calls[0].Path);
        var postIndex = stub.Calls.FindIndex(c => c.Method == "POST");
        Assert.True(postIndex > 0, "写动作之前必须先有一次读；否则前像只能是猜的。");

        // ③ 两次 GET：一次前像、一次写后回读。没有前像读取时这里只有一次。
        Assert.Equal(2, stub.Calls.Count(c => c.Method == "GET" && c.Path == "/supplierorders/1"));

        // ④ 落库：证据跟着结果一起存，事后再查不必回头拼。
        var persisted = await store.LoadResultAsync("p05-before", default);
        Assert.NotNull(persisted);
        Assert.NotNull(persisted!.BeforeImage);
        Assert.Equal("0", persisted.BeforeImage!.Value.GetProperty("status").GetString());
    }

    [Fact]
    public async Task P05_2_前像读不到时写不发()
    {
        // 前像读失败（对方读口 500 / 超时）：这次写直接拒绝，零外部写。
        // 理由：写下去之后「改之前是什么」永远补不回来，这份证据不能事后追补。
        var stub = new StubDolibarrTransport();
        stub.OnGet("/supplierorders/1", 500, """{"error":{"code":500,"message":"boom"}}""");
        stub.OnPost("/supplierorders/1/validate", 200, "");
        var set = new DolibarrActionSet(Options(), stub);
        var (service, _, _) = TestHarness.Create(set);

        var result = await service.RunAsync(
            Req("p05-noimage", DolibarrActionSpecs.OrderValidateKey, """{"order_id":1}"""), default);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(ActionRejectionCodes.BeforeImageUnavailable, result.Code);

        // 零外部写：这是 fail-closed 的唯一可观察证据。
        Assert.DoesNotContain(stub.Calls, c => c.Method == "POST");
        Assert.Null(result.BeforeImage);
    }

    [Fact]
    public async Task P05_3_新建类动作不读前像_但明确落不存在()
    {
        // 建单的前像是「不存在」。不能靠读一个不存在的对象推出来——
        // 那会拿到 404，而 404 与「读口坏了」在底座眼里分不开。
        var stub = new StubDolibarrTransport();
        stub.OnPost("/supplierorders", 200, """{"id":7,"ref":"PO-NEW"}""");
        stub.OnGet("/supplierorders/7", 200,
            """{"id":7,"ref":"PO-NEW","statut":"0","total_ttc":100,"lines":[]}""");
        var set = new DolibarrActionSet(Options(), stub);
        var (service, _, _) = TestHarness.Create(set);

        var result = await service.RunAsync(
            Req("p05-create", DolibarrActionSpecs.OrderCreateKey,
                """{"supplier_id":1,"lines":[{"product_id":1,"qty":1,"unit_price":10}]}"""), default);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.NotNull(result.BeforeImage);
        Assert.False(result.BeforeImage!.Value.GetProperty("exists").GetBoolean());

        // 建单之前不去读一个还不存在的对象。
        Assert.DoesNotContain(stub.Calls, c => c.Method == "GET" && c.Path == "/supplierorders/0");
    }

    private static DolibarrOptions Options()
        => new("http://127.0.0.1:8090", "test-key", AllowWrites: true);

    private static ActionRequest Req(string id, string actionKey, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new ActionRequest(id, "wang", actionKey, doc.RootElement.Clone(), id);
    }
}
