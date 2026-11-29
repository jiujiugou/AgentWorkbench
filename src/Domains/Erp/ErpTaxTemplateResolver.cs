namespace AgentWorkbench.Erp;

using System.Text.Json;
using AgentWorkbench.Ports;

/// <summary>税务模板解析的拒绝码。</summary>
public static class ErpTaxCodes
{
    /// <summary>调用方自带税额行 —— 税率只能来自对方的税务模板。</summary>
    public const string TaxRowsNotAllowed = "tax_rows_not_allowed";

    /// <summary>读不到模板，或模板里没有税额行 —— 不猜税率。</summary>
    public const string TaxTemplateUnreadable = "tax_template_unreadable";
}

/// <summary>
/// 把「对方税务模板里的税率」展开成单据子表。
/// </summary>
/// <remarks>
/// <para>
/// 为什么需要它：Frappe 的 REST 建单不会像网页表单那样按 <c>taxes_and_charges</c>
/// 自动带出 <c>taxes</c> 子表。只传模板名，建出来的单税额是 0 —— 这一条已经在真站上量到过。
/// </para>
/// <para>
/// 为什么不直接让调用方传税额行：那样「税率多少」就由我们这边说了算，
/// 而税率是对方的制度数据。这里让调用方只给模板名，我们**读对方模板**取税率行，
/// 再原样交给执行体。税额仍由 Frappe 按行算 —— 我们没有复制它的算术。
/// </para>
/// <para>
/// 这是「判定依据来自对方制度条文」的一个真实落点：模板是对方的制度条文，
/// 5 万档位那种写死在我们代码里的判定，和这里形成对照。
/// </para>
/// </remarks>
public sealed class ErpTaxTemplateResolver : IActionExecutor
{
    private const string TemplateDoctype = "Purchase Taxes and Charges Template";
    private const string TemplateArgument = "taxes_and_charges";
    private const string TaxRowsArgument = "taxes";

    // 只转发这些子表列；description 是给人看的，rate 决定税额，account_head 决定科目。
    private static readonly string[] RowFields =
        ["charge_type", "account_head", "rate", "description", "category"];

    private readonly IActionExecutor _inner;
    private readonly IToolInvoker _invoker;

    public ErpTaxTemplateResolver(IActionExecutor inner, IToolInvoker invoker)
    {
        _inner = inner;
        _invoker = invoker;
    }

    public async ValueTask<ActionResult> ExecuteAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
    {
        if (!string.Equals(spec.ActionKey, ErpActionSpecs.DraftKey, StringComparison.Ordinal) ||
            !request.Arguments.TryGetProperty(TemplateArgument, out var templateNode) ||
            templateNode.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(templateNode.GetString()))
        {
            return await _inner.ExecuteAsync(spec, request, ct);
        }

        // 调用方不得自带税额行。否则「模板说的是 7%，请求写的是 0%」时，
        // 到底按哪个算就成了没人判定的事 —— 宁可拒，也不做这种双重来源。
        if (request.Arguments.TryGetProperty(TaxRowsArgument, out _))
            return Reject(request.RequestId, ErpTaxCodes.TaxRowsNotAllowed,
                "税额行只能来自对方的税务模板，请求不得自带 taxes");

        var template = await ErpDocReader.ReadAsync(_invoker, TemplateDoctype, templateNode.GetString()!, ct);
        if (template is null)
            return Reject(request.RequestId, ErpTaxCodes.TaxTemplateUnreadable,
                $"读不到税务模板 {templateNode.GetString()}，不猜税率");

        if (!template.Value.TryGetProperty("taxes", out var rows) || rows.ValueKind != JsonValueKind.Array ||
            rows.GetArrayLength() == 0)
            return Reject(request.RequestId, ErpTaxCodes.TaxTemplateUnreadable,
                $"税务模板 {templateNode.GetString()} 里没有税额行，不猜税率");

        var rowValues = new List<JsonElement>();
        foreach (var row in rows.EnumerateArray())
        {
            var cells = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var field in RowFields)
            {
                if (row.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Null)
                    cells[field] = value.Clone();
            }
            if (!cells.ContainsKey("rate") || !cells.ContainsKey("account_head")) continue;
            rowValues.Add(JsonSerializer.SerializeToElement(cells));
        }

        if (rowValues.Count == 0)
            return Reject(request.RequestId, ErpTaxCodes.TaxTemplateUnreadable,
                $"税务模板 {templateNode.GetString()} 的税额行缺 rate 或 account_head，不猜税率");

        // 构造一份新请求：原参数一个不改，只补 taxes。
        // 不修改原 Arguments —— 请求是判定的输入，不能在执行途中被悄悄改写。
        var merged = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in request.Arguments.EnumerateObject())
            merged[property.Name] = property.Value.Clone();
        merged[TaxRowsArgument] = JsonSerializer.SerializeToElement(rowValues);

        var expanded = new ActionRequest(
            request.RequestId, request.Subject, request.ActionKey,
            JsonSerializer.SerializeToElement(merged), request.IdempotencyKey);

        return await _inner.ExecuteAsync(spec, expanded, ct);
    }

    private static ActionResult Reject(string requestId, string code, string reason)
        => new(requestId, ActionStatuses.Rejected, code, null, code,
            JsonSerializer.SerializeToElement(new { reason }));
}
