namespace AgentWorkbench.ActionGateway;

using AgentWorkbench.Ports;

/// <summary>ActionResult 的底座侧构造助手。Data 恒为空对象，业务内容由动作域填。</summary>
public static class ActionResults
{
    private static readonly JsonElement EmptyData = CreateEmptyData();

    private static JsonElement CreateEmptyData()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }

    public static JsonElement Empty => EmptyData;

    public static ActionResult Reject(string requestId, string code, string? errorCode = null)
        => new(requestId, ActionStatuses.Rejected, code, null, errorCode ?? code, EmptyData);

    public static ActionResult Fail(string requestId, string code, string? errorCode = null)
        => new(requestId, ActionStatuses.Failed, code, null, errorCode ?? code, EmptyData);

    /// <summary>
    /// 托管：不知道成没成，冻结等人接手。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="Fail"/> 的区别不是措辞：<c>failed</c> 会让调用方重做，
    /// <c>escrowed</c> 必须让调用方停手。用错这两个等于把「不知道」变成「再做一遍」，
    /// 而副作用可能已经发生过一次。
    /// <para>
    /// ExternalId 允许为空——恰恰因为不知道对方有没有留下记录。
    /// 有人会在托管时想填一个「疑似单号」；不要填，猜出来的外部单号会污染审计。
    /// </para>
    /// </remarks>
    public static ActionResult Escrow(string requestId, string code)
        => new(requestId, ActionStatuses.Escrowed, code, null, code, EmptyData);
}
