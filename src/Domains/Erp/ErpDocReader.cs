namespace AgentWorkbench.Erp;

using System.Text.Json;
using AgentWorkbench.Ports;

/// <summary>
/// 域内只读单据的共用入口：走同一个只读工具，不产生任何副作用。
/// </summary>
/// <remarks>
/// 上游守卫与税务模板解析都要读对方单据。两处共用这一个入口，
/// 是为了让「读不到就是 null」只有一种实现 —— 一处改成失败时返回空对象，
/// 另一处就会悄悄放行，那种分歧很难从测试里看出来。
/// </remarks>
internal static class ErpDocReader
{
    /// <summary>
    /// 按 doctype + 单号读一张单；读不到、解析不了、拿不到 data 都返回 null。
    /// </summary>
    public static async ValueTask<JsonElement?> ReadAsync(
        IToolInvoker invoker, string doctype, string name, CancellationToken ct)
    {
        var arguments = JsonSerializer.SerializeToElement(new { doctype, name });
        var result = await invoker.InvokeAsync(ErpMcpBindings.DefaultQueryTool, arguments, ct);
        if (!result.Ok || string.IsNullOrWhiteSpace(result.Content)) return null;

        try
        {
            using var parsed = JsonDocument.Parse(result.Content);
            var root = parsed.RootElement;
            return root.TryGetProperty("data", out var data) ? data.Clone() : root.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>取字符串字段；不是字符串就当没有。</summary>
    public static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString()
            : null;

    /// <summary>取数字字段；不是数字或越界就当没有。</summary>
    public static decimal? Number(JsonElement element, string name)
        => element.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.Number
           && node.TryGetDecimal(out var value)
            ? value
            : null;
}
