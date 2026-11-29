namespace AgentWorkbench.ApplicationTests.ActionGateway;

using System.Text.Json;
using AgentWorkbench.Erp;
using AgentWorkbench.Ports;
using Xunit;

/// <summary>
/// 第 3 道闸（业务规则）的判据：金额档位按动作取字段 —— 采购单读 <c>amount</c>，付款单读 <c>paid_amount</c>。
/// </summary>
/// <remarks>
/// 在此之前这条规则只有 S 系列与流程测试间接覆盖，没有一个「档位到底判没判」的直接判据。
/// 接了付款单之后它开始分字段取值，间接覆盖拦不住「取错字段」这种事 —— 取错了照样全绿。
/// </remarks>
public sealed class ErpBusinessRuleTests
{
    private readonly ErpBusinessRule _rule = new();

    [Fact]
    public async Task 采购单金额未超档位放行()
    {
        var decision = await Evaluate(ErpActionSpecs.SubmitKey, """{"document_id":"PO-1","amount":50000}""");

        Assert.True(decision.Allow, decision.Reason);
        Assert.NotEmpty(decision.Evidence!);
    }

    [Fact]
    public async Task 采购单金额超档位拒绝_并指出依据条款()
    {
        var decision = await Evaluate(ErpActionSpecs.SubmitKey, """{"document_id":"PO-1","amount":50000.01}""");

        Assert.False(decision.Allow);
        Assert.Contains("第 7 条", decision.Reason);
        Assert.Contains(decision.Evidence!, e => e.FragmentId == "clause-7");
    }

    [Fact]
    public async Task 付款金额读的是paid_amount而不是amount()
    {
        // 负控点：把 RequiresAmount 里两个 Payment 键去掉 → 本条的「拒」变「放行」，红；
        //         把 TryReadAmount 的字段选择改成一律读 amount → 付款单读不到金额，也被拒但原因不同，
        //         断言里的「第 7 条」不出现 → 红。
        var decision = await Evaluate(
            ErpActionSpecs.PaymentSubmitKey, """{"document_id":"ACC-PAY-1","paid_amount":60000}""");

        Assert.False(decision.Allow);
        Assert.Contains("第 7 条", decision.Reason);
    }

    [Fact]
    public async Task 付款金额未超档位放行()
    {
        var decision = await Evaluate(
            ErpActionSpecs.PaymentCreateKey, """{"document_id":"PE-1","paid_amount":50000}""");

        Assert.True(decision.Allow, decision.Reason);
    }

    [Fact]
    public async Task 一次性带两个金额字段不会挑一个判()
    {
        // 字段名与动作绑定，不做「先试 amount 再试 paid_amount」的回退 ——
        // 回退会让另一个字段变成没人看的摆设。付款动作只认 paid_amount：
        // 这里 paid_amount 未超档，即便 amount 写了超档的数也不影响结论，反之亦然。
        var onlyAmount = await Evaluate(
            ErpActionSpecs.PaymentSubmitKey, """{"document_id":"ACC-PAY-1","amount":999999}""");
        Assert.False(onlyAmount.Allow); // 付款动作看不到 amount → 金额缺失 → 拒

        var bothInScope = await Evaluate(
            ErpActionSpecs.PaymentSubmitKey, """{"document_id":"ACC-PAY-1","amount":999999,"paid_amount":1}""");
        Assert.True(bothInScope.Allow, bothInScope.Reason); // 只按 paid_amount 判
    }

    [Fact]
    public async Task 不涉及金额的动作直接放行_不必自带金额()
    {
        // 早先这里对一切原语读 amount，导致只读查询被「金额缺失」拒掉。
        // 负控点：把 RequiresAmount 改成恒 true → 本条红。
        foreach (var key in new[]
                 {
                     ErpActionSpecs.QueryKey, ErpActionSpecs.CancelKey,
                     ErpActionSpecs.ReceiptCreateKey, ErpActionSpecs.ReceiptSubmitKey,
                     ErpActionSpecs.InvoiceCreateKey, ErpActionSpecs.InvoiceSubmitKey,
                 })
        {
            var decision = await Evaluate(key, """{"document_id":"X-1"}""");
            Assert.True(decision.Allow, $"{key}: {decision.Reason}");
        }
    }

    private async Task<RuleDecision> Evaluate(string actionKey, string json)
    {
        var request = new ActionRequest(
            "req-rule", "wang", actionKey, JsonDocument.Parse(json).RootElement.Clone(), null);
        return await _rule.EvaluateAsync(request, CancellationToken.None);
    }
}
